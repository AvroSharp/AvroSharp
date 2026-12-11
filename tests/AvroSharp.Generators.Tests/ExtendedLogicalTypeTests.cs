using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;

namespace AvroSharp.Generators.Tests;

/// <summary><c>AvroSharpLogicalTypes=extended</c> (#166): AvroSharp's types for the values .NET's can't hold.</summary>
public class ExtendedLogicalTypeTests
{
    private const string Wide = """
        {"type":"record","name":"Wide","namespace":"ext","fields":[
          {"name":"narrow","type":{"type":"bytes","logicalType":"decimal","precision":28,"scale":2}},
          {"name":"bytes38","type":{"type":"bytes","logicalType":"decimal","precision":38,"scale":4}},
          {"name":"fixed38","type":{"type":"fixed","name":"Dec16","size":16,"logicalType":"decimal","precision":38,"scale":4}},
          {"name":"big","type":{"type":"bytes","logicalType":"big-decimal"}},
          {"name":"span","type":{"type":"fixed","name":"Span12","size":12,"logicalType":"duration"}},
          {"name":"maybe","type":["null",{"type":"long","logicalType":"timestamp-nanos"}],"default":null},
          {"name":"spans","type":{"type":"array","items":"Span12"},"default":[]},
          {"name":"price","type":{"type":"bytes","logicalType":"decimal","precision":30,"scale":2},"default":"\u0004Ò"}
        ]}
        """;

    // Compiled with the generated code: reads Java's file and round-trips Wide, returning text the test can compare.
    private const string Probe = """
        using System.Linq;
        using AvroSharp.Serialization;

        public static class Probe
        {
            public static string[] Java(string path)
            {
                using var reader = AvroSharp.Containers.AvroFileReader.Open<java.logical.Edges>(System.IO.File.OpenRead(path), _ => java.logical.Edges.Read);
                return reader.ReadAll()
                    .Select(e => string.Join("|", e.DecimalBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), e.AtNanos, e.LocalNanos, e.Span, e.AtNanos.GetType().Name, e.DecimalBytes.GetType().Name))
                    .ToArray();
            }

            public static string[] JavaBytesMatch(string path)
            {
                using var generic = AvroSharp.Containers.AvroFileReader.OpenGeneric(System.IO.File.OpenRead(path));
                var writer = AvroSharp.Generic.GenericDatumWriter.Create(generic.WriterSchema);
                var javas = generic.ReadAll().Select(v => System.Convert.ToBase64String(writer.WriteToArray(v))).ToArray();
                using var typed = AvroSharp.Containers.AvroFileReader.Open<java.logical.Edges>(System.IO.File.OpenRead(path), _ => java.logical.Edges.Read);
                return typed.ReadAll().Select((e, i) => (System.Convert.ToBase64String(e.ToAvroBytes()) == javas[i]).ToString()).ToArray();
            }

            public static string RoundTrip()
            {
                var wide = new ext.Wide
                {
                    Narrow = 12.34m,
                    Bytes38 = AvroDecimal.Parse("-9999999999999999999999999999999999.9999"),
                    Fixed38 = AvroDecimal.Parse("1234567890123456789012345678901234.5"),
                    Big = AvroDecimal.Parse("-0.000000000000000000000000000000000000000001"),
                    Span = new AvroDuration(1, 2, 3),
                    Maybe = new AvroNanoTimestamp(-1),
                    Spans = new System.Collections.Generic.List<AvroDuration> { new(4, 5, 6) },
                };
                var read = ext.Wide.FromAvroBytes(wide.ToAvroBytes());
                var defaults = new ext.Wide();
                return string.Join("|", read.Narrow.GetType().Name, read.Narrow, read.Bytes38, read.Fixed38, read.Big, read.Span, read.Maybe, read.Spans[0], defaults.Price, defaults.Maybe is null, read.ToAvroJson().Contains("\"maybe\""));
            }
        }
        """;

    private static readonly string s_java = Path.Combine(AppContext.BaseDirectory, "TestData", "java-avro");

    [Test]
    public async Task JavasLogicalValues_ReadAsExtendedValues_AndWriteJavasBytes()
    {
        var assembly = Load();
        var rows = (string[])Call(assembly, "Java", Path.Combine(s_java, "logical.avro"))!;
        var same = (string[])Call(assembly, "JavaBytesMatch", Path.Combine(s_java, "logical.avro"))!;

        // decimal(20, 4) fits decimal, so it stays decimal; the nanos and duration fields get AvroSharp's types.
        await Assert.That(rows[0]).IsEqualTo("-12345.6789|1969-12-31T23:59:59.999999999|" + rows[0].Split('|')[2] + "|P1M2DT0.003S|AvroNanoTimestamp|Decimal");
        await Assert.That(rows[1].Split('|')[1]).IsEqualTo("2038-01-19T03:14:08.000000001");
        await Assert.That(rows[4].Split('|')[1]).IsEqualTo("2262-04-11T23:47:16.854775807");
        await Assert.That(same).IsEquivalentTo(Enumerable.Repeat("True", 5), CollectionOrdering.Matching);
    }

    [Test]
    public async Task WideDecimals_BigDecimals_Durations_AndNanos_RoundTrip()
    {
        var text = (string)Call(Load(), "RoundTrip")!;

        await Assert.That(text).IsEqualTo(string.Join("|",
            "Decimal", "12.34", "-9999999999999999999999999999999999.9999", "1234567890123456789012345678901234.5000",
            "-0.000000000000000000000000000000000000000001", "P1M2DT0.003S", "1969-12-31T23:59:59.999999999", "P4M5DT0.006S",
            "12.34", "True", "True"));
    }

    [Test]
    public async Task Native_KeepsTheUnderlyingTypes_ForWhatDotNetCantHold()
    {
        var (sources, _, compile) = GeneratorHarness.Run([("wide.avsc", Wide)], logicalTypes: "native");
        var code = string.Concat(sources.Select(s => s.SourceText.ToString()));

        await Assert.That(compile.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(code).DoesNotContain("AvroDecimal");
        await Assert.That(code).DoesNotContain("AvroDuration");
        await Assert.That(code).DoesNotContain("AvroNanoTimestamp");
    }

    [Test]
    public async Task TheSchemaProperty_ChoosesExtended_ForOneValue()
    {
        var own = Wide.Replace("\"precision\":38,\"scale\":4}},", "\"precision\":38,\"scale\":4,\"avrosharp.logicalType\":\"extended\"}},", StringComparison.Ordinal);
        var (sources, diagnostics, compile) = GeneratorHarness.Run([("wide.avsc", own)], logicalTypes: "native");
        var code = string.Concat(sources.Select(s => s.SourceText.ToString()));

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(code).Contains("global::AvroSharp.Serialization.AvroDecimal Bytes38");
        await Assert.That(code).DoesNotContain("AvroDuration");
    }

    private static System.Reflection.Assembly Load() =>
        GeneratorHarness.GenerateAndLoad(
            [("logical.avsc", File.ReadAllText(Path.Combine(s_java, "logical.avsc"))), ("wide.avsc", Wide)],
            extraSource: Probe,
            logicalTypes: "extended");

    private static object? Call(System.Reflection.Assembly assembly, string method, params object[] args) =>
        assembly.GetType("Probe")!.GetMethod(method)!.Invoke(null, args);
}
