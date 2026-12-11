using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary>
/// Converters for one value (#268, #119): <c>"avrosharp.converter"</c> on a schema, <c>[AvroConverter]</c> on a member,
/// and <c>[assembly: AvroLogicalTypeConverter]</c>.
/// </summary>
public class FieldConverterTests
{
    private const string Schema = """
        {"type":"record","name":"Order","namespace":"conv","fields":[
          {"name":"code","type":{"type":"string","avrosharp.converter":"Acme.CountryConverter"}},
          {"name":"codes","type":{"type":"array","items":{"type":"string","avrosharp.converter":"global::Acme.CountryConverter"}}},
          {"name":"maybe","type":["null",{"type":"string","avrosharp.converter":"Acme.CountryConverter"}],"default":null},
          {"name":"origin","type":{"type":"string","logicalType":"iso-country","avrosharp.converter":"Acme.TextConverter"}},
          {"name":"home","type":{"type":"string","logicalType":"iso-country"}},
          {"name":"total","type":{"type":"bytes","logicalType":"decimal","precision":9,"scale":2,"avrosharp.converter":"Acme.MoneyConverter"}}
        ]}
        """;

    private static CodeGenOptions Options(bool apache = false) => new()
    {
        ApacheCompatible = apache,
        LogicalTypeConverters = new Dictionary<string, CodeGenConverter>(StringComparer.Ordinal) { ["iso-country"] = new("Acme.CountryConverter", "Acme.Country") },
        Converters =
        [
            new("Acme.CountryConverter", "Acme.Country"),
            new("Acme.TextConverter", "Acme.Text"),
            new("Acme.MoneyConverter", "Acme.Money") { ValueTypeIsStruct = true },
        ],
    };

