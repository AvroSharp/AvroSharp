using System;
using System.Globalization;
using System.Numerics;
using AvroSharp.IO;

namespace AvroSharp.Serialization;

/// <content>
/// Values beyond <see cref="decimal"/> and <see cref="DateTime"/> (#166): <see cref="AvroDecimal"/> for decimals of
/// any precision and <c>big-decimal</c>, <see cref="AvroDuration"/>, and the conversions of values the generic model
/// holds as bytes.
/// </content>
public static partial class AvroLogicalValues
{
    private const int DurationSize = 12;

    /// <summary>
    /// Converts the bytes of a <c>decimal</c> (a two's-complement big-endian unscaled integer), such as a generic
    /// record's <c>byte[]</c> or a <see cref="Generic.GenericFixed"/>'s bytes, to a <see cref="decimal"/>.
    /// </summary>
    /// <param name="unscaled">The bytes.</param>
    /// <param name="scale">The schema's scale (0 to 28).</param>
    /// <returns>The value.</returns>
    /// <exception cref="AvroDataException">The value doesn't fit in <see cref="decimal"/>, or there are no bytes.</exception>
    public static decimal DecimalFromBytes(ReadOnlySpan<byte> unscaled, int scale) => DecimalFromUnscaled(unscaled, scale);

    /// <summary>Converts the bytes of a <c>decimal</c> (a two's-complement big-endian unscaled integer) to an <see cref="AvroDecimal"/>.</summary>
    /// <param name="unscaled">The bytes.</param>
    /// <param name="scale">The schema's scale.</param>
    /// <returns>The value, with the schema's scale.</returns>
    /// <exception cref="AvroDataException">There are no bytes.</exception>
    public static AvroDecimal AvroDecimalFromBytes(ReadOnlySpan<byte> unscaled, int scale) =>
        unscaled.IsEmpty
            ? throw new AvroDataException("A decimal has no bytes; its unscaled value needs at least one.")
            : new(BigIntegerFromBytes(unscaled), scale);

    /// <summary>Converts a value to the bytes of a <c>decimal</c> on <c>bytes</c>: the fewest that hold its unscaled value at the schema's scale.</summary>
    /// <param name="value">The value; it must have at most <paramref name="scale"/> digits after the point that aren't zero, and at most <paramref name="precision"/> digits.</param>
    /// <param name="scale">The schema's scale.</param>
    /// <param name="precision">The schema's precision.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="AvroException">The value has more digits than the schema allows.</exception>
    public static byte[] BytesFromDecimal(AvroDecimal value, int scale, int precision) => BytesFromBigInteger(Rescale(value, scale, precision));

    /// <summary>Converts a value to the bytes of a <c>decimal</c> on <c>fixed</c>: its unscaled value at the schema's scale, sign-extended to the size.</summary>
    /// <param name="value">The value; it must have at most <paramref name="scale"/> digits after the point that aren't zero, and at most <paramref name="precision"/> digits.</param>
    /// <param name="scale">The schema's scale.</param>
    /// <param name="precision">The schema's precision.</param>
    /// <param name="size">The fixed type's size.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="AvroException">The value has more digits than the schema allows, or doesn't fit in the size.</exception>
    public static byte[] FixedBytesFromDecimal(AvroDecimal value, int scale, int precision, int size)
    {
        var bytes = BytesFromDecimal(value, scale, precision);
        if (bytes.Length > size)
        {
            throw new AvroException($"The decimal {value} does not fit in {size.ToString(CultureInfo.InvariantCulture)} bytes.");
        }

        if (bytes.Length == size)
        {
            return bytes;
        }

        var sized = new byte[size];
        sized.AsSpan(0, size - bytes.Length).Fill(bytes[0] >= 0x80 ? (byte)0xFF : (byte)0);
        bytes.CopyTo(sized, size - bytes.Length);
        return sized;
    }

