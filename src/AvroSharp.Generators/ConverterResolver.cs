using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AvroSharp.CodeGen;
using Microsoft.CodeAnalysis;

namespace AvroSharp.Generators;

/// <summary>
/// The converters of the schema files, looked up in the compilation: those of <c>AvroSharpLogicalTypeConverters</c> and
/// of <c>[assembly: AvroLogicalTypeConverter]</c> by logical type, and those the files name with
/// <c>"avrosharp.converter"</c>. Each one's value type and Avro type come from its <c>IAvroConverter&lt;TValue,
/// TAvro&gt;</c>. Names only, so the incremental pipeline compares them by value, and reuses its output while they don't
/// change.
/// </summary>
internal sealed class ConverterResolver : IEquatable<ConverterResolver>
{
    public const string ContractName = "AvroSharp.Serialization.IAvroConverter`2";
    public const string AssemblyAttributeName = "AvroSharp.Serialization.AvroLogicalTypeConverterAttribute";

    private const char Separator = '\t';

    // In schema JSON "avrosharp.converter": "Name", in Avro IDL @avrosharp.converter("Name").
    private static readonly Regex s_named = new("(?:\"avrosharp\\.converter\"\\s*:|@avrosharp\\.converter\\s*\\()\\s*\"(?<name>[^\"]*)\"", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));

    private ConverterResolver(EquatableArray<string> byLogicalType, EquatableArray<string> named, EquatableArray<string> errors)
    {
        ByLogicalType = byLogicalType;
        Named = named;
        Errors = errors;
    }

    // name, converter, value type, "struct" or "class", Avro type; separated by tabs.
    public EquatableArray<string> ByLogicalType { get; }

    // converter, value type, "struct" or "class", Avro type; separated by tabs.
    public EquatableArray<string> Named { get; }

    public EquatableArray<string> Errors { get; }

    public IReadOnlyDictionary<string, CodeGenConverter>? Options =>
        ByLogicalType.Count == 0
            ? null
            : ByLogicalType.Select(entry => entry.Split(Separator)).ToDictionary(parts => parts[0], parts => Converter(parts, 1), StringComparer.Ordinal);

    public IReadOnlyList<CodeGenConverter>? Converters =>
        Named.Count == 0 ? null : [.. Named.Select(entry => Converter(entry.Split(Separator), 0))];

    /// <summary>The converters that schema texts name with <c>"avrosharp.converter"</c>, without <c>global::</c>, in order.</summary>
    public static EquatableArray<string> NamedIn(IEnumerable<string> texts) =>
        new(texts.SelectMany(text => s_named.Matches(text).Cast<Match>().Select(match => WithoutGlobal(match.Groups["name"].Value.Trim())))
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal));

    /// <summary>Looks the converters up.</summary>
    /// <param name="entries">The MSBuild setting's valid entries, as <c>logical-type=Converter.Name</c>.</param>
    /// <param name="named">The converters the schema files name.</param>
    /// <param name="compilation">The compilation.</param>
    public static ConverterResolver Resolve(EquatableArray<string> entries, EquatableArray<string> named, Compilation compilation)
    {
        var byLogicalType = new List<string>();
        var converters = new List<string>();
        var errors = new List<string>();
        var contract = compilation.GetTypeByMetadataName(ContractName);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var equals = entry.IndexOf('=');
            var name = entry[..equals];
            var converterName = entry[(equals + 1)..];
            seen.Add(name);
            var found = compilation.GetTypeByMetadataName(converterName);
            if (Describe(found, contract, $"AvroSharpLogicalTypeConverters: the converter {converterName} for the logical type '{name}'", errors) is { } described)
            {
                byLogicalType.Add(name + Separator + described);
            }
        }

        foreach (var (name, type) in AssemblyConverters(compilation))
        {
            if (seen.Add(name)
                && Describe(type, contract, $"[assembly: AvroLogicalTypeConverter]: the converter {type?.ToDisplayString()} for the logical type '{name}'", errors) is { } described)
            {
                byLogicalType.Add(name + Separator + described);
            }
        }

        foreach (var converterName in named)
        {
            var found = compilation.GetTypeByMetadataName(converterName);
            if (Describe(found, contract, $"\"avrosharp.converter\": the converter {converterName}", errors) is { } described)
            {
                converters.Add(described);
            }
        }

        return new(new EquatableArray<string>(byLogicalType), new EquatableArray<string>(converters), new EquatableArray<string>(errors));
    }

    /// <summary>The assembly's <c>[assembly: AvroLogicalTypeConverter]</c> attributes, in order: name and converter.</summary>
    public static IEnumerable<(string Name, INamedTypeSymbol? Converter)> AssemblyConverters(Compilation compilation) =>
        compilation.Assembly.GetAttributes()
            .Where(attribute => string.Equals(attribute.AttributeClass?.ToDisplayString(), AssemblyAttributeName, StringComparison.Ordinal)
                && attribute.ConstructorArguments.Length == 2 && attribute.ConstructorArguments[0].Value is string { Length: > 0 })
            .Select(attribute => ((string)attribute.ConstructorArguments[0].Value!, attribute.ConstructorArguments[1].Value as INamedTypeSymbol));

    /// <summary>
    /// The converter's interface, or null with the reason in <paramref name="error"/>: it must be a struct that
    /// implements <c>IAvroConverter&lt;,&gt;</c> once.
    /// </summary>
    public static INamedTypeSymbol? Contract(INamedTypeSymbol? type, INamedTypeSymbol? contract, out string? error)
    {
        if (type is null || type.TypeKind == TypeKind.Error)
        {
            error = "is not a type of the project or of the assemblies it references.";
            return null;
        }

        if (type.TypeKind != TypeKind.Struct)
        {
            error = $"is not a struct: generated code calls the converter on default({type.Name}), so it must be a struct.";
            return null;
        }

        var implemented = contract is null
            ? []
            : type.AllInterfaces.Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contract)).ToList();
        if (implemented.Count != 1)
        {
            error = $"must implement IAvroConverter<TValue, TAvro> once; it implements it {implemented.Count} times.";
            return null;
        }

        error = null;
        return implemented[0];
    }

    /// <summary>The converter as CodeGen takes it: converter, value type, "struct" or "class", Avro type; separated by tabs.</summary>
    public static string Describe(INamedTypeSymbol converter, INamedTypeSymbol implemented)
    {
        var value = implemented.TypeArguments[0];
        return string.Join(
            Separator.ToString(),
            converter.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            value.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            value.IsValueType ? "struct" : "class",
            implemented.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
    }

    public bool Equals(ConverterResolver? other) =>
        other is not null && ByLogicalType.Equals(other.ByLogicalType) && Named.Equals(other.Named) && Errors.Equals(other.Errors);

    public override bool Equals(object? obj) => obj is ConverterResolver other && Equals(other);

    public override int GetHashCode() => ByLogicalType.GetHashCode() ^ Named.GetHashCode();

    /// <summary>A described converter for CodeGen.</summary>
    public static CodeGenConverter Converter(string[] parts, int start) =>
        new(parts[start], parts[start + 1]) { ValueTypeIsStruct = string.Equals(parts[start + 2], "struct", StringComparison.Ordinal), AvroType = parts[start + 3] };

    private static string? Describe(INamedTypeSymbol? type, INamedTypeSymbol? contract, string prefix, List<string> errors)
    {
        if (Contract(type, contract, out var error) is not { } implemented)
        {
            errors.Add($"{prefix} {error}");
            return null;
        }

        return Describe(type!, implemented);
    }

    private static string WithoutGlobal(string name) => name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name;
}
