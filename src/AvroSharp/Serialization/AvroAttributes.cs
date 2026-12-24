using System;

namespace AvroSharp.Serialization;

/// <summary>How the attribute-driven generator turns C# member names into Avro field names.</summary>
/// <seealso cref="AvroSerializableAttribute.FieldNames"/>
/// <seealso cref="AvroSerializableDefaultsAttribute.FieldNames"/>
public enum AvroNaming
{
    /// <summary>The member's name as written, as Apache Avro's Java reflection and Apache.Avro's <c>[AvroField]</c> matching use it.</summary>
    AsWritten,

    /// <summary>
    /// camelCase, as System.Text.Json's <c>JsonNamingPolicy.CamelCase</c> converts names (<c>OrderId</c> is
    /// <c>orderId</c>, <c>URLValue</c> is <c>urlValue</c>): the convention of schemas written for Java and most other
    /// languages, and the inverse of the <c>.avsc</c> generator's default PascalCase property names.
    /// </summary>
    CamelCase,
}

/// <summary>
/// Generates an Avro schema and serializers for a <see langword="partial"/> class or record class, with the members
/// that types generated from <c>.avsc</c> files have: <c>Schema</c>, <c>Write</c>, <c>Read</c>, <c>ToAvroBytes</c>,
/// <c>FromAvroBytes</c> and <see cref="IAvroWritable"/>, <see cref="IAvroReadable"/> and, on .NET 8 and later,
/// <c>IAvroSerializable&lt;T&gt;</c>. The <c>AvroSharp.Generators</c> package provides the generator.
/// </summary>
/// <remarks>
/// The fields are the public instance properties with a getter and a setter (or <c>init</c>, or a parameter of the primary
/// constructor), and the public instance fields, in declaration order (inherited ones first), except those marked
/// <see cref="AvroIgnoreAttribute"/>. A struct, or a type with <c>init</c>-only members or a primary constructor, can't be filled again,
/// so it has no <see cref="IAvroReadable"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class AvroSerializableAttribute : Attribute
{
    /// <summary>Gets or sets the record's Avro name. The default is the C# type's name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the record's Avro namespace. The default is the C# type's namespace.</summary>
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the record's <c>doc</c>. The default is the type's XML <c>summary</c>, when the compilation has documentation comments.</summary>
    public string? Doc { get; set; }

    /// <summary>
    /// Gets or sets how member names become field names. The default is the assembly's
    /// <see cref="AvroSerializableDefaultsAttribute.FieldNames"/>, or <see cref="AvroNaming.AsWritten"/>.
    /// </summary>
    public AvroNaming FieldNames { get; set; }
}

/// <summary>
/// Defaults for every <see cref="AvroSerializableAttribute"/> type in the assembly, such as
/// <c>[assembly: AvroSerializableDefaults(FieldNames = AvroNaming.CamelCase)]</c>. A type's own settings win.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class AvroSerializableDefaultsAttribute : Attribute
{
    /// <summary>Gets or sets how member names become field names. The default is <see cref="AvroNaming.AsWritten"/>.</summary>
    public AvroNaming FieldNames { get; set; }
}

/// <summary>The Avro name of a field, an enum symbol, or an enum, used as is, without the naming policy.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Enum)]
public sealed class AvroNameAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroNameAttribute"/> class.</summary>
    /// <param name="name">The Avro name.</param>
    public AvroNameAttribute(string name) => Name = name;

    /// <summary>Gets the Avro name.</summary>
    public string Name { get; }
}

/// <summary>An alias of a record, an enum or a field: the name an earlier version of the schema gave it.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Enum | AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = true)]
public sealed class AvroAliasAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroAliasAttribute"/> class.</summary>
    /// <param name="alias">The alias.</param>
    public AvroAliasAttribute(string alias) => Alias = alias;

    /// <summary>Gets the alias.</summary>
    public string Alias { get; }
}

/// <summary>The <c>doc</c> of a field or an enum, instead of its XML <c>summary</c>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Enum)]
public sealed class AvroDocAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroDocAttribute"/> class.</summary>
    /// <param name="doc">The documentation.</param>
    public AvroDocAttribute(string doc) => Doc = doc;

    /// <summary>Gets the documentation.</summary>
    public string Doc { get; }
}

