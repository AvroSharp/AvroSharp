using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tests.Containers;

/// <summary>Blocks decoded and compressed on several threads (#303): ReadAllParallelAsync and MaxDegreeOfParallelism.</summary>
public class ContainerParallelTests
{
    public static IEnumerable<(bool Deflate, int Degree)> Cases() => [(false, 1), (false, 4), (true, 1), (true, 2), (true, 8)];

    [Test]
    [MethodDataSource(nameof(Cases))]
    public async Task ParallelReading_ReturnsTheObjectsInOrder(bool deflate, int degree)
    {
        var rows = ContainerFileTests.Rows(2000);
        var file = ContainerFileTests.WriteFile(rows, new AvroFileWriterOptions { SyncInterval = 256, Codec = deflate ? AvroCodec.Deflate : AvroCodec.Null });
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(file));
        reader.TryRead(out var first);

        var read = await ReadAsync(reader, degree);

        await Assert.That(new[] { first }.Concat(read).SequenceEqual(rows)).IsTrue();
        await Assert.That(reader.TryRead(out _)).IsFalse();
    }

    [Test]
    public async Task ParallelReading_OfAFileWithoutBlocks_ReturnsNothing()
    {
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(ContainerFileTests.WriteFile([], AvroFileWriterOptions.Default)));

        await Assert.That(await ReadAsync(reader, 4)).IsEmpty();
    }

    /// <summary>The objects before a damaged one are returned, as sequential reading does, and then the same error.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnError_ComesAfterTheObjectsBeforeIt(bool damageSyncMarker)
    {
        var file = ContainerFileTests.WriteFile(ContainerFileTests.Rows(300), new AvroFileWriterOptions { SyncInterval = 256 });
        // The last sync marker, or the end of the array in the last block's last object.
        file[damageSyncMarker ? ^1 : ^17] ^= 0xFF;

        var expected = new List<AvroValue>();
        using var sequential = AvroFileReader.OpenGeneric(new MemoryStream(file));
        var expectedError = Assert.Throws<AvroDataException>(() =>
        {
            foreach (var value in sequential.ReadAll())
            {
                expected.Add(value);
            }
        });

        using var parallel = AvroFileReader.OpenGeneric(new MemoryStream(file));
        var read = new List<AvroValue>();
        var error = await Assert.ThrowsAsync<AvroDataException>(async () =>
        {
            await foreach (var value in parallel.ReadAllParallelAsync(4))
            {
                read.Add(value);
            }
        });

        await Assert.That(read.Count).IsGreaterThan(0);
        await Assert.That(read.SequenceEqual(expected)).IsTrue();
        await Assert.That(error!.Message).IsEqualTo(expectedError!.Message);
    }

    [Test]
    public async Task AtMostTheGivenNumberOfBlocks_IsDecompressedAtOnce()
    {
        const int Degree = 3;
        var file = ContainerFileTests.WriteFile(ContainerFileTests.Rows(1000), new AvroFileWriterOptions { SyncInterval = 256, Codec = new SlowCodec() });
        var codec = new SlowCodec();
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(file), options: new AvroFileReaderOptions { Codecs = [codec] });

        var read = await ReadAsync(reader, Degree);

        await Assert.That(read.Count).IsEqualTo(1000);
        await Assert.That(codec.MostAtOnce).IsLessThanOrEqualTo(Degree);
        await Assert.That(codec.Running).IsEqualTo(0);
    }

    [Test]
    public async Task StoppingEarly_LeavesNothingRunning()
    {
        var file = ContainerFileTests.WriteFile(ContainerFileTests.Rows(1000), new AvroFileWriterOptions { SyncInterval = 128, Codec = new SlowCodec() });
        var codec = new SlowCodec();
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(file), options: new AvroFileReaderOptions { Codecs = [codec] });

        await foreach (var _ in reader.ReadAllParallelAsync(4))
        {
            break;
        }

        var calls = codec.Calls;
        await Assert.That(codec.Running).IsEqualTo(0);
        await Task.Delay(50);
        await Assert.That(codec.Calls).IsEqualTo(calls);
        await Assert.That(calls).IsLessThanOrEqualTo(6);
    }

    [Test]
    public async Task Cancellation_StopsReading()
    {
        var file = ContainerFileTests.WriteFile(ContainerFileTests.Rows(2000), new AvroFileWriterOptions { SyncInterval = 128 });
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(file));
        using var cancel = new CancellationTokenSource();

        var read = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in reader.ReadAllParallelAsync(4, cancel.Token))
            {
                if (++read == 10)
                {
                    await cancel.CancelAsync();
                }
            }
        });

        await Assert.That(read).IsGreaterThanOrEqualTo(10);
        await Assert.That(read).IsLessThan(2000);
    }

    [Test]
    public async Task TheDegree_MustBePositive()
    {
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(ContainerFileTests.WriteFile([], AvroFileWriterOptions.Default)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReadAsync(reader, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AvroFileWriterOptions { MaxDegreeOfParallelism = 0 });
    }

    /// <summary>The same blocks as the sequential writer's, byte for byte but for the random sync marker.</summary>
    [Test]
    [Arguments(2, false)]
    [Arguments(8, false)]
    [Arguments(8, true)]
    public async Task ParallelWriting_WritesTheSameFile(int degree, bool async)
    {
        var rows = ContainerFileTests.Rows(2000);
        var expected = ContainerFileTests.WriteFile(rows, new AvroFileWriterOptions { SyncInterval = 256, Codec = AvroCodec.Deflate });

        using var stream = new MemoryStream();
        var options = new AvroFileWriterOptions { SyncInterval = 256, Codec = AvroCodec.Deflate, MaxDegreeOfParallelism = degree };
        var writer = AvroFileWriter.CreateGeneric(stream, Schema(), options);
        foreach (var row in rows)
        {
            if (async)
            {
                await writer.WriteAsync(row);
            }
            else
            {
                writer.Write(row);
            }
        }

        if (async)
        {
            await writer.DisposeAsync();
        }
        else
        {
            writer.Dispose();
        }

        await Assert.That(WithoutSync(stream.ToArray()).SequenceEqual(WithoutSync(expected))).IsTrue();
    }

    /// <summary>Sync writes every block handed over before it, so its position starts a block and what follows reads.</summary>
    [Test]
    public async Task Sync_WaitsForTheBlocksBeforeIt()
    {
        var rows = ContainerFileTests.Rows(600);
        using var stream = new MemoryStream();
        long position;
        using (var writer = AvroFileWriter.CreateGeneric(stream, Schema(), new AvroFileWriterOptions { SyncInterval = 256, Codec = new SlowCodec(), MaxDegreeOfParallelism = 4, LeaveOpen = true }))
        {
            rows.Take(400).ToList().ForEach(writer.Write);
            position = writer.Sync();
            await Assert.That(stream.Length).IsEqualTo(position);
            rows.Skip(400).ToList().ForEach(writer.Write);
        }

        stream.Position = 0;
        using var reader = AvroFileReader.OpenGeneric(stream, options: new AvroFileReaderOptions { Codecs = [new SlowCodec()] });
        reader.Seek(position);
        await Assert.That(reader.ReadAll().SequenceEqual(rows.Skip(400))).IsTrue();
    }

    /// <summary>After a failed write to the stream, the block is still first in line: nothing is lost or reordered.</summary>
    [Test]
    public async Task AFailedStreamWrite_KeepsTheBlocks()
    {
        var rows = ContainerFileTests.Rows(500);
        using var stream = new FailingStream();
        using (var writer = AvroFileWriter.CreateGeneric(stream, Schema(), new AvroFileWriterOptions { SyncInterval = 256, Codec = AvroCodec.Deflate, MaxDegreeOfParallelism = 3, LeaveOpen = true }))
        {
            rows.ForEach(writer.Write);
            writer.Write(rows[0]);
            stream.Fail = true;
            Assert.Throws<IOException>(() => writer.Flush());
            stream.Fail = false;
        }

        stream.Position = 0;
        using var reader = AvroFileReader.OpenGeneric(stream);
        await Assert.That(reader.ReadAll().SequenceEqual(rows.Append(rows[0]))).IsTrue();
    }

    [Test]
    public async Task ACompressionError_IsThrown_AndNothingAfterItIsWritten()
    {
        using var stream = new MemoryStream();
#pragma warning disable CA2000 // Disposed below, where it throws.
        var writer = AvroFileWriter.CreateGeneric(stream, Schema(), new AvroFileWriterOptions { SyncInterval = 256, Codec = new SlowCodec(failAt: 3), MaxDegreeOfParallelism = 2, LeaveOpen = true });
#pragma warning restore CA2000
        var rows = ContainerFileTests.Rows(500);

        var error = Assert.Throws<InvalidOperationException>(() => rows.ForEach(writer.Write));
        Assert.Throws<InvalidOperationException>(writer.Dispose);

        await Assert.That(error!.Message).IsEqualTo("Block 3.");
        stream.Position = 0;
        using var reader = AvroFileReader.OpenGeneric(stream, options: new AvroFileReaderOptions { Codecs = [new SlowCodec()] });
        var read = reader.ReadAll().ToList();
        await Assert.That(read.Count).IsGreaterThan(0);
        await Assert.That(read.SequenceEqual(rows.Take(read.Count))).IsTrue();
    }

    private static AvroSchema Schema()
    {
        using var reader = AvroFileReader.OpenGeneric(new MemoryStream(ContainerFileTests.WriteFile([], AvroFileWriterOptions.Default)));
        return reader.WriterSchema;
    }

    private static async Task<List<AvroValue>> ReadAsync(AvroFileReader<AvroValue> reader, int degree)
    {
        var read = new List<AvroValue>();
        await foreach (var value in reader.ReadAllParallelAsync(degree))
        {
            read.Add(value);
        }

        return read;
    }

    private static byte[] WithoutSync(byte[] file)
    {
        var sync = file.AsSpan(file.Length - 16).ToArray();
        for (var at = file.AsSpan().IndexOf(sync); at >= 0; at = file.AsSpan().IndexOf(sync))
        {
            file.AsSpan(at, 16).Clear();
        }

        return file;
    }

    /// <summary>Copies the bytes after a short wait, counting its calls and how many run at the same time.</summary>
    private sealed class SlowCodec(int failAt = 0) : AvroCodec
    {
        private int _calls;
        private int _running;
        private int _mostAtOnce;

        public int Calls => Volatile.Read(ref _calls);

        public int Running => Volatile.Read(ref _running);

        public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

        public override string Name => "slow";

        public override void Compress(ReadOnlyMemory<byte> source, IBufferWriter<byte> destination)
        {
            if (Interlocked.Increment(ref _calls) == failAt)
            {
                throw new InvalidOperationException($"Block {failAt}.");
            }

            destination.Write(source.Span);
        }

        public override void Decompress(ReadOnlyMemory<byte> source, IBufferWriter<byte> destination)
        {
            Interlocked.Increment(ref _calls);
            var running = Interlocked.Increment(ref _running);
            int most;
            while ((most = MostAtOnce) < running && Interlocked.CompareExchange(ref _mostAtOnce, running, most) != most)
            {
            }

            Thread.Sleep(1);
            destination.Write(source.Span);
            Interlocked.Decrement(ref _running);
        }
    }

    private sealed class FailingStream : MemoryStream
    {
        public bool Fail { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Fail)
            {
                throw new IOException("Disk full.");
            }

            base.Write(buffer, offset, count);
        }
    }
}
