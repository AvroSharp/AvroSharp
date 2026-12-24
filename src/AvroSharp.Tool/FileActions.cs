using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AvroSharp.Codecs;
using AvroSharp.Containers;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>
/// What the <c>file</c> and <c>datum</c> commands do (<see cref="FileCommands"/> and <see cref="DatumCommands"/> define
/// them). Each returns an exit code.
/// </summary>
internal sealed partial class FileActions(ToolConsole console)
{
    /// <summary>A file name that means standard input or output.</summary>
    public const string Standard = "-";

    // Files may use every codec of the specification.
    private static readonly AvroFileReaderOptions s_readerOptions = new() { Codecs = AvroCodecs.All, LeaveOpen = true };

    public int ToJson(string file, bool pretty, string? readerSchemaPath, string? fields, string? filter) => Run(() =>
    {
        var readerSchema = readerSchemaPath is null ? null : ReadSchema(readerSchemaPath);
        var paths = fields is null ? null : FieldSelection.ParsePaths(fields);
        using var input = OpenInput(file);
        using var reader = ValueQuery.Open(input, s_readerOptions, schema => new ValueQuery(readerSchema ?? schema, paths, filter), out var query);
        var json = GenericDatumJsonWriter.Create(query.Write);
        using var lines = new LineBuffer(console.Output);
        foreach (var value in reader.ReadAll().Where(query.Test))
        {
            lines.WriteLine(json.WriteToString(query.Select(value), pretty));
        }
    });

    public int FromJson(string jsonPath, string schemaPath, string outputPath, AvroCodec codec) => Run(() =>
    {
        var schema = ReadSchema(schemaPath);
        var jsonReader = GenericDatumJsonReader.Create(schema);
        using var input = OpenInput(jsonPath);
        using var output = OpenOutput(outputPath);
        using var writer = AvroFileWriter.CreateGeneric(output, schema, new AvroFileWriterOptions { Codec = codec, LeaveOpen = true });
        ReadJsonValues(input, jsonReader, value => writer.Write(value));
    });

    public int ToText(string file, string outputPath) => Run(() =>
    {
        using var input = OpenInput(file);
        using var reader = AvroFileReader.OpenGeneric(input, options: s_readerOptions);
        if (reader.WriterSchema is not { Type: AvroSchemaType.Bytes, LogicalType: null })
        {
            throw new AvroException($"The file's schema is {reader.WriterSchema.ToJson()}, not \"bytes\": totext reads files of lines, as fromtext writes them.");
        }

        using var output = OpenOutput(outputPath);
        // As avro-tools writes them: the platform's line separator.
        var separator = OperatingSystem.IsWindows() ? "\r\n"u8.ToArray() : "\n"u8.ToArray();
        foreach (var value in reader.ReadAll())
        {
            output.Write(value.AsBytes());
            output.Write(separator);
        }
    });

