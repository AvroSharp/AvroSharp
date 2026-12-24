using System.Collections.Generic;

namespace AvroSharp.CodeGen;

/// <summary>Options for <see cref="CSharpCodeGenerator"/>.</summary>
/// <seealso cref="CSharpCodeGenerator"/>
/// <seealso cref="GeneratedSource"/>
public sealed class CodeGenOptions
{
    /// <summary>Gets the default options.</summary>
    public static CodeGenOptions Default { get; } = new();

    /// <summary>
    /// Gets the C# namespace for named types that have no Avro namespace. Defaults to <see langword="null"/>: such
    /// types are generated in the global namespace.
    /// </summary>
    public string? Namespace { get; init; }

    /// <summary>
    /// Gets C# namespaces for Avro namespaces, as Apache.Avro's avrogen maps them with <c>--namespace avro:csharp</c>.
    /// A type's namespace is replaced by the longest key that equals it or is a prefix of it at a <c>.</c>: with
    /// <c>com.example</c> mapped to <c>Example</c>, <c>com.example.events</c> becomes <c>Example.events</c>. Only the C#
    /// namespace changes; the schema, and so the data and fingerprints, do not. Not supported with
    /// <see cref="ApacheCompatible"/>, since Apache.Avro finds generated types by the schema's full name. Defaults to
    /// <see langword="null"/>: no mapping.
    /// </summary>
    public IReadOnlyDictionary<string, string>? NamespaceMap { get; init; }

    /// <summary>Gets how values of logical types are represented. Defaults to <see cref="LogicalTypeMapping.Native"/>.</summary>
    public LogicalTypeMapping LogicalTypes { get; init; } = LogicalTypeMapping.Native;

    /// <summary>
    /// Gets whether the target framework has <c>System.DateOnly</c> and <c>System.TimeOnly</c> (.NET 6 and later).
    /// When it does not, <c>date</c> maps to <c>DateTime</c> and <c>time-*</c> to <c>TimeSpan</c>. Defaults to <see langword="true"/>.
    /// </summary>
    public bool TargetHasDateOnly { get; init; } = true;

    /// <summary>
    /// Gets whether generated types also work with Apache.Avro's specific API (<c>SpecificDatumWriter</c>/<c>Reader</c>):
    /// records implement <c>Avro.Specific.ISpecificRecord</c>, fixed types derive from <c>Avro.Specific.SpecificFixed</c>,
    /// and logical types use Apache's .NET types (<c>DateTime</c> for dates and timestamps, <c>TimeSpan</c> for times,
    /// <c>Guid</c> for string UUIDs, <c>Avro.AvroDecimal</c> for decimals), whatever <see cref="LogicalTypes"/> says.
    /// The generated code then needs a reference to Apache.Avro. Defaults to <see langword="false"/>.
    /// </summary>
    public bool ApacheCompatible { get; init; }

    /// <summary>
    /// Gets whether to emit nullable reference type annotations (<c>string?</c>, <c>#nullable enable</c>), which need
    /// C# 8 or later. Without them the generated code compiles as C# 7.3, the default for netstandard2.0 and .NET
    /// Framework projects. Defaults to <see langword="true"/>; with a <see cref="LanguageVersion"/> below 8 it must be
    /// <see langword="false"/>, or generation throws <see cref="System.ArgumentException"/>.
    /// </summary>
    public bool NullableAnnotations { get; init; } = true;

    /// <summary>
    /// Gets how record fields become property names, or <see langword="null"/> (the default) for the mode's own:
    /// <see cref="PropertyNaming.PascalCase"/>, or with <see cref="ApacheCompatible"/> <see cref="PropertyNaming.Avro"/>,
    /// the names Apache.Avro's avrogen uses.
    /// </summary>
    public PropertyNaming? PropertyNames { get; init; }

    /// <summary>
    /// Gets the major C# version the generated code may use. With 11 or later it adds, for .NET 8 and later,
    /// <c>IAvroSerializable&lt;T&gt;</c>. It must be 7 or later. Defaults to 14.
    /// </summary>
    public int LanguageVersion { get; init; } = 14;

    /// <summary>
    /// Gets whether record fields without a schema default are <c>required</c> members (#15), so the compiler checks that
    /// <c>new</c> sets them. They are only on targets that support them, .NET 7 and later, and with C# 11 or later
    /// (<see cref="LanguageVersion"/>); elsewhere they stay plain properties, so the code compiles for every target.
    /// Readers create values through a constructor that sets the members. Defaults to <see langword="false"/>.
    /// </summary>
    public bool RequiredMembers { get; init; }

