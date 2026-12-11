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
/// Type overrides (#18): a record of the schema files read and written with an existing C# type, through every path
/// that reads or writes a record.
/// </summary>
public class TypeOverrideTests
{
    private const string Address = """
        {"type":"record","name":"Address","namespace":"com.acme","fields":[
          {"name":"street","type":"string"},
          {"name":"country","type":{"type":"enum","name":"Country","symbols":["US","CA"]}}
        ]}
        """;

    // Every way generated code reads and writes a record, and a record default, which the constructor decodes.
    private const string Order = """
        {"type":"record","name":"Order","namespace":"com.acme","fields":[
          {"name":"id","type":"long"},
          {"name":"shipTo","type":"Address"},
          {"name":"billTo","type":["null","Address"],"default":null},
          {"name":"stops","type":{"type":"array","items":"Address"}},
          {"name":"byName","type":{"type":"map","values":"Address"}},
          {"name":"either","type":["Address",{"type":"record","name":"Note","fields":[{"name":"text","type":"string"}]}]},
          {"name":"origin","type":"Address","default":{"street":"Main St","country":"CA"}}
        ]}
        """;

    private static readonly Dictionary<string, string> s_overrides = new(StringComparer.Ordinal) { ["com.acme.Address"] = "Shared.Address" };

