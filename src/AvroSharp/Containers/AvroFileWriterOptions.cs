using System;
using System.Collections.Generic;

namespace AvroSharp.Containers;

/// <summary>Options for <see cref="AvroFileWriter{T}"/>.</summary>
/// <seealso cref="AvroFileWriter"/>
/// <seealso cref="AvroFileReaderOptions"/>
/// <seealso cref="AvroCodec"/>
public sealed class AvroFileWriterOptions
{
    /// <summary>Gets the default options.</summary>
    public static AvroFileWriterOptions Default { get; } = new();

    /// <summary>The default <see cref="SyncInterval"/>: 64 KiB.</summary>
    public const int DefaultSyncInterval = 64 * 1024;

    /// <summary>Gets the codec that compresses each block. The default is <see cref="AvroCodec.Null"/>.</summary>
    public AvroCodec Codec { get; init; } = AvroCodec.Null;

    /// <summary>
    /// Gets the approximate size of a block before compression: a block is written once its encoded objects
    /// reach this many bytes. The default is <see cref="DefaultSyncInterval"/>.
    /// </summary>
    public int SyncInterval
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = DefaultSyncInterval;

    /// <summary>
    /// Gets how many blocks may be compressed at the same time, on the thread pool. The default, 1, compresses each block
    /// on the thread that writes. The file is the same either way; the null codec has nothing to compress, so it ignores
    /// this.
    /// </summary>
    /// <remarks>
    /// <para>Above 1, a full block may reach the stream during a later call: <see cref="AvroFileWriter{T}.Sync"/>,
    /// <see cref="AvroFileWriter{T}.Flush"/> and disposing the writer wait for every block, and report a block that could
    /// not be compressed or written if no earlier call did. Only the calling thread writes to the stream. Memory holds up
    /// to this many blocks more.</para>
    /// <para>AvroSharp's codecs can be used from several threads at the same time; a codec of your own must allow it too.</para>
    /// </remarks>
    public int MaxDegreeOfParallelism
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            field = value;
        }
    } = 1;

    /// <summary>
    /// Gets the application metadata written to the file header. Keys beginning with <c>avro.</c> are reserved by the
    /// specification and rejected; strings are conventionally stored as UTF-8.
    /// </summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? Metadata { get; init; }

    /// <summary>Gets whether disposing the writer leaves the stream open. The default is <see langword="false"/>.</summary>
    public bool LeaveOpen { get; init; }
}
