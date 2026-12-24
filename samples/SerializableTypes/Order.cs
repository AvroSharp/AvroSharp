using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using AvroSharp.Serialization;

// Field names in camelCase for every type here, as schemas read by Java and other languages usually have them.
[assembly: AvroSerializableDefaults(FieldNames = AvroNaming.CamelCase)]

namespace Shop;

internal enum Status
{
    New,
    Paid,
    Shipped,
}

/// <summary>An order.</summary>
[AvroSerializable]
internal sealed partial class Order
{
    public long Id { get; set; }

    public string Customer { get; set; } = "";

    public DateTimeOffset PlacedAt { get; set; }

    [AvroDecimal(12, 2)]
    public decimal Total { get; set; }

    public Status Status { get; set; }

    public IReadOnlyList<OrderLine> Lines { get; set; } = [];

    /// <summary>How the order was paid: a card or a voucher.</summary>
    [AvroUnion(typeof(Card), typeof(Voucher))]
    public object? Payment { get; set; }

    public string? Note { get; set; }

    // Not part of the schema.
    [AvroIgnore]
    public int CachedLineCount { get; set; }
}

[AvroSerializable]
internal sealed partial record OrderLine(string Sku, int Quantity);

[AvroSerializable]
internal sealed partial class Card
{
    public string Last4 { get; set; } = "";
}

[AvroSerializable]
internal sealed partial class Voucher
{
    public string Code { get; set; } = "";
}

// Any values: the schema has the names, and data is written by name.
internal enum Carrier
{
    Post = 10,
    Courier = 20,
}

/// <summary>A position, as an immutable struct.</summary>
[AvroSerializable]
[StructLayout(LayoutKind.Auto)]
internal readonly partial record struct GeoPoint(double Latitude, double Longitude);

[AvroSerializable]
internal sealed partial class Shipment
{
    public Carrier Carrier { get; set; }

    public GeoPoint? LastSeen { get; set; }

    // Avro maps have string keys, so this is an array of key and value records.
    [AvroEntries]
    public Dictionary<DateOnly, int> ParcelsPerDay { get; set; } = [];
}
