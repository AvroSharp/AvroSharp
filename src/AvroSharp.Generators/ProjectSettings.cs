using System;
using System.Collections.Generic;
using System.Linq;
using AvroSharp.CodeGen;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis.Diagnostics;

namespace AvroSharp.Generators;

/// <summary>
/// The MSBuild properties that configure the generator, as the <see cref="CodeGenOptions"/> they set and the CLI's
/// options name them: <c>AvroSharpNamespace</c> (<c>--namespace</c>), <c>AvroSharpNamespaceMap</c>
/// (<c>--namespace-map</c>, entries separated by <c>;</c>), <c>AvroSharpLogicalTypes</c> (<c>native</c>, <c>raw</c> or <c>extended</c>),
/// <c>AvroSharpPropertyNames</c> (<c>pascal</c> or <c>avro</c>), <c>AvroSharpApacheCompatible</c> (<c>true</c> or
/// <c>false</c>), <c>AvroSharpRequiredMembers</c> (<c>true</c> or <c>false</c>), <c>AvroSharpTypeKind</c> (<c>class</c>
/// or <c>record</c>), <c>AvroSharpAccessibility</c> (<c>public</c> or <c>internal</c>) and <c>AvroSharpSealedTypes</c>
/// (<c>true</c> or <c>false</c>), and <c>AvroSharpTypeOverrides</c> (<c>--type-override</c>, entries
/// <c>avro.full.Name=CSharp.Type</c> separated by <c>;</c>), and <c>AvroSharpLogicalTypeConverters</c> (entries
/// <c>logical-type=Converter.Name</c> separated by <c>;</c>), and <c>AvroSharpWriteBlockSizes</c> (<c>true</c> or <c>false</c>). A value that is not recognized is reported (AVROGEN006) and the default is used, instead of a typo
/// passing silently. The C# version, nullable annotations and <c>DateOnly</c> come from the project.
/// </summary>
/// <remarks>Compared by value, so the incremental pipeline reuses its output while the properties are unchanged.</remarks>
internal sealed class ProjectSettings : IEquatable<ProjectSettings>
{
    private ProjectSettings(string? ns, EquatableArray<string> namespaceMap, EquatableArray<string> typeOverrides, EquatableArray<string> converters, LogicalTypeMapping logicalTypes, bool apache, PropertyNaming? propertyNames, bool requiredMembers, bool recordTypes, bool internalTypes, bool sealedTypes, CodeGenCollectionType collections, CodeGenUnionType unions, bool blockSizes, EquatableArray<string> warnings)
    {
        BlockSizes = blockSizes;
        Collections = collections;
        Unions = unions;
        InternalTypes = internalTypes;
        SealedTypes = sealedTypes;
        Namespace = ns;
        NamespaceMapEntries = namespaceMap;
        TypeOverrideEntries = typeOverrides;
        ConverterEntries = converters;
        LogicalTypes = logicalTypes;
        Apache = apache;
        PropertyNames = propertyNames;
        RequiredMembers = requiredMembers;
        RecordTypes = recordTypes;
        Warnings = warnings;
    }

    public string? Namespace { get; }

    // The valid entries, as avro:csharp, in the order given.
    public EquatableArray<string> NamespaceMapEntries { get; }

    // The valid entries, as avro=csharp, in the order given.
    public EquatableArray<string> TypeOverrideEntries { get; }

    // The valid entries, as logical-type=Converter.Name, in the order given; the compilation resolves them (ConverterResolver).
    public EquatableArray<string> ConverterEntries { get; }

    public LogicalTypeMapping LogicalTypes { get; }

    public bool Apache { get; }

    public PropertyNaming? PropertyNames { get; }

    public bool RequiredMembers { get; }

    public bool RecordTypes { get; }

    public bool InternalTypes { get; }

    public bool SealedTypes { get; }

    public CodeGenCollectionType Collections { get; }

    public CodeGenUnionType Unions { get; }

    public bool BlockSizes { get; }

    public EquatableArray<string> Warnings { get; }

