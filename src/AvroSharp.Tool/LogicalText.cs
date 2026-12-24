using System;
using System.Globalization;
using System.Text.RegularExpressions;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using AvroSharp.Serialization;

namespace AvroSharp.Tool;

/// <summary>Logical values as text a person reads: ISO 8601 dates and times, decimals and UUIDs, for CSV and filters.</summary>
internal static class LogicalText
{
    private const long SecondsPerDay = 86_400;

    // Not a [GeneratedRegex]: code scanning analyzes the generated matcher as the tool's own code and flags its patterns.
    private static readonly Regex s_iso = new(
        @"\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})?(?:(?:(?<=[0-9])[T ]|\A)(?<time>(?<hour>[0-9]{2}):(?<minute>[0-9]{2})(?::(?<second>[0-9]{2})(?:\.(?<fraction>[0-9]{1,9}))?)?)(?<offset>Z|[+-][0-9]{2}:[0-9]{2})?)?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        TimeSpan.FromSeconds(1));

    /// <summary>Whether values of the schema are dates, times or timestamps: numbers whose text is ISO 8601.</summary>
    public static bool IsTemporal(AvroSchema schema) => schema.LogicalType?.Kind is >= AvroLogicalTypeKind.Date and <= AvroLogicalTypeKind.LocalTimestampNanos;

    public static bool IsDecimal(AvroSchema schema) => schema.LogicalType?.Kind is AvroLogicalTypeKind.Decimal or AvroLogicalTypeKind.BigDecimal;

    /// <summary>A date, time or timestamp in ISO 8601, with as many decimals as its unit has; a number outside the years 1 to 9999, or the day, as it is.</summary>
    public static string FormatTemporal(AvroSchema schema, long value)
    {
        var kind = schema.LogicalType!.Kind;
        if (kind == AvroLogicalTypeKind.Date)
        {
            return IsInRange(value, 1) ? DateTime.UnixEpoch.AddDays(value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Raw(value);
        }

        var digits = Digits(kind);
        var unit = Unit(digits);
        var seconds = Math.DivRem(value, unit, out var fraction);
        if (fraction < 0)
        {
            fraction += unit;
            seconds--;
        }

        var decimals = "." + fraction.ToString("D" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        if (IsTime(kind))
        {
            return seconds is >= 0 and < SecondsPerDay ? DateTime.UnixEpoch.AddSeconds(seconds).ToString("HH:mm:ss", CultureInfo.InvariantCulture) + decimals : Raw(value);
        }

        return IsInRange(seconds, SecondsPerDay)
            ? DateTime.UnixEpoch.AddSeconds(seconds).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + decimals + (IsLocal(kind) ? string.Empty : "Z")
            : Raw(value);
    }

    /// <summary>Reads what <see cref="FormatTemporal"/> writes, and shorter forms: a date alone, no seconds, another offset, or the number itself.</summary>
    public static bool TryParseTemporal(AvroSchema schema, string text, out long value)
    {
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        var kind = schema.LogicalType!.Kind;
        var match = s_iso.Match(text);
        var hasDate = match.Groups["date"].Success;
        var hasTime = match.Groups["time"].Success;
        var hasOffset = match.Groups["offset"].Success;
        var fitsType = kind switch
        {
            AvroLogicalTypeKind.Date => hasDate && !hasTime,
            _ when IsTime(kind) => hasTime && !hasDate,
            _ => hasDate,
        };
        var offsetAllowed = hasTime && !IsTime(kind) && !IsLocal(kind);
        if (!match.Success || !fitsType || (hasOffset && !offsetAllowed))
        {
            return false;
        }

        long seconds = 0;
        if (hasDate)
        {
            if (!DateTime.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return false;
            }

            var days = (date - DateTime.UnixEpoch).Days;
            if (kind == AvroLogicalTypeKind.Date)
            {
                value = days;
                return true;
            }

            seconds = days * SecondsPerDay;
        }

        return TryParseTime(match, ref seconds) && TryScale(seconds, match.Groups["fraction"].Value, Digits(kind), out value);
    }

    public static AvroDecimal ToDecimal(AvroSchema schema, AvroValue value)
    {
        ReadOnlySpan<byte> bytes = value.Kind == AvroValueKind.Fixed ? value.AsFixed().Bytes.Span : value.AsBytes();
        return schema.LogicalType is DecimalLogicalType type
            ? AvroLogicalValues.AvroDecimalFromBytes(bytes, type.Scale)
            : AvroLogicalValues.BigDecimalFromBytes(bytes);
    }

    public static AvroValue FromDecimal(AvroSchema schema, AvroDecimal value) => (schema, schema.LogicalType) switch
    {
        (FixedSchema type, DecimalLogicalType logical) => new GenericFixed(type, AvroLogicalValues.FixedBytesFromDecimal(value, logical.Scale, logical.Precision, type.Size)),
        (_, DecimalLogicalType logical) => AvroLogicalValues.BytesFromDecimal(value, logical.Scale, logical.Precision),
        _ => AvroLogicalValues.BytesFromBigDecimal(value),
    };

    private static bool TryParseTime(Match match, ref long seconds)
    {
        if (!match.Groups["time"].Success)
        {
            return true;
        }

        var hour = Number(match.Groups["hour"].Value);
        var minute = Number(match.Groups["minute"].Value);
        var second = Number(match.Groups["second"].Value);
        if (hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        seconds += (hour * 3600) + (minute * 60) + second;
        var offset = match.Groups["offset"].Value;
        if (offset.Length > 1)
        {
            var shift = (Number(offset.Substring(1, 2)) * 3600) + (Number(offset.Substring(4, 2)) * 60);
            seconds -= offset[0] == '-' ? -shift : shift;
        }

        return true;
    }

    // Decimals beyond the unit's must be zeros: a value is never rounded.
    private static bool TryScale(long seconds, string fraction, int digits, out long value)
    {
        value = 0;
        if (fraction.Length > digits && fraction.AsSpan(digits).Trim('0').Length > 0)
        {
            return false;
        }

        var scaled = (new System.Numerics.BigInteger(seconds) * Unit(digits)) + Number(fraction.PadRight(digits, '0')[..digits]);
        if (scaled < long.MinValue || scaled > long.MaxValue)
        {
            return false;
        }

        value = (long)scaled;
        return true;
    }

    private static long Number(string digits) => digits.Length == 0 ? 0 : long.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    private static string Raw(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static bool IsInRange(long value, long perDay) =>
        value >= (DateTime.MinValue - DateTime.UnixEpoch).Days * perDay && value < ((DateTime.MaxValue - DateTime.UnixEpoch).Days + 1) * perDay;

    private static bool IsTime(AvroLogicalTypeKind kind) => kind is AvroLogicalTypeKind.TimeMillis or AvroLogicalTypeKind.TimeMicros;

    private static bool IsLocal(AvroLogicalTypeKind kind) => kind is AvroLogicalTypeKind.LocalTimestampMillis or AvroLogicalTypeKind.LocalTimestampMicros or AvroLogicalTypeKind.LocalTimestampNanos;

    private static int Digits(AvroLogicalTypeKind kind) => kind switch
    {
        AvroLogicalTypeKind.TimeMillis or AvroLogicalTypeKind.TimestampMillis or AvroLogicalTypeKind.LocalTimestampMillis => 3,
        AvroLogicalTypeKind.TimestampNanos or AvroLogicalTypeKind.LocalTimestampNanos => 9,
        _ => 6,
    };

    private static long Unit(int digits) => digits switch { 3 => 1_000, 6 => 1_000_000, _ => 1_000_000_000 };
}
