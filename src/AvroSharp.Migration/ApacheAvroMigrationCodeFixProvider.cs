using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Simplification;

namespace AvroSharp.Migration;

/// <summary>
/// Rewrites what <see cref="ApacheAvroMigrationAnalyzer"/> finds. A call is rewritten only in the shapes whose
/// meaning is known to stay the same; the others keep their diagnostic, and the migration guide covers them.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ApacheAvroMigrationCodeFixProvider))]
[Shared]
public sealed class ApacheAvroMigrationCodeFixProvider : CodeFixProvider
{
    /// <inheritdoc/>
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(
        MigrationDiagnostics.SchemaParse.Id, MigrationDiagnostics.Fingerprint.Id, MigrationDiagnostics.SpecificWrite.Id, MigrationDiagnostics.SpecificRead.Id);

    /// <inheritdoc/>
    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    /// <inheritdoc/>
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || model is null || ApacheAvroSymbols.Create(model.Compilation) is not { } symbols)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            if (root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true).FirstAncestorOrSelf<InvocationExpressionSyntax>() is not { } invocation)
            {
                continue;
            }

            var rewrite = diagnostic.Id switch
            {
                "AVROMIG001" => SchemaParse(invocation, model, symbols, context.CancellationToken),
                "AVROMIG002" => Fingerprint(invocation),
                "AVROMIG003" => SpecificWrite(invocation, model, symbols, context.CancellationToken),
                "AVROMIG004" => SpecificRead(invocation, model, symbols, context.CancellationToken),
                _ => null,
            };
            if (rewrite is not null)
            {
                var title = diagnostic.Descriptor.Title.ToString(System.Globalization.CultureInfo.InvariantCulture);
                context.RegisterCodeFix(
                    CodeAction.Create(title, token => ApplyAsync(context.Document, root, rewrite, token), equivalenceKey: diagnostic.Id),
                    diagnostic);
            }
        }
    }

    private static Task<Document> ApplyAsync(Document document, SyntaxNode root, Rewrite rewrite, CancellationToken cancellationToken)
    {
        var generator = SyntaxGenerator.GetGenerator(document);
        return Task.FromResult(document.WithSyntaxRoot(rewrite(root, generator)));
    }

    // Schema.Parse(json) → AvroSchema.Parse(json), with the cast and the declared type it is assigned to.
    private static Rewrite? SchemaParse(InvocationExpressionSyntax invocation, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken)
    {
        var replaced = new System.Collections.Generic.List<(SyntaxNode Node, INamedTypeSymbol Type)>();
        SyntaxNode outer = invocation;
        while (outer.Parent is ParenthesizedExpressionSyntax parenthesized)
        {
            outer = parenthesized;
        }

        if (outer.Parent is CastExpressionSyntax cast)
        {
            if (symbols.AvroSharpSchemaType(model.GetTypeInfo(cast.Type, cancellationToken).Type) is not { } castType)
            {
                return null;
            }

            replaced.Add((cast.Type, castType));
            outer = cast;
        }

        if (outer.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Variables.Count: 1, Type: { IsVar: false } declared } } }
            && symbols.AvroSharpSchemaType(model.GetTypeInfo(declared, cancellationToken).Type) is { } declaredType)
        {
            replaced.Add((declared, declaredType));
        }

        return (root, generator) =>
        {
            var parse = generator.InvocationExpression(
                generator.MemberAccessExpression(Type(generator, symbols.AvroSchema), "Parse"),
                invocation.ArgumentList.Arguments.Select(argument => argument.Expression));
            return root.ReplaceNodes(
                replaced.Select(r => r.Node).Append(invocation),
                (original, _) => original == invocation
                    ? parse.WithTriviaFrom(invocation)
                    : Type(generator, replaced.First(r => r.Node == original).Type).WithTriviaFrom(original));
        };
    }

    // SchemaNormalization.ParsingFingerprint64(schema) → schema.Fingerprint64.
    private static Rewrite? Fingerprint(InvocationExpressionSyntax invocation)
    {
        if (invocation.ArgumentList.Arguments is not [{ Expression: var schema }])
        {
            return null;
        }

        return (root, _) => root.ReplaceNode(
            invocation,
            SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, Receiver(schema), SyntaxFactory.IdentifierName("Fingerprint64"))
                .WithTriviaFrom(invocation));
    }

    // writer.Write(value, new BinaryEncoder(stream)); → var avroBytes = value.ToAvroBytes(); stream.Write(avroBytes, 0, avroBytes.Length);
    private static Rewrite? SpecificWrite(InvocationExpressionSyntax invocation, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken)
    {
        if (invocation.Parent is not ExpressionStatementSyntax { Parent: BlockSyntax or GlobalStatementSyntax } statement
            || invocation.ArgumentList.Arguments is not [{ Expression: var value }, { Expression: BaseObjectCreationExpressionSyntax encoder }]
            || encoder.ArgumentList?.Arguments is not [{ Expression: var stream }]
            || !ApacheAvroSymbols.Is(model.GetTypeInfo(encoder, cancellationToken).Type, symbols.BinaryEncoder))
        {
            return null;
        }

        var name = UniqueName(model, statement.SpanStart, "avroBytes");
        return (root, _) =>
        {
            var bytes = SyntaxFactory.IdentifierName(name);
            var declaration = SyntaxFactory.LocalDeclarationStatement(
                SyntaxFactory.VariableDeclaration(
                    SyntaxFactory.IdentifierName("var"),
                    SyntaxFactory.SingletonSeparatedList(SyntaxFactory.VariableDeclarator(name).WithInitializer(SyntaxFactory.EqualsValueClause(
                        SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, Receiver(value), SyntaxFactory.IdentifierName("ToAvroBytes"))))))));
            var write = SyntaxFactory.ExpressionStatement(SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, Receiver(stream), SyntaxFactory.IdentifierName("Write")),
                SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(new[]
                {
                    SyntaxFactory.Argument(bytes),
                    SyntaxFactory.Argument(SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                    SyntaxFactory.Argument(SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, bytes, SyntaxFactory.IdentifierName("Length"))),
                }))));
            // Each on its own line, indented as the statement was; in top-level code, each a statement of its own.
            var indentation = statement.GetLeadingTrivia().Reverse().TakeWhile(trivia => trivia.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();
            StatementSyntax first = declaration.NormalizeWhitespace().WithLeadingTrivia(statement.GetLeadingTrivia()).WithTrailingTrivia(statement.GetTrailingTrivia());
            StatementSyntax second = write.NormalizeWhitespace().WithLeadingTrivia(indentation).WithTrailingTrivia(statement.GetTrailingTrivia());
            return statement.Parent is GlobalStatementSyntax global
                ? root.ReplaceNode(global, new SyntaxNode[] { SyntaxFactory.GlobalStatement(first), SyntaxFactory.GlobalStatement(second) })
                : root.ReplaceNode(statement, new SyntaxNode[] { first, second });
        };
    }

    // reader.Read(null, new BinaryDecoder(new MemoryStream(bytes))) → T.FromAvroBytes(bytes), when the reader was created
    // with the same schema as writer and reader schema: with different ones, it resolves, which needs the writer's
    // schema as an AvroSchema (FromAvroBytes(bytes, writerSchema)), and that is left to the guide.
    private static Rewrite? SpecificRead(InvocationExpressionSyntax invocation, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax { Expression: var receiver }
            || invocation.ArgumentList.Arguments is not [{ Expression: var reuse }, { Expression: BaseObjectCreationExpressionSyntax decoder }]
            || !IsNull(reuse)
            || decoder.ArgumentList?.Arguments is not [{ Expression: BaseObjectCreationExpressionSyntax memory }]
            || memory.ArgumentList?.Arguments is not [{ Expression: var bytes }]
            || !ApacheAvroSymbols.Is(model.GetTypeInfo(decoder, cancellationToken).Type, symbols.BinaryDecoder)
            || !ApacheAvroSymbols.Is(model.GetTypeInfo(memory, cancellationToken).Type, symbols.MemoryStream)
            || model.GetTypeInfo(bytes, cancellationToken).Type is not IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }
            || model.GetTypeInfo(receiver, cancellationToken).Type is not INamedTypeSymbol { TypeArguments: [var type] }
            || ReaderCreation(receiver, model, cancellationToken) is not { } creation
            || !SameSchema(creation, model, cancellationToken))
        {
            return null;
        }

        return (root, generator) => root.ReplaceNode(
            invocation,
            generator.InvocationExpression(generator.MemberAccessExpression(Type(generator, type, addImport: false), "FromAvroBytes"), bytes).WithTriviaFrom(invocation));
    }

    // The creation of the reader: the receiver itself, or the initializer of a local that is not assigned again.
    private static BaseObjectCreationExpressionSyntax? ReaderCreation(ExpressionSyntax receiver, SemanticModel model, CancellationToken cancellationToken)
    {
        if (receiver is BaseObjectCreationExpressionSyntax created)
        {
            return created;
        }

        if (receiver is not IdentifierNameSyntax || model.GetSymbolInfo(receiver, cancellationToken).Symbol is not ILocalSymbol local
            || local.DeclaringSyntaxReferences is not [var reference]
            || reference.GetSyntax(cancellationToken) is not VariableDeclaratorSyntax { Initializer.Value: BaseObjectCreationExpressionSyntax initializer } declarator)
        {
            return null;
        }

        // The local's scope: its block, or the file for top-level code.
        var body = declarator.Ancestors().FirstOrDefault(node => node is BlockSyntax or CompilationUnitSyntax);
        var assigned = body is null || body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
            SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left, cancellationToken).Symbol, local));
        return assigned ? null : initializer;
    }

    // new SpecificDatumReader<T>(schema, schema): both arguments name the same field, property, local or parameter.
    private static bool SameSchema(BaseObjectCreationExpressionSyntax creation, SemanticModel model, CancellationToken cancellationToken)
    {
        if (creation.ArgumentList?.Arguments is not [{ Expression: var writer }, { Expression: var reader }]
            || writer is not (IdentifierNameSyntax or MemberAccessExpressionSyntax) || reader is not (IdentifierNameSyntax or MemberAccessExpressionSyntax))
        {
            return false;
        }

        var writerSymbol = model.GetSymbolInfo(writer, cancellationToken).Symbol;
        return writerSymbol is IFieldSymbol or IPropertySymbol or ILocalSymbol or IParameterSymbol
            && SymbolEqualityComparer.Default.Equals(writerSymbol, model.GetSymbolInfo(reader, cancellationToken).Symbol);
    }

    // null, null!, default or default(T).
    private static bool IsNull(ExpressionSyntax expression) =>
        expression is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression, Operand: var operand } ? IsNull(operand)
        : expression.IsKind(SyntaxKind.NullLiteralExpression) || expression.IsKind(SyntaxKind.DefaultLiteralExpression) || expression is DefaultExpressionSyntax;

    // The type, as short as the file's usings allow; with addImport, AvroSharp's namespace is added to them.
    private static SyntaxNode Type(SyntaxGenerator generator, ITypeSymbol type, bool addImport = true) =>
        addImport
            ? generator.TypeExpression(type).WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation)
            : generator.TypeExpression(type).WithAdditionalAnnotations(Simplifier.Annotation);

    // An expression as the receiver of a member access, in parentheses unless it binds tighter.
    private static ExpressionSyntax Receiver(ExpressionSyntax expression) =>
        expression is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax or ThisExpressionSyntax
            ? expression.WithoutTrivia()
            : SyntaxFactory.ParenthesizedExpression(expression.WithoutTrivia());

    private static string UniqueName(SemanticModel model, int position, string name)
    {
        var candidate = name;
        for (var n = 2; model.LookupSymbols(position, name: candidate).Length > 0 || Declared(model, position, candidate); n++)
        {
            candidate = name + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    // A local declared later in the same block also takes the name.
    private static bool Declared(SemanticModel model, int position, string name) =>
        model.SyntaxTree.GetRoot().FindToken(position).Parent?.Ancestors().FirstOrDefault(node => node is BlockSyntax or CompilationUnitSyntax) is { } block
        && block.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(declarator => string.Equals(declarator.Identifier.ValueText, name, System.StringComparison.Ordinal));

    private delegate SyntaxNode Rewrite(SyntaxNode root, SyntaxGenerator generator);
}
