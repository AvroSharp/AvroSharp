using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using AvroSharp.Generic;
using AvroSharp.IO;
using AvroSharp.Messages;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>What the <c>datum</c> commands do (<see cref="DatumCommands"/> defines them).</summary>
internal sealed partial class FileActions
{
    public const string NoFraming = "none";
    public const string SingleObjectFraming = "single-object";
    public const string ConfluentFraming = "confluent";

    /// <summary>The header each message starts with.</summary>
    internal enum Framing
    {
        None,
        SingleObject,
        Confluent,
    }

    public static Framing ParseFraming(string name) =>
        string.Equals(name, SingleObjectFraming, StringComparison.Ordinal) ? Framing.SingleObject
        : string.Equals(name, ConfluentFraming, StringComparison.Ordinal) ? Framing.Confluent
        : Framing.None;

    public int DatumToJson(string inputPath, DatumSchema schemaSource, bool pretty, Framing framing) => Run(() =>
    {
        var schema = ReadSchema(schemaSource);
        var reader = GenericDatumReader.Create(schema);
        var json = GenericDatumJsonWriter.Create(schema);
        var buffer = new ArrayBufferWriter<byte>();
        using (var input = OpenInput(inputPath))
        {
            int read;
            while ((read = input.Read(buffer.GetSpan(64 * 1024))) > 0)
            {
                buffer.Advance(read);
            }
        }

        var data = buffer.WrittenMemory;
        var what = framing == Framing.None ? "Value" : "Message";
        var offset = 0;
        for (var number = 1; offset < data.Length; number++)
        {
            var start = offset;
            AvroValue value;
            try
            {
                if (framing != Framing.None)
                {
                    offset += HeaderLength(data.Span[offset..], framing, schema);
                }

                var avro = new AvroReader(data.Span[offset..]);
                value = reader.Read(ref avro);
                offset += (int)avro.BytesConsumed;
            }
            catch (AvroException ex)
            {
                throw new AvroException($"{what} {number} (at byte {start}): {ex.Message}", ex);
            }

            if (offset == start)
            {
                // Only a value of no bytes ("null", an empty record) can get here, and then no data can follow it.
                throw new AvroException($"{data.Length - start} byte(s) at byte {start} are not a value of the schema {schema.ToJson()}, whose values have no bytes.");
            }

            console.Output.WriteLine(json.WriteToString(value, pretty));
        }
    });

    public int DatumFromJson(string jsonPath, DatumSchema schemaSource, Framing framing, int? schemaId, string outputPath) => Run(() =>
    {
        var schema = ReadSchema(schemaSource);
        var jsonReader = GenericDatumJsonReader.Create(schema);
        var writer = GenericDatumWriter.Create(schema);
        var header = framing switch
        {
            Framing.SingleObject => new byte[AvroMessage.HeaderLength],
            Framing.Confluent => new byte[AvroRegistryFraming.Confluent.HeaderLength],
            _ => [],
        };
        if (framing == Framing.SingleObject)
        {
            AvroMessage.WriteHeader(header, schema);
        }
        else if (framing == Framing.Confluent)
        {
            AvroRegistryFraming.Confluent.WriteHeader(header, AvroSchemaId.FromNumber(schemaId!.Value));
        }

        using var input = OpenInput(jsonPath);
        using var output = OpenOutput(outputPath);
        var bytes = new ArrayBufferWriter<byte>();
        ReadJsonValues(input, jsonReader, value =>
        {
            bytes.ResetWrittenCount();
            bytes.Write(header);
            writer.Write(bytes, value);
            output.Write(bytes.WrittenSpan);
        });
    });

    // Checks the header the message starts with, and returns its length.
    private static int HeaderLength(ReadOnlySpan<byte> message, Framing framing, AvroSchema schema)
    {
        int length;
        if (framing == Framing.SingleObject)
        {
            if (!AvroMessage.TryReadHeader(message, out var fingerprint))
            {
                throw new AvroDataException($"No single-object header: it is {AvroMessage.HeaderLength} bytes, C3 01 and a fingerprint, and the data has {Describe(message, AvroMessage.HeaderLength)}.");
            }

            if (fingerprint != schema.Fingerprint64)
            {
                throw new AvroDataException($"The message was written with the schema of fingerprint {Hex(fingerprint)}, not {Hex(schema.Fingerprint64)}, the given schema's.");
            }

            length = AvroMessage.HeaderLength;
        }
        else
        {
            var confluent = AvroRegistryFraming.Confluent;
            if (!confluent.TryReadHeader(message, out _))
            {
                throw new AvroDataException($"No Confluent header: it is {confluent.HeaderLength} bytes, 00 and a 4-byte schema ID, and the data has {Describe(message, confluent.HeaderLength)}.");
            }

            length = confluent.HeaderLength;
        }

        return length;
    }

    private static string Describe(ReadOnlySpan<byte> message, int headerLength) =>
        message.Length < headerLength
            ? $"{message.Length} byte(s) left{(message.IsEmpty ? string.Empty : ": " + Convert.ToHexString(message))}"
            : Convert.ToHexString(message[..headerLength]);

    // As schema fingerprint prints it: the little-endian bytes, as single-object encoding writes them.
    private static string Hex(long fingerprint)
    {
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, fingerprint);
        return Convert.ToHexStringLower(bytes);
    }

    private static AvroSchema ReadSchema(DatumSchema source) =>
        AvroSchema.Parse(source.Json ?? File.ReadAllText(source.Path!));
}
