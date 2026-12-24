using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AvroSharp.Buffers;

namespace AvroSharp.Containers;

/// <summary>
/// Parallel compression (<see cref="AvroFileWriterOptions.MaxDegreeOfParallelism"/>): full blocks are compressed on the
/// thread pool and wait in a queue, in file order. Only the caller's thread touches the stream, when it adds a block or
/// flushes.
/// </summary>
public sealed partial class AvroFileWriter<T>
{
    // The blocks being compressed or waiting to be written, oldest first; null when blocks are compressed inline.
    private readonly Queue<PendingBlock>? _pending;
    private readonly int _maxPending;

    // Buffers of blocks already written, for the next ones.
    private readonly Stack<PooledBufferWriter>? _spare;

    // Hands the buffered objects to a task that compresses them, and continues with an empty buffer.
    private void StartBlock(Queue<PendingBlock> pending)
    {
        var objects = _block;
        var count = _blockCount;
#pragma warning disable CA2000 // The pending block owns it: Recycle or ReleasePending takes it back.
        var compressed = TakeBuffer(objects.WrittenCount + AvroContainerFormat.SyncSize);
#pragma warning restore CA2000
        _block = TakeBuffer(objects.Capacity);
        ClearBlock();
        pending.Enqueue(new PendingBlock(objects, compressed, Task.Run(() => CompressBlock(objects, count, compressed))));
    }

    private PooledBufferWriter TakeBuffer(int capacity) => _spare!.Count > 0 ? _spare.Pop() : new PooledBufferWriter(capacity);

    // Writes the oldest blocks until at most `keep` are left, and any others that are ready. A block whose compression
    // or write fails stays first, so nothing is written after a gap.
    private void WritePending(Queue<PendingBlock> pending, int keep)
    {
        while (pending.Count > keep || (pending.Count > 0 && pending.Peek().Frame.IsCompleted))
        {
#pragma warning disable VSTHRD002 // Waits for work on the thread pool, which this thread runs itself if it hasn't started.
            WriteToStream(pending.Peek().Frame.GetAwaiter().GetResult());
#pragma warning restore VSTHRD002
            Recycle(pending.Dequeue());
        }
    }

    private async ValueTask WritePendingAsync(Queue<PendingBlock> pending, int keep, CancellationToken cancellationToken)
    {
        while (pending.Count > keep || (pending.Count > 0 && pending.Peek().Frame.IsCompleted))
        {
            await WriteToStreamAsync(await pending.Peek().Frame.ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            Recycle(pending.Dequeue());
        }
    }

    private void Recycle(PendingBlock block)
    {
        _spare!.Push(block.Objects);
        _spare.Push(block.Compressed);
    }

    // Blocks are left only when writing failed; each one's buffers go back once its task no longer uses them.
    private void ReleasePending()
    {
        while (_pending is { Count: > 0 })
        {
            var block = _pending.Dequeue();
            _ = block.Frame.ContinueWith(
                task =>
                {
                    _ = task.Exception;
                    block.Objects.Dispose();
                    block.Compressed.Dispose();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        while (_spare is { Count: > 0 })
        {
            _spare.Pop().Dispose();
        }
    }

    /// <summary>A block handed to a task, which compresses <c>Objects</c> into <c>Compressed</c> and frames it there.</summary>
    private sealed class PendingBlock(PooledBufferWriter objects, PooledBufferWriter compressed, Task<ArraySegment<byte>> frame)
    {
        public PooledBufferWriter Objects { get; } = objects;

        public PooledBufferWriter Compressed { get; } = compressed;

        public Task<ArraySegment<byte>> Frame { get; } = frame;
    }
}
