using System;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using AvroSharp.Buffers;
using AvroSharp.IO;

namespace AvroSharp.Serialization.Generated;

/// <summary>
/// An array or map that a generated serializer writes with its size (<c>AvroSharpWriteBlockSizes</c>): the serializer
/// writes it to <see cref="CreateWriter"/>, then <see cref="WriteTo"/> writes it again as one sized block. Dispose it
/// to give its buffer back. Not meant to be used directly; it may change with the generator.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types", Justification = "A lease of a buffer that generated code holds in one local; it is never compared.")]
public readonly struct AvroSizedBlock : IDisposable
{
    private readonly PooledBufferWriter _buffer;

    private AvroSizedBlock(PooledBufferWriter buffer) => _buffer = buffer;

    /// <summary>Takes a buffer of the thread's for one array or map.</summary>
    public static AvroSizedBlock Rent() => new(SizedBlocks.Rent());

    /// <summary>Creates the writer the array or map is written to, with its counts.</summary>
    public AvroWriter CreateWriter() => new(_buffer);

    /// <summary>Writes the array or map that <paramref name="inner"/> wrote to <paramref name="writer"/>, with its size.</summary>
    /// <param name="writer">The destination.</param>
    /// <param name="inner">The writer from <see cref="CreateWriter"/>.</param>
    public void WriteTo(ref AvroWriter writer, ref AvroWriter inner)
    {
        inner.Flush();
        SizedBlocks.WriteSized(ref writer, _buffer.WrittenSpan);
    }

    /// <summary>Gives the buffer back to the thread.</summary>
    public void Dispose()
    {
        if (_buffer is not null)
        {
            SizedBlocks.Return(_buffer);
        }
    }
}
