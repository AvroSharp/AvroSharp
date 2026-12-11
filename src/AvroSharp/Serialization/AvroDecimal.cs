using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace AvroSharp.Serialization;

/// <summary>
/// A decimal of any size: an unscaled integer and a scale, the value being <c>Unscaled × 10^-Scale</c>. It holds every
/// value of Avro's <c>decimal</c>, whose precision may exceed <see cref="decimal"/>'s 28 digits, and of
/// <c>big-decimal</c>, which stores the scale with each value. It carries values, and does no arithmetic: convert to
/// <see cref="decimal"/> or use <see cref="Unscaled"/>.
/// </summary>
/// <remarks>
/// Equality and comparison are by numeric value, as <see cref="decimal"/>'s are: <c>1.0</c> equals <c>1.00</c>, and
/// both have the same hash code, while <see cref="Scale"/> tells them apart.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
public readonly struct AvroDecimal : IEquatable<AvroDecimal>, IComparable<AvroDecimal>, IComparable
{
    private static readonly BigInteger s_max96 = (BigInteger.One << 96) - 1;

    /// <summary>Initializes a new instance of the <see cref="AvroDecimal"/> struct.</summary>
    /// <param name="unscaled">The unscaled integer.</param>
    /// <param name="scale">The number of digits after the decimal point; negative for trailing zeros before it, as <c>big-decimal</c> allows.</param>
    public AvroDecimal(BigInteger unscaled, int scale)
    {
        Unscaled = unscaled;
        Scale = scale;
    }

    /// <summary>Gets the unscaled integer.</summary>
    public BigInteger Unscaled { get; }

    /// <summary>Gets the scale: the value is <see cref="Unscaled"/> × 10^-<see cref="Scale"/>.</summary>
    public int Scale { get; }

    /// <summary>Converts a <see cref="decimal"/>, keeping its scale.</summary>
    /// <param name="value">The value.</param>
    public static implicit operator AvroDecimal(decimal value)
    {
        var bits = decimal.GetBits(value);
        var magnitude = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        return new(bits[3] < 0 ? -magnitude : magnitude, (bits[3] >> 16) & 0xFF);
    }

    /// <summary>Converts to a <see cref="decimal"/>, without rounding.</summary>
    /// <param name="value">The value.</param>
    /// <exception cref="OverflowException">The value has more than 28 digits after the point, or doesn't fit in 96 bits.</exception>
    public static explicit operator decimal(AvroDecimal value)
    {
        // The value's own scale when decimal holds it, as decimal keeps trailing zeros; otherwise without them.
        var (unscaled, scale) = value.Scale is >= 0 and <= 28 && BigInteger.Abs(value.Unscaled) <= s_max96
            ? (value.Unscaled, value.Scale)
            : Normalize(value.Unscaled, value.Scale);
        if (scale < 0)
        {
            unscaled *= BigInteger.Pow(10, -scale);
            scale = 0;
        }

        var magnitude = BigInteger.Abs(unscaled);
        if (scale > 28 || magnitude > s_max96)
        {
            throw new OverflowException($"{value} does not fit in System.Decimal (96 bits, at most 28 digits after the point).");
        }

        var low = (int)(uint)(magnitude & uint.MaxValue);
        var mid = (int)(uint)((magnitude >> 32) & uint.MaxValue);
        var high = (int)(uint)(magnitude >> 64);
        return new decimal(low, mid, high, unscaled.Sign < 0, (byte)scale);
    }

    /// <summary>Converts a <see cref="decimal"/>, keeping its scale (the implicit conversion).</summary>
    /// <param name="value">The value.</param>
    /// <returns>The value.</returns>
    public static AvroDecimal FromDecimal(decimal value) => value;

    /// <summary>Converts to a <see cref="decimal"/>, without rounding (the explicit conversion).</summary>
    /// <returns>The value.</returns>
    /// <exception cref="OverflowException">The value has more than 28 digits after the point, or doesn't fit in 96 bits.</exception>
    public decimal ToDecimal() => (decimal)this;

    /// <summary>Gets whether two values are numerically equal.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator ==(AvroDecimal left, AvroDecimal right) => left.Equals(right);

    /// <summary>Gets whether two values are not numerically equal.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator !=(AvroDecimal left, AvroDecimal right) => !left.Equals(right);

    /// <summary>Gets whether a value is less than another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator <(AvroDecimal left, AvroDecimal right) => left.CompareTo(right) < 0;

    /// <summary>Gets whether a value is less than or equal to another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator <=(AvroDecimal left, AvroDecimal right) => left.CompareTo(right) <= 0;

    /// <summary>Gets whether a value is greater than another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator >(AvroDecimal left, AvroDecimal right) => left.CompareTo(right) > 0;

    /// <summary>Gets whether a value is greater than or equal to another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator >=(AvroDecimal left, AvroDecimal right) => left.CompareTo(right) >= 0;

    /// <summary>Parses plain decimal notation, such as <c>-12.3400</c>, in the invariant culture, keeping its scale.</summary>
    /// <param name="text">The text: an optional sign, digits, and optionally a point and more digits.</param>
    /// <returns>The value.</returns>
    /// <exception cref="FormatException">The text is not in that form.</exception>
    public static AvroDecimal Parse(string text) =>
        TryParse(text, out var value) ? value : throw new FormatException($"'{text}' is not a decimal number in plain notation, such as -12.3400.");

    /// <summary>Parses plain decimal notation, such as <c>-12.3400</c>, in the invariant culture, keeping its scale.</summary>
    /// <param name="text">The text: an optional sign, digits, and optionally a point and more digits.</param>
    /// <param name="value">The value, when the text is valid.</param>
    /// <returns>Whether the text is valid.</returns>
    public static bool TryParse(string? text, out AvroDecimal value)
    {
        value = default;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var start = text![0] is '-' or '+' ? 1 : 0;
        var point = text.AsSpan(start).IndexOf('.');
        point = point < 0 ? -1 : point + start;
        var digits = point < 0 ? text[start..] : string.Concat(text[start..point], text[(point + 1)..]);
        if (digits.Length == 0 || point == start || point == text.Length - 1 || !IsDigits(digits))
        {
            return false;
        }

        var unscaled = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        value = new(text[0] == '-' ? -unscaled : unscaled, point < 0 ? 0 : text.Length - point - 1);
        return true;
    }

    /// <inheritdoc />
    public bool Equals(AvroDecimal other) => CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AvroDecimal other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var (unscaled, scale) = Normalize(Unscaled, Scale);
        return unchecked((unscaled.GetHashCode() * 397) ^ scale);
    }

    /// <inheritdoc />
    public int CompareTo(AvroDecimal other)
    {
        if (Scale == other.Scale)
        {
            return Unscaled.CompareTo(other.Unscaled);
        }

        if (Unscaled.Sign != other.Unscaled.Sign)
        {
            return Unscaled.Sign.CompareTo(other.Unscaled.Sign);
        }

        return Scale < other.Scale
            ? (Unscaled * BigInteger.Pow(10, other.Scale - Scale)).CompareTo(other.Unscaled)
            : Unscaled.CompareTo(other.Unscaled * BigInteger.Pow(10, Scale - other.Scale));
    }

    /// <inheritdoc />
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        AvroDecimal other => CompareTo(other),
        _ => throw new ArgumentException("The object is not an AvroDecimal.", nameof(obj)),
    };

    /// <summary>Gets the value in plain notation in the invariant culture, with <see cref="Scale"/> digits after the point, such as <c>-12.3400</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString()
    {
        var digits = BigInteger.Abs(Unscaled).ToString(CultureInfo.InvariantCulture);
        var sign = Unscaled.Sign < 0 ? "-" : string.Empty;
        if (Scale <= 0)
        {
            return sign + digits + (Unscaled.IsZero ? string.Empty : new string('0', -Scale));
        }

        digits = digits.PadLeft(Scale + 1, '0');
        return string.Concat(sign, digits[..^Scale], ".", digits[^Scale..]);
    }

    /// <summary>The value with its trailing zeros removed from the unscaled integer, for equal values to hash alike.</summary>
    internal static (BigInteger Unscaled, int Scale) Normalize(BigInteger unscaled, int scale)
    {
        if (unscaled.IsZero)
        {
            return (BigInteger.Zero, 0);
        }

        while (true)
        {
            var quotient = BigInteger.DivRem(unscaled, 10, out var remainder);
            if (!remainder.IsZero)
            {
                return (unscaled, scale);
            }

            unscaled = quotient;
            scale--;
        }
    }

    private static bool IsDigits(string text)
    {
        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }
}
