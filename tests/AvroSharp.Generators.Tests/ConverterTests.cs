using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary>
/// Converters by logical type (#268, #119): a logical type of your own and built-in ones, through every path that reads
/// or writes a value.
/// </summary>
public class ConverterTests
{
    private const string Schema = """
        {"type":"record","name":"Shipment","namespace":"conv","fields":[
          {"name":"origin","type":{"type":"string","logicalType":"iso-country"}},
          {"name":"home","type":{"type":"string","logicalType":"iso-country"},"default":"US"},
          {"name":"via","type":["null",{"type":"string","logicalType":"iso-country"}],"default":null},
          {"name":"route","type":{"type":"array","items":{"type":"string","logicalType":"iso-country"}}},
          {"name":"byCode","type":{"type":"map","values":{"type":"string","logicalType":"iso-country"}}},
          {"name":"price","type":{"type":"bytes","logicalType":"decimal","precision":9,"scale":2}},
          {"name":"discount","type":["null",{"type":"bytes","logicalType":"decimal","precision":9,"scale":2}],"default":null},
          {"name":"shipped","type":{"type":"long","logicalType":"timestamp-micros"}},
          {"name":"plain","type":{"type":"string","logicalType":"iso-country","avrosharp.logicalType":"raw"}}
        ]}
        """;

    internal const string Converters = """
        namespace Acme
        {
            public sealed class Country
            {
                public Country(string code) => Code = code;

                public string Code { get; }
            }

            public readonly struct CountryConverter : AvroSharp.Serialization.IAvroConverter<Country, string>
            {
                public string ToAvro(Country value) => value.Code;

                public Country FromAvro(string value) => new Country(value);
            }

            public readonly struct Money
            {
                public Money(decimal amount) => Amount = amount;

                public decimal Amount { get; }
            }

            public readonly struct MoneyConverter : AvroSharp.Serialization.IAvroConverter<Money, decimal>
            {
                public decimal ToAvro(Money value) => value.Amount;

                public Money FromAvro(decimal value) => new Money(value);
            }

            public sealed class Text
            {
                public Text(string value) => Value = value;

                public string Value { get; }
            }

            public readonly struct TextConverter : AvroSharp.Serialization.IAvroConverter<Text, string>
            {
                public string ToAvro(Text value) => value.Value;

                public Text FromAvro(string value) => new Text(value);
            }

            public readonly struct RecordConverter : AvroSharp.Serialization.IAvroConverter<Text, Inner>
            {
                public Inner ToAvro(Text value) => new Inner();

                public Text FromAvro(Inner value) => new Text("");
            }

            [AvroSharp.Serialization.AvroSerializable]
            public partial class Inner
            {
                public int X { get; set; }
            }

            // From the underlying long, not the built-in DateTimeOffset.
            public readonly struct MicrosConverter : AvroSharp.Serialization.IAvroConverter<System.TimeSpan, long>
            {
                public long ToAvro(System.TimeSpan value) => value.Ticks / 10;

                public System.TimeSpan FromAvro(long value) => System.TimeSpan.FromTicks(value * 10);
            }
        }
        """;

    internal static readonly string[] s_net10 =
        ["NET", "NETCOREAPP", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET7_0_OR_GREATER", "NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NET10_0_OR_GREATER"];

    private static Dictionary<string, CodeGenConverter> Mapping() => new(StringComparer.Ordinal)
    {
        ["iso-country"] = new("Acme.CountryConverter", "Acme.Country"),
        ["decimal"] = new("Acme.MoneyConverter", "Acme.Money") { ValueTypeIsStruct = true },
        ["timestamp-micros"] = new("Acme.MicrosConverter", "System.TimeSpan") { ValueTypeIsStruct = true, AvroType = "long" },
    };

    [Test]
    public async Task ThePropertiesHaveTheConvertersTypes()
    {
        var code = CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { LogicalTypeConverters = Mapping() }).Single().Text;

        await Assert.That(code).Contains("public global::Acme.Country Origin { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Country? Via { get; set; }");
        await Assert.That(code).Contains("public global::System.Collections.Generic.List<global::Acme.Country> Route { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Money Price { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Money? Discount { get; set; }");
        await Assert.That(code).Contains("public global::System.TimeSpan Shipped { get; set; }");
        await Assert.That(code).Contains("public string Plain { get; set; }");
    }

