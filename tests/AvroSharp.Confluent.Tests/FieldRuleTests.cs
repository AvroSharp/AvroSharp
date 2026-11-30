using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Encryption;
using Confluent.SchemaRegistry.Rules;
using Confluent.SchemaRegistry.Serdes;
using static AvroSharp.Confluent.Tests.TestData;
using ApacheGenericRecord = Avro.Generic.GenericRecord;
using ConfluentSchema = Confluent.SchemaRegistry.Schema;

namespace AvroSharp.Confluent.Tests;

/// <summary>
/// Field rules (#186): field-level encryption (<c>ENCRYPT</c>, with a local KMS) and <c>CEL_FIELD</c>, on the fields the
/// rules' tags name, against Confluent's own serde on the same registry and keys.
/// </summary>
public class FieldRuleTests
{
    // Customer's schema (test.native.Customer), with the Name field tagged PII.
    private const string Tagged = """{"type":"record","name":"Customer","namespace":"test.native","fields":[{"name":"Name","type":"string","confluent:tags":["PII"]},{"name":"Level","type":"int"}]}""";

    [Test]
    public async Task FieldEncryption_EncryptsTheTaggedField_AndEachSerdeReadsTheOthers()
    {
        using var keys = new InMemoryDekRegistry();
        using var encryption = new FieldEncryptionExecutor(keys, new TestClock());
        var rules = Rules(encryption);
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        await Register(registry, topic, Tagged, new RuleSet([], [EncryptPii()], []));

        var ours = await new AvroSharpSerializer<Customer>(registry, Latest(), rules).SerializeAsync(new Customer { Name = "Ada", Level = 3 }, Value(topic));
        var apacheSchema = (Avro.RecordSchema)Avro.Schema.Parse(Tagged);
        var record = new ApacheGenericRecord(apacheSchema);
        record.Add("Name", "Grace");
        record.Add("Level", 4);
        var theirs = await new AvroSerializer<ApacheGenericRecord>(registry, ConfluentLatest(), rules).SerializeAsync(record, Value(topic));

        // The name is encrypted, the level isn't.
        await Assert.That(Contains(ours!, "Ada")).IsFalse();
        await Assert.That(Contains(theirs, "Grace")).IsFalse();

        var oursReadByThem = await new AvroDeserializer<ApacheGenericRecord>(registry, null, rules).DeserializeAsync(ours, isNull: false, Value(topic));
        var theirsReadByUs = await new AvroSharpDeserializer<Customer>(registry, null, rules).DeserializeAsync(theirs, isNull: false, Value(topic));
        var oursReadByUs = new AvroSharpDeserializer<Customer>(registry, null, rules).Deserialize(ours, isNull: false, Value(topic));
        await Assert.That(oursReadByThem["Name"]).IsEqualTo("Ada");
        await Assert.That(oursReadByThem["Level"]).IsEqualTo(3);
        await Assert.That(theirsReadByUs.Name).IsEqualTo("Grace");
        await Assert.That(theirsReadByUs.Level).IsEqualTo(4);
        await Assert.That(oursReadByUs.Name).IsEqualTo("Ada");
    }

    [Test]
    public async Task FieldEncryption_OfGenericValues_AndOfFieldsInsideArraysAndUnions()
    {
        const string Nested = """
            {"type":"record","name":"Account","namespace":"test.native","fields":[
              {"name":"owner","type":["null","string"],"confluent:tags":["PII"]},
              {"name":"contacts","type":{"type":"array","items":{"type":"record","name":"Contact","fields":[
                {"name":"email","type":"string","confluent:tags":["PII"]},{"name":"kind","type":"string"}]}}}]}
            """;
        using var keys = new InMemoryDekRegistry();
        using var encryption = new FieldEncryptionExecutor(keys, new TestClock());
        var rules = Rules(encryption);
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        await Register(registry, topic, Nested, new RuleSet([], [EncryptPii()], []));
        var schema = (RecordSchema)AvroSchema.Parse(Nested);
        var contact = (RecordSchema)((ArraySchema)schema.Fields[1].Schema).Items;
        var value = AvroValue.FromRecord(new GenericRecord(schema)
        {
            ["owner"] = "Ada",
            ["contacts"] = AvroValue.FromArray([AvroValue.FromRecord(new GenericRecord(contact) { ["email"] = "ada@example.com", ["kind"] = "work" })]),
        });

        var bytes = await AvroSharpGeneric.CreateSerializer(registry, schema, Latest(), rules).SerializeAsync(value, Value(topic));
        var ours = (await AvroSharpGeneric.CreateDeserializer(registry, ruleRegistry: rules).DeserializeAsync(bytes, isNull: false, Value(topic))).AsRecord();
        var theirs = await new AvroDeserializer<ApacheGenericRecord>(registry, null, rules).DeserializeAsync(bytes, isNull: false, Value(topic));

        await Assert.That(Contains(bytes!, "ada@example.com")).IsFalse();
        await Assert.That(Contains(bytes!, "Ada")).IsFalse();
        await Assert.That(Contains(bytes!, "work")).IsTrue();
        await Assert.That(ours["owner"].AsString()).IsEqualTo("Ada");
        await Assert.That(ours["contacts"].AsArray()[0].AsRecord()["email"].AsString()).IsEqualTo("ada@example.com");
        await Assert.That(theirs["owner"]).IsEqualTo("Ada");
    }

