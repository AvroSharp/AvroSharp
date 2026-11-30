using System;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using AvroSharp.Serialization;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using test.shop;
using static AvroSharp.Confluent.Tests.TestData;
using ConfluentSchema = Confluent.SchemaRegistry.Schema;

namespace AvroSharp.Confluent.Tests;

/// <summary>
/// Schema contexts (#255): a schema ID is unique only within a context, so a serde used on topics whose subjects are in
/// different contexts sees one ID name different schemas, and mustn't mix up what it caches by ID.
/// </summary>
public class SchemaContextTests
{
    private static readonly AvroSharpSerializerConfig Latest = new() { UseLatestVersion = true, AutoRegisterSchemas = false };

    [Test]
    public async Task Deserializer_ReadsEachContextsSchema_ForTheSameId()
    {
        var (registry, current, older, strategy) = await TwoContexts();
        using var _ = registry;
        var currentBytes = await new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy }.SerializeAsync(NewOrder(), Value(current));
        var olderBytes = await new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy }.SerializeAsync(NewOrder(), Value(older));
        await Assert.That(currentBytes!.AsSpan(1, 4).SequenceEqual(olderBytes!.AsSpan(1, 4))).IsTrue();

        // Once the ID's reader is known from one topic, a message of the other topic with the ID is still read with its
        // own context's schema (the older version, without the status, tags and note).
        var deserializer = new AvroSharpDeserializer<Order>(registry) { CustomSubjectNameStrategy = strategy };
        await ConfluentInteropTests.AssertIsNewOrder(await deserializer.DeserializeAsync(currentBytes, isNull: false, Value(current)));
        var read = await deserializer.DeserializeAsync(olderBytes, isNull: false, Value(older));
        var readSync = deserializer.Deserialize(olderBytes, isNull: false, Value(older));

        foreach (var order in new[] { read, readSync })
        {
            await Assert.That(order.Customer).IsEqualTo("Ada");
            await Assert.That(order.Items.Count).IsEqualTo(2);
            await Assert.That(order.Note).IsNull();
            await Assert.That(order.Tags.Count).IsEqualTo(0);
        }

        await ConfluentInteropTests.AssertIsNewOrder(deserializer.Deserialize(currentBytes, isNull: false, Value(current)));
    }

    [Test]
    public async Task Serializer_WritesEachContextsLatestSchema_ForTheSameId()
    {
        var (registry, current, older, strategy) = await TwoContexts();
        using var _ = registry;

        var serializer = new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy };
        await serializer.SerializeAsync(NewOrder(), Value(current));
        var olderBytes = await serializer.SerializeAsync(NewOrder(), Value(older));
        var alone = await new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy }.SerializeAsync(NewOrder(), Value(older));

        await Assert.That(olderBytes).IsEquivalentTo(alone!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task GenericSerdes_TakeTheStrategyFromTheirConfiguration()
    {
        // #262: the generic serdes are created by AvroSharpGeneric, so the strategy comes with the configuration.
        var (registry, current, older, strategy) = await TwoContexts();
        using var _ = registry;
        var orderSchema = (RecordSchema)AvroTypes.Get<Order>().Schema;
        var olderSchema = (RecordSchema)AvroSchema.Parse(OrderV1);
        var latest = new AvroSharpSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false, CustomSubjectNameStrategy = strategy };
        var olderValue = GenericDatumReader.Create(orderSchema, olderSchema).Read(NewOrder().ToAvroBytes());

        var bySchema = await AvroSharpGeneric.CreateSerializer(registry, olderSchema, latest).SerializeAsync(olderValue, Value(older));
        var byRecord = await AvroSharpGeneric.CreateSerializer(registry, latest).SerializeAsync(olderValue, Value(older));
        var typed = await new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy }.SerializeAsync(NewOrder(), Value(older));
        await Assert.That(bySchema).IsEquivalentTo(typed!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(byRecord).IsEquivalentTo(typed!, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var deserializer = AvroSharpGeneric.CreateDeserializer(registry, config: new AvroSharpDeserializerConfig { CustomSubjectNameStrategy = strategy });
        var currentBytes = await new AvroSharpSerializer<Order>(registry, Latest) { CustomSubjectNameStrategy = strategy }.SerializeAsync(NewOrder(), Value(current));
        var readCurrent = await deserializer.DeserializeAsync(currentBytes, isNull: false, Value(current));
        var readOlder = deserializer.Deserialize(typed, isNull: false, Value(older));
        await Assert.That(readCurrent.AsRecord().Schema.Fields.Count).IsEqualTo(orderSchema.Fields.Count);
        await Assert.That(readOlder.AsRecord().Schema.Fields.Count).IsEqualTo(olderSchema.Fields.Count);
        await Assert.That(readOlder.AsRecord()["customer"].AsString()).IsEqualTo("Ada");
    }

    [Test]
    public async Task TheSerdesOwnStrategy_TakesPrecedenceOverTheConfigurations()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var config = new AvroSharpSerializerConfig { CustomSubjectNameStrategy = (_, _) => Task.FromResult("from-config") };
        await new AvroSharpSerializer<Order>(registry, config).SerializeAsync(NewOrder(), Value(topic));
        await new AvroSharpSerializer<Order>(registry, config) { CustomSubjectNameStrategy = (_, _) => Task.FromResult("from-serializer") }.SerializeAsync(NewOrder(), Value(topic));

        await Assert.That(await registry.GetAllSubjectsAsync()).Contains("from-config");
        await Assert.That(await registry.GetAllSubjectsAsync()).Contains("from-serializer");
    }

    // Two topics whose subjects are in contexts of their own, each with one schema, so both have the ID 1: Order's own
    // schema under one, and an older version of it under the other.
    private static async Task<(InMemorySchemaRegistry Registry, string Current, string Older, AsyncSubjectNameStrategyDelegate Strategy)> TwoContexts()
    {
        var registry = new InMemorySchemaRegistry();
        var (current, older) = (Topic(), Topic());
        AsyncSubjectNameStrategyDelegate strategy = (context, _) => Task.FromResult(
            $":.{(string.Equals(context.Topic, current, StringComparison.Ordinal) ? "current" : "older")}:{context.Topic}-{(context.Component == MessageComponentType.Key ? "key" : "value")}");
        await registry.RegisterSchemaAsync(await strategy(Value(current), null!), new ConfluentSchema(AvroTypes.Get<Order>().Schema.ToJson(), SchemaType.Avro));
        await registry.RegisterSchemaAsync(await strategy(Value(older), null!), new ConfluentSchema(OrderV1, SchemaType.Avro));
        return (registry, current, older, strategy);
    }
}
