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
    private static readonly string[] s_schemaProperties = ["AvroSharpSchema", "Schema"];

    /// <inheritdoc/>
    public override ImmutableArray<string> FixableDiagnosticIds { get; } = ImmutableArray.Create(
        MigrationDiagnostics.SchemaParse.Id, MigrationDiagnostics.Fingerprint.Id, MigrationDiagnostics.SpecificWrite.Id, MigrationDiagnostics.SpecificRead.Id,
        MigrationDiagnostics.FileWriter.Id);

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
                "AVROMIG005" => FileWriter(invocation, model, symbols, context.CancellationToken),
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
            || WriteToEncoder(statement, model, symbols, cancellationToken) is not var (value, stream))
        {
            return null;
        }

        // dotnet format computes every fix of a rule against the original code: each write takes the next free name
        // after those that the writes before it in its block or file take.
        var siblings = statement.Parent is GlobalStatementSyntax { Parent: CompilationUnitSyntax unit }
            ? unit.Members.OfType<GlobalStatementSyntax>().Select(global => global.Statement)
            : ((BlockSyntax)statement.Parent!).Statements;
        var before = siblings.TakeWhile(sibling => sibling != statement).Count(sibling => WriteToEncoder(sibling, model, symbols, cancellationToken) is not null);
        var name = UniqueName(model, statement.SpanStart, "avroBytes", before);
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

    // using var writer = DataFileWriter<T>.OpenWriter(new SpecificDatumWriter<T>(T._SCHEMA), stream[, codec][, leaveOpen]);
    // → using var writer = AvroFileWriter.Create<T>(stream, T.AvroSharpSchema, T.Write[, options]); and Append → Write,
    // Close → Dispose. Only when the writer is a local that is used for nothing else, and the codec is null or deflate.
    private static Rewrite? FileWriter(InvocationExpressionSyntax invocation, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken)
    {
        if (model.GetOperation(invocation, cancellationToken) is not Microsoft.CodeAnalysis.Operations.IInvocationOperation { TargetMethod.ContainingType.TypeArguments: [var type] } operation
            || invocation.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
            || declarator.Parent is not VariableDeclarationSyntax { Variables.Count: 1 } declaration
            || model.GetDeclaredSymbol(declarator, cancellationToken) is not ILocalSymbol local
            || SchemaProperty(type) is not { } schemaProperty
            || OpenWriterArguments(operation, type, model, symbols, cancellationToken) is not { } arguments
            || WriterCalls(declarator, local, model, cancellationToken) is not { } calls)
        {
            return null;
        }

        return (root, generator) =>
        {
            var replacements = new System.Collections.Generic.Dictionary<SyntaxNode, SyntaxNode>
            {
                [invocation] = CreateFileWriter(generator, symbols.Compilation, type, schemaProperty, arguments).WithTriviaFrom(invocation),
            };
            if (!declaration.Type.IsVar)
            {
                var fileWriter = symbols.Compilation.GetTypeByMetadataName("AvroSharp.Containers.AvroFileWriter`1")!.Construct(type);
                // Its namespace's using comes with AvroFileWriter.Create, and this one would also add the generated type's.
                replacements[declaration.Type] = Type(generator, fileWriter, addImport: false).WithTriviaFrom(declaration.Type);
            }

            var renames = calls
                .Select(call => ((MemberAccessExpressionSyntax)call.Parent!).Name)
                .Select(name => (Name: name, Renamed: name.Identifier.ValueText switch { "Append" => "Write", "Close" => "Dispose", _ => null }))
                .Where(rename => rename.Renamed is not null);
            foreach (var (name, renamed) in renames)
            {
                replacements[name] = SyntaxFactory.IdentifierName(renamed!).WithTriviaFrom(name);
            }

            return root.ReplaceNodes(replacements.Keys, (original, _) => replacements[original]);
        };
    }

    // OpenWriter's stream, codec (null for the default) and leaveOpen (null for the default), when its datum writer is
    // new SpecificDatumWriter<T>(T._SCHEMA) and its codec null or deflate.
    private static (ExpressionSyntax Stream, string? Codec, ExpressionSyntax? LeaveOpen)? OpenWriterArguments(
        Microsoft.CodeAnalysis.Operations.IInvocationOperation operation, ITypeSymbol type, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken)
    {
        ExpressionSyntax? stream = null;
        ExpressionSyntax? leaveOpen = null;
        string? codec = null;
        foreach (var argument in operation.Arguments)
        {
            var given = argument.ArgumentKind != Microsoft.CodeAnalysis.Operations.ArgumentKind.DefaultValue;
            var syntax = (argument.Syntax as ArgumentSyntax)?.Expression;
            switch (argument.Parameter?.Name)
            {
                case "writer" when syntax is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var schema }] } created
                    && ApacheAvroSymbols.Is(model.GetTypeInfo(created, cancellationToken).Type, symbols.SpecificDatumWriter)
                    && model.GetSymbolInfo(schema, cancellationToken).Symbol is IPropertySymbol { Name: "_SCHEMA" } property
                    && SymbolEqualityComparer.Default.Equals(property.ContainingType, type):
                    break;
                case "outStream" when syntax is not null:
                    stream = syntax;
                    break;
                case "codec" when !given:
                    break;
                case "codec" when CodecName(syntax, model, symbols, cancellationToken) is { } name:
                    codec = name;
                    break;
                case "leaveOpen" when !given:
                    break;
                case "leaveOpen" when syntax is not null:
                    leaveOpen = syntax;
                    break;
                default:
                    return null;
            }
        }

        return stream is null ? null : (stream, codec, leaveOpen);
    }

    // Every use of the writer, when each is a call of Append, Flush, Sync, Close or Dispose.
    private static System.Collections.Generic.List<IdentifierNameSyntax>? WriterCalls(VariableDeclaratorSyntax declarator, ILocalSymbol local, SemanticModel model, CancellationToken cancellationToken)
    {
        if (declarator.Ancestors().FirstOrDefault(node => node is BlockSyntax or CompilationUnitSyntax) is not { } scope)
        {
            return null;
        }

        var calls = new System.Collections.Generic.List<IdentifierNameSyntax>();
        foreach (var name in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (!SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, cancellationToken).Symbol, local))
            {
                continue;
            }

            if (name.Parent is not MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax, Name.Identifier.ValueText: "Append" or "Flush" or "Sync" or "Close" or "Dispose" } access
                || access.Expression != name)
            {
                return null;
            }

            calls.Add(name);
        }

        return calls;
    }

    // AvroFileWriter.Create<T>(stream, T.AvroSharpSchema, T.Write[, new AvroFileWriterOptions { Codec = ..., LeaveOpen = ... }])
    private static SyntaxNode CreateFileWriter(SyntaxGenerator generator, Compilation compilation, ITypeSymbol type, string schemaProperty, (ExpressionSyntax Stream, string? Codec, ExpressionSyntax? LeaveOpen) arguments)
    {
        TypeSyntax Containers(string name) => (TypeSyntax)Type(generator, compilation.GetTypeByMetadataName("AvroSharp.Containers." + name)!);
        var generated = (TypeSyntax)Type(generator, type, addImport: false);
        var parameters = new System.Collections.Generic.List<SyntaxNode>
        {
            arguments.Stream.WithoutTrivia(),
            generator.MemberAccessExpression(generated, schemaProperty),
            generator.MemberAccessExpression(generated, "Write"),
        };
        var settings = new System.Collections.Generic.List<ExpressionSyntax>();
        if (arguments.Codec is not null)
        {
            settings.Add(SyntaxFactory.AssignmentExpression(
                SyntaxKind.SimpleAssignmentExpression,
                SyntaxFactory.IdentifierName("Codec"),
                (ExpressionSyntax)generator.MemberAccessExpression(Containers("AvroCodec"), arguments.Codec)));
        }

        if (arguments.LeaveOpen is not null)
        {
            settings.Add(SyntaxFactory.AssignmentExpression(SyntaxKind.SimpleAssignmentExpression, SyntaxFactory.IdentifierName("LeaveOpen"), arguments.LeaveOpen.WithoutTrivia()));
        }

        if (settings.Count > 0)
        {
            parameters.Add(SyntaxFactory.ObjectCreationExpression(Containers("AvroFileWriterOptions"))
                .WithArgumentList(null)
                .WithInitializer(SyntaxFactory.InitializerExpression(SyntaxKind.ObjectInitializerExpression, SyntaxFactory.SeparatedList(settings))));
        }

        var create = generator.MemberAccessExpression(Containers("AvroFileWriter"), generator.GenericName("Create", generated));
        return generator.InvocationExpression(create, parameters).NormalizeWhitespace();
    }

    // AvroSharp's schema of a generated type: AvroSharpSchema in the Apache.Avro compatibility mode, else Schema.
    private static string? SchemaProperty(ITypeSymbol type) =>
        s_schemaProperties.FirstOrDefault(name => type.GetMembers(name).OfType<IPropertySymbol>().Any(property =>
            property.IsStatic && string.Equals(property.Type.ToDisplayString(), "AvroSharp.Schemas.AvroSchema", System.StringComparison.Ordinal)));

    // Codec.CreateCodec(Codec.Type.Null) or Codec.Type.Deflate: AvroSharp's codec of that name. The others are in
    // AvroSharp.Codecs, which the project may not reference.
    private static string? CodecName(ExpressionSyntax? codec, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken) =>
        codec is InvocationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var kind }] } create
        && model.GetSymbolInfo(create, cancellationToken).Symbol is IMethodSymbol { Name: "CreateCodec" } method
        && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.Codec)
        && model.GetSymbolInfo(kind, cancellationToken).Symbol is IFieldSymbol { Name: "Null" or "Deflate" } field
            ? field.Name
            : null;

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

    // writer.Write(value, new BinaryEncoder(stream)); as a statement: its value and stream.
    private static (ExpressionSyntax Value, ExpressionSyntax Stream)? WriteToEncoder(StatementSyntax statement, SemanticModel model, ApacheAvroSymbols symbols, CancellationToken cancellationToken) =>
        statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Write" } } invocation }
        && invocation.ArgumentList.Arguments is [{ Expression: var value }, { Expression: BaseObjectCreationExpressionSyntax encoder }]
        && encoder.ArgumentList?.Arguments is [{ Expression: var stream }]
        && ApacheAvroSymbols.Is(model.GetTypeInfo(encoder, cancellationToken).Type, symbols.BinaryEncoder)
            ? (value, stream)
            : null;

    // The name, or name2, name3 and on: the first free one after skipping as many free ones as skip says.
    private static string UniqueName(SemanticModel model, int position, string name, int skip = 0)
    {
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? name : name + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (model.LookupSymbols(position, name: candidate).Length == 0 && !Declared(model, position, candidate) && skip-- == 0)
            {
                return candidate;
            }
        }
    }

    // A local declared later in the same block also takes the name.
    private static bool Declared(SemanticModel model, int position, string name) =>
        model.SyntaxTree.GetRoot().FindToken(position).Parent?.Ancestors().FirstOrDefault(node => node is BlockSyntax or CompilationUnitSyntax) is { } block
        && block.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(declarator => string.Equals(declarator.Identifier.ValueText, name, System.StringComparison.Ordinal));

    private delegate SyntaxNode Rewrite(SyntaxNode root, SyntaxGenerator generator);
}