    [Test]
    public async Task CelField_TransformsAndChecksTheFieldsItNames()
    {
        using var cel = new CelFieldExecutor();
        var rules = Rules(cel);
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        var upper = new Rule("shout", RuleKind.Transform, RuleMode.Write, "CEL_FIELD", null, null, "name == 'Name' ; value + '!'", null, null, false);
        var positive = new Rule("positive", RuleKind.Condition, RuleMode.Write, "CEL_FIELD", null, null, "name == 'Level' ; value > 0", null, null, false);
        await Register(registry, topic, Tagged, new RuleSet([], [upper, positive], []));
        var serializer = new AvroSharpSerializer<Customer>(registry, Latest(), rules);

        var bytes = await serializer.SerializeAsync(new Customer { Name = "Ada", Level = 3 }, Value(topic));
        var read = await new AvroSharpDeserializer<Customer>(registry).DeserializeAsync(bytes, isNull: false, Value(topic));
        var theirs = await new AvroSerializer<ApacheGenericRecord>(registry, ConfluentLatest(), rules).SerializeAsync(ApacheCustomer("Ada", 3), Value(topic));

        await Assert.That(read.Name).IsEqualTo("Ada!");
        await Assert.That(bytes).IsEquivalentTo(theirs, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(async () => await serializer.SerializeAsync(new Customer { Name = "Ada", Level = -1 }, Value(topic))).ThrowsException();
    }

    [Test]
    public async Task CelField_ConditionOnANullField_AsConfluentDoes()
    {
        // Before Confluent 2.16.0 a null field skipped the rule, so size(value) passed; from 2.16.0 the rule sees null and
        // fails. Either way, as Confluent's own serde does on the same version.
        var notEmpty = new Rule("not-empty", RuleKind.Condition, RuleMode.Write, "CEL_FIELD", Pii(), null, "size(value) > 0", null, null, false);
        var (ours, theirs) = await SerializeNullOwner(notEmpty);

        await Assert.That(ours.Error is null).IsEqualTo(!NullsReachRules);
        await Assert.That(theirs.Error is null).IsEqualTo(!NullsReachRules);
        if (!NullsReachRules)
        {
            await Assert.That(ours.Bytes).IsEquivalentTo(theirs.Bytes!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task CelField_ConditionGuardingNull_PassesANullField()
    {
        var guarded = new Rule("not-empty", RuleKind.Condition, RuleMode.Write, "CEL_FIELD", Pii(), null, "typeName != 'NULL' ; size(value) > 0", null, null, false);
        var (ours, theirs) = await SerializeNullOwner(guarded);

        await Assert.That(ours.Error).IsNull();
        await Assert.That(ours.Bytes).IsEquivalentTo(theirs.Bytes!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task CelField_TransformOfANullField_WritesItsResult_AsConfluentDoes()
    {
        // From 2.16.0 the result is written into the union, in the branch that takes it. CEL types a null value as null,
        // so the rule tells a null field by its typeName.
        var named = new Rule("named", RuleKind.Transform, RuleMode.Write, "CEL_FIELD", Pii(), null, "typeName == 'NULL' ; 'nobody'", null, null, false);
        var (ours, theirs) = await SerializeNullOwner(named);

        await Assert.That(ours.Error).IsNull();
        await Assert.That(ours.Bytes).IsEquivalentTo(theirs.Bytes!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ours.Bytes!.Length > 6).IsEqualTo(NullsReachRules);
    }

    // Whether this Confluent version gives a null field to field rules (2.16.0 and later).
    private static bool NullsReachRules => typeof(RuleContext).Assembly.GetName().Version >= new Version(2, 16);

    private static HashSet<string> Pii() => new(StringComparer.Ordinal) { "PII" };

    // Serializes an Account whose owner is null with AvroSharp's generic serializer and Confluent's, under the rule.
    private static async Task<((byte[]? Bytes, Exception? Error) Ours, (byte[]? Bytes, Exception? Error) Theirs)> SerializeNullOwner(Rule rule)
    {
        const string Owned = """{"type":"record","name":"Account","namespace":"test.native","fields":[{"name":"owner","type":["null","string"],"confluent:tags":["PII"]}]}""";
        using var cel = new CelFieldExecutor();
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        await Register(registry, topic, Owned, new RuleSet([], [rule], []));
        var schema = (RecordSchema)AvroSchema.Parse(Owned);
        var record = new ApacheGenericRecord((Avro.RecordSchema)Avro.Schema.Parse(Owned));
        record.Add("owner", null);

        var ours = await Outcome(() => AvroSharpGeneric.CreateSerializer(registry, schema, Latest(), Rules(cel)).SerializeAsync(AvroValue.FromRecord(new GenericRecord(schema) { ["owner"] = AvroValue.Null }), Value(topic)));
        var theirs = await Outcome(async () => await new AvroSerializer<ApacheGenericRecord>(registry, ConfluentLatest(), Rules(cel)).SerializeAsync(record, Value(topic)));
        return (ours, theirs);
    }

    private static async Task<(byte[]? Bytes, Exception? Error)> Outcome(Func<Task<byte[]?>> serialize)
    {
        try
        {
            return (await serialize(), null);
        }
        catch (SerializationException e)
        {
            return (null, e);
        }
    }

    [Test]
    public async Task ARuleWithoutTags_AppliesToEveryField()
    {
        using var cel = new CelFieldExecutor();
        using var registry = new InMemorySchemaRegistry();
        var topic = Topic();
        // typeName names the field's type, so only the string fields change.
        var rule = new Rule("strings", RuleKind.Transform, RuleMode.Write, "CEL_FIELD", null, null, "typeName == 'STRING' ; value + '?'", null, null, false);
        await Register(registry, topic, Tagged, new RuleSet([], [rule], []));

        var bytes = await new AvroSharpSerializer<Customer>(registry, Latest(), Rules(cel)).SerializeAsync(new Customer { Name = "Ada", Level = 3 }, Value(topic));
        var read = await new AvroSharpDeserializer<Customer>(registry).DeserializeAsync(bytes, isNull: false, Value(topic));

        await Assert.That(read.Name).IsEqualTo("Ada?");
        await Assert.That(read.Level).IsEqualTo(3);
    }

    private static Rule EncryptPii() =>
        new("encryptPII", RuleKind.Transform, RuleMode.WriteRead, "ENCRYPT", new HashSet<string>(StringComparer.Ordinal) { "PII" }, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encrypt.kek.name"] = "kek1",
            ["encrypt.kms.type"] = "local-kms",
            ["encrypt.kms.key.id"] = "mykey",
        });

    private static ApacheGenericRecord ApacheCustomer(string name, int level)
    {
        var record = new ApacheGenericRecord((Avro.RecordSchema)Avro.Schema.Parse(Tagged));
        record.Add("Name", name);
        record.Add("Level", level);
        return record;
    }

    private static AvroSharpSerializerConfig Latest()
    {
        LocalKmsDriver.Register();
        var config = new AvroSharpSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false };
        config.Set("rules.secret", "mysecret");
        return config;
    }

    private static AvroSerializerConfig ConfluentLatest()
    {
        var config = new AvroSerializerConfig { UseLatestVersion = true, AutoRegisterSchemas = false };
        config.Set("rules.secret", "mysecret");
        return config;
    }

    private static bool Contains(byte[] message, string text) => message.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0;

    private static RuleRegistry Rules(IRuleExecutor executor)
    {
        var rules = new RuleRegistry();
        rules.RegisterExecutor(executor);
        return rules;
    }

    private static Task<int> Register(InMemorySchemaRegistry registry, string topic, string schema, RuleSet rules) =>
        registry.RegisterSchemaAsync(topic + "-value", new ConfluentSchema(schema, [], SchemaType.Avro, null, rules));
}
