using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.IO;
using AvroSharp.Schemas;
using TUnit.Assertions.Enums;

namespace AvroSharp.Tests.Generic;

/// <summary>
/// Arrays and maps written with their sizes (#269), as Apache Avro Java's BlockingDirectBinaryEncoder writes them: one
/// block per array or map with items, a negative count and the byte size, so a reader can skip it.
/// </summary>
public class BlockSizeTests
{
    private static readonly GenericDatumWriterOptions s_sized = new() { WriteBlockSizes = true };

    [Test]
    public async Task AnArray_IsOneSizedBlock()
    {
        var bytes = Write("""{"type":"array","items":"int"}""", AvroValue.FromArray([1, 2, 3]));

        // zigzag(-3) = 5, size 3, the items 1 2 3, the end.
        await Assert.That(bytes).IsEquivalentTo(new byte[] { 0x05, 0x06, 0x02, 0x04, 0x06, 0x00 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AnEmptyArrayOrMap_IsOnlyTheEnd()
    {
        await Assert.That(Write("""{"type":"array","items":"int"}""", AvroValue.FromArray([]))).IsEquivalentTo(new byte[] { 0 }, CollectionOrdering.Matching);
        await Assert.That(Write("""{"type":"map","values":"int"}""", AvroValue.FromMap(new Dictionary<string, AvroValue>(StringComparer.Ordinal)))).IsEquivalentTo(new byte[] { 0 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task NestedArrays_AreSizedFirst_AndCountInTheOuterSize()
    {
        var value = AvroValue.FromArray([AvroValue.FromArray([1]), AvroValue.FromArray([2, 3])]);

        var bytes = Write("""{"type":"array","items":{"type":"array","items":"int"}}""", value);

        byte[] first = [0x01, 0x02, 0x02, 0x00];         // -1, size 1, [1], end
        byte[] second = [0x03, 0x04, 0x04, 0x06, 0x00];  // -2, size 2, [2, 3], end
        byte[] expected = [0x03, 0x12, .. first, .. second, 0x00]; // -2, size 9
        await Assert.That(bytes).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AMap_IsOneSizedBlock()
    {
        var map = AvroValue.FromMap(new Dictionary<string, AvroValue>(StringComparer.Ordinal) { ["a"] = 1L });

        var bytes = Write("""{"type":"map","values":"long"}""", map);

        // -1, size 3 ("a" is 2 bytes, 1 is 1), the entry, the end.
        await Assert.That(bytes).IsEquivalentTo(new byte[] { 0x01, 0x06, 0x02, (byte)'a', 0x02, 0x00 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SizedData_ReadsBack_AndAProjectionSkipsIt()
    {
        var writer = (RecordSchema)AvroSchema.Parse("""
            {"type":"record","name":"R","fields":[
              {"name":"id","type":"long"},
              {"name":"items","type":{"type":"array","items":{"type":"record","name":"I","fields":[{"name":"tags","type":{"type":"map","values":{"type":"array","items":"double"}}}]}}},
              {"name":"name","type":"string"}]}
            """);
        var reader = AvroSchema.Parse("""{"type":"record","name":"R","fields":[{"name":"id","type":"long"},{"name":"name","type":"string"}]}""");

        foreach (var value in AvroRandomData.Generate(writer, seed: 269).Take(25))
        {
            var plain = GenericDatumWriter.Create(writer).WriteToArray(value);
            var sized = GenericDatumWriter.Create(writer, s_sized).WriteToArray(value);

            // Read back, the value is the same, and so is what a projection reads.
            await Assert.That(GenericDatumWriter.Create(writer).WriteToArray(GenericDatumReader.Create(writer).Read(sized))).IsEquivalentTo(plain, CollectionOrdering.Matching);
            var projection = GenericDatumReader.Create(writer, reader);
            await Assert.That(GenericDatumWriter.Create(reader).WriteToArray(projection.Read(sized)))
                .IsEquivalentTo(GenericDatumWriter.Create(reader).WriteToArray(projection.Read(plain)), CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task ArraysTheReaderMade_AreSizedToo()
    {
        // The reader returns primitive arrays, which the writer writes from their memory.
        var schema = AvroSchema.Parse("""{"type":"array","items":"long"}""");
        var read = GenericDatumReader.Create(schema).Read(GenericDatumWriter.Create(schema).WriteToArray(AvroValue.FromArray([1L, 2L])));

        await Assert.That(GenericDatumWriter.Create(schema, s_sized).WriteToArray(read)).IsEquivalentTo(new byte[] { 0x03, 0x04, 0x02, 0x04, 0x00 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WriteSizedBlock_RejectsACountBelowOne()
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            var writer = new AvroWriter(new byte[16]);
            writer.WriteSizedBlock(0, [1]);
        });

        await Assert.That(exception!.ParamName).IsEqualTo("count");
    }

    private static byte[] Write(string schema, AvroValue value) => GenericDatumWriter.Create(AvroSchema.Parse(schema), s_sized).WriteToArray(value);
}
