using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace AvroSharp.Migration;

/// <summary>
/// Finds Apache.Avro calls that have an AvroSharp equivalent, in projects that reference both libraries
/// (AVROMIG001 to AVROMIG004). <see cref="ApacheAvroMigrationCodeFixProvider"/> rewrites them.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ApacheAvroMigrationAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(
            MigrationDiagnostics.SchemaParse, MigrationDiagnostics.Fingerprint, MigrationDiagnostics.SpecificWrite, MigrationDiagnostics.SpecificRead,
            MigrationDiagnostics.FileWriter, MigrationDiagnostics.FileReader);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (ApacheAvroSymbols.Create(start.Compilation) is { } symbols)
            {
                start.RegisterOperationAction(operation => Analyze(operation, symbols), OperationKind.Invocation);
                start.RegisterOperationAction(operation => AnalyzeInvalid(operation, symbols), OperationKind.Invalid);
            }
        });
    }

    // A fingerprint of a schema that AVROMIG001 already made an AvroSchema: the call no longer binds, and still has a fix.
    private static void AnalyzeInvalid(OperationAnalysisContext context, ApacheAvroSymbols symbols)
    {
        if (context.Operation.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } syntax
            && context.Operation.SemanticModel?.GetSymbolInfo(syntax, context.CancellationToken).CandidateSymbols is [IMethodSymbol { Name: "ParsingFingerprint64" } method]
            && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.SchemaNormalization)
            && IsAvroSharpSchema(context.Operation.SemanticModel.GetTypeInfo(syntax.ArgumentList.Arguments[0].Expression, context.CancellationToken).Type, symbols))
        {
            context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.Fingerprint, syntax.GetLocation()));
        }
    }

    private static bool IsAvroSharpSchema(ITypeSymbol? type, ApacheAvroSymbols symbols)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, symbols.AvroSchema))
            {
                return true;
            }
        }

        return false;
    }

    private static void Analyze(OperationAnalysisContext context, ApacheAvroSymbols symbols)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        var location = invocation.Syntax.GetLocation();
        if (method.IsStatic)
        {
            if (method is { Name: "Parse", Parameters: [{ Type.SpecialType: SpecialType.System_String }] } && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.Schema))
            {
                context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.SchemaParse, location));
            }
            else if (method is { Name: "ParsingFingerprint64", Parameters.Length: 1 } && SymbolEqualityComparer.Default.Equals(method.ContainingType, symbols.SchemaNormalization))
            {
                context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.Fingerprint, location));
            }
            else if (method.ContainingType is { TypeArguments: [var fileType] } container && ApacheAvroSymbols.IsGenerated(fileType))
            {
                if (method.Name is "OpenWriter" && ApacheAvroSymbols.Is(container, symbols.DataFileWriter))
                {
                    context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.FileWriter, location, fileType.Name));
                }
                else if (method.Name is "OpenReader" && ApacheAvroSymbols.Is(container, symbols.DataFileReader))
                {
                    context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.FileReader, location, fileType.Name));
                }
            }

            return;
        }

        if (method.Parameters.Length != 2 || invocation.Instance?.Type is not INamedTypeSymbol { TypeArguments: [var type] } receiver || !ApacheAvroSymbols.IsGenerated(type))
        {
            return;
        }

        if (string.Equals(method.Name, "Write", System.StringComparison.Ordinal) && ApacheAvroSymbols.Is(receiver, symbols.SpecificDatumWriter))
        {
            context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.SpecificWrite, location, type.Name));
        }
        else if (string.Equals(method.Name, "Read", System.StringComparison.Ordinal) && ApacheAvroSymbols.Is(receiver, symbols.SpecificDatumReader))
        {
            context.ReportDiagnostic(Diagnostic.Create(MigrationDiagnostics.SpecificRead, location, type.Name));
        }
    }
}