    [Test]
    public async Task TheAnnotatedValues_HaveTheConvertersTypes()
    {
        var code = CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], Options()).Single().Text;

        await Assert.That(code).Contains("public global::Acme.Country Code { get; set; }");
        await Assert.That(code).Contains("public global::System.Collections.Generic.List<global::Acme.Country> Codes { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Country? Maybe { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Money Total { get; set; }");

        // The annotation comes before the converter of the logical type.
        await Assert.That(code).Contains("public global::Acme.Text Origin { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Country Home { get; set; }");
    }

    [Test]
    public async Task TheAnnotatedValues_RoundTrip()
    {
        var schema = AvroSchema.Parse(Schema);
        var sources = CSharpCodeGenerator.Generate([schema], Options());
        const string Use = """
            public static class Use
            {
                public static byte[] RoundTrip(byte[] bytes) => conv.Order.FromAvroBytes(bytes).ToAvroBytes();
            }
            """;
        var assembly = Emit(GeneratorHarness.CreateCompilation(true, false, LanguageVersion.Latest, ConverterTests.s_net10, [.. sources.Select(s => s.Text), ConverterTests.Converters, Use]));
        var writer = GenericDatumWriter.Create(schema);

        foreach (var value in AvroRandomData.Generate(schema, seed: 2682).Take(30))
        {
            var bytes = writer.WriteToArray(value);
            await Assert.That((byte[])assembly.GetType("Use")!.GetMethod("RoundTrip")!.Invoke(null, [bytes])!).IsEquivalentTo(bytes, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task AConverterTheOptionsDontDefine_IsAnError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions()));

        await Assert.That(ex!.Message).Contains("names the converter Acme.CountryConverter").And.Contains("CodeGenOptions.Converters");
    }

    [Test]
    public async Task AnAnnotationThatIsNotAName_IsAnError()
    {
        const string NotAName = """{"type":"record","name":"R","fields":[{"name":"x","type":{"type":"string","avrosharp.converter":1}}]}""";

        var ex = Assert.Throws<AvroException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(NotAName)], Options()));

        await Assert.That(ex!.Message).Contains("\"avrosharp.converter\" must be a converter's full C# name");
    }

    [Test]
    public async Task AnAnnotationOnAnEnum_IsAnError()
    {
        const string OnEnum = """{"type":"record","name":"R","fields":[{"name":"x","type":{"type":"enum","name":"E","symbols":["A"],"avrosharp.converter":"Acme.TextConverter"}}]}""";

        var ex = Assert.Throws<InvalidOperationException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(OnEnum)], Options()));

        await Assert.That(ex!.Message).Contains("The converter Acme.TextConverter is on an enum");
    }

    [Test]
    public async Task Converters_AreNotForTheApacheMode()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], Options(apache: true)));

        await Assert.That(ex!.Message).Contains("Apache.Avro");
    }

    [Test]
    public async Task TheSourceGenerator_FindsTheAnnotatedConverters_InTheCompilation()
    {
        var (sources, diagnostics, compile) = GeneratorHarness.RunWithProperties(
            [("order.avsc", Schema)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpLogicalTypeConverters"] = "iso-country=Acme.CountryConverter" },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters]);

        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
        var code = sources.Single(s => s.HintName.Contains("Order", StringComparison.Ordinal)).SourceText.ToString();
        await Assert.That(code).Contains("public global::Acme.Money Total { get; set; }");
        await Assert.That(code).Contains("public global::Acme.Text Origin { get; set; }");
    }

    [Test]
    public async Task TheSourceGenerator_ReportsAnAnnotatedConverterThatIsMissing()
    {
        const string Missing = """{"type":"record","name":"R","namespace":"conv","fields":[{"name":"x","type":{"type":"string","avrosharp.converter":"Acme.Nowhere"}}]}""";

        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("r.avsc", Missing)],
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters]);

        await Assert.That(Messages(diagnostics, "AVROGEN003")).Contains(m => m.Contains("\"avrosharp.converter\": the converter Acme.Nowhere is not a type", StringComparison.Ordinal));
    }

    [Test]
    public async Task TheAssemblyAttribute_ConvertsALogicalType_OfSchemaFiles_UnlessMSBuildNamesAnother()
    {
        const string ByAttribute = """{"type":"record","name":"R","namespace":"conv","fields":[{"name":"x","type":{"type":"string","logicalType":"iso-country"}}]}""";
        const string Attribute = """[assembly: AvroSharp.Serialization.AvroLogicalTypeConverter("iso-country", typeof(Acme.CountryConverter))]""";

        var (sources, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("r.avsc", ByAttribute)],
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters, Attribute]);
        var (overridden, _, _) = GeneratorHarness.RunWithProperties(
            [("r.avsc", ByAttribute)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpLogicalTypeConverters"] = "iso-country=Acme.TextConverter" },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters, Attribute]);

        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
        await Assert.That(sources.Single().SourceText.ToString()).Contains("public global::Acme.Country X { get; set; }");
        await Assert.That(overridden.Single().SourceText.ToString()).Contains("public global::Acme.Text X { get; set; }");
    }

    [Test]
    public async Task AnAssemblyAttributeThatDoesntFit_IsReported()
    {
        const string Attribute = """[assembly: AvroSharp.Serialization.AvroLogicalTypeConverter("iso-country", typeof(Acme.Country))]""";

        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [],
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters, Attribute]);

        await Assert.That(Messages(diagnostics, "AVROGEN003")).Contains(m => m.Contains("[assembly: AvroLogicalTypeConverter]: the converter Acme.Country for the logical type 'iso-country' is not a struct", StringComparison.Ordinal));
    }

    [Test]
    public async Task AvroConverter_OnMembers_ConvertsTheirValues()
    {
        const string Type = """
            using System.Collections.Generic;
            using AvroSharp.Serialization;

            namespace Shop
            {
                [AvroSerializable]
                public partial class Order
                {
                    [AvroConverter(typeof(Acme.MoneyConverter))]
                    [AvroDecimal(9, 2)]
                    public Acme.Money Price { get; set; }

                    [AvroConverter(typeof(Acme.MoneyConverter))]
                    [AvroDecimal(9, 2)]
                    public Acme.Money? Discount { get; set; }

                    [AvroConverter(typeof(Acme.CountryConverter))]
                    public List<Acme.Country> Route { get; set; } = new();

                    [AvroConverter(typeof(Acme.MicrosConverter))]
                    public System.TimeSpan Elapsed { get; set; }
                }

                public static class Probe
                {
                    public static string Run()
                    {
                        var order = new Order { Price = new Acme.Money(12.5m), Route = { new Acme.Country("US"), new Acme.Country("CA") }, Elapsed = System.TimeSpan.FromSeconds(3) };
                        var copy = Order.FromAvroBytes(order.ToAvroBytes());
                        return $"{copy.Price.Amount} {copy.Discount is null} {string.Join(",", copy.Route.ConvertAll(c => c.Code))} {copy.Elapsed.TotalSeconds}|{Order.Schema}";
                    }
                }
            }
            """;

        var result = (string)GeneratorHarness.LoadTypes(Type, ConverterTests.Converters).GetType("Shop.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        var (values, schema) = (result[..result.IndexOf('|', StringComparison.Ordinal)], AvroSchema.Parse(result[(result.IndexOf('|', StringComparison.Ordinal) + 1)..]));

        await Assert.That(values).IsEqualTo(string.Create(CultureInfo.CurrentCulture, $"{12.50m} True US,CA 3"));
        var record = (RecordSchema)schema;
        await Assert.That(record.GetField("Price")!.Schema.Properties["avrosharp.converter"].GetString()).IsEqualTo("Acme.MoneyConverter");
        await Assert.That(record.GetField("Price")!.Schema.LogicalType!.Name).IsEqualTo("decimal");
        await Assert.That(((ArraySchema)record.GetField("Route")!.Schema).Items.Type).IsEqualTo(AvroSchemaType.String);
        await Assert.That(record.GetField("Elapsed")!.Schema.Type).IsEqualTo(AvroSchemaType.Long);
    }

    [Test]
    public async Task TheAssemblyAttribute_ConvertsMembersOfItsType()
    {
        const string Type = """
            using AvroSharp.Serialization;

            [assembly: AvroLogicalTypeConverter("iso-country", typeof(Acme.CountryConverter))]

            namespace Shop
            {
                [AvroSerializable]
                public partial class Parcel
                {
                    public Acme.Country Origin { get; set; } = new("US");

                    public Acme.Country? ReturnTo { get; set; }

                    // The member's own converter comes first.
                    [AvroConverter(typeof(Acme.TextConverter))]
                    public Acme.Text Note { get; set; } = new("");
                }

                public static class Probe
                {
                    public static string Run()
                    {
                        var copy = Parcel.FromAvroBytes(new Parcel { ReturnTo = new Acme.Country("MX"), Note = new Acme.Text("fragile") }.ToAvroBytes());
                        return $"{copy.Origin.Code} {copy.ReturnTo!.Code} {copy.Note.Value}|{Parcel.Schema}";
                    }
                }
            }
            """;

        var (_, diagnostics, compile) = GeneratorHarness.RunTypes(Type, ConverterTests.Converters);
        var result = (string)GeneratorHarness.LoadTypes(Type, ConverterTests.Converters).GetType("Shop.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        var record = (RecordSchema)AvroSchema.Parse(result[(result.IndexOf('|', StringComparison.Ordinal) + 1)..]);

        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
        await Assert.That(result[..result.IndexOf('|', StringComparison.Ordinal)]).IsEqualTo("US MX fragile");
        var origin = record.GetField("Origin")!.Schema;
        await Assert.That(origin.Properties["logicalType"].GetString()).IsEqualTo("iso-country");
        await Assert.That(origin.Properties["avrosharp.converter"].GetString()).IsEqualTo("Acme.CountryConverter");
        await Assert.That(record.GetField("Note")!.Schema.Properties["avrosharp.converter"].GetString()).IsEqualTo("Acme.TextConverter");
        await Assert.That(record.GetField("Note")!.Schema.Properties.ContainsKey("logicalType")).IsFalse();
    }

    [Test]
    [Arguments("[AvroConverter(typeof(Acme.CountryConverter))] public Acme.Text Value { get; set; } = new(\"\");", "converts Acme.Country, but Value is a Acme.Text")]
    [Arguments("[AvroConverter(typeof(Acme.Country))] public Acme.Country Value { get; set; } = new(\"\");", "The converter Acme.Country of Value is not a struct")]
    [Arguments("[AvroConverter(typeof(Acme.RecordConverter))] public Acme.Text Value { get; set; } = new(\"\");", "converts from Acme.Inner, which is not an Avro primitive")]
    public async Task AConverterThatDoesntFitTheMember_IsAVROGEN119(string member, string message)
    {
        var type = $$"""
            using AvroSharp.Serialization;

            namespace Shop
            {
                [AvroSerializable]
                public partial class Bad
                {
                    {{member}}
                }
            }
            """;

        var (_, diagnostics, _) = GeneratorHarness.RunTypes(type, ConverterTests.Converters);

        await Assert.That(Messages(diagnostics, "AVROGEN119")).Contains(m => m.Contains(message, StringComparison.Ordinal));
    }

    private static List<string> Messages(IEnumerable<Diagnostic> diagnostics, string id) =>
        diagnostics.Where(d => string.Equals(d.Id, id, StringComparison.Ordinal)).Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();

    private static System.Reflection.Assembly Emit(CSharpCompilation compilation)
    {
        using var image = new System.IO.MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success || emitted.Diagnostics.Any(d => d.Severity >= DiagnosticSeverity.Warning))
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning)));
        }

        return System.Reflection.Assembly.Load(image.ToArray());
    }
}
