using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace AvroSharp.Containers;

/// <summary>
/// Parallel reading: a background task reads the blocks in order and starts a task per block that decompresses and
/// decodes it. The tasks pass through a channel in file order, and a semaphore bounds how many exist.
/// </summary>
public sealed partial class AvroFileReader<T>
{
    /// <summary>
    /// Reads the remaining objects in file order, decompressing and decoding up to
    /// <paramref name="maxDegreeOfParallelism"/> blocks at the same time on the thread pool while a background task
    /// reads the stream. This helps with files of many blocks, most of all with the slower codecs (xz, bzip2); a file
    /// of a block or two gains nothing.
    /// </summary>
    /// <remarks>
    /// <para>While the enumeration runs, the reader belongs to it: do not call other members. Stopping the enumeration
    /// early stops the background work; the rest of the file is then no longer readable with this reader.</para>
    /// <para>The codec and the function that reads an object are called from several threads at the same time.
    /// AvroSharp's codecs, generated types and the generic model allow that; a codec or a read function of your own
    /// must too.</para>
    /// <para>Memory holds the decoded objects of up to <paramref name="maxDegreeOfParallelism"/> + 1 blocks, where
    /// <see cref="ReadAllPipelinedAsync"/> holds their encoded bytes. An error is reported when the caller reaches the
    /// object it belongs to, after the objects before it.</para>
    /// </remarks>
    /// <param name="maxDegreeOfParallelism">How many blocks may be decoded at the same time, from 1.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <exception cref="AvroDataException">A block is malformed or truncated.</exception>
    public async IAsyncEnumerable<T> ReadAllParallelAsync(int maxDegreeOfParallelism, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);

        // Objects of a block already being read are returned first.
        while (_objectsLeft > 0)
        {
            yield return DecodeNext();
        }

        // Unbounded, because the slots bound it: a block takes one before it is read, and gives it back when the caller
        // starts on its objects.
        var channel = Channel.CreateUnbounded<Task<DecodedBlock>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var slots = new SemaphoreSlim(maxDegreeOfParallelism);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(() => StartBlocksAsync(channel.Writer, slots, stop.Token), CancellationToken.None);
        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var pending))
                {
                    var block = await pending.ConfigureAwait(false);
                    slots.Release();
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var value in block.Values)
                    {
                        yield return value;
                    }

                    block.Error?.Throw();
                }
            }
        }
        finally
        {
            // Nothing may outlive the enumeration: the producer uses the stream, and the tasks the reader's codec.
            await CancelAsync(stop).ConfigureAwait(false);
            await producer.ConfigureAwait(false);
            while (channel.Reader.TryRead(out var unread))
            {
                await unread.ConfigureAwait(false);
            }

            slots.Dispose();
        }
    }

    // Reads the blocks and starts decoding each. Never throws: a failure completes the channel, which hands it to the
    // caller after the blocks before it.
    private async Task StartBlocksAsync(ChannelWriter<Task<DecodedBlock>> writer, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                var (read, count, size) = await ReadRawBlockAsync(cancellationToken).ConfigureAwait(false);
                if (!read)
                {
                    break;
                }

                ConsumeSyncMarker();
                var raw = TakeRaw();
                writer.TryWrite(Task.Run(() => DecodeBlock(raw, count, size, cancellationToken), CancellationToken.None));
            }

            writer.TryComplete();
        }
#pragma warning disable CA1031 // Every failure is handed to the caller, who rethrows it when it reaches this block.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            writer.TryComplete(ex);
        }
    }

    // Decompresses and decodes one block, on a thread of its own. Never throws: the error comes after the objects before it.
    private DecodedBlock DecodeBlock(byte[] raw, long count, int size, CancellationToken cancellationToken)
    {
        // Grown as objects are decoded, not sized from the declared count, which a hostile block can inflate.
        var values = new List<T>();
        try
        {
            var block = OpenBlock(raw, count, size);
            try
            {
                var position = 0;
                for (var i = 0L; i < block.Count && !cancellationToken.IsCancellationRequested; i++)
                {
                    values.Add(Decode(block.Data, ref position, i == block.Count - 1));
                }
            }
            finally
            {
                block.Release();
            }
        }
#pragma warning disable CA1031 // Rethrown to the caller when it reaches the object.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new DecodedBlock(values, ExceptionDispatchInfo.Capture(ex));
        }

        return new DecodedBlock(values, null);
    }

    /// <summary>A block's objects, up to the first that could not be read, and that object's error.</summary>
    private sealed class DecodedBlock(List<T> values, ExceptionDispatchInfo? error)
    {
        public List<T> Values { get; } = values;

        public ExceptionDispatchInfo? Error { get; } = error;
    }
}
