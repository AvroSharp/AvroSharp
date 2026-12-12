using System;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.CodeGen;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary>
/// <see cref="CodeGenOptions.WriteBlockSizes"/> (#269): generated serializers write arrays and maps with their sizes,
/// byte for byte as the generic writer with <c>WriteBlockSizes</c> does, and read them back.
/// </summary>
public class BlockSizeCodeGenTests
{
    private const string Schema = """
        {"type":"record","name":"Event","namespace":"sized","fields":[
          {"name":"id","type":"long"},
          {"name":"numbers","type":{"type":"array","items":"int"}},
          {"name":"names","type":{"type":"array","items":"string"}},
          {"name":"nested","type":{"type":"array","items":{"type":"array","items":"long"}}},
          {"name":"items","type":{"type":"array","items":{"type":"record","name":"Item","fields":[
            {"name":"sku","type":"string"},
            {"name":"tags","type":{"type":"map","values":{"type":"array","items":"double"}}}]}}},
          {"name":"scores","type":{"type":"map","values":"double"}},
          {"name":"maybe","type":["null",{"type":"array","items":"boolean"}],"default":null},
          {"name":"choice","type":["null","string",{"type":"map","values":"int"}],"default":null}
        ]}
        """;

    private const string Use = """
        public static class Use
        {
            public static byte[] RoundTrip(byte[] bytes) => sized.Event.FromAvroBytes(bytes).ToAvroBytes();
        }
        """;

    private static readonly GenericDatumWriterOptions s_sized = new() { WriteBlockSizes = true };

    [Test]
    [Arguments(LanguageVersion.Latest)]
    [Arguments(LanguageVersion.CSharp8)]
    public async Task GeneratedSerializers_WriteTheGenericWritersSizedBlocks(LanguageVersion language)
    {
        var schema = AvroSchema.Parse(Schema);
        var options = new CodeGenOptions
        {
            WriteBlockSizes = true,
            LanguageVersion = language == LanguageVersion.Latest ? 14 : 8,
            TargetHasDateOnly = language == LanguageVersion.Latest,
        };
        var sources = CSharpCodeGenerator.Generate([schema], options);
        var assembly = Emit(GeneratorHarness.CreateCompilation(true, false, language, language == LanguageVersion.Latest ? ConverterTests.s_net10 : [], [.. sources.Select(s => s.Text), Use]));
        var plain = GenericDatumWriter.Create(schema);
        var sized = GenericDatumWriter.Create(schema, s_sized);
        var roundTrip = assembly.GetType("Use")!.GetMethod("RoundTrip")!;

        foreach (var value in AvroRandomData.Generate(schema, seed: 269).Take(40))
        {
            // The generated reader takes either encoding; its writer writes the sized one.
            var expected = sized.WriteToArray(value);
            await Assert.That((byte[])roundTrip.Invoke(null, [plain.WriteToArray(value)])!).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That((byte[])roundTrip.Invoke(null, [expected])!).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task TheMSBuildProperty_TurnsItOn()
    {
        var (sources, generatorDiagnostics, compileDiagnostics) = GeneratorHarness.RunWithProperties(
            [("event.avsc", Schema)],
            new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpWriteBlockSizes"] = "true" });

        await Assert.That(generatorDiagnostics).IsEmpty();
        await Assert.That(compileDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
        await Assert.That(sources.Any(s => s.SourceText.ToString().Contains("AvroSizedBlock.Rent()", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task WithoutTheOption_NothingIsSized()
    {
        var code = string.Concat(CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions()).Select(s => s.Text));

        await Assert.That(code).DoesNotContain("AvroSizedBlock");
    }

    [Test]
    public async Task BeforeCSharp8_IsAnError()
    {
        var ex = Assert.Throws<ArgumentException>(() => CSharpCodeGenerator.Generate([AvroSchema.Parse(Schema)], new CodeGenOptions { WriteBlockSizes = true, LanguageVersion = 7, NullableAnnotations = false }));

        await Assert.That(ex.Message).Contains("WriteBlockSizes needs C# 8 or later");
    }

    private static System.Reflection.Assembly Emit(CSharpCompilation compilation)
    {
        using var image = new System.IO.MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success || emitted.Diagnostics.Any(d => d.Severity >= DiagnosticSeverity.Warning))
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning)));
        }

        return System.Reflection.Assembly.Load(image.ToArray());
    }
}
