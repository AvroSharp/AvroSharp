using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AvroSharp.Schemas;

namespace AvroSharp.Tests.Schemas;

/// <summary>Avro protocols (<c>.avpr</c>): parsing, writing and validation, as Apache Avro Java's <c>Protocol</c> (#174, #33).</summary>
public class ProtocolTests
{
    // Modeled on the shape of Apache Avro's simple.avpr: types, a nested type, two-way and one-way messages, errors,
    // parameter defaults, docs and properties.
    private const string Simple = """
        {
          "protocol": "Simple",
          "namespace": "org.example.simple",
          "doc": "A protocol for tests.",
          "owner": "tests",
          "types": [
            {"type": "enum", "name": "Kind", "symbols": ["FOO", "BAR"]},
            {"type": "fixed", "name": "MD5", "size": 16},
            {"type": "record", "name": "TestRecord", "fields": [
              {"name": "name", "type": "string", "order": "ignore"},
              {"name": "kind", "type": "Kind"},
              {"name": "hash", "type": "MD5"},
              {"name": "inner", "type": {"type": "record", "name": "Inner", "namespace": "org.example.other", "fields": [{"name": "x", "type": "int"}]}}
            ]},
            {"type": "error", "name": "TestError", "fields": [{"name": "message", "type": "string"}]}
          ],
          "messages": {
            "hello": {
              "doc": "Says hello.",
              "request": [{"name": "greeting", "type": "string"}],
              "response": "string"
            },
            "add": {
              "request": [{"name": "arg1", "type": "int"}, {"name": "arg2", "type": "int", "default": 2}],
              "response": "int",
              "transport": "fast"
            },
            "error": {"request": [], "response": "null", "errors": ["TestError"]},
            "ack": {"request": [], "response": "null", "one-way": true}
          }
        }
        """;

