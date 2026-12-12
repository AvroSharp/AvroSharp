using System;
using System.Linq;
using AvroSharp.Generic;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using AvroSchema = AvroSharp.Schemas.AvroSchema;
using RecordSchema = AvroSharp.Schemas.RecordSchema;

namespace AvroSharp.Benchmarks;

/// <summary>
/// #269's open question, measured before anything is built: how much faster does a reader whose schema drops an
/// array field read the record when the array was written in sized blocks (a negative count and a byte size, as Java's
/// BlockingBinaryEncoder writes them), which it skips without decoding, than when it was written with plain counts?
/// The sized encoding is made here by hand from the plain one; AvroSharp has no writer for it yet.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory, BenchmarkLogicalGroupRule.ByParams)]
[CategoriesColumn]
public class BlockSkipBenchmarks
{
    private const string Writer = """
        {"type":"record","name":"Event","namespace":"bench.blocks","fields":[
          {"name":"id","type":"long"},
          {"name":"items","type":{"type":"array","items":{"type":"record","name":"Item","fields":[
            {"name":"sku","type":"string"},{"name":"quantity","type":"int"},{"name":"price","type":"double"},{"name":"tags","type":{"type":"array","items":"string"}}]}}},
          {"name":"source","type":"string"}
        ]}
        """;

    // The projection: the reader doesn't want the items.
    private const string Reader = """
        {"type":"record","name":"Event","namespace":"bench.blocks","fields":[{"name":"id","type":"long"},{"name":"source","type":"string"}]}
        """;

    private GenericDatumReader _projection = null!;
    private GenericDatumReader _full = null!;
    private byte[] _plain = [];
    private byte[] _sized = [];

    [Params(10, 100, 1000)]
    public int Items { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var writer = (RecordSchema)AvroSchema.Parse(Writer);
        var item = (RecordSchema)((Schemas.ArraySchema)writer.GetField("items").Schema).Items;
        var items = Enumerable.Range(0, Items).Select(i => (AvroValue)new GenericRecord(item)
        {
            ["sku"] = $"SKU-{i:D6}",
            ["quantity"] = i % 7,
            ["price"] = i * 1.25,
            ["tags"] = AvroValue.FromArray([(AvroValue)"blue", (AvroValue)"sale"]),
        }).ToList();

        const long Id = 1_234_567;
        const string Source = "checkout";
        _plain = GenericDatumWriter.Create(writer).WriteToArray(new GenericRecord(writer)
        {
            ["id"] = Id,
            ["items"] = AvroValue.FromArray(items),
            ["source"] = Source,
        });

        // The same record with the items in one sized block: id, -count, byte size, the items, 0, source.
        var itemWriter = GenericDatumWriter.Create(item);
        var itemBytes = items.SelectMany(value => itemWriter.WriteToArray(value)).ToArray();
        var longWriter = GenericDatumWriter.Create(AvroSchema.Parse("\"long\""));
        var stringWriter = GenericDatumWriter.Create(AvroSchema.Parse("\"string\""));
        _sized =
        [
            .. longWriter.WriteToArray(Id),
            .. longWriter.WriteToArray(-(long)Items),
            .. longWriter.WriteToArray(itemBytes.LongLength),
            .. itemBytes,
            0,
            .. stringWriter.WriteToArray(Source),
        ];

        _projection = GenericDatumReader.Create(writer, AvroSchema.Parse(Reader));
        _full = GenericDatumReader.Create(writer);

        // Both encodings must read to the same values before their times mean anything.
        var reader = AvroSchema.Parse(Reader);
        var projected = GenericDatumWriter.Create(reader).WriteToArray(_projection.Read(_plain));
        if (!projected.AsSpan().SequenceEqual(GenericDatumWriter.Create(reader).WriteToArray(_projection.Read(_sized)))
            || !GenericDatumWriter.Create(writer).WriteToArray(_full.Read(_sized)).AsSpan().SequenceEqual(_plain))
        {
            throw new InvalidOperationException("The plain and sized encodings read differently.");
        }
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Projection")]
    public AvroValue Projection_PlainCounts() => _projection.Read(_plain);

    [Benchmark]
    [BenchmarkCategory("Projection")]
    public AvroValue Projection_SizedBlocks() => _projection.Read(_sized);

    // Reading everything: what a sized block costs a reader that wants the items (one more varint per block).
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Full")]
    public AvroValue Full_PlainCounts() => _full.Read(_plain);

    [Benchmark]
    [BenchmarkCategory("Full")]
    public AvroValue Full_SizedBlocks() => _full.Read(_sized);
}
