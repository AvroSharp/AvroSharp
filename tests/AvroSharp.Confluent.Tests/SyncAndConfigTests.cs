using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using AvroSharp.Serialization;
using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using Microsoft.Extensions.Configuration;
using test.shop;
using TUnit.Assertions.Enums;
using static AvroSharp.Confluent.Tests.TestData;
using ApacheGenericRecord = Avro.Generic.GenericRecord;
using ConfluentSchema = Confluent.SchemaRegistry.Schema;

namespace AvroSharp.Confluent.Tests;

/// <summary>The synchronous serializer and deserializer, the configuration constructors, and the generic serializer of each record's own schema.</summary>
public class SyncAndConfigTests
{
    private const string PointSchema = """{"type":"record","name":"Point","namespace":"test.shop","fields":[{"name":"x","type":"int"}]}""";
    private const string LabelSchema = """{"type":"record","name":"Label","namespace":"test.shop","fields":[{"name":"text","type":"string"}]}""";

    [Test]
    public async Task Sync_WritesAndReadsTheBytesOfAsync()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var serializer = new AvroSharpSerializer<Order>(registry);
        var deserializer = new AvroSharpDeserializer<Order>(registry);

        var first = serializer.Serialize(NewOrder(), Value(topic));
        var again = serializer.Serialize(NewOrder(), Value(topic));
        var async = await serializer.SerializeAsync(NewOrder(), Value(topic));

