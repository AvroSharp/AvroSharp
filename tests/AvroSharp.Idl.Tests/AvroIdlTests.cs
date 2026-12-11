using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Schemas;

namespace AvroSharp.Idl.Tests;

/// <summary>AvroIdl beyond the conformance files: Java's other IdlReader tests, errors and their locations, and the API.</summary>
public class AvroIdlTests
{
    [Test]
    public async Task Doc_comments_and_warnings_follow_Java()
    {
        // TestIdlReader.testDocCommentsAndWarnings.
        var idl = AvroIdl.ParseFile(TestData.Idl("input/comments.avdl"));
        var protocol = idl.Protocol!;

        await Assert.That(Type(idl, "testing.DocumentedEnum").Doc).IsEqualTo("Documented Enum");
        await Assert.That(Type(idl, "testing.DocumentedFixed").Doc).IsEqualTo("Documented Fixed Type");
        var error = (RecordSchema)Type(idl, "testing.DocumentedError");
        await Assert.That(error.Doc).IsEqualTo("Documented Error");
        await Assert.That(error.Fields[0].Doc).IsEqualTo("Documented Reason Field");
        await Assert.That(error.Fields[1].Doc).IsEqualTo("Default Doc Explanation Field");
        var method = protocol.Messages.Single(m => string.Equals(m.Name, "documentedMethod", StringComparison.Ordinal));
        await Assert.That(method.Doc).IsEqualTo("Documented Method");
        await Assert.That(method.Request[0].Doc).IsEqualTo("Documented Parameter");
        await Assert.That(method.Request[1].Doc).IsEqualTo("Default Documented Parameter");
        await Assert.That(Type(idl, "testing.UndocumentedEnum").Doc).IsNull();
        await Assert.That(Type(idl, "testing.UndocumentedFixed").Doc).IsNull();
        await Assert.That(Type(idl, "testing.UndocumentedRecord").Doc).IsNull();
        await Assert.That(protocol.Messages.Single(m => string.Equals(m.Name, "undocumentedMethod", StringComparison.Ordinal)).Doc).IsNull();

        (int Line, int Char)[] expected =
        [
            (21, 8), (21, 45), (22, 5), (23, 5), (24, 5), (25, 5), (26, 7), (27, 7), (28, 7), (33, 7), (34, 7), (35, 5),
            (36, 5), (37, 7), (42, 7), (43, 7), (46, 9), (47, 5), (54, 7), (55, 7), (58, 9), (59, 7), (60, 11), (61, 11),
        ];
        await Assert.That(idl.Warnings).IsEquivalentTo(
            expected.Select(w => $"Line {w.Line}, char {w.Char}: Ignoring out-of-place documentation comment.{Environment.NewLine}"
                + "Did you mean to use a multiline comment ( /* ... */ ) instead?"),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Logical_types_from_keywords_and_annotations()
    {
        // TestLogicalTypes.
        var idl = AvroIdl.ParseFile(TestData.Idl("logicalTypes.avdl"));
        var record = (RecordSchema)Type(idl, "org.apache.avro.test.LogicalTypeFields");
        AvroLogicalType? LogicalType(string field) => ((PrimitiveSchema)record.Fields.Single(f => string.Equals(f.Name, field, StringComparison.Ordinal)).Schema).LogicalType;

        await Assert.That(LogicalType("aDate")!.Name).IsEqualTo("date");
        await Assert.That(LogicalType("aTime")!.Name).IsEqualTo("time-millis");
        await Assert.That(LogicalType("aTimestamp")!.Name).IsEqualTo("timestamp-millis");
        await Assert.That(LogicalType("aLocalTimestamp")!.Name).IsEqualTo("local-timestamp-millis");
        await Assert.That(LogicalType("identifier")!.Name).IsEqualTo("uuid");
        await Assert.That(LogicalType("anotherTimestamp")!.Name).IsEqualTo("timestamp-micros");
        await Assert.That(((DecimalLogicalType)LogicalType("pocketMoney")!).Precision).IsEqualTo(6);
        await Assert.That(((DecimalLogicalType)LogicalType("pocketMoney")!).Scale).IsEqualTo(2);
        await Assert.That(((DecimalLogicalType)LogicalType("allowance")!).Precision).IsEqualTo(6);

        // A precision that is not an int makes no logical type; the attributes stay as properties.
        var byteArray = (PrimitiveSchema)record.Fields.Single(f => string.Equals(f.Name, "byteArray", StringComparison.Ordinal)).Schema;
        await Assert.That(byteArray.LogicalType).IsNull();
        await Assert.That(byteArray.Properties["precision"].GetInt64()).IsEqualTo(3000000000L);
    }

    [Test]
    public async Task Protocol_syntax_result()
    {
        // TestIdlReader.validateProtocolParsingResult.
        var idl = AvroIdl.ParseFile(TestData.Idl("extra/protocolSyntax.avdl"));

        await Assert.That(idl.Types.Count).IsEqualTo(1);
        await Assert.That(idl.TryGetType("communication.Message", out _)).IsTrue();
        await Assert.That(idl.Protocol).IsNotNull();
        await Assert.That(idl.MainSchema).IsNull();
    }

    [Test]
    public async Task Schema_syntax_result()
    {
        // TestIdlReader.validateSchemaParsingResult.
        var idl = AvroIdl.ParseFile(TestData.Idl("extra/schemaSyntax.avdl"));

        await Assert.That(idl.Types.Count).IsEqualTo(1);
        await Assert.That(idl.TryGetType("communication.Message", out var message)).IsTrue();
        await Assert.That(idl.Protocol).IsNull();
        var main = (ArraySchema)idl.MainSchema!;
        await Assert.That(main.Items).IsSameReferenceAs(message);
    }

    [Test]
    public async Task Cyclic_references()
    {
        // TestCycle: records that refer to each other, declared in any order.
        var idl = AvroIdl.ParseFile(TestData.Idl("cycle.avdl"));
        var record1 = (RecordSchema)Type(idl, "org.apache.avro.gen.test.Record1");
        var record3 = (RecordSchema)record1.Fields[1].Schema;
        var record2 = (RecordSchema)record3.Fields[1].Schema;
        var union = (UnionSchema)record2.Fields[2].Schema;

        await Assert.That(union.Branches[1]).IsSameReferenceAs(record1);
        await Assert.That(idl.Types.Select(t => t.Name.Name)).IsEquivalentTo(
            ["Record1", "Record2", "Record3", "TestEnum", "TestFixed"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_type_cannot_be_declared_twice()
    {
        var ex = await Assert.ThrowsAsync<AvroSchemaException>(() => Task.FromResult(AvroIdl.ParseFile(TestData.Idl("extra/duplicateNameErrorParsing.avdl"))));

        await Assert.That(ex!.Reason).IsEqualTo("Can't redefine: duplicateNameParseError.Foo");
        await Assert.That(ex.LineNumber).IsEqualTo(11);
    }

    [Test]
    public async Task A_type_reference_cannot_be_annotated()
    {
        var ex = await Assert.ThrowsAsync<AvroSchemaException>(() => Task.FromResult(AvroIdl.ParseFile(TestData.Idl("AnnotationOnTypeReference.avdl"))));

        await Assert.That(ex!.Reason).IsEqualTo("Type references may not be annotated");
        await Assert.That(ex.LineNumber).IsEqualTo(29);
        await Assert.That(ex.BytePositionInLine).IsEqualTo(5);
    }

    [Test]
    [Arguments("protocol P { record R { int x }", "Expected ';' but found '}'", 1, 31)]
    [Arguments("protocol P {\n  record R { Missing m; }\n}", "Undefined name: Missing", 2, 14)]
    [Arguments("@namespace(\"n\") protocol P {\n  record R {\n    int x = \"text\";\n  }\n}", null, 3, 9)]
    [Arguments("protocol P {\n  int ping() oneway;\n}", "One-way message'ping' must return void", 2, 3)]
    [Arguments("protocol P {\n  record R { @doc(\"x\") int x; }\n}", "Can't set reserved property: doc", 2, 19)]
    [Arguments("protocol P {\n  record int { }\n}", "Illegal name: int", 2, 10)]
    [Arguments("protocol P {\n  enum E { A, B } = C;\n}", null, 2, 8)]
    [Arguments("protocol P {\n  import idl \"missing.avdl\";\n}", "Error importing missing.avdl: file not found", 2, 14)]
    [Arguments("protocol P { string s = \"unterminated; }", "Unterminated string", 1, 25)]
    [Arguments("protocol P { record R { double d = 1e; } }", "Invalid number '1e'", 1, 36)]
    [Arguments("protocol P { record R { long l = 99999999999999999999; } }", "Invalid integer '99999999999999999999'", 1, 34)]
    public async Task Errors_have_the_IDL_location(string idl, string? reason, int line, int column)
    {
        var ex = await Assert.ThrowsAsync<AvroSchemaException>(() => Task.FromResult(AvroIdl.Parse(idl)));

        if (reason is not null)
        {
            await Assert.That(ex!.Reason).IsEqualTo(reason);
        }

        await Assert.That(ex!.LineNumber).IsEqualTo(line);
        await Assert.That(ex.BytePositionInLine).IsEqualTo(column);
    }

    [Test]
    public async Task Optional_types_put_null_where_the_default_matches()
    {
        var idl = AvroIdl.Parse("""
            protocol P {
              record R {
                string? a;
                string? b = null;
                string? c = "x";
                array<int?> d;
              }
            }
            """);
        var record = (RecordSchema)idl.Types[0];
        string Branches(int field) => string.Join(",", ((UnionSchema)record.Fields[field].Schema).Branches.Select(b => b.Type));

        await Assert.That(Branches(0)).IsEqualTo("Null,String");
        await Assert.That(Branches(1)).IsEqualTo("Null,String");
        await Assert.That(Branches(2)).IsEqualTo("String,Null");
        await Assert.That(((ArraySchema)record.Fields[3].Schema).Items.ToJson()).IsEqualTo("""["null","int"]""");
    }

    [Test]
    public async Task Namespaces_annotations_and_aliases()
    {
        var idl = AvroIdl.Parse("""
            @namespace("org.example") protocol P {
              @namespace("org.other") @aliases(["Old"]) @owner("me") record A { org.example.B b; }
              record B { int @aliases(["y"]) @order("DESCENDING") x; }
              @namespace("") record C { }
              record D { C c; org.other.A a; }
            }
            """);

        var a = (RecordSchema)Type(idl, "org.other.A");
        await Assert.That(a.Aliases.Single().FullName).IsEqualTo("org.other.Old");
        await Assert.That(a.Properties["owner"].GetString()).IsEqualTo("me");

        // A's fields resolve names in A's namespace (then the null namespace), so B is named in full there.
        await Assert.That(a.Fields[0].Schema).IsSameReferenceAs(Type(idl, "org.example.B"));
        var b = (RecordSchema)Type(idl, "org.example.B");
        await Assert.That(b.Fields[0].Order).IsEqualTo(FieldOrder.Descending);
        await Assert.That(b.Fields[0].Aliases).IsEquivalentTo(["y"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Type(idl, "C").Name.Namespace).IsNull();
        var d = (RecordSchema)Type(idl, "org.example.D");
        await Assert.That(d.Fields[0].Schema).IsSameReferenceAs(Type(idl, "C"));
    }

    [Test]
    public async Task Literals()
    {
        var idl = AvroIdl.Parse("""
            protocol P {
              record R {
                long hex = 0x1F;
                long octal = 017;
                long suffix = 5L;
                long negative = -9223372036854775808;
                double exponent = 1.5e3;
                double hexFloat = 0x1.8p1;
                float nan = NaN;
                double infinity = -Infinity;
                string escapes = "tab\there é \101";
                @json({"a": [1, true, null, "s"]}) int annotated;
              }
            }
            """);
        var record = (RecordSchema)idl.Types[0];
        string Default(string name) => record.Fields.Single(f => string.Equals(f.Name, name, StringComparison.Ordinal)).DefaultValue!.Value.GetRawText();

        await Assert.That(Default("hex")).IsEqualTo("31");
        await Assert.That(Default("octal")).IsEqualTo("15");
        await Assert.That(Default("suffix")).IsEqualTo("5");
        await Assert.That(Default("negative")).IsEqualTo("-9223372036854775808");
        await Assert.That(record.Fields.Single(f => string.Equals(f.Name, "exponent", StringComparison.Ordinal)).DefaultValue!.Value.GetDouble()).IsEqualTo(1500d);
        await Assert.That(record.Fields.Single(f => string.Equals(f.Name, "hexFloat", StringComparison.Ordinal)).DefaultValue!.Value.GetDouble()).IsEqualTo(3d);
        await Assert.That(Default("nan")).IsEqualTo("\"NaN\"");
        await Assert.That(Default("infinity")).IsEqualTo("\"-Infinity\"");
        await Assert.That(record.Fields.Single(f => string.Equals(f.Name, "escapes", StringComparison.Ordinal)).DefaultValue!.Value.GetString()).IsEqualTo("tab\there é A");
        await Assert.That(((PrimitiveSchema)record.Fields.Single(f => string.Equals(f.Name, "annotated", StringComparison.Ordinal)).Schema).Properties["json"].GetRawText()).IsEqualTo("""{"a":[1,true,null,"s"]}""");
    }

    [Test]
    public async Task Imports_from_import_directories_and_their_warnings()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "avrosharp-idl-" + Guid.NewGuid().ToString("N")));
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "common.avdl"), """
                @namespace("org.common")
                protocol Common {
                  /** stray */ /** Shared. */
                  record Shared { int x; }
                  void ping();
                }
                """);
            var options = new AvroIdlOptions { ImportDirectories = [directory.FullName] };

            var idl = AvroIdl.Parse("""
                protocol P {
                  import idl "common.avdl";
                  import idl "common.avdl";
                  record R { org.common.Shared s; }
                  void ping() oneway;
                }
                """, options);

            await Assert.That(idl.Types.Select(t => t.FullName)).IsEquivalentTo(["org.common.Shared", "R"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(Type(idl, "org.common.Shared").Doc).IsEqualTo("Shared.");

            // A message of the importing file replaces the imported one of the same name, in its place.
            await Assert.That(idl.Protocol!.Messages.Single().OneWay).IsTrue();
            await Assert.That(idl.Warnings.Single()).StartsWith("common.avdl line 3, char 3: Ignoring out-of-place documentation comment.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Errors_in_imported_files_name_the_file()
    {
        var options = new AvroIdlOptions { ImportDirectories = [TestData.Idl("extra")] };

        var ex = await Assert.ThrowsAsync<AvroSchemaException>(() => Task.FromResult(
            AvroIdl.Parse("protocol P {\n  import idl \"duplicateNameErrorParsing.avdl\";\n}", options)));

        await Assert.That(ex!.Reason).IsEqualTo("duplicateNameErrorParsing.avdl: Can't redefine: duplicateNameParseError.Foo");
    }

    [Test]
    public async Task Defaults_are_validated_unless_disabled()
    {
        const string Idl = "protocol P { record R { int x = \"text\"; } }";
        var options = new AvroIdlOptions { SchemaOptions = new AvroSchemaParseOptions { ValidateDefaults = false } };

        await Assert.That(() => AvroIdl.Parse(Idl)).Throws<AvroSchemaException>();
        var idl = AvroIdl.Parse(Idl, options);
        await Assert.That(((RecordSchema)idl.Types[0]).Fields[0].DefaultValue!.Value.GetString()).IsEqualTo("text");
    }

    private static NamedSchema Type(AvroIdlFile idl, string fullName) =>
        idl.TryGetType(fullName, out var schema) ? schema : throw new InvalidOperationException($"No type {fullName}.");
}