/// <summary>Leaves a property or field out of the schema.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroIgnoreAttribute : Attribute
{
}

/// <summary>
/// The field's default, as Avro JSON (<c>"0"</c>, <c>"\"none\""</c>, <c>"[]"</c>): the value a reader gives the
/// field when the data was written without it. A nullable member has <c>null</c> without this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroDefaultAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroDefaultAttribute"/> class.</summary>
    /// <param name="json">The default, as Avro JSON.</param>
    public AvroDefaultAttribute(string json) => Json = json;

    /// <summary>Gets the default, as Avro JSON.</summary>
    public string Json { get; }
}

/// <summary>The precision and scale of a <see langword="decimal"/> member, which Avro's <c>decimal</c> needs.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroDecimalAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroDecimalAttribute"/> class.</summary>
    /// <param name="precision">The number of digits, 1 to 28.</param>
    /// <param name="scale">The digits after the decimal point, 0 to <paramref name="precision"/>.</param>
    public AvroDecimalAttribute(int precision, int scale)
    {
        Precision = precision;
        Scale = scale;
    }

    /// <summary>Gets the number of digits.</summary>
    public int Precision { get; }

    /// <summary>Gets the digits after the decimal point.</summary>
    public int Scale { get; }
}

/// <summary>Makes a <c>byte[]</c> or <see cref="Guid"/> member a <c>fixed</c> type of <see cref="Size"/> bytes, instead of <c>bytes</c> or <c>string</c>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroFixedAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroFixedAttribute"/> class.</summary>
    /// <param name="size">The size in bytes (16 for a <see cref="Guid"/>).</param>
    public AvroFixedAttribute(int size) => Size = size;

    /// <summary>Gets the size in bytes.</summary>
    public int Size { get; }

    /// <summary>Gets or sets the fixed type's name. The default is the member's name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the fixed type's namespace. The default is the record's.</summary>
    public string? Namespace { get; set; }
}

/// <summary>
/// The logical type of a member, instead of its type's default (<c>timestamp-millis</c> for a
/// <see cref="DateTimeOffset"/>, which is <c>timestamp-micros</c> by default). On a <see langword="long"/>,
/// <see langword="int"/> or <see langword="string"/> member it annotates the raw value, which the member keeps (the
/// schema gets <c>"avrosharp.logicalType": "raw"</c>): for values .NET's types can't hold.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroLogicalTypeAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroLogicalTypeAttribute"/> class.</summary>
    /// <param name="name">The logical type's name, such as <c>timestamp-millis</c>.</param>
    public AvroLogicalTypeAttribute(string name) => Name = name;

    /// <summary>Gets the logical type's name.</summary>
    public string Name { get; }
}

/// <summary>
/// Reads and writes a member's value through a converter: a <see langword="struct"/> that implements
/// <see cref="IAvroConverter{TValue, TAvro}"/>, where <c>TValue</c> is the member's type, or its items' or values' for a
/// list or a dictionary. The member's Avro type is <c>TAvro</c>'s, with the member's other attributes, such as
/// <see cref="AvroDecimalAttribute"/> for a <see cref="decimal"/>. Nulls never reach the converter.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroConverterAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroConverterAttribute"/> class.</summary>
    /// <param name="converterType">The converter.</param>
    public AvroConverterAttribute(Type converterType) => ConverterType = converterType;

    /// <summary>Gets the converter.</summary>
    public Type ConverterType { get; }
}

