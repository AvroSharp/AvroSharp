using System;
using System.Globalization;

namespace AvroSharp.Serialization;

/// <summary>
/// A timestamp with nanoseconds, for Avro's <c>timestamp-nanos</c> (UTC) and <c>local-timestamp-nanos</c> (local
/// time, no time zone): nanoseconds since 1970-01-01T00:00:00. <see cref="DateTimeOffset"/> and
/// <see cref="DateTime"/> count 100-nanosecond ticks, so they can't hold every such value; this type holds all of them,
/// and converts to and from them.
/// </summary>
public readonly struct AvroNanoTimestamp : IEquatable<AvroNanoTimestamp>, IComparable<AvroNanoTimestamp>, IComparable
{
    private const long UnixEpochTicks = 621355968000000000;
    private const long NanosecondsPerTick = 100;
    private const long NanosecondsPerSecond = 1_000_000_000;

    /// <summary>Initializes a new instance of the <see cref="AvroNanoTimestamp"/> struct.</summary>
    /// <param name="nanosecondsSinceEpoch">Nanoseconds since 1970-01-01T00:00:00.</param>
    public AvroNanoTimestamp(long nanosecondsSinceEpoch) => NanosecondsSinceEpoch = nanosecondsSinceEpoch;

    /// <summary>Gets the nanoseconds since 1970-01-01T00:00:00.</summary>
    public long NanosecondsSinceEpoch { get; }

    /// <summary>Gets whether two timestamps are the same.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator ==(AvroNanoTimestamp left, AvroNanoTimestamp right) => left.Equals(right);

    /// <summary>Gets whether two timestamps differ.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator !=(AvroNanoTimestamp left, AvroNanoTimestamp right) => !left.Equals(right);

    /// <summary>Gets whether a timestamp is earlier than another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator <(AvroNanoTimestamp left, AvroNanoTimestamp right) => left.NanosecondsSinceEpoch < right.NanosecondsSinceEpoch;

    /// <summary>Gets whether a timestamp is earlier than or the same as another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator <=(AvroNanoTimestamp left, AvroNanoTimestamp right) => left.NanosecondsSinceEpoch <= right.NanosecondsSinceEpoch;

    /// <summary>Gets whether a timestamp is later than another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator >(AvroNanoTimestamp left, AvroNanoTimestamp right) => left.NanosecondsSinceEpoch > right.NanosecondsSinceEpoch;

    /// <summary>Gets whether a timestamp is later than or the same as another.</summary>
    /// <param name="left">The first value.</param>
    /// <param name="right">The second value.</param>
    public static bool operator >=(AvroNanoTimestamp left, AvroNanoTimestamp right) => left.NanosecondsSinceEpoch >= right.NanosecondsSinceEpoch;

    /// <summary>Converts a UTC instant, for <c>timestamp-nanos</c>.</summary>
    /// <param name="timestamp">The instant.</param>
    /// <returns>The timestamp.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The instant is before 1677-09-21 or after 2262-04-11, which 64-bit nanoseconds can't hold.</exception>
    public static AvroNanoTimestamp FromDateTimeOffset(DateTimeOffset timestamp) => FromTicks(timestamp.UtcTicks, nameof(timestamp));

    /// <summary>Converts a local date and time, for <c>local-timestamp-nanos</c>; its <see cref="DateTime.Kind"/> is ignored.</summary>
    /// <param name="timestamp">The date and time.</param>
    /// <returns>The timestamp.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The date is before 1677-09-21 or after 2262-04-11, which 64-bit nanoseconds can't hold.</exception>
    public static AvroNanoTimestamp FromDateTime(DateTime timestamp) => FromTicks(timestamp.Ticks, nameof(timestamp));

    /// <summary>Converts to a UTC instant, for <c>timestamp-nanos</c>: the nanoseconds below a tick (100 ns) are dropped, rounding toward the past.</summary>
    /// <returns>The instant.</returns>
    public DateTimeOffset ToDateTimeOffset() => new(UnixEpochTicks + FloorDivide(NanosecondsSinceEpoch, NanosecondsPerTick), TimeSpan.Zero);

    /// <summary>
    /// Converts to a date and time of <see cref="DateTimeKind.Unspecified"/> kind, for <c>local-timestamp-nanos</c>:
    /// the nanoseconds below a tick (100 ns) are dropped, rounding toward the past.
    /// </summary>
    /// <returns>The date and time.</returns>
    public DateTime ToDateTime() => new(UnixEpochTicks + FloorDivide(NanosecondsSinceEpoch, NanosecondsPerTick), DateTimeKind.Unspecified);

    /// <inheritdoc />
    public bool Equals(AvroNanoTimestamp other) => NanosecondsSinceEpoch == other.NanosecondsSinceEpoch;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is AvroNanoTimestamp other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => NanosecondsSinceEpoch.GetHashCode();

    /// <inheritdoc />
    public int CompareTo(AvroNanoTimestamp other) => NanosecondsSinceEpoch.CompareTo(other.NanosecondsSinceEpoch);

    /// <inheritdoc />
    public int CompareTo(object? obj) => obj switch
    {
        null => 1,
        AvroNanoTimestamp other => CompareTo(other),
        _ => throw new ArgumentException("The object is not an AvroNanoTimestamp.", nameof(obj)),
    };

    /// <summary>Gets the timestamp in ISO 8601 notation with nine digits of nanoseconds and no time zone, such as <c>2026-12-11T10:00:00.123456789</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString()
    {
        var seconds = FloorDivide(NanosecondsSinceEpoch, NanosecondsPerSecond);
        var nanoseconds = NanosecondsSinceEpoch - (seconds * NanosecondsPerSecond);
        var time = new DateTime(UnixEpochTicks + (seconds * TimeSpan.TicksPerSecond), DateTimeKind.Unspecified);
        return time.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss", CultureInfo.InvariantCulture) + "." + nanoseconds.ToString("000000000", CultureInfo.InvariantCulture);
    }

    private static AvroNanoTimestamp FromTicks(long ticks, string parameter)
    {
        try
        {
            return new(checked((ticks - UnixEpochTicks) * NanosecondsPerTick));
        }
        catch (OverflowException ex)
        {
            throw new ArgumentOutOfRangeException(parameter, $"64-bit nanoseconds since 1970 hold dates from 1677-09-21 to 2262-04-11 only. {ex.Message}");
        }
    }

    private static long FloorDivide(long value, long divisor)
    {
        var quotient = value / divisor;
        return value % divisor < 0 ? quotient - 1 : quotient;
    }
}
