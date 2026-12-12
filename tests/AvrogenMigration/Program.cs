// An app as avrogen's users write it: Apache.Avro's datum writers and readers, its schema parser and fingerprint,
// and a container file, around the classes avrogen generated. build/test-avrogen-migration.sh runs it, migrates it
// to AvroSharp's generated types (avrosharp migrate, then the AvroSharp.Migration code fixes), and runs it again:
// the output must not change.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avro;
using Avro.File;
using Avro.Specific;
using e2e.monitoring;
using e2e.orders;
using e2e.people;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var order = new Order
{
    id = Guid.Parse("6f9619ff-8b86-d011-b42d-00c04fc964ff"),
    placed = new DateTime(2026, 12, 12, 10, 30, 15, 250, DateTimeKind.Utc),
    day = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc),
    amount = new AvroDecimal(1234.56m),
    status = Status.SHIPPED,
    customer = new Customer { name = "Ada", email = "ada@example.com" },
    lines = new List<Line> { new Line { sku = "A-1", quantity = 2, price = 9.5 }, new Line { sku = "B-2", quantity = 1, price = 0.25 } },
    tags = new Dictionary<string, string> { ["gift"] = "yes", ["channel"] = "web" },
    checksum = new MD5 { Value = Enumerable.Range(0, 16).Select(i => (byte)(i * 17)).ToArray() },
    note = null,
};
var ping = new Ping { host = "db-1", sequence = 1L << 40, up = true, latency = 1.5f, payload = new byte[] { 0, 1, 254, 255 }, detail = "slow" };

// AVROMIG001 and AVROMIG002: a schema parsed from its file, and its fingerprint.
var schema = Schema.Parse(File.ReadAllText(Path.Combine("Schemas", "Order.avsc")));
long fingerprint = SchemaNormalization.ParsingFingerprint64(schema);
Console.WriteLine($"fingerprint {fingerprint}");

// AVROMIG003: a datum written to a stream.
using var orderStream = new MemoryStream();
var orderWriter = new SpecificDatumWriter<Order>(Order._SCHEMA);
orderWriter.Write(order, new Avro.IO.BinaryEncoder(orderStream));
var orderBytes = orderStream.ToArray();
Console.WriteLine($"order {Convert.ToHexString(orderBytes)}");

using var pingStream = new MemoryStream();
var pingWriter = new SpecificDatumWriter<Ping>(Ping._SCHEMA);
pingWriter.Write(ping, new Avro.IO.BinaryEncoder(pingStream));
var pingBytes = pingStream.ToArray();
Console.WriteLine($"ping {Convert.ToHexString(pingBytes)}");

// AVROMIG004: a datum read from bytes.
var orderReader = new SpecificDatumReader<Order>(Order._SCHEMA, Order._SCHEMA);
var orderBack = orderReader.Read(null, new Avro.IO.BinaryDecoder(new MemoryStream(orderBytes)));
Console.WriteLine($"order back {Describe(orderBack)}");

var pingReader = new SpecificDatumReader<Ping>(Ping._SCHEMA, Ping._SCHEMA);
var pingBack = pingReader.Read(null, new Avro.IO.BinaryDecoder(new MemoryStream(pingBytes)));
Console.WriteLine($"ping back {pingBack.host} {pingBack.sequence} {pingBack.up} {pingBack.latency} {Convert.ToHexString(pingBack.payload)} {pingBack.detail}");

// AVROMIG005: a container file, deflated, on a stream that stays open. AVROMIG006 reports the reader: Apache.Avro
// reads the file whichever library wrote it.
var file = new MemoryStream();
using (var fileWriter = DataFileWriter<Order>.OpenWriter(new SpecificDatumWriter<Order>(Order._SCHEMA), file, Codec.CreateCodec(Codec.Type.Deflate), true))
{
    fileWriter.Append(order);
    fileWriter.Flush();
    fileWriter.Append(orderBack);
}

file.Position = 0;
using var fileReader = DataFileReader<Order>.OpenReader(file, Order._SCHEMA);
var fromFile = new List<string>();
while (fileReader.HasNext())
{
    fromFile.Add(Describe(fileReader.Next()));
}

Console.WriteLine($"file {fileReader.GetMetaString("avro.codec")} {fromFile.Count} {fromFile.Distinct().Single() == Describe(order)}");

static string Describe(Order o) =>
    string.Join(
        " ",
        o.id,
        o.placed.ToUniversalTime().ToString("O"),
        o.day.ToString("yyyy-MM-dd"),
        o.amount,
        o.status,
        o.customer.name,
        o.customer.email ?? "-",
        string.Join(",", o.lines.Select(line => $"{line.sku}x{line.quantity}@{line.price}")),
        string.Join(",", o.tags.OrderBy(tag => tag.Key, StringComparer.Ordinal).Select(tag => $"{tag.Key}={tag.Value}")),
        Convert.ToHexString(o.checksum.Value),
        o.note ?? "-");