/// <summary>
/// A converter for a logical type, for the assembly's generated code. Members of
/// <see cref="AvroSerializableAttribute">serializable</see> types whose type is the converter's <c>TValue</c> are read
/// and written through it, as <c>TAvro</c> with this logical type, unless they have an
/// <see cref="AvroConverterAttribute"/>. Code generated from schema files reads and writes every value of the logical
/// type through it, unless the <c>AvroSharpLogicalTypeConverters</c> MSBuild property names another converter for it.
/// </summary>
/// <remarks>The converter is a <see langword="struct"/> that implements <see cref="IAvroConverter{TValue, TAvro}"/>.</remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class AvroLogicalTypeConverterAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroLogicalTypeConverterAttribute"/> class.</summary>
    /// <param name="logicalType">The logical type's name, such as <c>iso-country</c>.</param>
    /// <param name="converterType">The converter.</param>
    public AvroLogicalTypeConverterAttribute(string logicalType, Type converterType)
    {
        LogicalType = logicalType;
        ConverterType = converterType;
    }

    /// <summary>Gets the logical type's name.</summary>
    public string LogicalType { get; }

    /// <summary>Gets the converter.</summary>
    public Type ConverterType { get; }
}

/// <summary>
/// Makes an <see cref="object"/> member, or a member of a base type of the given types, a union of the given
/// <see cref="AvroSerializableAttribute">serializable</see> types (and <c>null</c> when the member is nullable). A
/// value is written as the branch of its runtime type. On a member of a base type, it takes the place of the base's
/// <see cref="AvroDerivedTypeAttribute"/> list.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroUnionAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroUnionAttribute"/> class.</summary>
    /// <param name="types">The branches' types, in order.</param>
    public AvroUnionAttribute(params Type[] types) => Types = types;

    /// <summary>Gets the branches' types.</summary>
    public Type[] Types { get; }
}

/// <summary>
/// Lists a derived type of a class or interface, like System.Text.Json's <c>[JsonDerivedType]</c>: an
/// <see cref="AvroSerializableAttribute"/> type's member of this type (or a nullable one, or a list or dictionary of
/// it) is a union of the listed types, in the order of the attributes. A value is written as the branch of its runtime
/// type. The base needs no <see cref="AvroSerializableAttribute"/> of its own.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface, AllowMultiple = true, Inherited = false)]
public sealed class AvroDerivedTypeAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroDerivedTypeAttribute"/> class.</summary>
    /// <param name="derivedType">An <see cref="AvroSerializableAttribute"/> class that derives from the type, or implements it.</param>
    public AvroDerivedTypeAttribute(Type derivedType) => DerivedType = derivedType;

    /// <summary>Gets the derived type.</summary>
    public Type DerivedType { get; }
}

/// <summary>
/// Puts the fields of a member's <see cref="AvroSerializableAttribute">serializable</see> type into the record, in the
/// member's place, instead of a field holding a nested record. The member may not be nullable; readers create its
/// value with the type's parameterless constructor when the member is <see langword="null"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroFlattenAttribute : Attribute
{
}

/// <summary>
/// Makes a dictionary member with <c>int</c>, <c>long</c>, <see cref="Guid"/>, <c>DateOnly</c> or enum keys an Avro
/// array of records with the fields <c>key</c> and <c>value</c>, since an Avro map has only string keys. Apache Avro's
/// Java reflection writes such maps the same way. A reader keeps the last of entries with the same key.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroEntriesAttribute : Attribute
{
    /// <summary>Gets or sets the entry record's name; by default the declaring type's name, the member's and <c>Entry</c>: <c>OrderPricesEntry</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the entry record's namespace; by default the declaring type's.</summary>
    public string? Namespace { get; set; }
}

/// <summary>Marks the enum member that is the enum's <c>default</c>: the symbol a reader gives a symbol it doesn't know.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class AvroEnumDefaultAttribute : Attribute
{
}

/// <summary>
/// The field's position among the record's fields, like System.Text.Json's <c>[JsonPropertyOrder]</c> (not Avro's
/// <c>"order"</c>, which is the field's sort order). Needed only when the fields are declared in more than one part of
/// a partial type, whose order the compiler doesn't fix; then every field needs it.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class AvroFieldPositionAttribute : Attribute
{
    /// <summary>Initializes a new instance of the <see cref="AvroFieldPositionAttribute"/> class.</summary>
    /// <param name="position">The position, from 0.</param>
    public AvroFieldPositionAttribute(int position) => Position = position;

    /// <summary>Gets the position, from 0.</summary>
    public int Position { get; }
}
