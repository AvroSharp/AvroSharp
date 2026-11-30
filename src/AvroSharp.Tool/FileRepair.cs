using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.IO;

namespace AvroSharp.Tool;

/// <summary>
/// <c>avrosharp file repair</c>: copies the blocks of a damaged file that read whole, and skips the rest up to the next
/// sync marker, as avro-tools repair does. The input is read once, from start to end, holding at most a block at a time,
/// so it can be standard input.
/// </summary>
internal static class FileRepair
{
    // A block decompresses to at most this much, as a reader's default block limit.
    private const int MaxBlockLength = AvroFileReaderOptions.DefaultMaxBlockLength;

    // A block's stored size may exceed what it decompresses to, by a codec's worst case on data that doesn't compress
    // (snappy's is a sixth): a larger size is damage, and isn't read into memory.
    private const int MaxStoredBlockLength = MaxBlockLength + (MaxBlockLength / 4) + (64 * 1024);

    // Objects beyond one per byte that a block may declare: zero-size objects, as a reader allows.
    private const int MaxZeroSizeObjects = 1 << 16;

    // "Obj" and the version byte, which the header starts with.
    private const int MagicLength = 4;

    // A block's count and size: two longs of at most 10 bytes each.
    private const int MaxPrefixLength = 20;

    /// <summary>Writes the readable blocks of <paramref name="input"/> to <paramref name="output"/>, and describes what was kept and skipped.</summary>
    /// <exception cref="AvroDataException">The header is damaged: without it, nothing can be read.</exception>
    public static string Repair(Stream input, Stream output, AvroFileReaderOptions options)
    {
        // The header is read by a reader of the file, which reads ahead; what it read is recorded, so the blocks after
        // the header are read from the recording and then from the rest of the stream.
        var recording = new RecordingStream(input);
        using var file = AvroFileReader.OpenGeneric(recording, options: options);
        var sync = file.SyncMarker.ToArray();
        var recorded = recording.StopRecording();
        var window = new Window(input, recorded.AsSpan(HeaderLength(recorded, sync.Length)));

        var datumReader = GenericDatumReader.Create(file.WriterSchema);
        using var writer = AvroFileWriter.CreateGeneric(output, file.WriterSchema, new AvroFileWriterOptions
        {
            Codec = file.Codec,
            Metadata = FileActions.UserMetadata(file.Metadata),
            LeaveOpen = true,
        });

        long kept = 0;
        long blocks = 0;
        long skipped = 0;
        long regions = 0;
        while (window.Fill(1))
        {
            if (TryReadBlock(window, sync, file.Codec, datumReader, out var values))
            {
                values.ForEach(value => writer.Write(value));
                kept += values.Count;
                blocks++;
                continue;
            }

            // Damaged: skip to just after the next sync marker, where a block may start.
            skipped += window.SkipPast(sync);
            regions++;
        }

        return regions == 0
            ? $"The file is whole: {kept} objects in {blocks} blocks."
            : $"Kept {kept} objects in {blocks} blocks; skipped {regions} damaged {(regions == 1 ? "region" : "regions")} ({skipped} bytes).";
    }

    // The length of the header at the start of data, which the file's reader has checked: the magic, the metadata map
    // and the sync marker.
    private static int HeaderLength(byte[] data, int syncLength)
    {
        var reader = new AvroReader(data.AsSpan(MagicLength));
        for (var count = reader.ReadLong(); count != 0; count = reader.ReadLong())
        {
            if (count < 0)
            {
                count = -count;
                reader.SkipVarint();
            }

            for (var i = 0L; i < count; i++)
            {
                reader.SkipBytes();
                reader.SkipBytes();
            }
        }

        return MagicLength + (int)reader.BytesConsumed + syncLength;
    }