    /// <summary>
    /// Converts the bytes of a <c>big-decimal</c> to its value. As Java writes them, they hold the unscaled integer (as
    /// Avro <c>bytes</c>: a length, then two's-complement big-endian bytes), then the scale (as an Avro <c>int</c>).
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The value.</returns>
    /// <exception cref="AvroDataException">The bytes are not in that form.</exception>
    public static AvroDecimal BigDecimalFromBytes(ReadOnlySpan<byte> bytes)
    {
        const string Malformed = "A big-decimal's bytes are not its unscaled integer and its scale.";
        var reader = new AvroReader(bytes);
        ReadOnlySpan<byte> unscaled;
        int scale;
        try
        {
            unscaled = reader.ReadBytesSpan();
            scale = reader.ReadInt();
        }
        catch (AvroException ex)
        {
            throw new AvroDataException(Malformed, ex);
        }

        return reader.IsAtEnd && !unscaled.IsEmpty ? new(BigIntegerFromBytes(unscaled), scale) : throw new AvroDataException(Malformed);
    }

    /// <summary>Converts a value to the bytes of a <c>big-decimal</c>: its unscaled integer as Avro <c>bytes</c>, then its scale as an Avro <c>int</c>.</summary>
    /// <param name="value">The value, with its own scale.</param>
    /// <returns>The bytes.</returns>
    public static byte[] BytesFromBigDecimal(AvroDecimal value)
    {
        var unscaled = BytesFromBigInteger(value.Unscaled);
        Span<byte> length = stackalloc byte[10];
        Span<byte> scale = stackalloc byte[10];
        var lengthSize = ZigZag(unscaled.Length, length);
        var scaleSize = ZigZag(value.Scale, scale);
        var bytes = new byte[lengthSize + unscaled.Length + scaleSize];
        length[..lengthSize].CopyTo(bytes);
        unscaled.CopyTo(bytes, lengthSize);
        scale[..scaleSize].CopyTo(bytes.AsSpan(lengthSize + unscaled.Length));
        return bytes;
    }

