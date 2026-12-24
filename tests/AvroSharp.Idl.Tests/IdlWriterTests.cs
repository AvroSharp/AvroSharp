using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Generators.Tests;
using AvroSharp.Schemas;
using CsCheck;

namespace AvroSharp.Idl.Tests;

/// <summary><c>AvroIdl.Write</c> (#306): what is written is read back as the same protocol or schema, or it is an error.</summary>
public class IdlWriterTests
{
    [Test]
    public async Task ASchema_IsWritten_AsAPersonWouldWriteIt()
    {
        var schema = AvroSchema.Parse("""
            {"type":"record","name":"Order","namespace":"shop","doc":"An order.\nWith lines.","aliases":["Purchase"],"owner":"team a","fields":[
              {"name":"id","type":{"type":"string","logicalType":"uuid"},"doc":"The id."},
              {"name":"status","type":{"type":"enum","name":"Status","symbols":["NEW","error"],"default":"NEW"},"default":"NEW","order":"ignore"},
              {"name":"note","type":["null","string"],"default":null},
              {"name":"count","type":["int","null"],"default":5,"aliases":["n"]},
              {"name":"total","type":{"type":"bytes","logicalType":"decimal","precision":9,"scale":2}},
              {"name":"at","type":{"type":"long","logicalType":"timestamp-micros"},"java-key":[1,{"a":null}]},
              {"name":"previous","type":["null","Order"]},
              {"name":"hash","type":{"type":"fixed","name":"other.Hash","size":16}},
              {"name":"tags","type":{"type":"map","values":{"type":"array","items":["null","long",{"type":"string","avro.java.string":"String"}]}},"default":{}}
            ]}
            """);

        await Assert.That(AvroIdl.Write(schema)).IsEqualTo("""
            namespace shop;

            schema Order;

            /**
             * An order.
             * With lines.
             */
            @aliases(["Purchase"])
            @owner("team a")
            record Order {
              /** The id. */
              uuid id;
              Status @order("ignore") status = "NEW";
              string? note = null;
              int? @aliases(["n"]) count = 5;
              decimal(9, 2) total;
              @logicalType("timestamp-micros") long @java-key([1, {"a": null}]) at;
              Order? previous;
              other.Hash hash;
              map<array<union { null, long, @avro.java.string("String") string }>> tags = {};
            }

            enum Status {
              NEW, `error`
            } = NEW;

            @namespace("other")
            fixed Hash(16);

            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task AProtocol_IsWritten_WithItsMessages()
    {
        const string Idl = """
            /** A service. */
            @namespace("demo")
            @version("1")
            protocol Mail {
              error Failed {
                string reason;
              }

              /** Sends. */
              @timeout(5)
              string send(string to, int retries = 3) throws Failed;

              void ping() oneway;

              Failed? last(
                  /** Who. */
                  string `throws`);
            }

            """;

        await Assert.That(AvroIdl.Write(AvroIdl.Parse(Idl).Protocol!)).IsEqualTo(Idl.ReplaceLineEndings("\n"));
    }

    /// <summary>Every IDL file of Java's tests, and their JSON, after a trip through the writer.</summary>
    [Test]
    public async Task JavasFiles_AreReadBackTheSame()
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(TestData.Idl("input"), "*.avdl").Concat(Directory.EnumerateFiles(TestData.Idl("output"))))
        {
            var isIdl = path.EndsWith(".avdl", StringComparison.Ordinal);
            var idl = isIdl ? AvroIdl.ParseFile(path, TestData.Options) : null;
            var protocol = isIdl ? idl!.Protocol : path.EndsWith(".avpr", StringComparison.Ordinal) ? AvroProtocol.Parse(File.ReadAllText(path), new AvroSchemaParseOptions { ValidateNames = false }) : null;
            if (protocol is not null)
            {
                await Assert.That(Canonical(AvroIdl.Parse(AvroIdl.Write(protocol)).Protocol!.ToJson())).IsEqualTo(Canonical(protocol.ToJson()));
                count++;
            }

            if (idl?.MainSchema is { } main)
            {
                await Assert.That(Canonical(AvroIdl.Parse(AvroIdl.Write(main)).MainSchema!.ToJson())).IsEqualTo(Canonical(main.ToJson()));
                count++;
            }

            if (idl is not null)
            {
                var again = AvroIdl.Parse(AvroIdl.Write(idl.Types));
                await Assert.That(again.Types.Select(t => Canonical(t.ToJson())).Order(StringComparer.Ordinal).SequenceEqual(idl.Types.Select(t => Canonical(t.ToJson())).Order(StringComparer.Ordinal))).IsTrue();
                count++;
            }
        }

        await Assert.That(count).IsGreaterThan(40);
    }

    /// <summary>Random record schemas, with names and defaults that are hard to write.</summary>
    [Test]
    public void RandomSchemas_AreReadBackTheSame() =>
        RandomCodeGenSchemas.Json("s0").Sample(
            json =>
            {
                var schema = AvroSchema.Parse(json);
                string idl;
                try
                {
                    idl = AvroIdl.Write(schema);
                }
                catch (AvroSchemaException ex) when (ex.Message.Contains("which has a type of the same name", StringComparison.Ordinal)
                    || (json.Contains("1e400", StringComparison.Ordinal) && ex.Message.Contains("would be read back as something else", StringComparison.Ordinal)))
                {
                    return;
                }

                var back = AvroIdl.Parse(idl);
                if (back.Warnings.Count > 0 || !string.Equals(Canonical(back.MainSchema!.ToJson()), Canonical(schema.ToJson()), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(idl + schema.ToJson() + "\n" + back.MainSchema?.ToJson());
                }
            },
            iter: 2000);

    /// <summary>Docs in every shape, strings with escapes, and numbers: the text reads back as the value.</summary>
    [Test]
    [Arguments("plain")]
    [Arguments("two\nlines")]
    [Arguments("* starred")]
    [Arguments("** twice\n* and\n\n  indented\n")]
    [Arguments("  leading")]
    [Arguments("windows\r\nlines\rold\u2028odd")]
    [Arguments("quote \" back\\slash \t tab \u0001 é 漢 😀")]
    public async Task DocsAndStrings_KeepTheirText(string text)
    {
        var json = $$"""{"type":"record","name":"R","doc":{{System.Text.Json.JsonSerializer.Serialize(text)}},"fields":[{"name":"f","type":"string","doc":{{System.Text.Json.JsonSerializer.Serialize(text)}},"default":{{System.Text.Json.JsonSerializer.Serialize(text)}}}]}""";

        var record = (RecordSchema)AvroIdl.Parse(AvroIdl.Write(AvroSchema.Parse(json))).MainSchema!;

        await Assert.That(record.Doc!.TrimEnd()).IsEqualTo(text.TrimEnd());
        await Assert.That(record.Fields[0].Doc!.TrimEnd()).IsEqualTo(text.TrimEnd());
        await Assert.That(record.Fields[0].DefaultValue!.Value.GetString()).IsEqualTo(text);
    }

    [Test]
    [Arguments("""{"type":"record","name":"R","doc":"a */ b","fields":[]}""", "Avro IDL can't express the doc of 'R', which contains '*/', the end of a comment.")]
    [Arguments("""{"type":"record","name":"R","a b":1,"fields":[]}""", "Avro IDL can't express the property name 'a b'.")]
    [Arguments("""{"type":"record","name":"R","big":123456789012345678901,"fields":[]}""", "The schema can't be written as Avro IDL, whose text for it is not valid: Invalid integer '123456789012345678901'")]
    [Arguments("""{"type":"record","name":"R","fields":[{"name":"d","type":"double","default":1e400}]}""", "The schema can't be written as Avro IDL: its JSON at $.fields[0].default would be read back as something else.")]
    [Arguments("""{"type":"record","name":"uuid","fields":[]}""", "The schema can't be written as Avro IDL, whose text for it is not valid: Illegal name: uuid")]
    [Arguments("""{"type":"record","name":"n.R","fields":[{"name":"a","type":{"type":"fixed","name":"F","namespace":"","size":1}},{"name":"b","type":{"type":"fixed","name":"n.F","size":2}}]}""", "Avro IDL can't express a reference to 'F', which has no namespace, from the namespace 'n', which has a type of the same name.")]
    public async Task WhatIdlCannotExpress_IsAnError(string json, string message)
    {
        var error = Assert.Throws<AvroSchemaException>(() => AvroIdl.Write(AvroSchema.Parse(json)));

        await Assert.That(error.Message).StartsWith(message);
    }

    [Test]
    public async Task AnAnnotatedResponse_AndTwoDefinitionsOfAName_AreErrors()
    {
        var protocol = AvroProtocol.Parse("""{"protocol":"P","messages":{"now":{"request":[],"response":{"type":"long","logicalType":"timestamp-micros"}}}}""");
        var one = (NamedSchema)AvroSchema.Parse("""{"type":"fixed","name":"F","size":1}""");
        var two = (NamedSchema)AvroSchema.Parse("""{"type":"record","name":"R","fields":[{"name":"f","type":{"type":"fixed","name":"F","size":2}}]}""");

        await Assert.That(Assert.Throws<AvroSchemaException>(() => AvroIdl.Write(protocol)).Message).Contains("the annotated response type of the message 'now'");
        await Assert.That(Assert.Throws<AvroSchemaException>(() => AvroIdl.Write([one, two])).Message).Contains("would be read back as something else");
    }

    /// <summary>Java's reader takes NaN as a literal, not as a string.</summary>
    [Test]
    public async Task ADefaultOfNaN_IsALiteral()
    {
        var schema = AvroSchema.Parse("""{"type":"record","name":"A","fields":[{"name":"n","type":["double","null"],"default":"NaN"},{"name":"s","type":"string","default":"NaN"}]}""");

        await Assert.That(AvroIdl.Write(schema)).IsEqualTo("schema A;\n\nrecord A {\n  double? n = NaN;\n  string s = \"NaN\";\n}\n");
    }

    /// <summary>System.Text.Json writes the double -0.0 as -0, which was then read as the integer 0.</summary>
    [Test]
    public async Task NegativeZero_KeepsItsSign() =>
        await Assert.That(AvroIdl.Parse("schema R; record R { double d = -0.0; }").MainSchema!.ToJson()).Contains("\"default\":-0.0");

    [Test]
    [Arguments("\"string\"", "schema string;\n")]
    [Arguments("[\"null\",\"int\"]", "schema int?;\n")]
    [Arguments("{\"type\":\"array\",\"items\":{\"type\":\"int\",\"logicalType\":\"date\"}}", "schema array<date>;\n")]
    public async Task ASchemaWithoutNamedTypes_IsWritten(string json, string idl) =>
        await Assert.That(AvroIdl.Write(AvroSchema.Parse(json))).IsEqualTo(idl);

    private static string Canonical(string json) => JavaIdlConformanceTests.Canonical(json);
}