    /// <summary>
    /// Gets whether the serializers write each array and map that has items as one block with its size in bytes, as
    /// <c>GenericDatumWriterOptions.WriteBlockSizes</c> does in the generic model, so a reader whose schema leaves the
    /// field out skips it without decoding it (#269). Writing costs a copy of each array's and map's encoding. Needs
    /// C# 8 or later (<see cref="LanguageVersion"/>). Defaults to <see langword="false"/>.
    /// </summary>
    public bool WriteBlockSizes { get; init; }

    /// <summary>
    /// Gets what kind of C# type records become. Defaults to <see cref="CodeGenTypeKind.Class"/>;
    /// <see cref="CodeGenTypeKind.Record"/> needs C# 9 or later.
    /// </summary>
    public CodeGenTypeKind TypeKind { get; init; }

    /// <summary>
    /// Gets the C# type of Avro arrays in generated records, nested arrays included. Defaults to
    /// <see cref="CodeGenCollectionType.List"/>, which the Apache.Avro compatibility mode requires.
    /// </summary>
    public CodeGenCollectionType CollectionType { get; init; }

    /// <summary>
    /// Gets the C# type of unions with more than one branch besides <c>null</c>. Defaults to
    /// <see cref="CodeGenUnionType.Object"/>; the Apache.Avro compatibility mode always uses it. New in 1.3.0.
    /// </summary>
    public CodeGenUnionType UnionTypes { get; init; }

    /// <summary>Gets the accessibility of generated types. Defaults to <see cref="CodeGenAccessibility.Public"/>.</summary>
    public CodeGenAccessibility Accessibility { get; init; }

    /// <summary>
    /// Gets whether generated records and fixed types are <c>sealed</c>. Defaults to <see langword="true"/>; with
    /// <see langword="false"/>, the user may derive from them. Readers always create the generated type itself, and the
    /// writers write only its fields.
    /// </summary>
    public bool SealedTypes { get; init; } = true;

    /// <summary>
    /// Gets existing C# types to use for named records instead of generating them: Avro full names
    /// (<c>com.acme.Address</c>) to C# full names (<c>Shared.Contracts.Address</c>). Generated code reads and writes such
    /// a record through the type's static <c>Schema</c>, <c>Write</c> and <c>Read</c> members, those of
    /// <c>IAvroSerializable&lt;T&gt;</c>, which every generated or <c>[AvroSerializable]</c> type has. The type's schema
    /// must have the schema's Parsing Canonical Form, which is checked when the type is first used. Types that only the
    /// overridden record uses are not generated either. Not supported with <see cref="ApacheCompatible"/>. Defaults to
    /// <see langword="null"/>: every record is generated.
    /// </summary>
    public IReadOnlyDictionary<string, string>? TypeOverrides { get; init; }

    /// <summary>
    /// Gets converters for logical types, by the logical type's name: every value whose schema has that
    /// <c>logicalType</c>, in fields, arrays, maps and unions, becomes the converter's type. The name may be one the
    /// specification defines, which replaces its built-in mapping, or one of your own (<c>iso-country</c>), which
    /// otherwise keeps its underlying type. A schema with <c>"avrosharp.logicalType": "raw"</c> keeps its underlying
    /// type. The converters are the project's. Not supported with <see cref="ApacheCompatible"/>. Defaults to
    /// <see langword="null"/>: no converters.
    /// </summary>
    public IReadOnlyDictionary<string, CodeGenConverter>? LogicalTypeConverters { get; init; }

    /// <summary>
    /// Gets the converters that schemas name with <c>"avrosharp.converter"</c>, on the schema of a value: a field's
    /// type, an array's items, a map's values or a union's branch. A converter named there reads and writes those values
    /// whatever their logical type, and before <see cref="LogicalTypeConverters"/>. A name the schemas use that isn't
    /// here is an error. The converters are the project's. Not supported with <see cref="ApacheCompatible"/>. Defaults
    /// to <see langword="null"/>: none.
    /// </summary>
    public IReadOnlyList<CodeGenConverter>? Converters { get; init; }

    /// <summary>
    /// Gets the full names of the <c>fixed</c> types that are <c>byte[]</c> members of C# types the user declared (the
    /// attribute-driven generator's <c>[AvroFixed]</c>), rather than generated wrapper types.
    /// </summary>
    internal IReadOnlyCollection<string>? ByteArrayFixed { get; init; }

    /// <summary>
    /// Gets whether <c>"avrosharp.type"</c> gives an <c>int</c> or <c>long</c> a narrower C# type, as the
    /// attribute-driven generator writes it for a member of one.
    /// </summary>
    internal bool NarrowIntegers { get; init; }
}