    [Test]
    public async Task Parse_ReadsTheNameTypesAndMessages()
    {
        var protocol = AvroProtocol.Parse(Simple);

        await Assert.That(protocol.FullName).IsEqualTo("org.example.simple.Simple");
        await Assert.That(protocol.Doc).IsEqualTo("A protocol for tests.");
        await Assert.That(protocol.Properties["owner"].GetString()).IsEqualTo("tests");
        await Assert.That(protocol.Types.Select(t => t.FullName)).IsEquivalentTo(
            ["org.example.simple.Kind", "org.example.simple.MD5", "org.example.simple.TestRecord", "org.example.other.Inner", "org.example.simple.TestError"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(protocol.Messages.Select(m => m.Name)).IsEquivalentTo(["hello", "add", "error", "ack"], TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var hello = protocol.Messages[0];
        await Assert.That(hello.Doc).IsEqualTo("Says hello.");
        await Assert.That(hello.Request.Single().Schema.Type).IsEqualTo(AvroSchemaType.String);
        await Assert.That(hello.Response.Type).IsEqualTo(AvroSchemaType.String);
        await Assert.That(hello.OneWay).IsFalse();

        var add = protocol.Messages[1];
        await Assert.That(add.Request[1].DefaultValue!.Value.GetInt32()).IsEqualTo(2);
        await Assert.That(add.Properties["transport"].GetString()).IsEqualTo("fast");

        await Assert.That(protocol.Messages[2].Errors.Single().FullName).IsEqualTo("org.example.simple.TestError");
        await Assert.That(protocol.Messages[3].OneWay).IsTrue();

        await Assert.That(protocol.TryGetType("TestRecord", out var record)).IsTrue();
        await Assert.That(record).IsSameReferenceAs(protocol.Types[2]);
        await Assert.That(protocol.TryGetType("org.example.other.Inner", out _)).IsTrue();
        await Assert.That(protocol.TryGetType("Inner", out _)).IsFalse();
    }

    [Test]
    public async Task ToJson_WritesJavasLayout_AndReadsBackTheSame()
    {
        var protocol = AvroProtocol.Parse(Simple);

        var json = protocol.ToJson();

        const string Expected = """
            {"protocol":"Simple","namespace":"org.example.simple","doc":"A protocol for tests.","owner":"tests","types":[{"type":"enum","name":"Kind","symbols":["FOO","BAR"]},{"type":"fixed","name":"MD5","size":16},{"type":"record","name":"TestRecord","fields":[{"name":"name","type":"string","order":"ignore"},{"name":"kind","type":"Kind"},{"name":"hash","type":"MD5"},{"name":"inner","type":{"type":"record","name":"Inner","namespace":"org.example.other","fields":[{"name":"x","type":"int"}]}}]},{"type":"error","name":"TestError","fields":[{"name":"message","type":"string"}]}],"messages":{"hello":{"doc":"Says hello.","request":[{"name":"greeting","type":"string"}],"response":"string"},"add":{"transport":"fast","request":[{"name":"arg1","type":"int"},{"name":"arg2","type":"int","default":2}],"response":"int"},"error":{"request":[],"response":"null","errors":["TestError"]},"ack":{"request":[],"response":"null","one-way":true}}}
            """;
        await Assert.That(json).IsEqualTo(Expected);
        await Assert.That(AvroProtocol.Parse(json).ToJson()).IsEqualTo(json);
        await Assert.That(AvroProtocol.Parse(protocol.ToJson(indented: true)).ToJson()).IsEqualTo(json);
        await Assert.That(protocol.ToString()).IsEqualTo(json);
    }

    [Test]
    public async Task ADottedName_GivesTheNamespace_AndATypeDefinedInAMessageIsWrittenInTypes()
    {
        var protocol = AvroProtocol.Parse("""
            {"protocol": "a.b.P", "messages": {"m": {"request": [{"name": "p", "type": {"type": "record", "name": "Param", "fields": []}}], "response": "Param"}}}
            """);

        await Assert.That(protocol.Name).IsEqualTo("P");
        await Assert.That(protocol.Namespace).IsEqualTo("a.b");
        await Assert.That(protocol.Types.Single().FullName).IsEqualTo("a.b.Param");
        await Assert.That(protocol.Messages[0].Response).IsSameReferenceAs(protocol.Types[0]);
        await Assert.That(protocol.ToJson()).IsEqualTo("""{"protocol":"P","namespace":"a.b","types":[{"type":"record","name":"Param","fields":[]}],"messages":{"m":{"request":[{"name":"p","type":"Param"}],"response":"Param"}}}""");
    }

    [Test]
    public async Task AProtocol_IsBuiltInCode()
    {
        var error = new RecordSchema(new SchemaName("Oops", "x"), [new RecordField("why", AvroSchema.String)], isError: true);
        var message = new AvroProtocolMessage("call", null, [new RecordField("n", AvroSchema.Int)], AvroSchema.Long, [error]);

        var protocol = new AvroProtocol("Calls", "x", "Docs.", [], [message]);

        await Assert.That(protocol.Types.Single()).IsSameReferenceAs(error);
        await Assert.That(protocol.ToJson()).IsEqualTo("""{"protocol":"Calls","namespace":"x","doc":"Docs.","types":[{"type":"error","name":"Oops","fields":[{"name":"why","type":"string"}]}],"messages":{"call":{"request":[{"name":"n","type":"int"}],"response":"long","errors":["Oops"]}}}""");
        await Assert.That(AvroProtocol.Parse(protocol.ToJson()).ToJson()).IsEqualTo(protocol.ToJson());
    }

    [Test]
    [Arguments("""{"messages": {}}""", "'protocol' attribute")]
    [Arguments("""[]""", "must be a JSON object")]
    [Arguments("""{"protocol": "P", "types": ["string"]}""", "definitions of named types")]
    [Arguments("""{"protocol": "P", "types": [{"type": "array", "items": "int"}]}""", "must be named types")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": []}}}""", "must have a 'response'")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"response": "int"}}}""", "'request' array")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [], "response": "int", "one-way": true}}}""", "One-way message 'm'")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [], "response": "null", "one-way": "yes"}}}""", "'one-way' attribute")]
    [Arguments("""{"protocol": "P", "types": [{"type": "record", "name": "R", "fields": []}], "messages": {"m": {"request": [], "response": "null", "errors": ["R"]}}}""", "'R' is not an error")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [], "response": "null", "errors": ["Nope"]}}}""", "'Nope' is not a defined type")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [], "response": "null"}, "m": {"request": [], "response": "null"}}}""", "two messages named 'm'")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [{"name": "a", "type": "int"}, {"name": "a", "type": "int"}], "response": "null"}}}""", "two parameters named 'a'")]
    [Arguments("""{"protocol": "P", "messages": {"m": {"request": [{"name": "a", "type": "int", "default": "x"}], "response": "null"}}}""", "does not match its schema")]
    [Arguments("""{"protocol": "1P"}""", "1P")]
    public async Task AnInvalidProtocol_IsAnError(string json, string message)
    {
        var exception = Assert.Throws<AvroSchemaException>(() => AvroProtocol.Parse(json));

        await Assert.That(exception.Message).Contains(message);
    }

    [Test]
    public async Task AnError_HasItsLocation()
    {
        const string Json = "{\n  \"protocol\": \"P\",\n  \"messages\": {\n    \"m\": {\"request\": [], \"response\": \"Nope\"}\n  }\n}";

        var exception = Assert.Throws<AvroSchemaException>(() => AvroProtocol.Parse(Json));

        await Assert.That(exception.LineNumber).IsEqualTo(4);
        await Assert.That(exception.Path).IsEqualTo("$.messages.m.response");
    }

    [Test]
    public async Task TwoDifferentTypesWithOneName_AreAnError()
    {
        var a = new EnumSchema(new SchemaName("E"), ["A"]);
        var b = new EnumSchema(new SchemaName("E"), ["B"]);

        var exception = Assert.Throws<AvroSchemaException>(() => new AvroProtocol("P", null, null, [a, b], []));

        await Assert.That(exception.Message).Contains("two different types named 'E'");
    }

    [Test]
    public async Task ParseFromUtf8_IsParseFromText()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(Simple);

        await Assert.That(AvroProtocol.Parse(bytes).ToJson()).IsEqualTo(AvroProtocol.Parse(Simple).ToJson());
        using var indented = JsonDocument.Parse(AvroProtocol.Parse(bytes).ToJson(indented: true));
        await Assert.That(indented.RootElement.GetProperty("protocol").GetString()).IsEqualTo("Simple");
    }
}
