using System;
using System.Linq;
using System.Threading.Tasks;

namespace AvroSharp.Migration.Tests;

/// <summary>The migration rules AVROMIG001 to AVROMIG004 and their code fixes (#151).</summary>
public class MigrationTests
{
    private const string SampleJson = """{"type":"record","name":"User","namespace":"sample","fields":[{"name":"name","type":"string"},{"name":"age","type":"int"},{"name":"emails","type":{"type":"array","items":"string"}}]}""";

    // The usual Apache.Avro code around a generated type: it must build and give the same results after the fixes.
    // Its type is in a namespace of its own: Apache.Avro's specific reader finds types by name in every assembly of
    // the process, and takes the first. So no other test's assembly has a sample.User, and the original runs first.
    private const string Sample = $$""""
        using System;
        using System.IO;
        using Avro;
        using Avro.Specific;

        public static class Probe
        {
            private const string Json = """{{SampleJson}}""";

            public static string Run()
            {
                var schema = Schema.Parse(Json);
                long fingerprint = SchemaNormalization.ParsingFingerprint64(schema);

                var user = new sample.User { name = "Ada", age = 36, emails = new System.Collections.Generic.List<string> { "ada@example.com" } };
                using var output = new MemoryStream();
                var writer = new SpecificDatumWriter<sample.User>(sample.User._SCHEMA);
                writer.Write(user, new Avro.IO.BinaryEncoder(output));
                var bytes = output.ToArray();

                var reader = new SpecificDatumReader<sample.User>(sample.User._SCHEMA, sample.User._SCHEMA);
                var back = reader.Read(null!, new Avro.IO.BinaryDecoder(new MemoryStream(bytes)));
                return $"{fingerprint} {Convert.ToBase64String(bytes)} {back.name} {back.age} {string.Join(",", back.emails)}";
            }
        }
        """";

    [Test]
    public async Task TheSample_IsFound()
    {
        var diagnostics = await MigrationHarness.DiagnosticsAsync(MigrationHarness.Document(Sample, userNamespace: "sample"));

        await Assert.That(string.Join(" ", diagnostics.Select(d => d.Id + "@" + d.Location.GetLineSpan().StartLinePosition.Line))).IsEqualTo("AVROMIG001@11 AVROMIG002@12 AVROMIG003@17 AVROMIG004@21");
    }

    [Test]
    public async Task TheSample_BuildsAndRunsTheSame_AfterTheFixes()
    {
        var original = MigrationHarness.Document(Sample, userNamespace: "sample");
        var originalOutput = await MigrationHarness.RunAsync(original);
        var fixedDocument = await MigrationHarness.FixAllAsync(original);
        var text = await MigrationHarness.TextAsync(fixedDocument);

        await Assert.That(await MigrationHarness.DiagnosticsAsync(fixedDocument)).IsEmpty();
        await Assert.That(text).Contains("var schema = AvroSchema.Parse(Json);");
        await Assert.That(text).Contains("long fingerprint = schema.Fingerprint64;");
        await Assert.That(text).Contains("var avroBytes = user.ToAvroBytes();");
        await Assert.That(text).Contains("output.Write(avroBytes, 0, avroBytes.Length);");
        await Assert.That(text).Contains("var back = sample.User.FromAvroBytes(bytes);");
        await Assert.That(text).Contains("using AvroSharp.Schemas;");
        await Assert.That(await MigrationHarness.RunAsync(fixedDocument)).IsEqualTo(originalOutput);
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

    // A container file written with DataFileWriter and read back with Apache.Avro's generic reader. (Its specific reader
    // finds types by name across the process, where each test compiles a migration.User of its own.)
    private const string ContainerFile = """
        using System.IO;
        using Avro.File;
        using Avro.Specific;

        public static class Probe
        {
            public static string Run()
            {
                var file = new MemoryStream();
                using (IFileWriter<migration.User> writer = DataFileWriter<migration.User>.OpenWriter(
                    new SpecificDatumWriter<migration.User>(migration.User._SCHEMA), file, Codec.CreateCodec(Codec.Type.Deflate), leaveOpen: true))
                {
                    writer.Append(new migration.User { name = "Ada", age = 36, emails = new System.Collections.Generic.List<string> { "a@example.com" } });
                    writer.Flush();
                    writer.Append(new migration.User { name = "Bob", age = 41, emails = new System.Collections.Generic.List<string>() });
                }

                file.Position = 0;
                using var reader = DataFileReader<Avro.Generic.GenericRecord>.OpenReader(file);
                var names = new System.Collections.Generic.List<string>();
                while (reader.HasNext())
                {
                    var user = reader.Next();
                    names.Add($"{user["name"]}:{user["age"]}:{((object[])user["emails"]).Length}");
                }

                return reader.GetMetaString("avro.codec") + " " + string.Join(",", names);
            }
        }
        """;

    [Test]
    public async Task AContainerFileWriter_BecomesAvroFileWriter_AndApacheStillReadsTheFile()
    {
        var original = MigrationHarness.Document(ContainerFile);
        var diagnostics = await MigrationHarness.DiagnosticsAsync(original);
        var fixedDocument = await MigrationHarness.FixAllAsync(original);
        var text = await MigrationHarness.TextAsync(fixedDocument);

        await Assert.That(string.Join(" ", diagnostics.Select(d => d.Id))).IsEqualTo("AVROMIG005");
        await Assert.That(text).Contains("using (AvroFileWriter<migration.User> writer = AvroFileWriter.Create<migration.User>(file, migration.User.AvroSharpSchema, migration.User.Write, new AvroFileWriterOptions { Codec = AvroCodec.Deflate, LeaveOpen = true }))");
        await Assert.That(text).Contains("writer.Write(new migration.User { name = \"Ada\"");
        await Assert.That(text).Contains("writer.Flush();");
        await Assert.That(text).Contains("using AvroSharp.Containers;");
        await Assert.That(await MigrationHarness.DiagnosticsAsync(fixedDocument)).IsEmpty();
        await Assert.That(await MigrationHarness.RunAsync(fixedDocument)).IsEqualTo(await MigrationHarness.RunAsync(original));
        await Assert.That(await MigrationHarness.RunAsync(original)).IsEqualTo("deflate Ada:36:1,Bob:41:0");
    }

    [Test]
    public async Task AContainerFileReader_IsReported_ButNotRewritten()
    {
        const string Code = """
            public static class Probe
            {
                public static int Count(System.IO.Stream stream)
                {
                    using var reader = Avro.File.DataFileReader<migration.User>.OpenReader(stream, migration.User._SCHEMA);
                    var count = 0;
                    while (reader.HasNext())
                    {
                        reader.Next();
                        count++;
                    }

                    return count;
                }
            }
            """;

        var document = MigrationHarness.Document(Code);

        await Assert.That((await MigrationHarness.DiagnosticsAsync(document)).Single().Id).IsEqualTo("AVROMIG006");
        await Assert.That(await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(document))).IsEqualTo(Code);
    }

