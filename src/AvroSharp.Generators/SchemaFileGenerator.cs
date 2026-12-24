using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using AvroSharp.CodeGen;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace AvroSharp.Generators;

/// <summary>
/// Generates C# types and serializers for the Avro schema files (<c>.avsc</c>), Avro IDL files (<c>.avdl</c>) and
/// protocol files (<c>.avpr</c>) passed to the compiler as <c>AdditionalFiles</c>. Files may refer to named types defined
/// in other files; an IDL file's imports must be additional files too.
/// </summary>
/// <remarks>
/// MSBuild properties configure it: see <see cref="ProjectSettings"/>. <c>AvroSharpNamespace</c>, for example, is the C#
/// namespace for Avro types without a namespace.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class SchemaFileGenerator : IIncrementalGenerator
{
    private const string Category = "AvroSharp";

    private static readonly DiagnosticDescriptor s_invalidSchema = new(
        "AVROGEN001", "Invalid Avro schema", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_missingRuntime = new(
        "AVROGEN002",
        "AvroSharp runtime not referenced",
        "Code generated from Avro schemas needs the AvroSharp package; add a reference to it",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_generationFailed = new(
        "AVROGEN003", "Avro code generation failed", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_renamed = new(
        "AVROGEN005", "Generated name changed", "{0}", Category, DiagnosticSeverity.Info, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_missingApache = new(
        "AVROGEN004",
        "Apache.Avro not referenced",
        "AvroSharpApacheCompatible is true, but the project does not reference Apache.Avro; add a reference to it, or remove the property",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_invalidSetting = new(
        "AVROGEN006", "Unrecognized AvroSharp setting", "{0}", Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_idlWarning = new(
        "AVROGEN007", "Avro IDL warning", "{0}", Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_missingUnions = new(
        "AVROGEN008",
        "C# union types not available",
        "AvroSharpUnionTypes is union, which needs C# 15 and System.Runtime.CompilerServices.UnionAttribute; {0}",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly string[] s_extensions = [".avsc", ".avdl", ".avpr"];

    private static readonly System.Text.RegularExpressions.Regex s_warningPosition = new(
        @"\ALine (?<line>[0-9]{1,9}), char (?<column>[0-9]{1,9}):", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Each file with its own settings (#18): AdditionalFiles metadata named like the MSBuild properties.
        var files = context.AdditionalTextsProvider
            .Where(static file => s_extensions.Any(extension => file.Path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
            .Combine(context.AnalyzerConfigOptionsProvider)
            .Select(static (input, cancellationToken) => new SchemaFile(
                input.Left.Path,
                input.Left.GetText(cancellationToken)?.ToString() ?? string.Empty,
                FileSettings.Read(input.Right.GetOptions(input.Left), input.Left.Path)))
            .Collect();

        var properties = context.AnalyzerConfigOptionsProvider.Select(static (options, _) => ProjectSettings.Read(options.GlobalOptions));

        var hasRuntime = context.CompilationProvider.Select(static (compilation, _) =>
            compilation.GetTypeByMetadataName("AvroSharp.Serialization.Generated.AvroGeneratedCode") is not null);

        // A multi-targeted project runs the generator once per framework: DateOnly/TimeOnly exist from .NET 6.
        var target = context.CompilationProvider.Select(static (compilation, _) =>
        (
            HasDateOnly: compilation.GetTypeByMetadataName("System.DateOnly") is not null,
            HasApache: compilation.GetTypeByMetadataName("Avro.Specific.ISpecificRecord") is not null,
            HasUnion: compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnionAttribute") is not null));

        // The project's major C# version: nullable annotations need 8, static abstract members 11. netstandard2.0 and
        // .NET Framework projects default to C# 7.3. The enum's values are 7 for C# 7.0 and 701 to 703 for 7.1 to 7.3,
        // then 800 and up; the generated code needs 7.2 (readonly structs), so 7.0 and 7.1 are reported as 0.
        var language = context.ParseOptionsProvider.Select(static (options, _) =>
            options is CSharpParseOptions csharp ? MajorVersion(csharp.LanguageVersion.MapSpecifiedToEffectiveVersion()) : 7);

        // The converters' types, from the compilation: reduced to names, so a change elsewhere in the code doesn't
        // generate again.
        var named = files.Select(static (schemaFiles, _) => ConverterResolver.NamedIn(schemaFiles.Select(file => file.Text)));
        var converters = properties.Combine(named).Combine(context.CompilationProvider)
            .Select(static (input, _) => ConverterResolver.Resolve(input.Left.Left.ConverterEntries, input.Left.Right, input.Right));

        var results = files.Combine(properties).Combine(target).Combine(language).Combine(converters)
            .Select(static (input, cancellationToken) => Generate(
                input.Left.Left.Left.Left,
                input.Left.Left.Right.HasApache,
                ProjectOptions(input.Left.Left.Left.Right, input.Left.Left.Right.HasDateOnly, input.Left.Left.Right.HasApache, input.Left.Right, input.Right),
                input.Right.Errors,
                cancellationToken))
            .WithTrackingName("Generate");

        // The project or a file asks for the compatibility mode without Apache.Avro.
        var apacheMissing = properties.Combine(files).Combine(target).Select(static (input, _) =>
            !input.Right.HasApache && (input.Left.Left.Apache || input.Left.Right.Any(file => file.Settings.Apache == true)));

        context.RegisterSourceOutput(results.Combine(hasRuntime).Combine(apacheMissing), static (output, input) => AddOutput(output, input.Left.Left, input.Left.Right, input.Right));
        ReportSettingWarnings(context, properties, files);
        ReportMissingUnions(context, properties, files, target.Select(static (framework, _) => framework.HasUnion), language);
    }

    // Settings the generator doesn't recognize, the project's and the files'.
    private static void ReportSettingWarnings(IncrementalGeneratorInitializationContext context, IncrementalValueProvider<ProjectSettings> properties, IncrementalValueProvider<ImmutableArray<SchemaFile>> files)
    {
        context.RegisterSourceOutput(properties, static (output, settings) =>
        {
            foreach (var warning in settings.Warnings)
            {
                output.ReportDiagnostic(Diagnostic.Create(s_invalidSetting, Location.None, warning));
            }
        });
        context.RegisterSourceOutput(files, static (output, schemaFiles) =>
        {
            foreach (var warning in schemaFiles.SelectMany(file => file.Settings.Warnings))
            {
                output.ReportDiagnostic(Diagnostic.Create(s_invalidSetting, Location.None, warning));
            }
        });
    }

    // C# unions, asked for by the project or a file, where the compiler or the framework doesn't have them.
    private static void ReportMissingUnions(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<ProjectSettings> properties,
        IncrementalValueProvider<ImmutableArray<SchemaFile>> files,
        IncrementalValueProvider<bool> hasUnion,
        IncrementalValueProvider<int> language)
    {
        var missing = properties.Combine(files).Combine(hasUnion).Combine(language).Select(static (input, _) =>
        {
            var ((settings, schemaFiles), attribute) = input.Left;
            if (!schemaFiles.Any(file => (file.Settings.Unions ?? settings.Unions) == CodeGenUnionType.Union && !(file.Settings.Apache ?? settings.Apache)))
            {
                return null;
            }

            return input.Right < 15 ? "the project's C# version is older: use struct, or set LangVersion to 15"
                : !attribute ? "the target framework has no such attribute (.NET 11 does): use struct, or declare it in the project"
                : null;
        });
        context.RegisterSourceOutput(missing, static (output, reason) =>
        {
            if (reason is not null)
            {
                output.ReportDiagnostic(Diagnostic.Create(s_missingUnions, Location.None, reason));
            }
        });
    }

    // The options of the project's types: its MSBuild properties, its C# version and what its target framework has.
    private static CodeGenOptions ProjectOptions(ProjectSettings settings, bool hasDateOnly, bool hasApache, int language, ConverterResolver converters) => new()
    {
        Namespace = settings.Namespace,
        NamespaceMap = settings.NamespaceMap,
        TypeOverrides = settings.TypeOverrides,
        LogicalTypeConverters = converters.Options,
        Converters = converters.Converters,
        LogicalTypes = settings.LogicalTypes,
        TargetHasDateOnly = hasDateOnly,
        ApacheCompatible = settings.Apache && hasApache,
        NullableAnnotations = language >= 8,
        LanguageVersion = language,
        PropertyNames = settings.PropertyNames,
        RequiredMembers = settings.RequiredMembers,
        TypeKind = settings.RecordTypes ? CodeGenTypeKind.Record : CodeGenTypeKind.Class,
        Accessibility = settings.InternalTypes ? CodeGenAccessibility.Internal : CodeGenAccessibility.Public,
        SealedTypes = settings.SealedTypes,
        CollectionType = settings.Collections,
        UnionTypes = settings.Unions,
        WriteBlockSizes = settings.BlockSizes,
    };

    /// <summary>Reports the diagnostics and, when the project can compile it, adds the generated code.</summary>
    private static void AddOutput(SourceProductionContext output, GenerationResult result, bool runtime, bool missingApache)
    {
        foreach (var diagnostic in result.Diagnostics)
        {
            output.ReportDiagnostic(diagnostic.ToDiagnostic());
        }

        if (result.Sources.Count == 0)
        {
            return;
        }

        if (!runtime)
        {
            output.ReportDiagnostic(Diagnostic.Create(s_missingRuntime, Location.None));
            return;
        }

        if (missingApache)
        {
            output.ReportDiagnostic(Diagnostic.Create(s_missingApache, Location.None));
            return;
        }

        // Hint names must be unique ignoring case, so types whose names differ only by case (cs.Order and cs.order)
        // made the generator fail and drop all its output (#131). The later one gets a number: hint names only name
        // the generated files.
        var hintNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in result.Sources)
        {
            var hintName = source.HintName;
            for (var n = 2; !hintNames.Add(hintName); n++)
            {
                hintName = source.HintName[..^".g.cs".Length] + "." + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".g.cs";
            }

            output.AddSource(hintName, SourceText.From(source.Text, System.Text.Encoding.UTF8));
        }
    }

    /// <summary>Parses every file together (see <see cref="SchemaFileSet"/>), then generates code for all of them.</summary>
    private static int MajorVersion(LanguageVersion version) => version < LanguageVersion.CSharp7_2 ? 0 : (int)version / 100;

    private static GenerationResult Generate(ImmutableArray<SchemaFile> files, bool hasApache, CodeGenOptions options, EquatableArray<string> converterErrors, CancellationToken cancellationToken)
    {
        if (options.LanguageVersion == 0)
        {
            var message = "The generated code needs C# 7.2 or later, and the project uses C# 7.0 or 7.1: set <LangVersion> to 7.3 or later.";
            return new GenerationResult(new EquatableArray<GeneratedSource>([]), new EquatableArray<DiagnosticInfo>([new DiagnosticInfo(s_generationFailed.Id, message, null, 0, 0)]));
        }

        // An IDL file's imports are additional files too: the generator reads no other file.
        var set = SchemaFileSet.Parse(files.Select(file => (file.Path, file.Text)), readFile: null, cancellationToken);
        var parsed = set.Schemas;
        var definedIn = set.DefinedIn;
        var diagnostics = set.Errors.Keys.OrderBy(path => path, StringComparer.Ordinal).Select(path => DiagnosticInfo.InvalidSchema(path, set)).ToList();
        diagnostics.AddRange(set.Warnings.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .SelectMany(pair => pair.Value.Select(warning => DiagnosticInfo.IdlWarning(pair.Key, warning))));
        diagnostics.AddRange(converterErrors.Select(error => new DiagnosticInfo(s_generationFailed.Id, error, null, 0, 0)));
        IReadOnlyList<GeneratedSource> sources = [];
        try
        {
            // A type has the options of the file that defines it.
            var perFile = files.Where(file => !file.Settings.IsEmpty).ToDictionary(file => file.Path, file => file.Settings.Apply(options, hasApache), StringComparer.Ordinal);
            sources = perFile.Count == 0
                ? CSharpCodeGenerator.Generate(parsed, options)
                : CSharpCodeGenerator.Generate(parsed, options, schema =>
                    definedIn.TryGetValue(schema.FullName, out var path) && perFile.TryGetValue(path, out var own) ? own : null);

            // Notes about the generated code (renamed properties) are reported at the file that defines the type.
            foreach (var source in sources)
            {
                var typeName = source.HintName[..^".g.cs".Length];
                var path = definedIn.TryGetValue(typeName, out var file) ? file : null;
                diagnostics.AddRange(source.Notes.Select(note => new DiagnosticInfo(s_renamed.Id, note, path, 1, 1)));
            }
        }
        catch (Exception ex) when (ex is AvroException or ArgumentException or InvalidOperationException)
        {
            diagnostics.Add(new DiagnosticInfo(s_generationFailed.Id, ex.Message, null, 0, 0));
        }

        return new GenerationResult(new EquatableArray<GeneratedSource>(sources), new EquatableArray<DiagnosticInfo>(diagnostics));
    }

    private sealed class SchemaFile(string path, string text, FileSettings settings) : IEquatable<SchemaFile>
    {
        public string Path { get; } = path;

        public string Text { get; } = text;

        public FileSettings Settings { get; } = settings;

        public bool Equals(SchemaFile? other) =>
            other is not null && string.Equals(Path, other.Path, StringComparison.Ordinal) && string.Equals(Text, other.Text, StringComparison.Ordinal)
            && Settings.Equals(other.Settings);

        public override bool Equals(object? obj) => obj is SchemaFile other && Equals(other);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Path);
    }

    private sealed class GenerationResult(EquatableArray<GeneratedSource> sources, EquatableArray<DiagnosticInfo> diagnostics) : IEquatable<GenerationResult>
    {
        public EquatableArray<GeneratedSource> Sources { get; } = sources;

        public EquatableArray<DiagnosticInfo> Diagnostics { get; } = diagnostics;

        public bool Equals(GenerationResult? other) => other is not null && Sources.Equals(other.Sources) && Diagnostics.Equals(other.Diagnostics);

        public override bool Equals(object? obj) => obj is GenerationResult other && Equals(other);

        public override int GetHashCode() => Sources.GetHashCode();
    }

    /// <summary>A diagnostic without Roslyn objects, so it can be cached and compared.</summary>
    private sealed class DiagnosticInfo(string id, string message, string? path, long line, long column) : IEquatable<DiagnosticInfo>
    {
        public string Id { get; } = id;

        public string Message { get; } = message;

        public string? Path { get; } = path;

        public long Line { get; } = line;

        public long Column { get; } = column;

        public static DiagnosticInfo InvalidSchema(string path, SchemaFileSet set)
        {
            var ex = set.Errors[path];
            return new(s_invalidSchema.Id, set.GetErrorMessage(path), path, ex.LineNumber ?? 1, ex.BytePositionInLine ?? 1);
        }

        // Java's IdlReader starts a warning with "Line 3, char 5: "; a warning from an imported file starts with its location.
        public static DiagnosticInfo IdlWarning(string path, string warning)
        {
            var match = s_warningPosition.Match(warning);
            return match.Success
                ? new(s_idlWarning.Id, warning, path, int.Parse(match.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(match.Groups["column"].Value, System.Globalization.CultureInfo.InvariantCulture))
                : new(s_idlWarning.Id, warning, path, 1, 1);
        }

        public Diagnostic ToDiagnostic()
        {
            var descriptor = string.Equals(Id, s_invalidSchema.Id, StringComparison.Ordinal) ? s_invalidSchema
                : string.Equals(Id, s_renamed.Id, StringComparison.Ordinal) ? s_renamed
                : string.Equals(Id, s_idlWarning.Id, StringComparison.Ordinal) ? s_idlWarning
                : s_generationFailed;
            var location = Path is null
                ? Location.None
                : Location.Create(Path, default, new LinePositionSpan(Position(), Position()));
            return Diagnostic.Create(descriptor, location, Message);
        }

        public bool Equals(DiagnosticInfo? other) =>
            other is not null
            && string.Equals(Id, other.Id, StringComparison.Ordinal)
            && string.Equals(Message, other.Message, StringComparison.Ordinal)
            && string.Equals(Path, other.Path, StringComparison.Ordinal)
            && Line == other.Line
            && Column == other.Column;

        public override bool Equals(object? obj) => obj is DiagnosticInfo other && Equals(other);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Message);

        private LinePosition Position() => new((int)Math.Max(0, Line - 1), (int)Math.Max(0, Column - 1));
    }
}
