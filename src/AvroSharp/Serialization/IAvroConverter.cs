namespace AvroSharp.Serialization;

/// <summary>
/// Converts between a type of yours and the value Avro holds, for generated code: every value of a logical type
/// (<c>CodeGenOptions.LogicalTypeConverters</c>, the <c>AvroSharpLogicalTypeConverters</c> MSBuild property). The
/// generator calls it on <c>default(TConverter)</c>, so a converter must be a <see langword="struct"/>, and keeps any
/// state it needs in statics; the JIT then inlines it, with no allocation and no interface call.
/// </summary>
/// <remarks>
/// <typeparamref name="TAvro"/> is the C# type the generated code would otherwise use for the value: the logical
/// type's built-in .NET type, such as <see cref="decimal"/> or <see cref="System.DateTimeOffset"/>, or its underlying
/// type (<see cref="int"/>, <see cref="long"/>, <see cref="float"/>, <see cref="double"/>, <see cref="bool"/>,
/// <see cref="string"/>, or <see cref="byte"/><c>[]</c> for <c>bytes</c> and <c>fixed</c>). Nulls never reach a
/// converter: the null branch of a union is written and read as null.
/// </remarks>
/// <typeparam name="TValue">Your type.</typeparam>
/// <typeparam name="TAvro">The value's C# type without the converter.</typeparam>
public interface IAvroConverter<TValue, TAvro>
{
    /// <summary>Converts your value to the value to write.</summary>
    /// <param name="value">The value.</param>
    TAvro ToAvro(TValue value);

    /// <summary>Converts a value read to yours.</summary>
    /// <param name="value">The value read.</param>
    TValue FromAvro(TAvro value);
}