    [Test]
    public async Task AContainerFileWriter_WithDefaults_GetsNoOptions()
    {
        const string Code = """
            public static class Probe
            {
                public static void Write(System.IO.Stream stream, migration.User user)
                {
                    using var writer = Avro.File.DataFileWriter<migration.User>.OpenWriter(new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA), stream);
                    writer.Append(user);
                    writer.Close();
                }
            }
            """;

        var text = await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(MigrationHarness.Document(Code)));

        await Assert.That(text).Contains("using var writer = AvroFileWriter.Create<migration.User>(stream, migration.User.AvroSharpSchema, migration.User.Write);");
        await Assert.That(text).Contains("writer.Write(user);");
        await Assert.That(text).Contains("writer.Dispose();");
    }

    [Test]
    [Arguments("Codec.CreateCodec(Codec.Type.Snappy)", "")]
    [Arguments("Codec.CreateCodec(Codec.Type.Null)", "writer.SetSyncInterval(4096);")]
    [Arguments("Codec.CreateCodec(Codec.Type.Null)", "Keep(writer);")]
    public async Task AContainerFileWriter_InAnotherShape_IsReported_ButNotRewritten(string codec, string use)
    {
        var code = $$"""
            using Avro.File;

            public static class Probe
            {
                public static void Write(System.IO.Stream stream, migration.User user)
                {
                    using var writer = DataFileWriter<migration.User>.OpenWriter(new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA), stream, {{codec}});
                    writer.Append(user);
                    {{use}}
                }

                private static void Keep(IFileWriter<migration.User> writer)
                {
                }
            }
            """;

        var document = MigrationHarness.Document(code);

        await Assert.That((await MigrationHarness.DiagnosticsAsync(document)).Single().Id).IsEqualTo("AVROMIG005");
        await Assert.That(await MigrationHarness.TextAsync(await MigrationHarness.FixAllAsync(document))).IsEqualTo(code);
    }

    // dotnet format applies all of a rule's fixes at once, each computed against the original code; one at a time,
    // each sees the names the earlier ones took. Both must give each write a name of its own, and the same names.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoWritesInOneBlock_GetNamesOfTheirOwn(bool atOnce)
    {
        const string Code = """
            public static class Probe
            {
                public static void Write(migration.User user, migration.User other, System.IO.Stream stream)
                {
                    var avroBytes2 = 1;
                    var writer = new Avro.Specific.SpecificDatumWriter<migration.User>(migration.User._SCHEMA);
                    writer.Write(user, new Avro.IO.BinaryEncoder(stream));
                    writer.Write(other, new Avro.IO.BinaryEncoder(stream));
                    stream.WriteByte((byte)avroBytes2);
                }
            }
            """;

        var document = MigrationHarness.Document(Code);
        var fixedDocument = atOnce ? await MigrationHarness.FixAllAtOnceAsync(document, "AVROMIG003") : await MigrationHarness.FixAllAsync(document);
        var text = await MigrationHarness.TextAsync(fixedDocument);

        await Assert.That(text).Contains("var avroBytes = user.ToAvroBytes();");
        await Assert.That(text).Contains("var avroBytes3 = other.ToAvroBytes();");
        await Assert.That(text).Contains("stream.Write(avroBytes3, 0, avroBytes3.Length);");
        await Assert.That(await MigrationHarness.DiagnosticsAsync(fixedDocument)).IsEmpty();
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
