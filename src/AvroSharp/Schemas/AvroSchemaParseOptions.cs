using System;
using System.Collections.Generic;

namespace AvroSharp.Schemas;

/// <summary>Options for <see cref="AvroSchemaParser"/>.</summary>
/// <seealso cref="AvroSchema"/>
public sealed class AvroSchemaParseOptions
{
    /// <summary>The default <see cref="MaxDepth"/>: 256.</summary>
    public const int DefaultMaxDepth = 256;

    /// <summary>Gets the default options.</summary>
    public static AvroSchemaParseOptions Default { get; } = new();

    /// <summary>
    /// The options for a schema that came with its data, such as a container file's header: the data is already
    /// written, so the schema is read as Java reads it (JsonSchemaParser.parseInternal), without validating names or
    /// defaults, and with Java's other leniencies (<see cref="Lenient"/>).
    /// </summary>
    internal static AvroSchemaParseOptions Embedded { get; } = new() { ValidateNames = false, ValidateDefaults = false, Lenient = true };

    /// <summary>
    /// Gets a value indicating whether the attributes Java's parser tolerates are accepted: a <c>doc</c> or an enum's
    /// <c>default</c> of <c>null</c> (read as absent), and a <c>namespace</c> that is not a string (ignored).
    /// </summary>
    internal bool Lenient { get; init; }

    /// <summary>
    /// Gets a value indicating whether names, namespaces, field names and enum symbols must follow the
    /// specification's <c>[A-Za-z_][A-Za-z0-9_]*</c> rule. Defaults to <see langword="true"/>.
    /// Disable only to read legacy schemas produced by non-conforming tools.
    /// </summary>
    /// <seealso cref="AvroNames"/>
    public bool ValidateNames { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether field default values must match the field schema, as described in the
    /// specification. Defaults to <see langword="true"/>.
    /// </summary>
    public bool ValidateDefaults { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether JavaScript-style comments and trailing commas are accepted.
    /// Defaults to <see langword="false"/> (strict JSON).
    /// </summary>
    public bool AllowComments { get; init; }

    /// <summary>Gets the maximum JSON nesting depth, at least 1. The default is <see cref="DefaultMaxDepth"/>.</summary>
    public int MaxDepth
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = DefaultMaxDepth;

    /// <summary>
    /// Gets whether a named type that an earlier <see cref="AvroSchemaParser.Parse(string)"/> call on the same parser
    /// defined may be defined again, provided both definitions have the same Parsing Canonical Form (docs, aliases
    /// and defaults may differ). Schema sets written for tools that read one file at a time often repeat shared types
    /// in every file. The first definition stays the one that later schemas refer to. A name defined twice within one
    /// schema is always an error. Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowIdenticalRedefinitions { get; init; }

    /// <summary>
    /// Gets logical types of your own (<see cref="AvroLogicalType.Create(string, AvroSchemaType[])"/>), which the parser
    /// reads into <see cref="AvroSchema.LogicalType"/> as it reads the specification's: a schema whose
    /// <c>"logicalType"</c> has one's name, on a type it is valid for, gets it, and loses the <c>"logicalType"</c>
    /// property. Without it, such a logical type is unknown, and stays among the schema's
    /// <see cref="AvroSchema.Properties"/>. Defaults to <see langword="null"/>: none.
    /// </summary>
    /// <exception cref="ArgumentException">A logical type is not one of your own, or two have the same name.</exception>
    public IReadOnlyList<AvroLogicalType>? LogicalTypes
    {
        get;
        init
        {
            Dictionary<string, AvroLogicalType>? byName = null;
            foreach (var logicalType in value ?? [])
            {
                ArgumentNullException.ThrowIfNull(logicalType, nameof(value));
                if (logicalType.Kind != AvroLogicalTypeKind.Custom)
                {
                    throw new ArgumentException($"'{logicalType.Name}' is a logical type of the Avro specification, which the parser knows already: LogicalTypes takes those of AvroLogicalType.Create.", nameof(value));
                }

                if (!(byName ??= new(StringComparer.Ordinal)).TryAdd(logicalType.Name, logicalType))
                {
                    throw new ArgumentException($"LogicalTypes has more than one logical type named '{logicalType.Name}'.", nameof(value));
                }
            }

            field = value;
            CustomByName = byName;
        }
    }

    /// <summary>Gets <see cref="LogicalTypes"/> by name, or <see langword="null"/> when there are none.</summary>
    internal Dictionary<string, AvroLogicalType>? CustomByName { get; private init; }
}
