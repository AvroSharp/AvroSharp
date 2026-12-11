using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using AvroSharp.IO;
using AvroSharp.Serialization;
using TUnit.Assertions.Enums;

namespace AvroSharp.Tests.Serialization;

/// <summary>Values beyond <see cref="decimal"/> and <see cref="DateTime"/> (#166): their types, and their bytes as Java writes them.</summary>
public class ExtendedLogicalValueTests
{
    [Test]
    public async Task AvroDecimal_FromDecimal_KeepsTheScale_AndConvertsBack()
    {
        AvroDecimal value = -12.3400m;

        await Assert.That(value.Unscaled).IsEqualTo(new BigInteger(-123400));
        await Assert.That(value.Scale).IsEqualTo(4);
        await Assert.That((decimal)value).IsEqualTo(-12.3400m);
        await Assert.That(((decimal)value).ToString(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo("-12.3400");
        await Assert.That((decimal)(AvroDecimal)decimal.MaxValue).IsEqualTo(decimal.MaxValue);
        await Assert.That((decimal)(AvroDecimal)decimal.MinValue).IsEqualTo(decimal.MinValue);
        await Assert.That(AvroDecimal.FromDecimal(1.5m).ToDecimal()).IsEqualTo(1.5m);
    }

    [Test]
    public async Task AvroDecimal_ToDecimal_DropsTrailingZeros_ButNeverRounds()
    {
        // 30 digits after the point, but only 1 that isn't zero.
        var trailing = new AvroDecimal(BigInteger.Pow(10, 29), 30);
        var tooPrecise = new AvroDecimal(BigInteger.Parse("1234567890123456789012345678901", System.Globalization.CultureInfo.InvariantCulture), 30);
        var tooLarge = new AvroDecimal(BigInteger.One << 96, 0);

        await Assert.That((decimal)trailing).IsEqualTo(0.1m);
        await Assert.That((decimal)new AvroDecimal(12, -3)).IsEqualTo(12000m);
        Assert.Throws<OverflowException>(() => _ = (decimal)tooPrecise);
        Assert.Throws<OverflowException>(() => _ = (decimal)tooLarge);
    }

    [Test]
    public async Task AvroDecimal_IsComparedByValue()
    {
        var a = new AvroDecimal(10, 1);
        var b = new AvroDecimal(100, 2);

        await Assert.That(a == b).IsTrue();
        await Assert.That(a.GetHashCode()).IsEqualTo(b.GetHashCode());
        await Assert.That(new AvroDecimal(0, 5) == default).IsTrue();
        await Assert.That(new AvroDecimal(0, 5).GetHashCode()).IsEqualTo(default(AvroDecimal).GetHashCode());
        await Assert.That(new AvroDecimal(-1, 0) < new AvroDecimal(1, 30)).IsTrue();
        await Assert.That(new AvroDecimal(15, 1) > new AvroDecimal(149, 2)).IsTrue();
        await Assert.That(new AvroDecimal(-15, 1) < new AvroDecimal(-149, 2)).IsTrue();
        await Assert.That(new AvroDecimal(1, -2) == new AvroDecimal(100, 0)).IsTrue();
    }

    [Test]
    [Arguments("0", 0)]
    [Arguments("-12.3400", 4)]
    [Arguments("0.05", 2)]
    [Arguments("-0.000001", 6)]
    [Arguments("123456789012345678901234567890.123456789", 9)]
    public async Task AvroDecimal_ParsesAndPrints_PlainNotation(string text, int scale)
    {
        var value = AvroDecimal.Parse(text);

        await Assert.That(value.Scale).IsEqualTo(scale);
        await Assert.That(value.ToString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("")]
    [Arguments("-")]
    [Arguments("1.")]
    [Arguments(".5")]
    [Arguments("1e3")]
    [Arguments("1,5")]
    [Arguments(" 1")]
    public async Task AvroDecimal_RejectsOtherText(string text)
    {
        await Assert.That(AvroDecimal.TryParse(text, out _)).IsFalse();
        Assert.Throws<FormatException>(() => AvroDecimal.Parse(text));
    }

    [Test]
    public async Task AvroDecimal_PrintsANegativeScale_AsTrailingZeros()
    {
        await Assert.That(new AvroDecimal(-12, -3).ToString()).IsEqualTo("-12000");
        await Assert.That(new AvroDecimal(0, -3).ToString()).IsEqualTo("0");
    }

    [Test]
    [Arguments(new byte[] { 0x00 }, "0")]
    [Arguments(new byte[] { 0x7F }, "127")]
    [Arguments(new byte[] { 0x80 }, "-128")]
    [Arguments(new byte[] { 0x00, 0x80 }, "128")]
    [Arguments(new byte[] { 0xFF }, "-1")]
    [Arguments(new byte[] { 0xFF, 0xFF, 0xFF }, "-1")]
    public async Task DecimalBytes_AreTwosComplementBigEndian(byte[] bytes, string unscaled)
    {
        var value = AvroLogicalValues.AvroDecimalFromBytes(bytes, 0);

        await Assert.That(value.Unscaled.ToString(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(unscaled);
        await Assert.That(AvroLogicalValues.DecimalFromBytes(bytes, 0)).IsEqualTo(decimal.Parse(unscaled, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task DecimalBytes_AreMinimal_AsJavasBigIntegerWritesThem()
    {
        await Assert.That(AvroLogicalValues.BytesFromDecimal(128m, 0, 3)).IsEquivalentTo(new byte[] { 0x00, 0x80 }, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.BytesFromDecimal(-128m, 0, 3)).IsEquivalentTo(new byte[] { 0x80 }, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.BytesFromDecimal(0m, 2, 3)).IsEquivalentTo(new byte[] { 0x00 }, CollectionOrdering.Matching);

        // 1.5 at scale 2 is 150; 1.50 at scale 2 too.
        await Assert.That(AvroLogicalValues.BytesFromDecimal(1.5m, 2, 3)).IsEquivalentTo(new byte[] { 0x00, 0x96 }, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.FixedBytesFromDecimal(-1m, 0, 3, 4)).IsEquivalentTo(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.FixedBytesFromDecimal(1m, 0, 3, 4)).IsEquivalentTo(new byte[] { 0, 0, 0, 1 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ADecimalOf38Digits_RoundTrips_AtItsBoundaries()
    {
        var max = AvroDecimal.Parse("9999999999999999999999999999999999.9999");
        var min = AvroDecimal.Parse("-9999999999999999999999999999999999.9999");

        foreach (var value in new[] { max, min, new AvroDecimal(1, 4), new AvroDecimal(-1, 4) })
        {
            var bytes = AvroLogicalValues.BytesFromDecimal(value, 4, 38);
            var fixedBytes = AvroLogicalValues.FixedBytesFromDecimal(value, 4, 38, 16);

            await Assert.That(AvroLogicalValues.AvroDecimalFromBytes(bytes, 4)).IsEqualTo(value);
            await Assert.That(AvroLogicalValues.AvroDecimalFromBytes(fixedBytes, 4)).IsEqualTo(value);
            await Assert.That(fixedBytes.Length).IsEqualTo(16);
        }
    }

    [Test]
    public async Task AValueTheSchemaCantHold_IsAnError()
    {
        var digits = Assert.Throws<AvroException>(() => AvroLogicalValues.BytesFromDecimal(AvroDecimal.Parse("1000"), 0, 3));
        var fraction = Assert.Throws<AvroException>(() => AvroLogicalValues.BytesFromDecimal(AvroDecimal.Parse("1.234"), 2, 10));
        var size = Assert.Throws<AvroException>(() => AvroLogicalValues.FixedBytesFromDecimal(AvroDecimal.Parse("100000"), 0, 10, 2));

        await Assert.That(digits!.Message).Contains("more than 3 digits");
        await Assert.That(fraction!.Message).Contains("more than 2 fractional digits");
        await Assert.That(size!.Message).Contains("does not fit in 2 bytes");

        // Zeros past the scale are no digits lost.
        await Assert.That(AvroLogicalValues.AvroDecimalFromBytes(AvroLogicalValues.BytesFromDecimal(AvroDecimal.Parse("1.2000"), 2, 10), 2)).IsEqualTo(AvroDecimal.Parse("1.2"));
        Assert.Throws<AvroDataException>(() => AvroLogicalValues.AvroDecimalFromBytes([], 2));
    }

    [Test]
    public async Task BigDecimalBytes_AreTheUnscaledBytes_ThenTheScale_AsJavaWritesThem()
    {
        // 12.34: unscaled 1234 = 0x04D2 as Avro bytes (length 2, zigzag 0x04), then scale 2 as an Avro int (zigzag 0x04).
        var bytes = AvroLogicalValues.BytesFromBigDecimal(AvroDecimal.Parse("12.34"));

        await Assert.That(bytes).IsEquivalentTo(new byte[] { 0x04, 0x04, 0xD2, 0x04 }, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.BigDecimalFromBytes(bytes)).IsEqualTo(AvroDecimal.Parse("12.34"));
        await Assert.That(AvroLogicalValues.BigDecimalFromBytes(bytes).Scale).IsEqualTo(2);

        foreach (var value in new[] { new AvroDecimal(-5, -7), new AvroDecimal(BigInteger.Pow(-7, 99), 300), default })
        {
            var read = AvroLogicalValues.BigDecimalFromBytes(AvroLogicalValues.BytesFromBigDecimal(value));
            await Assert.That((read.Unscaled, read.Scale)).IsEqualTo((value.Unscaled, value.Scale));
        }
    }

    [Test]
    [Arguments(new byte[0])]
    [Arguments(new byte[] { 0x02, 0x01 })]
    [Arguments(new byte[] { 0x00, 0x00 })]
    [Arguments(new byte[] { 0x02, 0x01, 0x00, 0x00 })]
    public async Task BigDecimalBytes_InAnotherForm_AreAnError(byte[] bytes)
    {
        var ex = Assert.Throws<AvroDataException>(() => AvroLogicalValues.BigDecimalFromBytes(bytes));

        await Assert.That(ex!.Message).Contains("big-decimal");
    }

    [Test]
    public async Task DurationBytes_AreThreeLittleEndianCounts()
    {
        byte[] javas = [1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0];
        var max = new AvroDuration(uint.MaxValue, uint.MaxValue, uint.MaxValue);

        await Assert.That(AvroLogicalValues.DurationFromBytes(javas)).IsEqualTo(new AvroDuration(1, 2, 3));
        await Assert.That(AvroLogicalValues.BytesFromDuration(new AvroDuration(1, 2, 3))).IsEquivalentTo(javas, CollectionOrdering.Matching);
        await Assert.That(AvroLogicalValues.DurationFromBytes(AvroLogicalValues.BytesFromDuration(max))).IsEqualTo(max);
        await Assert.That(new AvroDuration(1, 2, 3003).ToString()).IsEqualTo("P1M2DT3.003S");
        await Assert.That(new AvroDuration(0, 0, 0).ToString()).IsEqualTo("P0M0DT0S");
        Assert.Throws<AvroDataException>(() => AvroLogicalValues.DurationFromBytes(new byte[11]));
    }

    [Test]
    public async Task TheReadersAndWriters_RoundTrip()
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new AvroWriter(buffer);
        AvroLogicalValues.WriteAvroDecimalBytes(ref writer, AvroDecimal.Parse("-1.25"), 3, 10);
        AvroLogicalValues.WriteAvroDecimalFixed(ref writer, AvroDecimal.Parse("-1.25"), 3, 10, 8);
        AvroLogicalValues.WriteBigDecimal(ref writer, AvroDecimal.Parse("-1.25"));
        AvroLogicalValues.WriteDuration(ref writer, new AvroDuration(4, 5, 6));
        writer.Flush();

        var (bytes, fixedValue, big, duration, atEnd) = Read(buffer.WrittenSpan.ToArray());

        await Assert.That(bytes.ToString()).IsEqualTo("-1.250");
        await Assert.That(fixedValue.ToString()).IsEqualTo("-1.250");
        await Assert.That(big.ToString()).IsEqualTo("-1.25");
        await Assert.That(duration).IsEqualTo(new AvroDuration(4, 5, 6));
        await Assert.That(atEnd).IsTrue();

        static (AvroDecimal, AvroDecimal, AvroDecimal, AvroDuration, bool) Read(byte[] data)
        {
            var reader = new AvroReader(data);
            return (
                AvroLogicalValues.ReadAvroDecimalBytes(ref reader, 3),
                AvroLogicalValues.ReadAvroDecimalFixed(ref reader, 3, 8),
                AvroLogicalValues.ReadBigDecimal(ref reader),
                AvroLogicalValues.ReadDuration(ref reader),
                reader.IsAtEnd);
        }
    }

    [Test]
    public async Task AvroNanoTimestamp_KeepsEveryNanosecond_AndConvertsTowardThePast()
    {
        var beforeEpoch = new AvroNanoTimestamp(-1);
        var instant = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

        await Assert.That(beforeEpoch.ToString()).IsEqualTo("1969-12-31T23:59:59.999999999");
        await Assert.That(beforeEpoch.ToDateTimeOffset()).IsEqualTo(new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(-1));
        await Assert.That(beforeEpoch.ToDateTime().Kind).IsEqualTo(DateTimeKind.Unspecified);
        await Assert.That(AvroNanoTimestamp.FromDateTimeOffset(instant).NanosecondsSinceEpoch % 1_000_000_000).IsEqualTo(123_456_700);
        await Assert.That(AvroNanoTimestamp.FromDateTimeOffset(instant).ToDateTimeOffset()).IsEqualTo(instant);
        await Assert.That(AvroNanoTimestamp.FromDateTime(instant.DateTime).ToDateTime()).IsEqualTo(instant.DateTime);
        await Assert.That(new AvroNanoTimestamp(long.MaxValue).ToString()).IsEqualTo("2262-04-11T23:47:16.854775807");
        await Assert.That(new AvroNanoTimestamp(long.MinValue).ToString()).IsEqualTo("1677-09-21T00:12:43.145224192");
        await Assert.That(new AvroNanoTimestamp(long.MinValue).ToDateTimeOffset().Year).IsEqualTo(1677);
        await Assert.That(new AvroNanoTimestamp(1) > new AvroNanoTimestamp(0)).IsTrue();
        await Assert.That(new[] { new AvroNanoTimestamp(2), new AvroNanoTimestamp(-2) }.Min()).IsEqualTo(new AvroNanoTimestamp(-2));
    }

    [Test]
    public async Task AvroNanoTimestamp_FromADateLongNanosecondsCantHold_IsAnError()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => AvroNanoTimestamp.FromDateTimeOffset(new DateTimeOffset(2300, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        await Assert.That(ex!.ParamName).IsEqualTo("timestamp");
        Assert.Throws<ArgumentOutOfRangeException>(() => AvroNanoTimestamp.FromDateTime(new DateTime(1600, 1, 1)));
    }
}