    [Test]
    public async Task EveryPath_RoundTrips_ThroughTheConverters()
    {
        var schema = AvroSchema.Parse(Schema);
        var use = Load(s_net10).GetType("Use")!;
        var writer = GenericDatumWriter.Create(schema);

        foreach (var value in AvroRandomData.Generate(schema, seed: 268).Take(50))
        {
            var bytes = writer.WriteToArray(value);
            await Assert.That((byte[])use.GetMethod("RoundTrip")!.Invoke(null, [bytes])!).IsEquivalentTo(bytes, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }

        // The default "US" is decoded through the converter.
        await Assert.That((string)use.GetMethod("Home")!.Invoke(null, null)!).IsEqualTo("US");
    }

    [Test]
    public async Task TheCode_CompilesForNetStandard()
    {
        var sources = CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { LogicalTypeConverters = Mapping(), NullableAnnotations = false, LanguageVersion = 7, TargetHasDateOnly = false });

        var diagnostics = GeneratorHarness.CreateCompilation(true, false, LanguageVersion.CSharp7_3, ["NETSTANDARD", "NETSTANDARD2_0"], [.. sources.Select(s => s.Text), Converters]).GetDiagnostics();

        await Assert.That(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
    }

    [Test]
    public async Task ARegisteredLogicalType_GetsItsConverter_Too()
    {
        // Parsed with the runtime's registration (AvroSchemaParseOptions.LogicalTypes), "iso-country" is the schema's
        // LogicalType rather than a property; the converter is chosen by its name either way.
        var options = new AvroSchemaParseOptions { LogicalTypes = [AvroLogicalType.Create("iso-country", AvroSchemaType.String)] };

        var code = CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema, options)], new CodeGenOptions { LogicalTypeConverters = Mapping() }).Single().Text;

        await Assert.That(code).Contains("public global::Acme.Country Origin { get; set; }");
        await Assert.That(code).Contains("public string Plain { get; set; }");
    }

    [Test]
    public async Task AConverterFromAnotherType_IsAnError()
    {
        var mapping = Mapping();
        mapping["decimal"] = new("Acme.MoneyConverter", "Acme.Money") { ValueTypeIsStruct = true, AvroType = "double" };

        var ex = Assert.Throws<InvalidOperationException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { LogicalTypeConverters = mapping }));

        await Assert.That(ex!.Message).Contains("converts from double").And.Contains("decimal or byte[]");
    }

    [Test]
    public async Task AConverterOnARecordsLogicalType_IsAnError()
    {
        const string OnRecord = """{"type":"record","name":"R","fields":[{"name":"x","type":{"type":"record","name":"Inner","logicalType":"iso-country","fields":[]}}]}""";

        var ex = Assert.Throws<InvalidOperationException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(OnRecord)], new CodeGenOptions { LogicalTypeConverters = Mapping() }));

        await Assert.That(ex!.Message).Contains("converters are for primitive, bytes and fixed values");
    }

    [Test]
    public async Task ALogicalTypeOfTheSpecificationThatIsNotValid_GetsNoConverter()
    {
        // date on a string is not valid, so it is ignored: the string stays a string.
        const string Invalid = """{"type":"record","name":"R","fields":[{"name":"x","type":{"type":"string","logicalType":"date"}}]}""";
        var mapping = new Dictionary<string, CodeGenConverter>(StringComparer.Ordinal) { ["date"] = new("Acme.DayConverter", "Acme.Day") };

        var code = CSharpCodeGenerator.Generate([AvroSchema.Parse(Invalid)], new CodeGenOptions { LogicalTypeConverters = mapping }).Single().Text;

        await Assert.That(code).Contains("public string X { get; set; }");
    }

    [Test]
    public async Task Converters_AreNotForTheApacheMode()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { LogicalTypeConverters = Mapping(), ApacheCompatible = true }));

        await Assert.That(ex!.Message).Contains("Apache.Avro");
    }

    [Test]
    public async Task Converters_AreTheProjects()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions(), _ => new CodeGenOptions { LogicalTypeConverters = Mapping() }));

        await Assert.That(ex!.Message).Contains("LogicalTypeConverters");
    }

    [Test]
    public async Task TheMSBuildProperty_FindsTheConverters_InTheCompilation()
    {
        var (sources, diagnostics, compile) = GeneratorHarness.RunWithProperties(
            [("shipment.avsc", Schema)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["_AvroSharpLogicalTypeConverters"] = "iso-country=Acme.CountryConverter, decimal = global::Acme.MoneyConverter,timestamp-micros=Acme.MicrosConverter" },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            s_net10,
            [Converters]);

        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
        var code = sources.Single().SourceText.ToString();
        await Assert.That(code).Contains("public global::Acme.Money? Discount { get; set; }");
        await Assert.That(code).Contains("FromAvro<global::Acme.MicrosConverter, global::System.TimeSpan, long>(reader.ReadLong())");
    }

    [Test]
    [Arguments("iso-country=Acme.Missing", "is not a type of the project")]
    [Arguments("iso-country=Acme.Country", "is not a struct")]
    [Arguments("iso-country=Acme.Money", "must implement IAvroConverter<TValue, TAvro> once")]
    public async Task AConverterThatDoesntFit_IsReported(string value, string message)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("shipment.avsc", Schema)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpLogicalTypeConverters"] = value },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            s_net10,
            [Converters]);

        await Assert.That(diagnostics.Where(d => string.Equals(d.Id, "AVROGEN003", StringComparison.Ordinal)).Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))).Contains(m => m.Contains(message, StringComparison.Ordinal));
    }

    [Test]
    [Arguments("iso-country")]
    [Arguments("iso-country=Acme.Country<int>")]
    public async Task AnInvalidMSBuildEntry_IsAWarning(string value)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("shipment.avsc", Schema)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpLogicalTypeConverters"] = value });

        await Assert.That(diagnostics.Where(d => string.Equals(d.Id, "AVROGEN006", StringComparison.Ordinal)).Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))).Contains(m => m.Contains("not logical-type=Converter.Name", StringComparison.Ordinal));
    }

    private static System.Reflection.Assembly Load(string[] symbols)
    {
        var sources = CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { LogicalTypeConverters = Mapping() });
        const string Use = """
            public static class Use
            {
                public static byte[] RoundTrip(byte[] bytes) => conv.Shipment.FromAvroBytes(bytes).ToAvroBytes();

                public static string Home() => new conv.Shipment().Home.Code;
            }
            """;
        var compilation = GeneratorHarness.CreateCompilation(true, false, LanguageVersion.Latest, symbols, [.. sources.Select(s => s.Text), Converters, Use]);
        using var image = new System.IO.MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success || emitted.Diagnostics.Any(d => d.Severity >= DiagnosticSeverity.Warning))
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning)));
        }

        return System.Reflection.Assembly.Load(image.ToArray());
    }
}
