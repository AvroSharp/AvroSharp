using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AvroSharp.Messages;
using AvroSharp.Schemas;

namespace AvroSharp.Tool.Tests;

/// <summary><c>avrosharp datum ...</c>: avro-tools' fragtojson and jsontofrag, with message framing (#271).</summary>
public class DatumCommandTests
{
    private const string UserSchema = """{"type":"record","name":"User","fields":[{"name":"name","type":"string"},{"name":"age","type":"int"}]}""";

    // {"name":"Ann","age":30} and {"name":"Bo","age":-1}, as Java's GenericDatumWriter writes them.
    private static readonly byte[] Ann = [0x06, (byte)'A', (byte)'n', (byte)'n', 0x3C];
    private static readonly byte[] Bo = [0x04, (byte)'B', (byte)'o', 0x01];

    [Test]
    public async Task ToJson_PrintsEachValue_OnALine()
    {
        using var tool = new ToolRunner();
        var schema = tool.Write("user.avsc", UserSchema);
        var data = tool.PathOf("users.bin");
        File.WriteAllBytes(data, [.. Ann, .. Bo]);

        var result = ToolRunner.Run("datum", "tojson", data, "--schema", schema);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Output.ReplaceLineEndings("\n")).IsEqualTo("{\"name\":\"Ann\",\"age\":30}\n{\"name\":\"Bo\",\"age\":-1}\n");
        await Assert.That(result.Error).IsEmpty();
    }

    [Test]
    public async Task ToJson_Pretty_IndentsTheValue()
    {
        var (result, _) = ToolRunner.RunWithStreams(Ann, "datum", "tojson", "-", "--schema-json", UserSchema, "--pretty");

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(result.Output.ReplaceLineEndings("\n")).IsEqualTo("{\n  \"name\": \"Ann\",\n  \"age\": 30\n}\n");
    }

    [Test]
    public async Task FromJson_WritesTheBinaryEncoding_ToStandardOutput()
    {
        var json = Encoding.UTF8.GetBytes("{\"name\":\"Ann\",\"age\":30}\n{\"name\":\"Bo\",\"age\":-1}");

        var (result, output) = ToolRunner.RunWithStreams(json, "datum", "fromjson", "-", "--schema-json", UserSchema);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        await Assert.That(Convert.ToHexString(output)).IsEqualTo(Convert.ToHexString([.. Ann, .. Bo]));
    }

    [Test]
    public async Task FromJson_ToAFile_ReadsBackWithToJson()
    {
        using var tool = new ToolRunner();
        var schema = tool.Write("user.avsc", UserSchema);
        var json = tool.Write("users.json", "{\"name\":\"Ann\",\"age\":30}");
        var data = tool.PathOf("users.bin");

        var written = ToolRunner.Run("datum", "fromjson", json, "--schema", schema, "-o", data);
        var read = ToolRunner.Run("datum", "tojson", data, "--schema", schema);

        await Assert.That(written.ExitCode).IsEqualTo(0);
        await Assert.That(File.ReadAllBytes(data)).IsEquivalentTo(Ann, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(read.Output.Trim()).IsEqualTo("{\"name\":\"Ann\",\"age\":30}");
    }

    [Test]
    public async Task SingleObjectFraming_WritesTheHeader_AndReadsItBack()
    {
        var schema = AvroSchema.Parse(UserSchema);
        var json = Encoding.UTF8.GetBytes("{\"name\":\"Ann\",\"age\":30} {\"name\":\"Bo\",\"age\":-1}");

        var (written, messages) = ToolRunner.RunWithStreams(json, "datum", "fromjson", "-", "--schema-json", UserSchema, "--framing", "single-object");
        var (read, _) = ToolRunner.RunWithStreams(messages, "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", "single-object");

        var header = new byte[AvroMessage.HeaderLength];
        AvroMessage.WriteHeader(header, schema);
        await Assert.That(written.ExitCode).IsEqualTo(0);
        await Assert.That(Convert.ToHexString(messages)).IsEqualTo(Convert.ToHexString([.. header, .. Ann, .. header, .. Bo]));
        await Assert.That(read.ExitCode).IsEqualTo(0);
        await Assert.That(read.Output.ReplaceLineEndings("\n")).IsEqualTo("{\"name\":\"Ann\",\"age\":30}\n{\"name\":\"Bo\",\"age\":-1}\n");
    }

    [Test]
    public async Task ConfluentFraming_WritesTheSchemaId_AndSkipsIt()
    {
        var json = Encoding.UTF8.GetBytes("{\"name\":\"Ann\",\"age\":30}");

        var (written, message) = ToolRunner.RunWithStreams(json, "datum", "fromjson", "-", "--schema-json", UserSchema, "--framing", "confluent", "--schema-id", "42");
        var (read, _) = ToolRunner.RunWithStreams(message, "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", "confluent");

        await Assert.That(written.ExitCode).IsEqualTo(0);
        await Assert.That(Convert.ToHexString(message)).IsEqualTo("000000002A" + Convert.ToHexString(Ann));
        await Assert.That(read.ExitCode).IsEqualTo(0);
        await Assert.That(read.Output.Trim()).IsEqualTo("{\"name\":\"Ann\",\"age\":30}");
    }

    [Test]
    [Arguments("single-object", "No single-object header")]
    [Arguments("confluent", "No Confluent header")]
    public async Task ToJson_OfDataWithoutTheHeader_IsAnError(string framing, string message)
    {
        var (result, _) = ToolRunner.RunWithStreams([0x01, .. Ann], "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", framing);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("error: Message 1 (at byte 0): " + message);
        await Assert.That(result.Output).IsEmpty();
    }

    [Test]
    public async Task ToJson_WithAnotherSchemasFingerprint_IsAnError()
    {
        var header = new byte[AvroMessage.HeaderLength];
        AvroMessage.WriteHeader(header, AvroSchema.Parse("\"string\""));
        var expected = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(expected, AvroSchema.Parse(UserSchema).Fingerprint64);

        var (result, _) = ToolRunner.RunWithStreams([.. header, .. Ann], "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", "single-object");

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains($"fingerprint {Convert.ToHexStringLower(header.AsSpan(2))}, not {Convert.ToHexStringLower(expected)}");
    }

    [Test]
    public async Task ToJson_OfTruncatedData_NamesTheValue()
    {
        var (result, _) = ToolRunner.RunWithStreams([.. Ann, .. Bo[..^1]], "datum", "tojson", "-", "--schema-json", UserSchema);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("error: Value 2 (at byte 5): Unexpected end of Avro data");
    }

    [Test]
    public async Task ToJson_OfTruncatedHeader_IsAnError()
    {
        var (result, _) = ToolRunner.RunWithStreams([0xC3, 0x01, 0x02], "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", "single-object");

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("3 byte(s) left: C30102");
    }

    [Test]
    public async Task ToJson_WithTheWrongSchema_IsAnError()
    {
        // Ann's first byte, 06, is the enum index 3, which a schema of two symbols doesn't have.
        var (result, _) = ToolRunner.RunWithStreams(Ann, "datum", "tojson", "-", "--schema-json", """{"type":"enum","name":"E","symbols":["A","B"]}""");

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("error: Value 1 (at byte 0): ");
    }

    [Test]
    public async Task ToJson_OfBytesAfterAValueOfNoBytes_IsAnError()
    {
        var (result, _) = ToolRunner.RunWithStreams([0x00], "datum", "tojson", "-", "--schema-json", "\"null\"");

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("1 byte(s) at byte 0 are not a value of the schema");
    }

    [Test]
    public async Task EmptyInput_HasNoValues()
    {
        var (toJson, _) = ToolRunner.RunWithStreams([], "datum", "tojson", "-", "--schema-json", UserSchema, "--framing", "single-object");
        var (fromJson, bytes) = ToolRunner.RunWithStreams(Encoding.UTF8.GetBytes(" \n"), "datum", "fromjson", "-", "--schema-json", UserSchema);

        await Assert.That(toJson.ExitCode).IsEqualTo(0);
        await Assert.That(toJson.Output).IsEmpty();
        await Assert.That(fromJson.ExitCode).IsEqualTo(0);
        await Assert.That(bytes).IsEmpty();
    }

    [Test]
    public async Task FromJson_NamesTheValueThatDoesNotFit_AndWritesNoFile()
    {
        using var tool = new ToolRunner();
        var json = tool.Write("users.json", "{\"name\":\"Ann\",\"age\":30}\n{\"name\":\"Bo\"}");
        var output = tool.PathOf("out.bin");

        var result = ToolRunner.Run("datum", "fromjson", json, "--schema-json", UserSchema, "-o", output);

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("Value 2");
        await Assert.That(File.Exists(output)).IsFalse();
    }

    [Test]
    public async Task AnInvalidSchema_IsAnError()
    {
        var result = ToolRunner.Run("datum", "tojson", "-", "--schema-json", "{\"type\":\"nothing\"}");

        await Assert.That(result.ExitCode).IsEqualTo(1);
        await Assert.That(result.Error).Contains("error: Invalid schema");
    }

    [Test]
    public async Task Help_NamesAvroToolsCommands()
    {
        var toJson = ToolRunner.Run("datum", "tojson", "--help");
        var fromJson = ToolRunner.Run("datum", "fromjson", "--help");

        await Assert.That(toJson.Output).Contains("fragtojson");
        await Assert.That(toJson.Output).Contains("--framing <confluent|none|single-object>");
        await Assert.That(fromJson.Output).Contains("jsontofrag");
        await Assert.That(fromJson.Output).Contains("--schema-id");
    }

    [Test]
    [Arguments(new[] { "datum", "tojson", "x.bin" }, "Option '--schema' or '--schema-json' is required.", "avrosharp datum tojson --help")]
    [Arguments(new[] { "datum", "tojson", "x.bin", "-s", "a.avsc", "--schema-json", "\"int\"" }, "--schema and --schema-json can't both be given.", "avrosharp datum tojson --help")]
    [Arguments(new[] { "datum", "tojson", "x.bin", "-s", "a.avsc", "--framing", "glue" }, "Argument 'glue' not recognized. Must be one of:", "avrosharp datum tojson --help")]
    [Arguments(new[] { "datum", "fromjson", "x.json", "-s", "a.avsc", "--framing", "confluent" }, "--framing confluent needs --schema-id.", "avrosharp datum fromjson --help")]
    [Arguments(new[] { "datum", "fromjson", "x.json", "-s", "a.avsc", "--schema-id", "1" }, "--schema-id needs --framing confluent.", "avrosharp datum fromjson --help")]
    [Arguments(new[] { "datum" }, "Required command was not provided.", "avrosharp datum --help")]
    public async Task InvalidCommandLines_AreUsageErrors(string[] args, string message, string help)
    {
        var result = ToolRunner.Run(args);

        await Assert.That(result.ExitCode).IsEqualTo(2);
        await Assert.That(result.Error).Contains("error: " + message);
        await Assert.That(result.Error).Contains($"Run '{help}' for usage.");
    }
}