    public int FromText(string textPath, string outputPath, AvroCodec codec) => Run(() =>
    {
        using var input = OpenInput(textPath);
        using var output = OpenOutput(outputPath);
        using var writer = AvroFileWriter.CreateGeneric(output, AvroSchema.Bytes, new AvroFileWriterOptions { Codec = codec, LeaveOpen = true });

        // A line ends at \n, \r or \r\n. Unlike avro-tools, which drops it, a last line without an end is kept.
        var line = new ArrayBufferWriter<byte>();
        var buffer = new byte[64 * 1024];
        var afterReturn = false;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            var span = buffer.AsSpan(0, read);
            while (!span.IsEmpty)
            {
                if (afterReturn && span[0] == (byte)'\n')
                {
                    span = span[1..];
                    afterReturn = false;
                    continue;
                }

                afterReturn = false;
                var end = span.IndexOfAny((byte)'\n', (byte)'\r');
                if (end < 0)
                {
                    line.Write(span);
                    break;
                }

                line.Write(span[..end]);
                writer.Write(line.WrittenSpan.ToArray());
                line.ResetWrittenCount();
                afterReturn = span[end] == (byte)'\r';
                span = span[(end + 1)..];
            }
        }

        if (line.WrittenCount > 0)
        {
            writer.Write(line.WrittenSpan.ToArray());
        }
    });

    public int GetSchema(string file) => Run(() =>
    {
        using var input = OpenInput(file);
        using var reader = AvroFileReader.OpenGeneric(input, options: s_readerOptions);
        console.Output.WriteLine(reader.WriterSchema.ToJson());
    });

    public int GetMeta(string file, string? key) => Run(() =>
    {
        using var input = OpenInput(file);
        using var reader = AvroFileReader.OpenGeneric(input, options: s_readerOptions);
        if (key is null)
        {
            foreach (var entry in reader.Metadata)
            {
                console.Output.WriteLine($"{entry.Key}\t{Encoding.UTF8.GetString(entry.Value.Span)}");
            }
        }
        else if (reader.TryGetMetadataString(key, out var value))
        {
            console.Output.WriteLine(value);
        }
        else
        {
            throw new AvroException($"The header has no '{key}' entry.");
        }
    });

    public int Count(string[] files, string? filter) => Run(() =>
    {
        foreach (var file in files)
        {
            using var input = OpenInput(file);
            var count = filter is null ? CountBlocks(input) : CountMatches(input, filter);

            var text = count.ToString(CultureInfo.InvariantCulture);
            console.Output.WriteLine(files.Length == 1 ? text : $"{file}: {text}");
        }
    });

    private static long CountBlocks(Stream input)
    {
        using var reader = AvroFileReader.OpenGeneric(input, options: s_readerOptions);
        var count = 0L;
        while (reader.TryReadBlock(out var block))
        {
            count += block.Count;
        }

        return count;
    }

    // Only the fields that the filter compares are decoded.
    private static long CountMatches(Stream input, string filter)
    {
        using var reader = ValueQuery.Open(input, s_readerOptions, schema => new ValueQuery(schema, [], filter), out var query);
        return reader.ReadAll().LongCount(query.Test);
    }

    public int Concat(string[] files, string outputPath) => Run(() =>
    {
        using var inputs = new DisposableList<Stream>(files.Select(OpenInput));
        using var output = OpenOutput(outputPath);
        AvroFile.Concat(output, inputs.Items, s_readerOptions);
    });

    public int Cat(string[] files, long offset, long? limit, double sampleRate, string? fields, string? filter, string outputPath, AvroCodec? codec)
    {
        if (offset == 0 && limit is null && sampleRate >= 1 && codec is null && fields is null && filter is null)
        {
            return Concat(files, outputPath);
        }

        return Run(() =>
        {
            var paths = fields is null ? null : FieldSelection.ParsePaths(fields);
            using var inputs = new DisposableList<Stream>(files.Select(OpenInput));

            // The first file's schema decides what is read from all of them.
            ValueQuery? shared = null;
            using var readers = new DisposableList<AvroFileReader<AvroValue>>(inputs.Items.Select(input =>
                ValueQuery.Open(input, s_readerOptions, schema => shared ??= new ValueQuery(schema, paths, filter), out _)));
            var first = readers.Items[0];
            var query = shared!;
            using var output = OpenOutput(outputPath);
            using var writer = AvroFileWriter.CreateGeneric(output, query.Write, new AvroFileWriterOptions
            {
                Codec = codec ?? first.Codec,
                Metadata = UserMetadata(first.Metadata),
                LeaveOpen = true,
            });
            var skip = offset;
            var left = limit ?? long.MaxValue;

            // As avro-tools samples: the first object after the offset is written, then one each time the rate adds up
            // to a whole one.
            var sample = 1.0;
            for (var i = 0; i < files.Length && left > 0; i++)
            {
                RequireSameSchema(readers.Items[i].WriterSchema, first.WriterSchema, files[i]);
                foreach (var value in readers.Items[i].ReadAll().Where(query.Test))
                {
                    if (skip > 0)
                    {
                        skip--;
                        continue;
                    }

                    sample += sampleRate;
                    if (sample < 1)
                    {
                        continue;
                    }

                    sample--;
                    writer.Write(query.Select(value));
                    if (--left == 0)
                    {
                        break;
                    }
                }
            }
        });
    }

    public int Recodec(string file, string outputPath, AvroCodec codec, bool recompress) => Run(() =>
    {
        using var input = OpenInput(file);
        using var reader = AvroFileReader.OpenGeneric(input, options: s_readerOptions);
        using var output = OpenOutput(outputPath);
        using var writer = AvroFileWriter.CreateGeneric(output, reader.WriterSchema, new AvroFileWriterOptions
        {
            Codec = codec,
            Metadata = UserMetadata(reader.Metadata),
            LeaveOpen = true,
        });
        while (reader.TryReadBlock(out var block))
        {
            // A level asks for compression again even with the same codec.
            writer.WriteBlock(block, recompress);
        }
    });

    public int Random(string schemaPath, int count, int? seed, string outputPath, AvroCodec codec) => Run(() =>
    {
        var schema = ReadSchema(schemaPath);
        if (seed is null)
        {
            seed = System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue);
            console.Error.WriteLine($"Seed: {seed.Value.ToString(CultureInfo.InvariantCulture)} (--seed repeats this file)");
        }

        var values = AvroRandomData.Generate(schema, seed.Value);
        using var output = OpenOutput(outputPath);
        using var writer = AvroFileWriter.CreateGeneric(output, schema, new AvroFileWriterOptions { Codec = codec, LeaveOpen = true });
        foreach (var value in values.Take(count))
        {
            writer.Write(value);
        }
    });

    public int Repair(string file, string outputPath) => Run(() =>
    {
        using var input = OpenInput(file);
        using var output = OpenOutput(outputPath);
        var report = FileRepair.Repair(input, output, s_readerOptions);
        console.Error.WriteLine(report);
    });

    /// <summary>
    /// Reads JSON values one after another, separated by whitespace, a value at a time: the text is buffered until it
    /// holds a whole value, which a reader of just that value then reads.
    /// </summary>
    private static void ReadJsonValues(Stream input, GenericDatumJsonReader jsonReader, Action<AvroValue> write)
    {
        var options = new JsonReaderOptions { MaxDepth = (8 * GenericDatumReaderOptions.DefaultMaxDepth) + 64 };
        var text = new JsonText(input);
        for (var number = 1; text.SkipWhitespace(); number++)
        {
            try
            {
                var length = text.NextValueLength(options);
                var reader = new Utf8JsonReader(text.Data[..length], options);
                write(jsonReader.Read(ref reader));
                text.Consume(length);
            }
            catch (Exception ex) when (ex is AvroException or JsonException)
            {
                throw new AvroException($"Value {number}: {ex.Message}", ex);
            }
        }
    }

    /// <summary>JSON text read from a stream as far as it is needed: whitespace, and a whole value at a time.</summary>
    private sealed class JsonText(Stream stream)
    {
        private byte[] _buffer = new byte[64 * 1024];
        private int _start;
        private int _end;
        private bool _ended;
        private bool _started;

        public ReadOnlySpan<byte> Data => _buffer.AsSpan(_start, _end - _start);

        /// <summary>Skips JSON whitespace (and a byte order mark at the start); whether anything is left.</summary>
        public bool SkipWhitespace()
        {
            if (!_started)
            {
                _started = true;
                Fill(3);
                if (Data.StartsWith("\ufeff"u8))
                {
                    _start += 3;
                }
            }

            while (true)
            {
                while (_start < _end && _buffer[_start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                {
                    _start++;
                }

                if (_start < _end)
                {
                    return true;
                }

                if (!Fill(1))
                {
                    return false;
                }
            }
        }

        /// <summary>The length of the value at the start, read from the stream until it is whole.</summary>
        /// <exception cref="JsonException">The value is malformed, or the text ends inside it.</exception>
        public int NextValueLength(JsonReaderOptions options)
        {
            while (true)
            {
                // Until the stream ends, a value that runs to the end of what is read may go on (a number, or an
                // unfinished object): the reader then asks for more.
                var probe = new Utf8JsonReader(Data, _ended, new JsonReaderState(options));
                if (probe.Read() && probe.TrySkip())
                {
                    return (int)probe.BytesConsumed;
                }

                Fill(_end - _start + 1);
            }
        }

        public void Consume(int count) => _start += count;

        // Reads until at least count bytes are unread, or the stream ends; whether there are.
        private bool Fill(int count)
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
                    Array.Resize(ref _buffer, _buffer.Length * 2);
                }

                var read = stream.Read(_buffer, _end, _buffer.Length - _end);
                _ended = read == 0;
                _end += read;
            }

            return _end - _start >= count;
        }
    }

    /// <summary>Disposes the items it holds, all of them, in order.</summary>
    private sealed class DisposableList<T> : IDisposable
        where T : IDisposable
    {
        public DisposableList(IEnumerable<T> items)
        {
            try
            {
                foreach (var item in items)
                {
                    Items.Add(item);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public List<T> Items { get; } = [];

        public void Dispose() => Items.ForEach(item => item.Dispose());
    }

    /// <summary>The entries an application added: the avro.* ones belong to the writer.</summary>
    internal static Dictionary<string, ReadOnlyMemory<byte>>? UserMetadata(IReadOnlyDictionary<string, ReadOnlyMemory<byte>> metadata)
    {
        var user = metadata
            .Where(e => !e.Key.StartsWith("avro.", StringComparison.Ordinal))
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        return user.Count == 0 ? null : user;
    }

    private static void RequireSameSchema(AvroSchema schema, AvroSchema expected, string file)
    {
        if (!string.Equals(schema.CanonicalForm, expected.CanonicalForm, StringComparison.Ordinal))
        {
            throw new AvroException($"'{file}' has the schema {schema.CanonicalForm}, not the first file's {expected.CanonicalForm}.");
        }
    }

    private static AvroSchema ReadSchema(string path) => AvroSchema.Parse(File.ReadAllText(path));

    /// <summary>Runs a command, reporting the failures of its input and output as errors.</summary>
    private int Run(Action action)
    {
        try
        {
            action();
            CommitOutputs();
            return Cli.Success;
        }
        catch (AvroSchemaException ex)
        {
            Diagnostics.Error(console.Error, $"Invalid schema: {ex.Message}");
        }
        catch (Exception ex) when (ex is AvroException or IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            Diagnostics.Error(console.Error, ex.Message);
        }

        DiscardOutputs();
        return Cli.Failure;
    }

    // The files a command writes, each first as a temporary file beside it: an existing file, or the input itself
    // (repair x.avro -o x.avro), is replaced only when the command succeeds.
    private readonly List<(string Temporary, string Path)> _outputs = [];

    private void CommitOutputs()
    {
        foreach (var (temporary, path) in _outputs)
        {
            File.Move(temporary, path, overwrite: true);
        }

        _outputs.Clear();
    }

    private void DiscardOutputs()
    {
        foreach (var (temporary, _) in _outputs)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left behind; the error already reported is the command's.
            }
        }

        _outputs.Clear();
    }

    // Standard input is read as it comes: every command reads its inputs once, from the start.
    private Stream OpenInput(string path)
    {
        if (string.Equals(path, Standard, StringComparison.Ordinal))
        {
            return console.OpenStandardInput();
        }

        return File.OpenRead(path);
    }

    private Stream OpenOutput(string path)
    {
        if (string.Equals(path, Standard, StringComparison.Ordinal))
        {
            return console.OpenStandardOutput();
        }

        var full = Path.GetFullPath(path);
        var temporary = Path.Join(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        var stream = File.Create(temporary);
        _outputs.Add((temporary, full));
        return stream;
    }
}
