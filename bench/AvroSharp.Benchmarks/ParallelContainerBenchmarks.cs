using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Codecs;
using AvroSharp.Containers;
using AvroSharp.Generic;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using AvroSchema = AvroSharp.Schemas.AvroSchema;

namespace AvroSharp.Benchmarks;

/// <summary>
/// Container files on several threads (#303): 50,000 orders with the generic model, on one thread and with 4 and 8
/// blocks at the same time. Apache.Avro's C# library has no equivalent, so these are not gated.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ParallelContainerBenchmarks
{
    private const int Records = 50_000;

    private static readonly AvroFileReaderOptions s_readerOptions = new() { Codecs = AvroCodecs.All };

    private readonly MemoryStream _output = new();
    private AvroSchema _schema = null!;
    private AvroValue[] _records = [];
    private byte[] _file = [];

    [Params("deflate", "zstandard", "xz")]
    public string Codec { get; set; } = "deflate";

    /// <summary>Blocks at the same time; 1 is the sequential reader and writer.</summary>
    [Params(1, 4, 8)]
    public int Degree { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _schema = AvroSchema.Parse(GenericRecordBenchmarks.OrderJson);
        _records = [.. AvroRandomData.Generate(_schema, 42).Take(Records)];
        Write();
        _file = _output.ToArray();
    }

    [Benchmark]
    [BenchmarkCategory("Write", Gate.Ungated)]
    public long Write()
    {
        _output.SetLength(0);
        var codec = string.Equals(Codec, AvroCodecNames.Deflate, StringComparison.Ordinal) ? AvroCodec.Deflate : AvroCodecs.All.Single(c => string.Equals(c.Name, Codec, StringComparison.Ordinal));
        using var writer = AvroFileWriter.CreateGeneric(_output, _schema, new AvroFileWriterOptions { Codec = codec, MaxDegreeOfParallelism = Degree, LeaveOpen = true });
        foreach (var record in _records)
        {
            writer.Write(record);
        }

        writer.Flush();
        return _output.Length;
    }

    [Benchmark]
    [BenchmarkCategory("Read", Gate.Ungated)]
    public async Task<int> ReadAsync()
    {
        var reader = await AvroFileReader.OpenGenericAsync(new MemoryStream(_file, writable: false), options: s_readerOptions).ConfigureAwait(false);
        await using var disposeReader = reader.ConfigureAwait(false);
        var count = 0;
        await foreach (var _ in (Degree == 1 ? reader.ReadAllAsync() : reader.ReadAllParallelAsync(Degree)).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }
}
