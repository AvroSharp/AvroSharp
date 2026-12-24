using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TUnit.Assertions.Enums;

namespace AvroSharp.Tool.Tests;

/// <summary><c>avrosharp idl</c>, <c>avrosharp idl2schemata</c>, and <c>avrosharp gen</c> with IDL files (#174).</summary>
public class IdlCommandTests
{
    private const string Shop = """
        @namespace("shop")
        protocol Shop {
          import schema "money.avsc";

          enum Status { NEW, PAID }

          record Order {
            long id;
            Status status;
            common.Money total;
          }
        }
        """;

    private const string Money = """{"type":"record","name":"Money","namespace":"common","fields":[{"name":"cents","type":"long"}]}""";

    [Test]
    public async Task Idl_PrintsTheProtocol_OrWritesItToAFile()
    {
        using var tool = new ToolRunner();
        var input = tool.Write("shop.avdl", Shop);
        tool.Write("money.avsc", Money);

        var printed = ToolRunner.Run("idl", input);
        await Assert.That(printed.ExitCode).IsEqualTo(0);
        await Assert.That(printed.Error).IsEmpty();
        using (var json = JsonDocument.Parse(printed.Output))
        {
            await Assert.That(json.RootElement.GetProperty("protocol").GetString()).IsEqualTo("Shop");
            await Assert.That(json.RootElement.GetProperty("types").GetArrayLength()).IsEqualTo(3);
        }

        var written = ToolRunner.Run("idl", input, tool.PathOf("shop.avpr"));
        await Assert.That(written.ExitCode).IsEqualTo(0);
        await Assert.That(File.ReadAllText(tool.PathOf("shop.avpr")).ReplaceLineEndings()).IsEqualTo(printed.Output.ReplaceLineEndings());
    }

    [Test]
    public async Task Idl_SchemaSyntax_PrintsTheMainSchema_AndReadsStandardInput()
    {
        var result = ToolRunner.RunWithInput("namespace n;\nschema Pair;\nrecord Pair { int a; int b; }\n", "idl", "-");

        await Assert.That(result.ExitCode).IsEqualTo(0);
        using var json = JsonDocument.Parse(result.Output);
        await Assert.That(json.RootElement.GetProperty("name").GetString()).IsEqualTo("Pair");
        await Assert.That(json.RootElement.GetProperty("namespace").GetString()).IsEqualTo("n");
    }

    [Test]
    public async Task Idl_FindsImportsInImportDirectories()
    {
        using var tool = new ToolRunner();
        var input = tool.Write("idl/shop.avdl", Shop);
        tool.Write("shared/money.avsc", Money);

        var missing = ToolRunner.Run("idl", input);
        await Assert.That(missing.ExitCode).IsEqualTo(1);
        await Assert.That(missing.Error).Contains($"{input}(3,17): error AVROGEN001: Error importing money.avsc: file not found");

        var found = ToolRunner.Run("idl", input, "--import-dir", tool.PathOf("shared"));
        await Assert.That(found.ExitCode).IsEqualTo(0);
    }

