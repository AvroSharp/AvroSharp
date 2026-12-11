using System;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tests.Schemas;

/// <summary>Logical types of your own (#268): <see cref="AvroLogicalType.Create"/> and <see cref="AvroSchemaParseOptions.LogicalTypes"/>.</summary>
public class CustomLogicalTypeTests
{
    private static readonly AvroLogicalType s_country = AvroLogicalType.Create("iso-country", AvroSchemaType.String);
    private static readonly AvroLogicalType s_hash = AvroLogicalType.Create("hash", AvroSchemaType.Bytes, AvroSchemaType.Fixed);

    private static readonly AvroSchemaParseOptions s_options = new() { LogicalTypes = [s_country, s_hash] };

    [Test]
    public async Task ARegisteredLogicalType_IsTheSchemasLogicalType()
    {
        var bare = AvroSchema.Parse("""{"type":"string","logicalType":"iso-country"}""", s_options);
        var withDoc = AvroSchema.Parse("""{"type":"string","logicalType":"iso-country","doc":"ISO 3166"}""", s_options);
        var onFixed = AvroSchema.Parse("""{"type":"fixed","name":"H","size":32,"logicalType":"hash"}""", s_options);

        await Assert.That(bare.LogicalType).IsSameReferenceAs(s_country);
        await Assert.That(bare.LogicalType!.Kind).IsEqualTo(AvroLogicalTypeKind.Custom);
        await Assert.That(bare.Properties.ContainsKey("logicalType")).IsFalse();
        await Assert.That(withDoc.LogicalType).IsSameReferenceAs(s_country);
        await Assert.That(withDoc.Properties.ContainsKey("doc")).IsTrue();
        await Assert.That(onFixed.LogicalType).IsSameReferenceAs(s_hash);
    }

    [Test]
    public async Task WithoutTheOptions_ItIsUnknown_AndStaysAProperty()
    {
        var schema = AvroSchema.Parse("""{"type":"string","logicalType":"iso-country"}""");

        await Assert.That(schema.LogicalType).IsNull();
        await Assert.That(schema.Properties["logicalType"].GetString()).IsEqualTo("iso-country");
    }

    [Test]
    public async Task OnATypeItIsNotValidFor_ItIsIgnored_AsTheSpecificationSays()
    {
        var schema = AvroSchema.Parse("""{"type":"int","logicalType":"iso-country"}""", s_options);

        await Assert.That(schema.LogicalType).IsNull();
        await Assert.That(schema.Properties["logicalType"].GetString()).IsEqualTo("iso-country");
        await Assert.That(s_country.IsValidFor(AvroSchema.Parse("\"string\""))).IsTrue();
        await Assert.That(s_country.IsValidFor(AvroSchema.Parse("\"int\""))).IsFalse();
    }

    [Test]
    public async Task TheSchemaIsWrittenBack_AndItsValuesAreTheUnderlyingOnes()
    {
        const string Json = """{"type":"record","name":"R","fields":[{"name":"c","type":{"type":"string","logicalType":"iso-country"}}]}""";
        var schema = AvroSchema.Parse(Json, s_options);
        var value = new GenericRecord((RecordSchema)schema);
        value["c"] = "NO";

        var bytes = GenericDatumWriter.Create(schema).WriteToArray(value);
        var read = GenericDatumReader.Create(schema).Read(bytes).AsRecord();

        await Assert.That(schema.ToString()).IsEqualTo(Json);
        await Assert.That(schema.CanonicalForm).IsEqualTo(AvroSchema.Parse(Json).CanonicalForm);
        await Assert.That(read["c"].AsString()).IsEqualTo("NO");
    }

    [Test]
    public async Task AnotherLogicalTypeOnRead_IsAWarning_AsTheSpecificationsAre()
    {
        var writer = AvroSchema.Parse("""{"type":"string","logicalType":"iso-country"}""", s_options);
        var reader = AvroSchema.Parse("\"string\"");

        var result = AvroSchemaCompatibility.Check(writer, reader);

        await Assert.That(result.IsCompatible).IsTrue();
        await Assert.That(result.Warnings).Contains(w => w.Kind == AvroCompatibilityKind.LogicalTypeChanged);
    }

    [Test]
    [Arguments("")]
    [Arguments("decimal")]
    [Arguments("timestamp-micros")]
    public async Task Create_RejectsTheSpecificationsNames(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => AvroLogicalType.Create(name, AvroSchemaType.String));

        await Assert.That(ex!.ParamName).IsEqualTo("name");
    }

    [Test]
    [Arguments(new AvroSchemaType[0])]
    [Arguments(new[] { AvroSchemaType.Record })]
    [Arguments(new[] { AvroSchemaType.String, AvroSchemaType.Null })]
    public async Task Create_RejectsTypesALogicalTypeCantAnnotate(AvroSchemaType[] validFor)
    {
        var ex = Assert.Throws<ArgumentException>(() => AvroLogicalType.Create("x", validFor));

        await Assert.That(ex!.ParamName).IsEqualTo("validFor");
    }

    [Test]
    public async Task TheOptions_RejectTheSpecificationsTypes_AndTwoOfOneName()
    {
        var builtIn = Assert.Throws<ArgumentException>(() => new AvroSchemaParseOptions { LogicalTypes = [AvroLogicalType.Uuid] });
        var twice = Assert.Throws<ArgumentException>(() => new AvroSchemaParseOptions { LogicalTypes = [s_country, AvroLogicalType.Create("iso-country", AvroSchemaType.Bytes)] });

        await Assert.That(builtIn!.Message).Contains("AvroLogicalType.Create");
        await Assert.That(twice!.Message).Contains("more than one logical type named 'iso-country'");
    }
}
