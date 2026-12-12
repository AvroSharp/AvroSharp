using System.Linq;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using Microsoft.CodeAnalysis;
using TUnit.Assertions.Enums;

namespace AvroSharp.Generators.Tests;

/// <summary>Avro IDL (.avdl) and protocol (.avpr) files in a schema file set and in the source generator (#174).</summary>
public class IdlFileTests
{
    private const string Shop = """
        @namespace("shop")
        protocol Shop {
          /** Where an order is. */
          enum Status { NEW, PAID }

          record Order {
            long id;
            Status status;
            date day;
            string? note = null;
          }

          void ping();
        }
        """;

    private const string Protocol = """
        {"protocol":"Billing","namespace":"billing","types":[{"type":"record","name":"Invoice","fields":[{"name":"total","type":"double"}]}],"messages":{}}
        """;

    [Test]
    public async Task IdlAndProtocolFiles_DefineTypes_ThatSchemaFilesUse()
    {
        var set = SchemaFileSet.Parse(
            [
                ("a.avsc", """{"type":"record","name":"Line","fields":[{"name":"order","type":"shop.Order"},{"name":"invoice","type":"billing.Invoice"}]}"""),
                ("shop.avdl", Shop),
                ("billing.avpr", Protocol),
            ],
            readFile: null);

        await Assert.That(set.Errors).IsEmpty();
        await Assert.That(set.Warnings).IsEmpty();
        await Assert.That(set.DefinedIn["shop.Order"]).IsEqualTo("shop.avdl");
        await Assert.That(set.DefinedIn["shop.Status"]).IsEqualTo("shop.avdl");
        await Assert.That(set.DefinedIn["billing.Invoice"]).IsEqualTo("billing.avpr");
        await Assert.That(set.DefinedIn["Line"]).IsEqualTo("a.avsc");
        await Assert.That(set.SchemasByPath.Keys.ToArray()).IsEquivalentTo(["a.avsc"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task ASchemaFileThatAnIdlFileImports_DefinesItsTypes_AndIsReadFromTheSet()
    {
        var set = SchemaFileSet.Parse(
            [
                ("common/money.avsc", """{"type":"record","name":"Money","namespace":"m","fields":[{"name":"cents","type":"long"}]}"""),
                ("svc.avdl", """protocol Svc { import schema "common/money.avsc"; record Price { m.Money amount; } }"""),
            ],
            readFile: null);

        await Assert.That(set.Errors).IsEmpty();
        await Assert.That(set.DefinedIn["m.Money"]).IsEqualTo("common/money.avsc");
        await Assert.That(set.DefinedIn["Price"]).IsEqualTo("svc.avdl");
    }

    [Test]
    public async Task AnImportOutsideTheSet_IsReadWithReadFile_OrIsAnError()
    {
        (string, string)[] files = [("svc.avdl", "protocol Svc {\n  import schema \"elsewhere.avsc\";\n  record Price { Money amount; }\n}")];

        var withoutReader = SchemaFileSet.Parse(files, readFile: null);
        await Assert.That(withoutReader.Errors["svc.avdl"].Message).Contains("Error importing elsewhere.avsc: file not found");
        await Assert.That(withoutReader.Errors["svc.avdl"].LineNumber).IsEqualTo(2);

        var withReader = SchemaFileSet.Parse(
            files,
            path => path.EndsWith("elsewhere.avsc", System.StringComparison.Ordinal) ? """{"type":"record","name":"Money","fields":[{"name":"cents","type":"long"}]}""" : null);
        await Assert.That(withReader.Errors).IsEmpty();
        await Assert.That(withReader.DefinedIn["Money"]).IsEqualTo("svc.avdl");
    }

    [Test]
    public async Task ATypeThatAnIdlFileDefinesDifferently_IsAnError_ThatNamesTheOtherFile()
    {
        var set = SchemaFileSet.Parse(
            [
                ("a.avsc", """{"type":"enum","name":"Status","namespace":"shop","symbols":["OTHER"]}"""),
                ("shop.avdl", Shop),
            ],
            readFile: null);

        await Assert.That(set.Errors.Keys.ToArray()).IsEquivalentTo(["shop.avdl"], CollectionOrdering.Matching);
        await Assert.That(set.GetErrorMessage("shop.avdl")).Contains("It is also defined in a.avsc.");
    }

    [Test]
    public async Task AnIdlError_HasItsLineAndColumn_AndWarningsAreKept()
    {
        var set = SchemaFileSet.Parse(
            [
                ("bad.avdl", "protocol Bad {\n  record R {\n    Missing m;\n  }\n}"),
                ("warn.avdl", "protocol Warn {\n  record R { /** Lost. */ /** Kept. */ int a; }\n}"),
            ],
            readFile: null);

        var error = set.Errors["bad.avdl"];
        await Assert.That(error.Message).Contains("Undefined name: Missing");
        await Assert.That(error.LineNumber).IsEqualTo(3);
        await Assert.That(set.Warnings["warn.avdl"].Single()).StartsWith("Line 2, char 14: Ignoring out-of-place documentation comment.");
    }

    [Test]
    public async Task Generator_AnIdlFile_GeneratesItsTypes_AndNoRpcInterface()
    {
        var (sources, generatorDiagnostics, compileDiagnostics) = GeneratorHarness.Run([("shop.avdl", Shop), ("billing.avpr", Protocol)]);

        await Assert.That(generatorDiagnostics).IsEmpty();
        await Assert.That(compileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(sources.Select(s => s.HintName).ToArray())
            .IsEquivalentTo(["billing.Invoice.g.cs", "shop.Order.g.cs", "shop.Status.g.cs"], CollectionOrdering.Any);
        var order = sources.Single(s => string.Equals(s.HintName, "shop.Order.g.cs", System.StringComparison.Ordinal)).SourceText.ToString();
        await Assert.That(order).Contains("public global::System.DateOnly Day");
        await Assert.That(order).Contains("public string? Note");
    }

    [Test]
    public async Task Generator_AConverterNamedInIdl_IsFound()
    {
        const string Idl = """
            @namespace("conv")
            protocol P {
              record Order { @avrosharp.converter("Acme.CountryConverter") string code; }
            }
            """;
        var (sources, generatorDiagnostics, compileDiagnostics) = GeneratorHarness.RunWithProperties(
            [("conv.avdl", Idl)],
            new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.Ordinal),
            new System.Collections.Generic.Dictionary<string, System.Collections.Generic.IReadOnlyDictionary<string, string>>(System.StringComparer.Ordinal),
            ConverterTests.s_net10,
            [ConverterTests.Converters]);

        await Assert.That(generatorDiagnostics).IsEmpty();
        await Assert.That(compileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(sources.Single().SourceText.ToString()).Contains("public global::Acme.Country Code { get; set; }");
    }

    [Test]
    public async Task Generator_IdlErrorsAndWarnings_AreDiagnosticsAtTheirLines()
    {
        var (_, diagnostics, _) = GeneratorHarness.Run(
        [
            ("bad.avdl", "protocol Bad {\n  record R {\n    Missing m;\n  }\n}"),
            ("warn.avdl", "protocol Warn {\n  record R { /** Lost. */ /** Kept. */ int a; }\n}"),
        ]);

        var error = diagnostics.Single(d => string.Equals(d.Id, "AVROGEN001", System.StringComparison.Ordinal));
        await Assert.That(error.Location.GetLineSpan().Path).IsEqualTo("bad.avdl");
        await Assert.That(error.Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(2);
        var warning = diagnostics.Single(d => string.Equals(d.Id, "AVROGEN007", System.StringComparison.Ordinal));
        await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(warning.Location.GetLineSpan().Path).IsEqualTo("warn.avdl");
        await Assert.That(warning.Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(1);
    }
}