    [Test]
    public async Task Idl_PrintsWarnings()
    {
        using var tool = new ToolRunner();
        var input = tool.Write("warn.avdl", "protocol Warn {\n  record R { /** Lost. */ /** Kept. */ int a; }\n}");

        var result = ToolRunner.Run("idl", input);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Error).StartsWith($"{input}: warning AVROGEN007: Line 2, char 14: Ignoring out-of-place documentation comment.");
    }

    [Test]
    public async Task Idl2Schemata_WritesAFilePerNamedType()
    {
        using var tool = new ToolRunner();
        var input = tool.Write("shop.avdl", Shop);
        tool.Write("money.avsc", Money);

        var result = ToolRunner.Run("idl2schemata", input, tool.PathOf("out"));

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Output).Contains("Wrote 3 schema file(s)");
        await Assert.That(Directory.GetFiles(tool.PathOf("out")).Select(path => Path.GetFileName(path)!).ToArray())
            .IsEquivalentTo(["Money.avsc", "Order.avsc", "Status.avsc"], CollectionOrdering.Any);

        // Each file stands alone: Order's defines the types it uses.
        var order = AvroSharp.Schemas.AvroSchema.Parse(File.ReadAllText(tool.PathOf("out/Order.avsc")));
        await Assert.That(order.ToString()).Contains("\"name\":\"Money\",\"namespace\":\"common\"");
    }

    [Test]
    public async Task SchemaToIdl_WritesASchema_AProtocol_OrSeveralSchemas()
    {
        using var tool = new ToolRunner();
        var money = tool.Write("money.avsc", Money);
        var line = tool.Write("line.avsc", """{"type":"record","name":"Line","namespace":"shop","fields":[{"name":"price","type":"common.Money"}]}""");
        var protocol = tool.Write("p.avpr", """{"protocol":"P","namespace":"n","messages":{"ping":{"request":[],"response":"null","one-way":true}}}""");
        const string LineAndMoney = "record Line {\n  common.Money price;\n}\n\n@namespace(\"common\")\nrecord Money {\n  long cents;\n}\n";

        var one = ToolRunner.Run("schema", "toidl", line, "-r", money, "-o", tool.PathOf("line.avdl"));
        await Assert.That(one.Error).IsEmpty();
        await Assert.That(one.ExitCode).IsEqualTo(0);
        await Assert.That(File.ReadAllText(tool.PathOf("line.avdl"))).IsEqualTo("namespace shop;\n\nschema Line;\n\n" + LineAndMoney);

        var several = ToolRunner.Run("schema", "toidl", line, money);
        await Assert.That(several.Error).IsEmpty();
        await Assert.That(several.Output.ReplaceLineEndings("\n")).IsEqualTo("namespace shop;\n\n" + LineAndMoney);

        var service = ToolRunner.Run("schema", "toidl", protocol);
        await Assert.That(service.Output.ReplaceLineEndings("\n")).IsEqualTo("@namespace(\"n\")\nprotocol P {\n  void ping() oneway;\n}\n");

        var piped = ToolRunner.RunWithInput(Money, "schema", "toidl", "-");
        await Assert.That(piped.Output).StartsWith("namespace common;");
    }

    [Test]
    public async Task SchemaToIdl_ReportsWhatItCannotWrite()
    {
        using var tool = new ToolRunner();
        var money = tool.Write("money.avsc", Money);
        var doc = tool.Write("doc.avsc", """{"type":"record","name":"R","doc":"a */ b","fields":[]}""");
        var array = tool.Write("array.avsc", """{"type":"array","items":"int"}""");
        var protocol = tool.Write("p.avpr", """{"protocol":"P"}""");

        var unsupported = ToolRunner.Run("schema", "toidl", doc, "-o", tool.PathOf("doc.avdl"));
        await Assert.That(unsupported.ExitCode).IsEqualTo(1);
        await Assert.That(unsupported.Error).Contains($"{doc}(1,1): error AVROGEN001: Avro IDL can't express the doc of 'R'");
        await Assert.That(File.Exists(tool.PathOf("doc.avdl"))).IsFalse();

        await Assert.That(ToolRunner.Run("schema", "toidl", money, array).Error).Contains("array.avsc' is not a record, error, enum or fixed type");
        await Assert.That(ToolRunner.Run("schema", "toidl", protocol, "-r", money).Error).Contains("--reference is for schemas");
        await Assert.That(ToolRunner.Run("schema", "toidl", money, protocol).ExitCode).IsEqualTo(1);
    }

    [Test]
    public async Task Gen_ReadsIdlFiles_AndTheirImports()
    {
        using var tool = new ToolRunner();
        tool.Write("schemas/shop.avdl", Shop);
        tool.Write("schemas/money.avsc", Money);
        tool.Write("schemas/line.avsc", """{"type":"record","name":"Line","namespace":"shop","fields":[{"name":"order","type":"shop.Order"}]}""");
        var output = tool.PathOf("out");

        var result = ToolRunner.Run("gen", tool.PathOf("schemas"), "-o", output, "--flat");

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Error).IsEmpty();
        await Assert.That(Directory.GetFiles(output).Select(path => Path.GetFileName(path)!).ToArray())
            .IsEquivalentTo(["common.Money.g.cs", "shop.Line.g.cs", "shop.Order.g.cs", "shop.Status.g.cs"], CollectionOrdering.Any);
    }
}