    // A whole block at the window's start: its count and size, its data, the sync marker after it, and every object
    // decoded. Consumed from the window only when it is whole.
    private static bool TryReadBlock(Window window, byte[] sync, AvroCodec codec, GenericDatumReader datumReader, out List<AvroValue> values)
    {
        values = [];
        try
        {
            window.Fill(MaxPrefixLength);
            var prefix = new AvroReader(window.Data);
            var count = prefix.ReadLong();
            var size = prefix.ReadLong();
            var start = (int)prefix.BytesConsumed;

            // A block of no objects is legal when it holds no data.
            if (count < 0 || (count == 0 && size != 0) || size < 0 || size > MaxStoredBlockLength
                || !window.Fill(start + (int)size + sync.Length)
                || !window.Data.Slice(start + (int)size, sync.Length).SequenceEqual(sync))
            {
                return false;
            }

            var objects = new LimitedOutput();
            codec.Decompress(window.Memory.Slice(start, (int)size), objects);
            if (count > (long)objects.WrittenCount + MaxZeroSizeObjects)
            {
                return false;
            }

            var reader = new AvroReader(objects.WrittenSpan);
            for (var i = 0L; i < count; i++)
            {
                values.Add(datumReader.Read(ref reader));
            }

            if (!reader.IsAtEnd)
            {
                return false;
            }

            window.Consume(start + (int)size + sync.Length);
            return true;
        }
        catch (Exception ex) when (ex is AvroException or InvalidDataException or ArgumentException)
        {
            values = [];
            return false;
        }
    }

    /// <summary>The unread part of the input, read from the stream as far as it is needed.</summary>
    private sealed class Window(Stream stream, ReadOnlySpan<byte> start)
    {
        private byte[] _buffer = start.Length == 0 ? new byte[64 * 1024] : start.ToArray();
        private int _start;
        private int _end = start.Length;
        private bool _ended;

        public ReadOnlySpan<byte> Data => _buffer.AsSpan(_start, _end - _start);

        public ReadOnlyMemory<byte> Memory => _buffer.AsMemory(_start, _end - _start);

        /// <summary>Reads until at least <paramref name="count"/> bytes are unread, or the stream ends; whether there are.</summary>
        public bool Fill(int count)
        {
            while (_end - _start < count && !_ended)
            {
                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }

                if (_end == _buffer.Length)
                {
                    Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, count));
                }

                var read = stream.Read(_buffer, _end, _buffer.Length - _end);
                _ended = read == 0;
                _end += read;
            }

            return _end - _start >= count;
        }

        public void Consume(int count) => _start += count;

        /// <summary>Skips past the first sync marker after the first byte, or to the end; the number of bytes skipped.</summary>
        public long SkipPast(byte[] sync)
        {
            long skipped = 1;
            Consume(1);
            while (true)
            {
                var found = Data.IndexOf(sync);
                if (found >= 0)
                {
                    Consume(found + sync.Length);
                    return skipped + found + sync.Length;
                }

                // Not in what is read: all but the bytes a marker could start in are skipped, and more is read.
                var gone = Math.Max(0, _end - _start - (sync.Length - 1));
                Consume(gone);
                skipped += gone;
                if (!Fill(sync.Length + (64 * 1024)) && _end - _start < sync.Length)
                {
                    skipped += _end - _start;
                    Consume(_end - _start);
                    return skipped;
                }
            }
        }
    }

    /// <summary>A stream that keeps a copy of what is read from it, until told to stop.</summary>
    private sealed class RecordingStream(Stream inner) : Stream
    {
        private ArrayBufferWriter<byte>? _recorded = new();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public byte[] StopRecording()
        {
            var recorded = _recorded!.WrittenSpan.ToArray();
            _recorded = null;
            return recorded;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            _recorded?.Write(buffer[..read]);
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>A decompression destination that refuses to grow past <see cref="MaxBlockLength"/>.</summary>
    private sealed class LimitedOutput : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _inner = new();

        public int WrittenCount => _inner.WrittenCount;

        public ReadOnlySpan<byte> WrittenSpan => _inner.WrittenSpan;

        // Every write is counted against the limit, whatever size a codec asks for: the memory handed out ends at it.
        public void Advance(int count)
        {
            Check(count);
            _inner.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Check(Math.Max(sizeHint, 1));
            var memory = _inner.GetMemory(sizeHint);
            return memory[..Math.Min(memory.Length, MaxBlockLength - _inner.WrittenCount)];
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Check(Math.Max(sizeHint, 1));
            var span = _inner.GetSpan(sizeHint);
            return span[..Math.Min(span.Length, MaxBlockLength - _inner.WrittenCount)];
        }

        private void Check(int count)
        {
            if ((long)_inner.WrittenCount + count > MaxBlockLength)
            {
                throw new InvalidDataException($"A block decompresses to more than {MaxBlockLength} bytes.");
            }
        }
    }
}
