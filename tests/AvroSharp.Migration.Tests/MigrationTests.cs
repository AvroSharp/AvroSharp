using System;
using System.Linq;
using System.Threading.Tasks;

namespace AvroSharp.Migration.Tests;

/// <summary>The migration rules AVROMIG001 to AVROMIG004 and their code fixes (#151).</summary>
public class MigrationTests
{
    // The usual Apache.Avro code around a generated type: it must build and give the same results after the fixes.
    private const string Sample = $$""""
        using System;
        using System.IO;
        using Avro;
        using Avro.Specific;

        public static class Probe
        {
            private const string Json = """{{MigrationHarness.UserJson}}""";

            public static string Run()
            {
                var schema = Schema.Parse(Json);
                long fingerprint = SchemaNormalization.ParsingFingerprint64(schema);

                var user = new migration.User { name = "Ada", age = 36, emails = new System.Collections.Generic.List<string> { "ada@example.com" } };
                using var output = new MemoryStream();
                var writer = new SpecificDatumWriter<migration.User>(migration.User._SCHEMA);
                writer.Write(user, new Avro.IO.BinaryEncoder(output));
                var bytes = output.ToArray();

                var reader = new SpecificDatumReader<migration.User>(migration.User._SCHEMA, migration.User._SCHEMA);
                var back = reader.Read(null!, new Avro.IO.BinaryDecoder(new MemoryStream(bytes)));
                return $"{fingerprint} {Convert.ToBase64String(bytes)} {back.name} {back.age} {string.Join(",", back.emails)}";
            }
        }
        """";

    [Test]
    public async Task TheSample_IsFound()
    {
        var diagnostics = await MigrationHarness.DiagnosticsAsync(MigrationHarness.Document(Sample));

        await Assert.That(string.Join(" ", diagnostics.Select(d => d.Id + "@" + d.Location.GetLineSpan().StartLinePosition.Line))).IsEqualTo("AVROMIG001@11 AVROMIG002@12 AVROMIG003@17 AVROMIG004@21");
    }

    [Test]
    public async Task TheSample_BuildsAndRunsTheSame_AfterTheFixes()
    {
        var original = MigrationHarness.Document(Sample);
        var fixedDocument = await MigrationHarness.FixAllAsync(original);
        var text = await MigrationHarness.TextAsync(fixedDocument);

        await Assert.That(await MigrationHarness.DiagnosticsAsync(fixedDocument)).IsEmpty();
        await Assert.That(text).Contains("var schema = AvroSchema.Parse(Json);");
        await Assert.That(text).Contains("long fingerprint = schema.Fingerprint64;");
        await Assert.That(text).Contains("var avroBytes = user.ToAvroBytes();");
        await Assert.That(text).Contains("output.Write(avroBytes, 0, avroBytes.Length);");
        await Assert.That(text).Contains("var back = migration.User.FromAvroBytes(bytes);");
        await Assert.That(text).Contains("using AvroSharp.Schemas;");
        await Assert.That(await MigrationHarness.RunAsync(fixedDocument)).IsEqualTo(await MigrationHarness.RunAsync(original));
    }

    [Test]
    public async Task ACastAndADeclaredType_BecomeAvroSharpsSchemaTypes()
    {
        const string Code = """
            public static class Probe
            {
                public static string Run()
                {
                    Avro.RecordSchema record = (Avro.RecordSchema)Avro.Schema.Parse("{\"type\":\"record\",\"name\":\"R\",\"fields\":[]}");
                    Avro.Schema plain = Avro.Schema.Parse("\"int\"");
                    return record.ToString() + plain.ToString();
                }
            }
            """;

        var text = await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(MigrationHarness.Document(Code)));

