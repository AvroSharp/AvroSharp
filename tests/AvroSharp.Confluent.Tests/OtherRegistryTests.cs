using System;
using System.Threading.Tasks;
using Avro.Generic;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using test.shop;
using TUnit.Assertions.Enums;
using static AvroSharp.Confluent.Tests.TestData;

namespace AvroSharp.Confluent.Tests;

/// <summary>
/// Against Karapace (#199), with the default settings, whose subject name strategy, Associated, asks the registry for
/// the topic's association first. They need Docker with Linux containers, so they run only when a filter names them:
/// dotnet test --project tests/AvroSharp.Confluent.Tests --treenode-filter "/*/*/KarapaceTests/*".
/// </summary>
[Explicit]
[NotInParallel]
[ClassDataSource<KarapaceFixture>(Shared = SharedType.PerClass)]
public class KarapaceTests(KarapaceFixture karapace)
{
    // Karapace doesn't take Apache.Avro's JSON of the schema (which Confluent's serializer registers) and AvroSharp's for
    // the same schema: they differ only in where nested names' namespaces and fields' defaults are written.
    [Test]
    public Task Defaults_RegisterUnderTheTopicsSubject_AsTwoVersionsOfOneSchema() => OtherRegistryChecks.Defaults(karapace.Registry(), sameId: false);

    [Test]
    public Task LatestVersion_ShareOneId() => OtherRegistryChecks.LatestVersion(karapace.Registry());

    [Test]
    public Task OlderWriter_ReadsAsTheCurrentType() => OtherRegistryChecks.OlderWriter(karapace.Registry());

    [Test]
    public Task TopicStrategy_Works() => OtherRegistryChecks.TopicStrategy(karapace.Registry());
}

/// <summary>
/// Against Apicurio Registry's Confluent-compatible API (#199), as <see cref="KarapaceTests"/> against Karapace:
/// dotnet test --project tests/AvroSharp.Confluent.Tests --treenode-filter "/*/*/ApicurioTests/*".
/// </summary>
[Explicit]
[NotInParallel]
[ClassDataSource<ApicurioFixture>(Shared = SharedType.PerClass)]
public class ApicurioTests(ApicurioFixture apicurio)
{
    [Test]
    public Task Defaults_RegisterUnderTheTopicsSubject_AsConfluentsSerializer() => OtherRegistryChecks.Defaults(apicurio.Registry(), sameId: true);

    [Test]
    public Task LatestVersion_ShareOneId() => OtherRegistryChecks.LatestVersion(apicurio.Registry());

    [Test]
    public Task OlderWriter_ReadsAsTheCurrentType() => OtherRegistryChecks.OlderWriter(apicurio.Registry());

    [Test]
    public Task TopicStrategy_Works() => OtherRegistryChecks.TopicStrategy(apicurio.Registry());
}

internal static class OtherRegistryChecks
{
    // With no settings: the registry has no association for the topic, so both serializers fall back to the Topic
    // strategy and register under its subject, and each deserializer reads the other's. With sameId, the registry takes
    // both serializers' JSON as one schema: one version, and the same bytes.
    public static async Task Defaults(CachedSchemaRegistryClient registry, bool sameId)
    {
        using var _ = registry;
        var topic = Topic();

        var theirs = await new AvroSerializer<Order>(registry).SerializeAsync(NewOrder(), Value(topic));
        var ours = await new AvroSharpSerializer<Order>(registry).SerializeAsync(NewOrder(), Value(topic));

        await Assert.That(ours!.AsSpan(5).SequenceEqual(theirs.AsSpan(5))).IsTrue();
        await Assert.That(ours!.AsSpan(1, 4).SequenceEqual(theirs.AsSpan(1, 4))).IsEqualTo(sameId);
        await Assert.That(await registry.GetSubjectVersionsAsync(topic + "-value")).Count().IsEqualTo(sameId ? 1 : 2);
        await ConfluentInteropTests.AssertIsNewOrder(await new AvroSharpDeserializer<Order>(registry).DeserializeAsync(theirs, isNull: false, Value(topic)));
        await ConfluentInteropTests.AssertIsNewOrder(await new AvroDeserializer<Order>(registry).DeserializeAsync(ours!, isNull: false, Value(topic)));
    }

    // The schema registered once, and both serializers writing with the subject's latest version without registering:
    // one ID on any registry, whatever JSON each would have registered. (normalize.schemas doesn't do it on Karapace.)
    public static async Task LatestVersion(CachedSchemaRegistryClient registry)
    {
        using var _ = registry;
        var topic = Topic();
        await new AvroSharpSerializer<Order>(registry).SerializeAsync(NewOrder(), Value(topic));

        var theirs = await new AvroSerializer<Order>(registry, new AvroSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false }).SerializeAsync(NewOrder(), Value(topic));
        var ours = await new AvroSharpSerializer<Order>(registry, new AvroSharpSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false }).SerializeAsync(NewOrder(), Value(topic));

        await Assert.That(ours).IsEquivalentTo(theirs, CollectionOrdering.Matching);
        await Assert.That(await registry.GetSubjectVersionsAsync(topic + "-value")).Count().IsEqualTo(1);
    }

    public static async Task OlderWriter(CachedSchemaRegistryClient registry)
    {
        using var _ = registry;
        var topic = Topic();
        var old = new GenericRecord((Avro.RecordSchema)Avro.Schema.Parse(OrderV1));
        old.Add("id", Guid.NewGuid());
        old.Add("customer", "from v1");
        old.Add("placed_at", new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        old.Add("total", new Avro.AvroDecimal(5.00m));
        old.Add("items", Array.Empty<object>());
        var bytes = await new AvroSerializer<GenericRecord>(registry).SerializeAsync(old, Value(topic));

        var order = await new AvroSharpDeserializer<Order>(registry).DeserializeAsync(bytes, isNull: false, Value(topic));

        await Assert.That(order.Customer).IsEqualTo("from v1");
        await Assert.That(order.Status).IsEqualTo(Status.NEW);
    }

    // The setting the docs recommend for a registry without associations.
    public static async Task TopicStrategy(CachedSchemaRegistryClient registry)
    {
        using var _ = registry;
        var topic = Topic();

        var bytes = await new AvroSharpSerializer<Order>(registry, new AvroSharpSerializerConfig { SubjectNameStrategy = SubjectNameStrategy.Topic }).SerializeAsync(NewOrder(), Value(topic));

        await Assert.That(await registry.GetSubjectVersionsAsync(topic + "-value")).Count().IsEqualTo(1);
        await ConfluentInteropTests.AssertIsNewOrder(await new AvroSharpDeserializer<Order>(registry, new AvroSharpDeserializerConfig { SubjectNameStrategy = SubjectNameStrategy.Topic }).DeserializeAsync(bytes, isNull: false, Value(topic)));
    }
}
