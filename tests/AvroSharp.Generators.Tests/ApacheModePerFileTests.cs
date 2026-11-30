using System;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary>
/// Per-file settings (#18) that mix the Apache.Avro compatibility mode with native types and raw logical types: which
/// generated types Apache.Avro's SpecificDatumWriter and SpecificDatumReader accept (#254). docs/code-generation.md
/// states the rule these tests check.
/// </summary>
public class ApacheModePerFileTests
{
    private const string Schemas = """
        [
          {"type":"record","name":"Moment","namespace":"mix","fields":[{"name":"day","type":{"type":"int","logicalType":"date"}}]},
          {"type":"enum","name":"Color","namespace":"mix","symbols":["RED","GREEN"]},
          {"type":"fixed","name":"Hash","namespace":"mix","size":4},
          {"type":"record","name":"Stamp","namespace":"mix","fields":[{"name":"day","type":{"type":"int","logicalType":"date"}}]},
          {"type":"record","name":"HoldsRecord","namespace":"mix","fields":[{"name":"moment","type":"Moment"}]},
          {"type":"record","name":"HoldsEnum","namespace":"mix","fields":[{"name":"color","type":"Color"}]},
          {"type":"record","name":"HoldsFixed","namespace":"mix","fields":[{"name":"hash","type":"Hash"}]},
          {"type":"record","name":"HoldsApache","namespace":"mix","fields":[{"name":"stamp","type":"Stamp"},{"name":"when","type":{"type":"long","logicalType":"timestamp-millis"}}]}
        ]
        """;

    private static readonly string[] s_net10 =
        ["NET", "NETCOREAPP", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER", "NET7_0_OR_GREATER", "NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NET10_0_OR_GREATER"];

    // Through Apache.Avro's specific writer and reader: "ok", or the exception's type.
    private const string Use = """
        using System;
        using System.IO;

        public static class Use
        {
            public static string Apache<T>(T value, Func<T, byte[]> ours)
                where T : Avro.Specific.ISpecificRecord
            {
                string write;
                try
                {
                    var stream = new MemoryStream();
                    new Avro.Specific.SpecificDatumWriter<T>(value.Schema).Write(value, new Avro.IO.BinaryEncoder(stream));
                    write = "ok";
                }
                catch (Exception ex)
                {
                    write = ex.GetType().Name;
                }

                string read;
                try
                {
                    var bytes = ours(value);
                    new Avro.Specific.SpecificDatumReader<T>(value.Schema, value.Schema).Read(default!, new Avro.IO.BinaryDecoder(new MemoryStream(bytes)));
                    read = "ok";
                }
                catch (Exception ex)
                {
                    read = ex.GetType().Name;
                }

                return $"write {write}, read {read}";
            }

            public static string[] Run() =>
            [
                Apache(new mix.HoldsApache { stamp = new mix.Stamp { day = new DateTime(2026, 11, 30) }, when = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc) }, v => v.ToAvroBytes()),
                Apache(new mix.HoldsRecord { moment = new mix.Moment { Day = new DateOnly(2026, 11, 30) } }, v => v.ToAvroBytes()),
                Apache(new mix.HoldsEnum { color = mix.Color.GREEN }, v => v.ToAvroBytes()),
                Apache(new mix.HoldsFixed { hash = new mix.Hash(new byte[4]) }, v => v.ToAvroBytes()),
            ];
        }
        """;

    [Test]
    public async Task ApacheReaders_AcceptAType_OnlyWhenEveryTypeItReaches_IsInTheMode_EnumsExcepted()
    {
        // The Holds* and Stamp files are in the mode; Moment, Color and Hash native. HoldsApache's file also asks for raw
        // logical types, which the mode overrides.
        var apache = new CodeGenOptions { ApacheCompatible = true, LogicalTypes = LogicalTypeMapping.Raw };
        var (types, results) = CompileAndRun(apache, schema => schema.Name.Name is "Moment" or "Color" or "Hash" ? CodeGenOptions.Default : apache);

        await Assert.That(results[0]).IsEqualTo("write ok, read ok");
        await Assert.That(types.GetType("mix.HoldsApache")!.GetProperty("when")!.PropertyType).IsEqualTo(typeof(DateTime));
        await Assert.That(types.GetType("mix.Stamp")!.GetProperty("day")!.PropertyType).IsEqualTo(typeof(DateTime));
        // A native record or fixed fails both ways (with whichever exception Apache.Avro throws on a type it can't use).
        await Assert.That(results[1]).DoesNotContain("ok");
        await Assert.That(results[2]).IsEqualTo("write ok, read ok");
        await Assert.That(results[3]).DoesNotContain("ok");
    }

    private static (System.Reflection.Assembly Types, string[] Results) CompileAndRun(CodeGenOptions project, Func<NamedSchema, CodeGenOptions?> optionsOf)
    {
        var union = (UnionSchema)AvroSchema.Parse(Schemas);
        var named = union.Branches.Cast<NamedSchema>().ToList();
        var sources = CSharpCodeGenerator.Generate(named, project, optionsOf);
        var compilation = GeneratorHarness.CreateCompilation(true, true, LanguageVersion.Latest, s_net10, [.. sources.Select(s => s.Text), Use]);
        using var image = new System.IO.MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }

        var assembly = System.Reflection.Assembly.Load(image.ToArray());
        return (assembly, (string[])assembly.GetType("Use")!.GetMethod("Run")!.Invoke(null, null)!);
    }
}