        await Assert.That(first).IsEquivalentTo(async!, CollectionOrdering.Matching);
        await Assert.That(again).IsEquivalentTo(async!, CollectionOrdering.Matching);
        await Assert.That(registry.RegistrationCalls).IsEqualTo(1);
        await ConfluentInteropTests.AssertIsNewOrder(deserializer.Deserialize(first, isNull: false, Value(topic)));
        await ConfluentInteropTests.AssertIsNewOrder(deserializer.Deserialize(again, isNull: false, Value(topic)));
        await Assert.That(serializer.Serialize(null!, Value(topic))).IsNull();
        await Assert.That(deserializer.Deserialize(default, isNull: true, Value(topic))).IsNull();
    }

    // With use.latest.version every message needs the latest schema, but the writer's schema and the check for
    // migrations between them are looked up once, not per message.
    [Test]
    public async Task UseLatestVersion_LooksTheWriterSchemaUpOnce()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var message = (await new AvroSharpSerializer<Order>(registry).SerializeAsync(NewOrder(), Value(topic)))!;
        var deserializer = new AvroSharpDeserializer<Order>(registry, new AvroSharpDeserializerConfig { UseLatestVersion = true });
        await deserializer.DeserializeAsync(message, isNull: false, Value(topic));
        var (schemas, lookups) = (registry.GetSchemaCalls, registry.RegistrationCalls);

        for (var i = 0; i < 10; i++)
        {
            await ConfluentInteropTests.AssertIsNewOrder(await deserializer.DeserializeAsync(message, isNull: false, Value(topic)));
            await ConfluentInteropTests.AssertIsNewOrder(deserializer.Deserialize(message, isNull: false, Value(topic)));
        }

        await Assert.That(registry.GetSchemaCalls).IsEqualTo(schemas);
        await Assert.That(registry.RegistrationCalls).IsEqualTo(lookups);
    }

    // After warm-up a serialize allocates only the message (the buffer it is written into is kept per thread), and the
    // asynchronous path adds no more than its task: neither goes through the state machine, nor Confluent's subject and
    // schema lookups. A read allocates the value; the synchronous one also copies the message, which Confluent's schema
    // ID decoders take as memory, and the asynchronous one adds its task instead. A string is measured: the serde's own
    // costs, not those of a type's values (such as Apache.Avro's AvroDecimal, which allocates as it converts).
    // Not while TelemetryTests listens (#279): its listener is process-wide, so every message here would be measured,
    // and its callback allocates on this thread (335 bytes a message instead of 67).
    [Test]
    [NotInParallel(TelemetryTests.Listening)]
    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Measures the allocations of an asynchronous call that completes synchronously; awaiting it would add the state machine's.")]
    public async Task AfterWarmUp_SerializeAllocatesOnlyTheMessage_AndAsyncOnlyATaskMore()
    {
        const int TaskSize = 100;
        const string Text = "a string value of some length";
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var serializer = new AvroSharpSerializer<string>(registry);
        var deserializer = new AvroSharpDeserializer<string>(registry);
        var message = serializer.Serialize(Text, Value(topic))!;
        deserializer.Deserialize(message, isNull: false, Value(topic));
        await serializer.SerializeAsync(Text, Value(topic));
        await deserializer.DeserializeAsync(message, isNull: false, Value(topic));

        var sync = Allocated(() => serializer.Serialize(Text, Value(topic)));
        var async = Allocated(() => serializer.SerializeAsync(Text, Value(topic)).GetAwaiter().GetResult());
        var syncRead = Allocated(() => deserializer.Deserialize(message, isNull: false, Value(topic)));
        var asyncRead = Allocated(() => deserializer.DeserializeAsync(message, isNull: false, Value(topic)).GetAwaiter().GetResult());

        await Assert.That(async).IsLessThanOrEqualTo(sync + TaskSize);
        await Assert.That(asyncRead).IsLessThanOrEqualTo(syncRead + TaskSize);
#if NET
        // On .NET Framework, Confluent's .NET Standard build allocates as it writes the schema ID too.
        const int ArrayOverhead = 32;
        await Assert.That(sync).IsLessThanOrEqualTo(message.Length + ArrayOverhead);
        var value = syncRead - (message.Length + ArrayOverhead);
        await Assert.That(asyncRead).IsLessThanOrEqualTo(value + TaskSize);
#endif

        static long Allocated(Action action)
        {
            const int Messages = 100;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < Messages; i++)
            {
                action();
            }

            return (GC.GetAllocatedBytesForCurrentThread() - before) / Messages;
        }
    }

    [Test]
    public async Task Sync_ReadsConfluentsMessages_AndKeysApartFromValues()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var theirs = await new AvroSerializer<Order>(registry).SerializeAsync(NewOrder(), Value(topic));
        var key = new AvroSharpSerializer<string>(registry).Serialize("order-1", new SerializationContext(MessageComponentType.Key, topic));

        await ConfluentInteropTests.AssertIsNewOrder(new AvroSharpDeserializer<Order>(registry).Deserialize(theirs, isNull: false, Value(topic)));
        await Assert.That(new AvroSharpDeserializer<string>(registry).Deserialize(key, isNull: false, new SerializationContext(MessageComponentType.Key, topic))).IsEqualTo("order-1");
        await Assert.That(await registry.GetAllSubjectsAsync()).IsEquivalentTo([$"{topic}-value", $"{topic}-key"], CollectionOrdering.Any);
    }

    [Test]
    public async Task Sync_WithUseLatestVersion_StillChecksEachMessage()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        await registry.RegisterSchemaAsync(topic + "-value", new ConfluentSchema(AvroTypes.Get<Order>().Schema.ToJson(), SchemaType.Avro));
        var serializer = new AvroSharpSerializer<Order>(registry, new AvroSharpSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false });

        var bytes = serializer.Serialize(NewOrder(), Value(topic))!;
        var v1 = await registry.RegisterSchemaAsync(topic + "-value", new ConfluentSchema(OrderV1, SchemaType.Avro));

        // The latest version now has another schema, which the serializer sees on the next message, and writes in.
        var next = serializer.Serialize(NewOrder(), Value(topic))!;
        await Assert.That((next[1] << 24) | (next[2] << 16) | (next[3] << 8) | next[4]).IsEqualTo(v1);
        await Assert.That(next.Length).IsLessThan(bytes.Length);
    }

    [Test]
    public async Task BuilderExtensions_SetTheSynchronousInterfaces()
    {
        // The builders aren't built: that loads librdkafka, which has no Windows Arm64 build.
        using var registry = new InMemorySchemaRegistry();
        var rules = new RuleRegistry();
        var producer = new InspectedProducerBuilder();
        var consumer = new InspectedConsumerBuilder();

        producer.SetAvroSharpKeySerializer(registry, ruleRegistry: rules).SetAvroSharpValueSerializer(registry, ruleRegistry: rules);
        consumer.SetAvroSharpKeyDeserializer(registry, ruleRegistry: rules).SetAvroSharpValueDeserializer(registry, ruleRegistry: rules);

        await Assert.That(producer.Key).IsTypeOf<AvroSharpSerializer<string>>();
        await Assert.That(producer.Value).IsTypeOf<AvroSharpSerializer<Order>>();
        await Assert.That(producer.HasAsync).IsFalse();
        await Assert.That(consumer.Key).IsTypeOf<AvroSharpDeserializer<string>>();
        await Assert.That(consumer.Value).IsTypeOf<AvroSharpDeserializer<Order>>();
    }

    [Test]
    public async Task GenericBuilderExtensions_SetTheGenericSerdes()
    {
        using var registry = new InMemorySchemaRegistry();
        var perRecord = new InspectedGenericProducerBuilder();
        var bySchema = new InspectedGenericProducerBuilder();
        var consumer = new InspectedGenericConsumerBuilder();

        perRecord.SetAvroSharpGenericValueSerializer(registry);
        bySchema.SetAvroSharpGenericValueSerializer(registry, AvroSchema.Parse(PointSchema));
        consumer.SetAvroSharpGenericValueDeserializer(registry);

        await Assert.That(perRecord.Value).IsTypeOf<AvroSharpGenericRecordSerializer>();
        await Assert.That(bySchema.Value).IsTypeOf<AvroSharpSerializer<AvroValue>>();
        await Assert.That(consumer.Value).IsTypeOf<AvroSharpDeserializer<AvroValue>>();
    }

    private sealed class InspectedGenericProducerBuilder() : ProducerBuilder<string, AvroValue>(new ProducerConfig())
    {
        public object? Value => ValueSerializer;
    }

    private sealed class InspectedGenericConsumerBuilder() : ConsumerBuilder<string, AvroValue>(new ConsumerConfig())
    {
        public object? Value => ValueDeserializer;
    }

    // Builders whose serializers can be read: Confluent.Kafka keeps them in protected properties.
    private sealed class InspectedProducerBuilder() : ProducerBuilder<string, Order>(new ProducerConfig())
    {
        public object? Key => KeySerializer;

        public object? Value => ValueSerializer;

        public bool HasAsync => AsyncKeySerializer is not null || AsyncValueSerializer is not null;
    }

    private sealed class InspectedConsumerBuilder() : ConsumerBuilder<string, Order>(new ConsumerConfig())
    {
        public object? Key => KeyDeserializer;

        public object? Value => ValueDeserializer;
    }

    [Test]
    public async Task Config_CopiesThePairs()
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal) { ["avro.serializer.buffer.bytes"] = "512" };
        var readOnly = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal) { ["avro.deserializer.use.latest.version"] = "true" });

        var serializer = new AvroSharpSerializerConfig(pairs) { AutoRegisterSchemas = false };
        var deserializer = new AvroSharpDeserializerConfig(readOnly) { UseLatestVersion = false };

        await Assert.That(serializer.BufferBytes).IsEqualTo(512);
        await Assert.That(serializer.AutoRegisterSchemas).IsFalse();
        await Assert.That(pairs.Keys).IsEquivalentTo(["avro.serializer.buffer.bytes"], CollectionOrdering.Any);
        await Assert.That(deserializer.UseLatestVersion).IsFalse();
        await Assert.That(readOnly["avro.deserializer.use.latest.version"]).IsEqualTo("true");
    }

    [Test]
    public async Task Config_FromAnAppSettingsSection()
    {
        const string AppSettings = """
            {
              "Kafka": {
                "Serializer": { "avro.serializer.auto.register.schemas": "false", "avro.serializer.subject.name.strategy": "Record" },
                "Deserializer": { "avro.deserializer.use.latest.version": "true" }
              }
            }
            """;
        var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(AppSettings))).Build();

        // A section's pairs, with keys relative to it. The section itself has no value, and is left out.
        var serializer = new AvroSharpSerializerConfig(configuration.GetSection("Kafka:Serializer").AsEnumerable(makePathsRelative: true)!);
        var deserializer = new AvroSharpDeserializerConfig(configuration.GetSection("Kafka:Deserializer").AsEnumerable(makePathsRelative: true)!);

        await Assert.That(serializer.AutoRegisterSchemas).IsFalse();
        await Assert.That(serializer.SubjectNameStrategy).IsEqualTo(SubjectNameStrategy.Record);
        await Assert.That(deserializer.UseLatestVersion).IsTrue();
        // Without auto-registration, a schema the subject doesn't have is looked up and not found.
        using var registry = new InMemorySchemaRegistry();
        await Assert.That(() => new AvroSharpSerializer<Order>(registry, serializer).Serialize(NewOrder(), Value(Topic()))).Throws<SchemaRegistryException>();
    }

    [Test]
    public async Task GenericRecordSerializer_WritesEachRecordWithItsSchema_AsConfluents()
    {
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var point = (RecordSchema)AvroSchema.Parse(PointSchema);
        var label = (RecordSchema)AvroSchema.Parse(LabelSchema);
        var config = new AvroSharpSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.TopicRecord };
        var ours = AvroSharpGeneric.CreateSerializer(registry, config);

        var ourPoint = await ours.SerializeAsync(AvroValue.FromRecord(new GenericRecord(point) { ["x"] = 7 }), Value(topic));
        var ourLabel = ours.Serialize(AvroValue.FromRecord(new GenericRecord(label) { ["text"] = "hi" }), Value(topic));
        var theirs = new AvroSerializer<ApacheGenericRecord>(registry, new AvroSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.TopicRecord });
        var apachePoint = new ApacheGenericRecord((Avro.RecordSchema)Avro.Schema.Parse(PointSchema));
        apachePoint.Add("x", 7);
        var apacheLabel = new ApacheGenericRecord((Avro.RecordSchema)Avro.Schema.Parse(LabelSchema));
        apacheLabel.Add("text", "hi");

        await Assert.That(ourPoint).IsEquivalentTo(await theirs.SerializeAsync(apachePoint, Value(topic)), CollectionOrdering.Matching);
        await Assert.That(ourLabel).IsEquivalentTo(await theirs.SerializeAsync(apacheLabel, Value(topic)), CollectionOrdering.Matching);
        await Assert.That(await registry.GetAllSubjectsAsync()).IsEquivalentTo([$"{topic}-test.shop.Point", $"{topic}-test.shop.Label"], CollectionOrdering.Any);
        await Assert.That(await ours.SerializeAsync(AvroValue.Null, Value(topic))).IsNull();
        await Assert.That(() => ours.Serialize(AvroValue.FromInt32(1), Value(topic))).Throws<ArgumentException>().WithMessageContaining("not a record", StringComparison.Ordinal);
        await Assert.That(() => AvroSharpGeneric.CreateSerializer(registry, new AvroSharpSerializerConfig { UseLatestVersion = true })).Throws<ArgumentException>();
    }
}