    /// <summary>Converts the 12 bytes of a <c>duration</c> (three little-endian unsigned 32-bit counts) to its value.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The value.</returns>
    /// <exception cref="AvroDataException">There are not 12 bytes.</exception>
    public static AvroDuration DurationFromBytes(ReadOnlySpan<byte> bytes) =>
        bytes.Length != DurationSize
            ? throw new AvroDataException($"A duration has 12 bytes, not {bytes.Length.ToString(CultureInfo.InvariantCulture)}.")
            : new(
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]),
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]));

    /// <summary>Converts a value to the 12 bytes of a <c>duration</c>: months, days and milliseconds, little-endian.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The bytes.</returns>
    public static byte[] BytesFromDuration(AvroDuration value)
    {
        var bytes = new byte[DurationSize];
        WriteDuration(value, bytes);
        return bytes;
    }

    /// <summary>Reads a <c>decimal</c> on <c>bytes</c> of any precision.</summary>
    /// <param name="reader">The source.</param>
    /// <param name="scale">The schema's scale.</param>
    /// <returns>The value.</returns>
    public static AvroDecimal ReadAvroDecimalBytes(ref AvroReader reader, int scale) => AvroDecimalFromBytes(reader.ReadBytesSpan(), scale);

    /// <summary>Reads a <c>decimal</c> on <c>fixed</c> of any precision.</summary>
    /// <param name="reader">The source.</param>
    /// <param name="scale">The schema's scale.</param>
    /// <param name="size">The fixed type's size.</param>
    /// <returns>The value.</returns>
    public static AvroDecimal ReadAvroDecimalFixed(ref AvroReader reader, int scale, int size) => AvroDecimalFromBytes(reader.ReadFixedSpan(size), scale);

    /// <summary>Writes a <c>decimal</c> on <c>bytes</c> of any precision.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="value">The value (see <see cref="BytesFromDecimal"/>).</param>
    /// <param name="scale">The schema's scale.</param>
    /// <param name="precision">The schema's precision.</param>
    public static void WriteAvroDecimalBytes(ref AvroWriter writer, AvroDecimal value, int scale, int precision) =>
        writer.WriteBytes(BytesFromDecimal(value, scale, precision));

    /// <summary>Writes a <c>decimal</c> on <c>fixed</c> of any precision.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="value">The value (see <see cref="FixedBytesFromDecimal"/>).</param>
    /// <param name="scale">The schema's scale.</param>
    /// <param name="precision">The schema's precision.</param>
    /// <param name="size">The fixed type's size.</param>
    public static void WriteAvroDecimalFixed(ref AvroWriter writer, AvroDecimal value, int scale, int precision, int size) =>
        writer.WriteFixed(FixedBytesFromDecimal(value, scale, precision, size));

    /// <summary>Reads a <c>big-decimal</c>.</summary>
    /// <param name="reader">The source.</param>
    /// <returns>The value.</returns>
    public static AvroDecimal ReadBigDecimal(ref AvroReader reader) => BigDecimalFromBytes(reader.ReadBytesSpan());

    /// <summary>Writes a <c>big-decimal</c>.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="value">The value, with its own scale.</param>
    public static void WriteBigDecimal(ref AvroWriter writer, AvroDecimal value) => writer.WriteBytes(BytesFromBigDecimal(value));

    /// <summary>Reads a <c>duration</c>.</summary>
    /// <param name="reader">The source.</param>
    /// <returns>The value.</returns>
    public static AvroDuration ReadDuration(ref AvroReader reader) => DurationFromBytes(reader.ReadFixedSpan(DurationSize));

    /// <summary>Writes a <c>duration</c>.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="value">The value.</param>
    public static void WriteDuration(ref AvroWriter writer, AvroDuration value)
    {
        Span<byte> bytes = stackalloc byte[DurationSize];
        WriteDuration(value, bytes);
        writer.WriteFixed(bytes);
    }

    private static void WriteDuration(AvroDuration value, Span<byte> bytes)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes, value.Months);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], value.Days);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes[8..], value.Milliseconds);
    }

    // The unscaled integer at the schema's scale, checked against its precision.
    private static BigInteger Rescale(AvroDecimal value, int scale, int precision)
    {
        var unscaled = value.Unscaled;
        if (value.Scale < scale)
        {
            unscaled *= BigInteger.Pow(10, scale - value.Scale);
        }
        else if (value.Scale > scale)
        {
            unscaled = BigInteger.DivRem(unscaled, BigInteger.Pow(10, value.Scale - scale), out var remainder);
            if (!remainder.IsZero)
            {
                throw new AvroException($"The decimal {value} has more than {scale.ToString(CultureInfo.InvariantCulture)} fractional digits.");
            }
        }

        if (BigInteger.Abs(unscaled) >= BigInteger.Pow(10, precision))
        {
            throw new AvroException($"The decimal {value} has more than {precision.ToString(CultureInfo.InvariantCulture)} digits.");
        }

        return unscaled;
    }

    private static BigInteger BigIntegerFromBytes(ReadOnlySpan<byte> bigEndian)
    {
#if NETSTANDARD2_0
        var littleEndian = bigEndian.ToArray();
        Array.Reverse(littleEndian);
        return new BigInteger(littleEndian);
#else
        return new BigInteger(bigEndian, isUnsigned: false, isBigEndian: true);
#endif
    }

    // Minimal two's-complement big-endian bytes, as Java's BigInteger.toByteArray (one byte for zero).
    private static byte[] BytesFromBigInteger(BigInteger value)
    {
#if NETSTANDARD2_0
        var bytes = value.ToByteArray();
        Array.Reverse(bytes);
        return bytes;
#else
        return value.ToByteArray(isUnsigned: false, isBigEndian: true);
#endif
    }

    private static int ZigZag(long value, Span<byte> destination)
    {
        var encoded = (ulong)((value << 1) ^ (value >> 63));
        var length = 0;
        while (encoded >= 0x80)
        {
            destination[length++] = (byte)(encoded | 0x80);
            encoded >>= 7;
        }

        destination[length++] = (byte)encoded;
        return length;
    }
}
