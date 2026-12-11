using System;
using System.Collections.Generic;
using System.Linq;
using AvroSharp.CodeGen;
using Microsoft.CodeAnalysis;

namespace AvroSharp.Generators;

/// <summary>
/// The converters of <c>AvroSharpLogicalTypeConverters</c>, looked up in the compilation: each one's value type and
/// Avro type, from its <c>IAvroConverter&lt;TValue, TAvro&gt;</c>. Names only, so the incremental pipeline compares
/// them by value, and reuses its output while they don't change.
/// </summary>
internal sealed class ConverterResolver : IEquatable<ConverterResolver>
{
    private const char Separator = '\t';

    private ConverterResolver(EquatableArray<string> converters, EquatableArray<string> errors)
    {
        Converters = converters;
        Errors = errors;
    }

    // name, converter, value type, "struct" or "class", Avro type; separated by tabs.
    public EquatableArray<string> Converters { get; }

    public EquatableArray<string> Errors { get; }

    public IReadOnlyDictionary<string, CodeGenConverter>? Options =>
        Converters.Count == 0
            ? null
            : Converters.Select(entry => entry.Split(Separator)).ToDictionary(
                parts => parts[0],
                parts => new CodeGenConverter(parts[1], parts[2]) { ValueTypeIsStruct = string.Equals(parts[3], "struct", StringComparison.Ordinal), AvroType = parts[4] },
                StringComparer.Ordinal);

    /// <summary>Looks the converters up.</summary>
    /// <param name="entries">The setting's valid entries, as <c>logical-type=Converter.Name</c>.</param>
    /// <param name="compilation">The compilation.</param>
    public static ConverterResolver Resolve(EquatableArray<string> entries, Compilation compilation)
    {
        var converters = new List<string>();
        var errors = new List<string>();
        if (entries.Count == 0)
        {
            return new(new EquatableArray<string>(converters), new EquatableArray<string>(errors));
        }

        var contract = compilation.GetTypeByMetadataName("AvroSharp.Serialization.IAvroConverter`2");
        foreach (var entry in entries)
        {
            var equals = entry.IndexOf('=');
            var name = entry[..equals];
            var converterName = entry[(equals + 1)..];
            var prefix = $"AvroSharpLogicalTypeConverters: the converter {converterName} for the logical type '{name}'";
            var type = compilation.GetTypeByMetadataName(converterName);
            if (type is null)
            {
                errors.Add($"{prefix} is not a type of the project or of the assemblies it references.");
                continue;
            }

            if (type.TypeKind != TypeKind.Struct)
            {
                errors.Add($"{prefix} is not a struct: generated code calls the converter on default({type.Name}), so it must be a struct.");
                continue;
            }

            var implemented = contract is null
                ? []
                : type.AllInterfaces.Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, contract)).ToList();
            if (implemented.Count != 1)
            {
                errors.Add($"{prefix} must implement IAvroConverter<TValue, TAvro> once; it implements it {implemented.Count} times.");
                continue;
            }

            var value = implemented[0].TypeArguments[0];
            var avro = implemented[0].TypeArguments[1];
            converters.Add(string.Join(
                Separator.ToString(),
                name,
                type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                value.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                value.IsValueType ? "struct" : "class",
                avro.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        }

        return new(new EquatableArray<string>(converters), new EquatableArray<string>(errors));
    }

    public bool Equals(ConverterResolver? other) => other is not null && Converters.Equals(other.Converters) && Errors.Equals(other.Errors);

    public override bool Equals(object? obj) => obj is ConverterResolver other && Equals(other);

    public override int GetHashCode() => Converters.GetHashCode();
}