    public IReadOnlyDictionary<string, string>? NamespaceMap =>
        NamespaceMapEntries.Count == 0
            ? null
            : NamespaceMapEntries.ToDictionary(entry => entry[..entry.IndexOf(':')], entry => entry[(entry.IndexOf(':') + 1)..], StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string>? TypeOverrides =>
        TypeOverrideEntries.Count == 0
            ? null
            : TypeOverrideEntries.ToDictionary(entry => entry[..entry.IndexOf('=')], entry => entry[(entry.IndexOf('=') + 1)..], StringComparer.Ordinal);

    public static ProjectSettings Read(AnalyzerConfigOptions options)
    {
        var warnings = new List<string>();
        var ns = Get(options, "AvroSharpNamespace");
        var logicalTypes = Mapping(Choice(options, "AvroSharpLogicalTypes", ["native", "raw", "extended"], "native", warnings));
        var apache = string.Equals(Choice(options, "AvroSharpApacheCompatible", ["true", "false"], "false", warnings), "true", StringComparison.Ordinal);
        PropertyNaming? naming = Choice(options, "AvroSharpPropertyNames", ["pascal", "avro"], null, warnings) switch
        {
            "pascal" => PropertyNaming.PascalCase,
            "avro" => PropertyNaming.Avro,
            _ => null,
        };

        // build/AvroSharp.Generators.targets passes the map on as _AvroSharpNamespaceMap, with ',' for ';' and line breaks;
        // a project that makes AvroSharpNamespaceMap visible to the compiler itself, without the .targets, has only that.
        var map = Get(options, "_AvroSharpNamespaceMap") ?? Get(options, "AvroSharpNamespaceMap");
        var required = string.Equals(Choice(options, "AvroSharpRequiredMembers", ["true", "false"], "false", warnings), "true", StringComparison.Ordinal);
        var record = string.Equals(Choice(options, "AvroSharpTypeKind", ["class", "record"], "class", warnings), "record", StringComparison.Ordinal);
        var internalTypes = string.Equals(Choice(options, "AvroSharpAccessibility", ["public", "internal"], "public", warnings), "internal", StringComparison.Ordinal);
        var sealedTypes = string.Equals(Choice(options, "AvroSharpSealedTypes", ["true", "false"], "true", warnings), "true", StringComparison.Ordinal);
        var collections = CollectionTypeOf(Choice(options, "AvroSharpCollectionType", ["list", "array", "readonlylist"], "list", warnings)) ?? CodeGenCollectionType.List;
        var unions = UnionTypeOf(Choice(options, "AvroSharpUnionTypes", ["object", "struct", "union"], "object", warnings)) ?? CodeGenUnionType.Object;
        var overrides = Get(options, "_AvroSharpTypeOverrides") ?? Get(options, "AvroSharpTypeOverrides");
        var converters = Get(options, "_AvroSharpLogicalTypeConverters") ?? Get(options, "AvroSharpLogicalTypeConverters");
        var blockSizes = string.Equals(Choice(options, "AvroSharpWriteBlockSizes", ["true", "false"], "false", warnings), "true", StringComparison.Ordinal);
        return new ProjectSettings(ns, NamespaceMapOf(map, warnings), TypeOverridesOf(overrides, warnings), ConvertersOf(converters, warnings), logicalTypes, apache, naming, required, record, internalTypes, sealedTypes, collections, unions, blockSizes, new EquatableArray<string>(warnings));
    }

    internal static CodeGenUnionType? UnionTypeOf(string? value) => value switch
    {
        "object" => CodeGenUnionType.Object,
        "struct" => CodeGenUnionType.Struct,
        "union" => CodeGenUnionType.Union,
        _ => null,
    };

    internal static CodeGenCollectionType? CollectionTypeOf(string? value) => value switch
    {
        "list" => CodeGenCollectionType.List,
        "array" => CodeGenCollectionType.Array,
        "readonlylist" => CodeGenCollectionType.ReadOnlyList,
        _ => null,
    };

    public bool Equals(ProjectSettings? other) =>
        other is not null
        && string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
        && NamespaceMapEntries.Equals(other.NamespaceMapEntries)
        && TypeOverrideEntries.Equals(other.TypeOverrideEntries)
        && ConverterEntries.Equals(other.ConverterEntries)
        && LogicalTypes == other.LogicalTypes
        && Apache == other.Apache
        && PropertyNames == other.PropertyNames
        && RequiredMembers == other.RequiredMembers
        && RecordTypes == other.RecordTypes
        && InternalTypes == other.InternalTypes
        && SealedTypes == other.SealedTypes
        && Collections == other.Collections
        && Unions == other.Unions
        && BlockSizes == other.BlockSizes
        && Warnings.Equals(other.Warnings);

    public override bool Equals(object? obj) => obj is ProjectSettings other && Equals(other);

    public override int GetHashCode() => NamespaceMapEntries.GetHashCode() ^ (Namespace is null ? 0 : StringComparer.Ordinal.GetHashCode(Namespace));

    private static string? Get(AnalyzerConfigOptions options, string property) => GetKey(options, "build_property." + property);

    internal static string? GetKey(AnalyzerConfigOptions options, string key) =>
        options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string? Choice(AnalyzerConfigOptions options, string property, string[] choices, string? fallback, List<string> warnings) =>
        Choice(GetKey(options, "build_property." + property), property, choices, fallback, warnings);

    // The choice the value names (case is ignored); otherwise a warning and the default.
    internal static string? Choice(string? value, string property, string[] choices, string? fallback, List<string> warnings)
    {
        if (value is null)
        {
            return fallback;
        }

        if (choices.FirstOrDefault(choice => string.Equals(choice, value, StringComparison.OrdinalIgnoreCase)) is { } chosen)
        {
            return chosen;
        }

        var used = fallback is null ? "the default is used" : fallback + " is used";
        warnings.Add($"{property} is '{value}', which is not {string.Join(" or ", choices)}; {used}.");
        return fallback;
    }

    private static EquatableArray<string> NamespaceMapOf(string? value, List<string> warnings)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // ',' as well as ';': the compiler reads the properties from an .editorconfig file, where ';' starts a comment, so
        // build/AvroSharp.Generators.targets passes the ';' of the MSBuild property on as ','.
        foreach (var part in (value ?? string.Empty).Split(';', ',').Select(part => part.Trim()).Where(part => part.Length > 0))
        {
            var colon = part.IndexOf(':');
            var avro = colon < 0 ? string.Empty : part[..colon].Trim();
            var csharp = colon < 0 ? string.Empty : part[(colon + 1)..].Trim();
            if (!IsNamespace(avro) || !IsNamespace(csharp))
            {
                warnings.Add($"AvroSharpNamespaceMap has '{part}', which is not avro.namespace:CSharp.Namespace (names separated by dots, on both sides of the colon); it is ignored.");
            }
            else if (!seen.Add(avro))
            {
                warnings.Add($"AvroSharpNamespaceMap maps '{avro}' more than once; the first mapping is used.");
            }
            else
            {
                entries.Add(avro + ":" + csharp);
            }
        }

        return new EquatableArray<string>(entries);
    }

