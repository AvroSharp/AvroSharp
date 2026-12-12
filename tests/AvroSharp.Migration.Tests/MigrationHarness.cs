using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace AvroSharp.Migration.Tests;

/// <summary>
/// Code that uses Apache.Avro, in a workspace with a type generated in the Apache.Avro compatibility mode: runs the
/// analyzer, applies the code fixes as <c>dotnet format analyzers</c> does, and compiles and runs the result.
/// </summary>
internal static class MigrationHarness
{
    // On one line, so tests can put it in a C# string of their own.
    public const string UserJson =
        """{"type":"record","name":"User","namespace":"migration","fields":[{"name":"name","type":"string"},{"name":"age","type":"int"},{"name":"emails","type":{"type":"array","items":"string"}}]}""";

    // The generated type, as the source generator writes it with AvroSharpApacheCompatible, by namespace.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_users = new(StringComparer.Ordinal);

    /// <summary>The User schema in another namespace.</summary>
    public static string UserJsonIn(string ns) => UserJson.Replace("\"namespace\":\"migration\"", $"\"namespace\":\"{ns}\"", StringComparison.Ordinal);

    private static string User(string ns) => s_users.GetOrAdd(ns, key =>
        string.Concat(CSharpCodeGenerator.Generate([AvroSchema.Parse(UserJsonIn(key))], new CodeGenOptions { ApacheCompatible = true }).Select(source => source.Text)));

    // What the .NET SDK suppresses by default: assembly unification, here of AvroSharp's System.Text.Json on .NET 8.
    private static readonly Dictionary<string, ReportDiagnostic> s_sdkNoWarn = new(StringComparer.Ordinal)
    {
        ["CS1701"] = ReportDiagnostic.Suppress,
        ["CS1702"] = ReportDiagnostic.Suppress,
    };

    // Every assembly of the test process: the framework, Apache.Avro and its Newtonsoft.Json, and AvroSharp.
    private static readonly Lazy<MetadataReference[]> s_references = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path))]);

    /// <summary>A project with the code, and the generated type unless <paramref name="referenceAvroSharp"/> is false.</summary>
    /// <param name="code">The code.</param>
    /// <param name="referenceAvroSharp">Whether the project references AvroSharp and has the generated type.</param>
    /// <param name="program">Whether the project is a program, which may have top-level statements.</param>
    /// <param name="userNamespace">The namespace of the generated User type.</param>
    public static Document Document(string code, bool referenceAvroSharp = true, bool program = false, string userNamespace = "migration")
    {
        // The workspace lives as long as the documents of the test.
#pragma warning disable CA2000
        var workspace = new AdhocWorkspace();
#pragma warning restore CA2000
        var references = referenceAvroSharp
            ? s_references.Value
            : [.. s_references.Value.Where(reference => !string.Equals(Path.GetFileName(reference.Display), "AvroSharp.dll", StringComparison.OrdinalIgnoreCase))];
        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Default,
            "Consumer",
            "Consumer",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(program ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions(s_sdkNoWarn),
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
            metadataReferences: references));
        if (referenceAvroSharp)
        {
            project = project.AddDocument("User.g.cs", User(userNamespace)).Project;
        }

        return project.AddDocument("Code.cs", code);
    }

    /// <summary>The migration diagnostics in the code (not in the generated type), in source order. The code must compile.</summary>
    public static async Task<ImmutableArray<Diagnostic>> DiagnosticsAsync(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync().ConfigureAwait(false))!;
        if (compilation.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
        {
            throw new InvalidOperationException(error + Environment.NewLine + await TextAsync(document).ConfigureAwait(false));
        }

        return await AnalyzeAsync(document).ConfigureAwait(false);
    }

    // As dotnet format does, diagnostics are taken again after each fix, when the code may not compile in between.
    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync().ConfigureAwait(false))!;

        var diagnostics = await compilation.WithAnalyzers([new ApacheAvroMigrationAnalyzer()]).GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
        var tree = await document.GetSyntaxTreeAsync().ConfigureAwait(false);
        return [.. diagnostics.Where(d => d.Location.SourceTree == tree).OrderBy(d => d.Location.SourceSpan.Start)];
    }

    /// <summary>Applies the code fixes one at a time until none of the remaining diagnostics has one.</summary>
    public static async Task<Document> FixAllAsync(Document document)
    {
        var provider = new ApacheAvroMigrationCodeFixProvider();
        await DiagnosticsAsync(document).ConfigureAwait(false);
        for (var round = 0; round < 50; round++)
        {
            CodeAction? action = null;
            foreach (var diagnostic in await AnalyzeAsync(document).ConfigureAwait(false))
            {
                var actions = new List<CodeAction>();
                await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (a, _) => actions.Add(a), CancellationToken.None)).ConfigureAwait(false);
                if (actions.Count > 0)
                {
                    action = actions[0];
                    break;
                }
            }

            if (action is null)
            {
                return document;
            }

            var operation = (await action.GetOperationsAsync(CancellationToken.None).ConfigureAwait(false)).OfType<ApplyChangesOperation>().Single();
            document = operation.ChangedSolution.GetDocument(document.Id)!;
        }

        throw new InvalidOperationException("The fixes did not converge.");
    }

    /// <summary>
    /// Applies every fix of one rule at once, through the provider's fix-all provider, as <c>dotnet format analyzers
    /// --diagnostics</c> does: each fix is computed against the original code, then the changes are merged.
    /// </summary>
    public static async Task<Document> FixAllAtOnceAsync(Document document, string diagnosticId)
    {
        var provider = new ApacheAvroMigrationCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Document, diagnosticId, [diagnosticId], new Diagnostics(), CancellationToken.None);
        var action = await provider.GetFixAllProvider()!.GetFixAsync(context).ConfigureAwait(false);
        if (action is null)
        {
            return document;
        }

        var operation = (await action.GetOperationsAsync(CancellationToken.None).ConfigureAwait(false)).OfType<ApplyChangesOperation>().Single();
        return operation.ChangedSolution.GetDocument(document.Id)!;
    }

    private sealed class Diagnostics : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            await AnalyzeAsync(document).ConfigureAwait(false);

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            await AnalyzeAsync(project.Documents.Single(document => string.Equals(document.Name, "Code.cs", StringComparison.Ordinal))).ConfigureAwait(false);
    }

    public static async Task<string> TextAsync(Document document) => (await document.GetTextAsync().ConfigureAwait(false)).ToString();

    /// <summary>Compiles the project, with no errors or warnings, and returns what <c>Probe.Run()</c> returns.</summary>
    public static async Task<string> RunAsync(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync().ConfigureAwait(false))!;
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        var problems = emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).ToList();
        if (!emitted.Success || problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems) + Environment.NewLine + await TextAsync(document).ConfigureAwait(false));
        }

        var probe = System.Reflection.Assembly.Load(image.ToArray()).GetType("Probe")!;
        return (string)probe.GetMethod("Run")!.Invoke(null, null)!;
    }
}
