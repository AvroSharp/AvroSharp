namespace AvroSharp.CodeGen;

/// <summary>
/// A converter for every value of a logical type (<see cref="CodeGenOptions.LogicalTypeConverters"/>): a
/// <see langword="struct"/> that implements <c>AvroSharp.Serialization.IAvroConverter&lt;TValue, TAvro&gt;</c>.
/// </summary>
/// <seealso cref="CodeGenOptions"/>
public sealed class CodeGenConverter
{
    /// <summary>Initializes a new instance of the <see cref="CodeGenConverter"/> class.</summary>
    /// <param name="converter">The converter's full C# name, such as <c>Acme.CountryConverter</c>.</param>
    /// <param name="valueType">The full C# name of the converter's <c>TValue</c>, such as <c>Acme.Country</c>.</param>
    public CodeGenConverter(string converter, string valueType)
    {
        Converter = converter;
        ValueType = valueType;
    }

    /// <summary>Gets the converter's full C# name, such as <c>Acme.CountryConverter</c>.</summary>
    public string Converter { get; }

    /// <summary>Gets the full C# name of the converter's <c>TValue</c>, the type of the generated properties.</summary>
    public string ValueType { get; }

    /// <summary>
    /// Gets whether <see cref="ValueType"/> is a value type, which decides how the generated code makes it nullable for
    /// the <c>null</c> branch of a union. Defaults to <see langword="false"/>.
    /// </summary>
    public bool ValueTypeIsStruct { get; init; }

    /// <summary>
    /// Gets the C# name of the converter's <c>TAvro</c>, as C# writes it in code (<c>decimal</c>, <c>byte[]</c>,
    /// <c>global::System.DateOnly</c>), or <see langword="null"/> for the type the generated code would otherwise use for
    /// the value: the logical type's built-in .NET type when it has one, otherwise its underlying type. The source
    /// generator sets it from the converter; any other value than those two is an error.
    /// </summary>
    public string? AvroType { get; init; }
}