    private static readonly string[] s_net10 =
        ["NET", "NETCOREAPP", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET7_0_OR_GREATER", "NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NET10_0_OR_GREATER"];

    // The order's schema files: Address is defined in its own file, which the order refers to.
    private static IReadOnlyList<AvroSchema> OrderSchemas()
    {
        var parser = new AvroSchemaParser();
        parser.Parse(Address);
        return [parser.Parse(Order)];
    }

    // The existing type: Address generated on its own, in the C# namespace Shared, as another project would have it.
    private static IEnumerable<string> SharedAddress(string address = Address) =>
        CSharpCodeGenerator.Generate([AvroSchema.Parse(address)], new CodeGenOptions { NamespaceMap = new Dictionary<string, string>(StringComparer.Ordinal) { ["com.acme"] = "Shared" } })
            .Select(source => source.Text);

    [Test]
    public async Task TheOverriddenRecord_AndTypesOnlyItUses_AreNotGenerated()
    {
        var sources = CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions { TypeOverrides = s_overrides });

        await Assert.That(sources.Select(s => s.HintName).OrderBy(n => n, StringComparer.Ordinal).ToList()).IsEquivalentTo(
            ["AvroSharp.Generated.TypeOverrides.com.acme.Address.g.cs", "com.acme.Note.g.cs", "com.acme.Order.g.cs"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var order = sources.Single(s => string.Equals(s.HintName, "com.acme.Order.g.cs", StringComparison.Ordinal)).Text;
        await Assert.That(order).Contains("public global::Shared.Address ShipTo { get; set; }");
        await Assert.That(order).Contains("global::AvroSharp.Generated.TypeOverrides.com.acme.Address.WriteCore(");
    }

    [Test]
    public async Task EveryRecordPath_RoundTrips_WithTheExistingType()
    {
        var schema = OrderSchemas()[0];
        var use = Load(OrderSchemas(), SharedAddress()).GetType("Use")!;
        var writer = GenericDatumWriter.Create(schema);

        foreach (var value in AvroRandomData.Generate(schema, seed: 18).Take(50))
        {
            var bytes = writer.WriteToArray(value);
            await Assert.That((byte[])use.GetMethod("RoundTrip")!.Invoke(null, [bytes])!).IsEquivalentTo(bytes, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }

        // The record default is decoded into the existing type.
        await Assert.That((string)use.GetMethod("Origin")!.Invoke(null, null)!).IsEqualTo("Main St/CA/Shared.Address");
    }

    [Test]
    public async Task AnOlderWriterSchema_IsResolved_AroundTheExistingType()
    {
        var use = Load(OrderSchemas(), SharedAddress()).GetType("Use")!;

        // Version 1 had no billTo, origin or either; the reader fills them from their defaults.
        var parser = new AvroSchemaParser();
        parser.Parse(Address);
        var older = parser.Parse("""
            {"type":"record","name":"Order","namespace":"com.acme","fields":[
              {"name":"id","type":"int"},
              {"name":"shipTo","type":"Address"},
              {"name":"stops","type":{"type":"array","items":"Address"}},
              {"name":"byName","type":{"type":"map","values":"Address"}},
              {"name":"either","type":["Address",{"type":"record","name":"Note","fields":[{"name":"text","type":"string"}]}]}
            ]}
            """);
        var value = new AvroRandomData(7).Next(older);
        var bytes = GenericDatumWriter.Create(older).WriteToArray(value);

        var street = (string)use.GetMethod("ShipToStreet")!.Invoke(null, [bytes, older])!;

        await Assert.That(street).IsEqualTo(value.AsRecord()["shipTo"].AsRecord()["street"].AsString());
    }

    [Test]
    public async Task AnExistingTypeWithAnotherSchema_IsRejected_WhenFirstUsed()
    {
        var other = Address.Replace("""{"name":"street","type":"string"},""", """{"name":"street","type":"string"},{"name":"zip","type":"string"},""", StringComparison.Ordinal);
        var use = Load(OrderSchemas(), SharedAddress(other)).GetType("Use")!;

        var ex = Assert.Throws<System.Reflection.TargetInvocationException>(() => use.GetMethod("Origin")!.Invoke(null, null));

        await Assert.That(ex!.InnerException).IsTypeOf<TypeInitializationException>();
        await Assert.That(ex.InnerException!.InnerException).IsTypeOf<AvroSchemaException>();
        await Assert.That(ex.InnerException.InnerException!.Message).Contains("Shared.Address").And.Contains("\"zip\"");
    }

    [Test]
    public async Task AnAvroSerializableType_CanBeTheOverride()
    {
        var sources = CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions { TypeOverrides = s_overrides });
        const string Declared = """
            namespace com.acme
            {
                // Not generated from the schema files: only Address uses it. An enum's Avro namespace is its C# namespace.
                public enum Country { US, CA }
            }

            namespace Shared
            {
                [AvroSharp.Serialization.AvroSerializable(Name = "Address", Namespace = "com.acme", FieldNames = AvroSharp.Serialization.AvroNaming.CamelCase)]
                public partial class Address
                {
                    public string Street { get; set; } = "";

                    public com.acme.Country Country { get; set; }
                }
            }

            public static class Probe
            {
                public static string Run()
                {
                    var order = new com.acme.Order { ShipTo = new Shared.Address { Street = "Elm", Country = com.acme.Country.CA }, Either = new com.acme.Note { Text = "n" } };
                    var copy = com.acme.Order.FromAvroBytes(order.ToAvroBytes());
                    return copy.ShipTo.Street + "/" + copy.ShipTo.Country + "/" + copy.Origin.Street;
                }
            }
            """;

        var assembly = GeneratorHarness.LoadTypes([.. sources.Select(s => s.Text), Declared]);

        await Assert.That((string)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!).IsEqualTo("Elm/CA/Main St");
    }

    [Test]
    public async Task TheCode_CompilesForNetStandard()
    {
        var project = new CodeGenOptions { TypeOverrides = s_overrides, NullableAnnotations = false, LanguageVersion = 7 };
        var shared = CSharpCodeGenerator.Generate(
            [AvroSchema.Parse(Address)],
            new CodeGenOptions { NamespaceMap = new Dictionary<string, string>(StringComparer.Ordinal) { ["com.acme"] = "Shared" }, NullableAnnotations = false, LanguageVersion = 7 });
        var sources = CSharpCodeGenerator.Generate(OrderSchemas(), project);

        var diagnostics = GeneratorHarness.CreateCompilation(true, false, LanguageVersion.CSharp7_3, ["NETSTANDARD", "NETSTANDARD2_0"], [.. shared.Select(s => s.Text), .. sources.Select(s => s.Text)]).GetDiagnostics();

        await Assert.That(diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
    }

    [Test]
    [Arguments("com.acme.Missing", "Shared.Address", "names no type of the schemas")]
    [Arguments("com.acme.Country", "Shared.Country", "only records can be overridden")]
    public async Task AnOverrideOfNoRecord_IsAnError(string avro, string csharp, string message)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions { TypeOverrides = new Dictionary<string, string>(StringComparer.Ordinal) { [avro] = csharp } }));

        await Assert.That(ex!.Message).Contains(message);
    }