        await Assert.That(text).Contains("RecordSchema record = (RecordSchema)AvroSchema.Parse(");
        await Assert.That(text).Contains("AvroSchema plain = AvroSchema.Parse(\"\\\"int\\\"\");");
        await Assert.That(text).DoesNotContain("Avro.");
    }

    [Test]
    public async Task AReaderThatResolves_IsReported_ButNotRewritten()
    {
        const string Code = """
            public static class Probe
            {
                public static migration.User Read(byte[] bytes, Avro.Schema writerSchema) =>
                    new Avro.Specific.SpecificDatumReader<migration.User>(writerSchema, migration.User._SCHEMA)
                        .Read(null!, new Avro.IO.BinaryDecoder(new System.IO.MemoryStream(bytes)));
            }
            """;

        var document = MigrationHarness.Document(Code);
        var fixedDocument = await MigrationHarness.FixAllAsync(document);

        await Assert.That((await MigrationHarness.DiagnosticsAsync(document)).Single().Id).IsEqualTo("AVROMIG004");
        await Assert.That(await MigrationHarness.TextAsync(fixedDocument)).IsEqualTo(Code);
    }

    [Test]
    public async Task AnEncoderInAVariable_IsReported_ButNotRewritten()
    {
        const string Code = """
            public static class Probe
            {
                public static void Write(migration.User user, System.IO.Stream stream)
                {
                    var encoder = new Avro.IO.BinaryEncoder(stream);
                    new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA).Write(user, encoder);
                    encoder.Flush();
                }
            }
            """;

        var document = MigrationHarness.Document(Code);

        await Assert.That((await MigrationHarness.DiagnosticsAsync(document)).Single().Id).IsEqualTo("AVROMIG003");
        await Assert.That(await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(document))).IsEqualTo(Code);
    }

    [Test]
    public async Task ATypeNotGeneratedByAvroSharp_IsNotReported()
    {
        const string Code = """
            public static class Probe
            {
                public static void Write(Avro.Specific.ISpecificRecord record, System.IO.Stream stream) =>
                    new Avro.Specific.SpecificDatumWriter<Avro.Specific.ISpecificRecord>(record.Schema).Write(record, new Avro.IO.BinaryEncoder(stream));
            }
            """;

        await Assert.That(await MigrationHarness.DiagnosticsAsync(MigrationHarness.Document(Code))).IsEmpty();
    }

    [Test]
    public async Task WithoutAvroSharp_NothingIsReported()
    {
        const string Code = """
            public static class Probe
            {
                public static long Run() => Avro.SchemaNormalization.ParsingFingerprint64(Avro.Schema.Parse("\"int\""));
            }
            """;

        await Assert.That(await MigrationHarness.DiagnosticsAsync(MigrationHarness.Document(Code, referenceAvroSharp: false))).IsEmpty();
    }

    [Test]
    public async Task TopLevelStatements_AreRewritten()
    {
        const string Code = """
            var user = new migration.User { name = "Ada", emails = new System.Collections.Generic.List<string>() };
            using var output = new System.IO.MemoryStream();
            new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA).Write(user, new Avro.IO.BinaryEncoder(output));
            var reader = new Avro.Specific.SpecificDatumReader<migration.User>(migration.User._SCHEMA, migration.User._SCHEMA);
            var back = reader.Read(null!, new Avro.IO.BinaryDecoder(new System.IO.MemoryStream(output.ToArray())));
            System.Console.WriteLine(back.name);
            """;

        var fixedDocument = await MigrationHarness.FixAllAsync(MigrationHarness.Document(Code, program: true));
        var text = await MigrationHarness.TextAsync(fixedDocument);

        await Assert.That(await MigrationHarness.DiagnosticsAsync(fixedDocument)).IsEmpty();
        await Assert.That(text).Contains("var avroBytes = user.ToAvroBytes();\noutput.Write(avroBytes, 0, avroBytes.Length);\n");
        await Assert.That(text).Contains("var back = migration.User.FromAvroBytes(output.ToArray());");
    }

    [Test]
    public async Task ANameInUse_GetsANumber()
    {
        const string Code = """
            public static class Probe
            {
                public static int Write(migration.User user, System.IO.Stream stream)
                {
                    var avroBytes = 1;
                    new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA).Write(user, new Avro.IO.BinaryEncoder(stream));
                    return avroBytes;
                }
            }
            """;

        var text = await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(MigrationHarness.Document(Code)));

        await Assert.That(text).Contains("var avroBytes2 = user.ToAvroBytes();");
        await Assert.That(text).Contains("stream.Write(avroBytes2, 0, avroBytes2.Length);");
    }
}