    private static EquatableArray<string> TypeOverridesOf(string? value, List<string> warnings)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // ',' as well as ';', as for AvroSharpNamespaceMap.
        foreach (var part in (value ?? string.Empty).Split(';', ',').Select(part => part.Trim()).Where(part => part.Length > 0))
        {
            var equals = part.IndexOf('=');
            var avro = equals < 0 ? string.Empty : part[..equals].Trim();
            var csharp = equals < 0 ? string.Empty : part[(equals + 1)..].Trim();
            if (!IsNamespace(avro) || !CSharpCodeGenerator.IsCSharpTypeName(csharp))
            {
                warnings.Add($"AvroSharpTypeOverrides has '{part}', which is not avro.full.Name=CSharp.Type (names separated by dots on both sides of the =, and no generic arguments); it is ignored.");
            }
            else if (!seen.Add(avro))
            {
                warnings.Add($"AvroSharpTypeOverrides overrides '{avro}' more than once; the first is used.");
            }
            else
            {
                entries.Add(avro + "=" + csharp);
            }
        }

        return new EquatableArray<string>(entries);
    }

    /// <summary>An <c>AvroSharpLogicalTypes</c> value the generator accepts, as the mapping it names.</summary>
    internal static LogicalTypeMapping Mapping(string? value) => value switch
    {
        "raw" => LogicalTypeMapping.Raw,
        "extended" => LogicalTypeMapping.Extended,
        _ => LogicalTypeMapping.Native,
    };

    private static EquatableArray<string> ConvertersOf(string? value, List<string> warnings)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in (value ?? string.Empty).Split(';', ',').Select(part => part.Trim()).Where(part => part.Length > 0))
        {
            var equals = part.IndexOf('=');
            var name = equals < 0 ? string.Empty : part[..equals].Trim();
            var converter = equals < 0 ? string.Empty : part[(equals + 1)..].Trim();
            if (converter.StartsWith("global::", StringComparison.Ordinal))
            {
                converter = converter["global::".Length..];
            }

            if (name.Length == 0 || name.Any(char.IsWhiteSpace) || !CSharpCodeGenerator.IsCSharpTypeName(converter))
            {
                warnings.Add($"AvroSharpLogicalTypeConverters has '{part}', which is not logical-type=Converter.Name (a logical type's name, and a converter's full C# name); it is ignored.");
            }
            else if (!seen.Add(name))
            {
                warnings.Add($"AvroSharpLogicalTypeConverters has more than one converter for '{name}'; the first is used.");
            }
            else
            {
                entries.Add(name + "=" + converter);
            }
        }

        return new EquatableArray<string>(entries);
    }

    private static bool IsNamespace(string value) => value.Length > 0 && AvroNames.IsValidNamespace(value.AsSpan());
}