    [Test]
    [Arguments("com.acme.Address", "Shared.Address<int>", "not a C# type's full name")]
    [Arguments("com.acme.Address", "", "not a C# type's full name")]
    [Arguments("com..Address", "Shared.Address", "does not name an Avro type")]
    public async Task AnInvalidOverride_IsAnArgumentError(string avro, string csharp, string message)
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions { TypeOverrides = new Dictionary<string, string>(StringComparer.Ordinal) { [avro] = csharp } }));

        await Assert.That(ex!.Message).Contains(message);
    }

    [Test]
    public async Task Overrides_AreNotForTheApacheMode()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions { TypeOverrides = s_overrides, ApacheCompatible = true }));

        await Assert.That(ex!.Message).Contains("Apache.Avro");
    }

    [Test]
    public async Task Overrides_AreTheProjects()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate(OrderSchemas(), new CodeGenOptions(), _ => new CodeGenOptions { TypeOverrides = s_overrides }));

        await Assert.That(ex!.Message).Contains("TypeOverrides");
    }

    [Test]
    public async Task TheMSBuildProperty_SetsThem()
    {
        var (sources, diagnostics, compile) = GeneratorHarness.RunWithProperties(
            [("address.avsc", Address), ("order.avsc", Order)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["_AvroSharpTypeOverrides"] = "com.acme.Address=Shared.Address, com.acme.Note = global::Shared.Note" },
            new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal),
            s_net10,
            [.. SharedAddress(), .. CSharpCodeGenerator.Generate([AvroSchema.Parse("""{"type":"record","name":"Note","namespace":"Shared","fields":[{"name":"text","type":"string"}]}""")]).Select(s => s.Text)]);

        await Assert.That(diagnostics.Select(d => d.ToString())).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();
        await Assert.That(sources.Select(s => s.HintName).Where(n => n.StartsWith("com.acme.", StringComparison.Ordinal)).ToList()).IsEquivalentTo(["com.acme.Order.g.cs"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("com.acme.Address", "not avro.full.Name=CSharp.Type")]
    [Arguments("com.acme.Address=Shared.Address,com.acme.Address=Other.Address", "more than once")]
    [Arguments("com.acme.Address=Shared.Address<int>", "not avro.full.Name=CSharp.Type")]
    public async Task AnInvalidMSBuildEntry_IsReported(string value, string message)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("address.avsc", Address)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpTypeOverrides"] = value });

        await Assert.That(diagnostics.Where(d => string.Equals(d.Id, "AVROGEN006", StringComparison.Ordinal)).Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))).Contains(m => m.Contains(message, StringComparison.Ordinal));
    }

    private static System.Reflection.Assembly Load(IReadOnlyList<AvroSchema> schemas, IEnumerable<string> shared)
    {
        var sources = CSharpCodeGenerator.Generate(schemas, new CodeGenOptions { TypeOverrides = s_overrides });
        const string Use = """
            public static class Use
            {
                public static byte[] RoundTrip(byte[] bytes) => com.acme.Order.FromAvroBytes(bytes).ToAvroBytes();

                public static string Origin()
                {
                    var origin = new com.acme.Order().Origin;
                    return origin.Street + "/" + origin.Country + "/" + origin.GetType().FullName;
                }

                public static string ShipToStreet(byte[] bytes, AvroSharp.Schemas.AvroSchema writer) =>
                    com.acme.Order.FromAvroBytes(bytes, writer).ShipTo.Street;
            }
            """;
        var compilation = GeneratorHarness.CreateCompilation(true, false, LanguageVersion.Latest, s_net10, [.. shared, .. sources.Select(s => s.Text), Use]);
        using var image = new System.IO.MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success || emitted.Diagnostics.Any(d => d.Severity >= DiagnosticSeverity.Warning))
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning)));
        }

        return System.Reflection.Assembly.Load(image.ToArray());
    }
}
