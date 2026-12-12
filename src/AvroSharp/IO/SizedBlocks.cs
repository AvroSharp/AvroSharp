using System;
using System.Collections.Generic;
using AvroSharp.Buffers;

namespace AvroSharp.IO;

/// <summary>
/// Arrays and maps written with their sizes (#269): the counted encoding goes into a buffer of the thread's, then is
/// written again as one sized block. Used by the generic writer and by generated serializers.
/// </summary>
internal static class SizedBlocks
{
    // Buffers kept for the next value: one per nesting level on each thread, up to this size each.
    private const int KeptCapacity = 1 << 20;

    [ThreadStatic]
    private static Stack<PooledBufferWriter>? t_buffers;

    public static PooledBufferWriter Rent() => t_buffers is { Count: > 0 } buffers ? buffers.Pop() : new PooledBufferWriter();

    /// <summary>Gives a buffer back: kept for the next value on this thread, unless it grew large.</summary>
    public static void Return(PooledBufferWriter buffer)
    {
        if (buffer.Capacity > KeptCapacity)
        {
            buffer.Dispose();
            return;
        }

        buffer.Clear();
        (t_buffers ??= new Stack<PooledBufferWriter>()).Push(buffer);
    }

    /// <summary>
    /// Writes a counted array or map encoding (a count and the items then a 0, or a lone 0 when there are no items) as
    /// one sized block, as Java's BlockingDirectBinaryEncoder writes it.
    /// </summary>
    public static void WriteSized(ref AvroWriter writer, ReadOnlySpan<byte> counted)
    {
        var reader = new AvroReader(counted);
        var count = reader.ReadLong();
        if (count != 0)
        {
            var start = counted.Length - (int)reader.BytesRemaining;
            writer.WriteSizedBlock(count, counted[start..^1]);
        }

        writer.WriteBlockEnd();
    }
}
