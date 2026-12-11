using System.Threading.Tasks;
using ApacheProtocol = Avro.Protocol;
using AvroProtocol = AvroSharp.Schemas.AvroProtocol;

namespace AvroSharp.Interop.Tests;

/// <summary>AvroSharp and Apache.Avro read each other's protocol JSON as the same protocol (#174, #33).</summary>
/// <remarks>
/// Apache.Avro C# does not split a dotted protocol name into its namespace, as Java and AvroSharp do, and throws a
/// NullReferenceException for a protocol without a namespace; these protocols give the namespace as an attribute.
/// </remarks>
public class ApacheAvroProtocolInteropTests
{
    public static System.Collections.Generic.IEnumerable<string> Protocols()
    {
        yield return """
            {"protocol": "Simple", "namespace": "org.example.simple", "doc": "Tests.",
             "types": [
               {"type": "enum", "name": "Kind", "symbols": ["FOO", "BAR"]},
               {"type": "fixed", "name": "MD5", "size": 16},
               {"type": "record", "name": "TestRecord", "fields": [
                 {"name": "name", "type": "string"}, {"name": "kind", "type": "Kind"}, {"name": "hash", "type": "MD5"},
                 {"name": "inner", "type": {"type": "record", "name": "Inner", "namespace": "org.example.other", "fields": [{"name": "x", "type": ["null", "int"], "default": null}]}}]},
               {"type": "error", "name": "TestError", "fields": [{"name": "message", "type": "string"}]}],
             "messages": {
               "hello": {"doc": "Says hello.", "request": [{"name": "greeting", "type": "string"}], "response": "string"},
               "echo": {"request": [{"name": "record", "type": "TestRecord"}], "response": "TestRecord"},
               "add": {"request": [{"name": "arg1", "type": "int"}, {"name": "arg2", "type": "int"}], "response": "int"},
               "error": {"request": [], "response": "null", "errors": ["TestError"]},
               "ack": {"request": [], "response": "null", "one-way": true}}}
            """;
        yield return """
            {"protocol": "Recursive", "namespace": "a.b", "types": [{"type": "record", "name": "R", "fields": [{"name": "items", "type": {"type": "array", "items": "R"}}]}],
             "messages": {"get": {"request": [{"name": "ids", "type": {"type": "map", "values": "long"}}], "response": ["null", "R"]}}}
            """;
    }

    [Test]
    [MethodDataSource(nameof(Protocols))]
    public async Task AProtocol_ReadsTheSameInBothLibraries(string json)
    {
        var ours = AvroProtocol.Parse(json);
        var theirs = ApacheProtocol.Parse(json);

        // Apache.Avro reads AvroSharp's JSON as the protocol it read itself...
        await Assert.That(ApacheProtocol.Parse(ours.ToJson())).IsEqualTo(theirs);

        // ...and AvroSharp reads Apache.Avro's JSON as the protocol it read itself.
        await Assert.That(AvroProtocol.Parse(theirs.ToString()).ToJson()).IsEqualTo(ours.ToJson());
        await Assert.That(ours.FullName).IsEqualTo(string.IsNullOrEmpty(theirs.Namespace) ? theirs.Name : theirs.Namespace + "." + theirs.Name);
        await Assert.That(ours.Messages.Count).IsEqualTo(theirs.Messages.Count);
    }
}
