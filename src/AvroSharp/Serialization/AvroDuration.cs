using System;
using System.Globalization;
using System.Runtime.InteropServices;

namespace AvroSharp.Serialization;

/// <summary>
/// Avro's <c>duration</c>: an amount of months, days and milliseconds, each an unsigned 32-bit count. The three are kept
/// apart, as the specification says: a month has no fixed number of days, nor a day of milliseconds (with daylight
/// saving time), so there is no conversion to <see cref="TimeSpan"/>.
/// </summary>
[StructLayout(LayoutKind.Auto)]
public readonly struct AvroDuration : IEquatable<AvroDuration>
{
    /// <summary>Initializes a new instance of the <see cref="AvroDuration"/> struct.</summary>
    /// <param name="months">The months.</param>
    /// <param name="days">The days.</param>
    /// <param name="milliseconds">The milliseconds.</param>
    public AvroDuration(uint months, uint days, uint milliseconds)
    {
        Months = months;
        Days = days;
        Milliseconds = milliseconds;
    }

    /// <summary>Gets the months.</summary>
    public uint Months { get; }

    /// <summary>Gets the days.</summary>
    public uint Days { get; }

    /// <summary>Gets the milliseconds.</summary>
    public uint Milliseconds { get; }

    /// <summary>Gets whether two durations have the same months, days and milliseconds.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator ==(AvroDuration left, AvroDuration right) => left.Equals(right);

    /// <summary>Gets whether two durations differ in their months, days or milliseconds.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator !=(AvroDuration left, AvroDuration right) => !left.Equals(right);

    /// <inheritdoc />
    public bool Equals(AvroDuration other) => Months == other.Months && Days == other.Days && Milliseconds == other.Milliseconds;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AvroDuration other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => unchecked((int)((Months * 397) ^ (Days * 31) ^ Milliseconds));

    /// <summary>Gets the duration in ISO 8601 notation, such as <c>P1M2DT0.003S</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString()
    {
        var seconds = (Milliseconds / 1000).ToString(CultureInfo.InvariantCulture);
        var fraction = Milliseconds % 1000 == 0 ? string.Empty : "." + (Milliseconds % 1000).ToString("000", CultureInfo.InvariantCulture);
        return string.Format(CultureInfo.InvariantCulture, "P{0}M{1}DT{2}{3}S", Months, Days, seconds, fraction);
    }
}
