using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Serialization;

[assembly: AvroLogicalTypeConverter("iso-country", typeof(Conversions.CountryConverter))]

namespace AvroSharp.Generators.Consumer.Tests
{
    /// <summary>
    /// Converters by logical type (#268) as a project sets them: AvroSharpLogicalTypeConverters in the project file maps
    /// the logical type iso-country, which is the project's own, to Country through CountryConverter below.
    /// </summary>
    public class ConverterTests
    {
        [Test]
        public async Task ALogicalTypeOfYourOwn_IsReadAndWritten_ThroughItsConverter()
        {
            var parcel = new consumer.Parcel { Origin = new Conversions.Country("US"), Via = [new Conversions.Country("MX")] };

            var bytes = parcel.ToAvroBytes();
            var copy = consumer.Parcel.FromAvroBytes(bytes);
            var generic = GenericDatumReader.Create(consumer.Parcel.Schema).Read(bytes).AsRecord();

            await Assert.That(copy.Origin.Code).IsEqualTo("US");
            await Assert.That(copy.Via.Single().Code).IsEqualTo("MX");
            await Assert.That(copy.ReturnTo).IsNull();
            await Assert.That(copy.Home.Code).IsEqualTo("CA");
            await Assert.That(generic["origin"].AsString()).IsEqualTo("US");
        }

        [Test]
        public async Task AConverterTheSchemaNames_IsFoundInTheProject()
        {
            var labelled = new consumer.Labelled { More = { ["k"] = new Conversions.Label("v") } };

            var copy = consumer.Labelled.FromAvroBytes(labelled.ToAvroBytes());

            await Assert.That(copy.Label.Text).IsEqualTo("none");
            await Assert.That(copy.More["k"].Text).IsEqualTo("v");
        }

        [Test]
        public async Task SerializableTypes_UseAvroConverter_AndTheAssemblysConverters()
        {
            var tag = new Conversions.Tag { Origin = new Conversions.Country("NO"), Labels = [new Conversions.Label("a"), new Conversions.Label("b")] };

            var copy = Conversions.Tag.FromAvroBytes(tag.ToAvroBytes());
            var fields = ((AvroSharp.Schemas.RecordSchema)Conversions.Tag.Schema).Fields;

            await Assert.That(copy.Origin.Code).IsEqualTo("NO");
            await Assert.That(copy.Labels.Select(l => l.Text)).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(fields[0].Schema.Properties["logicalType"].GetString()).IsEqualTo("iso-country");
        }
    }
}

namespace Conversions
{
    public sealed class Country
    {
        public Country(string code) => Code = code;

        public string Code { get; }
    }

    // Generated code only calls it on default(CountryConverter); a stateless converter has nothing to compare.
#pragma warning disable CA1815
    public readonly struct CountryConverter : IAvroConverter<Country, string>
    {
        public string ToAvro(Country value) => value.Code;

        public Country FromAvro(string value) => new(value);
    }

    public sealed class Label
    {
        public Label(string text) => Text = text;

        public string Text { get; }
    }

    public readonly struct LabelConverter : IAvroConverter<Label, string>
    {
        public string ToAvro(Label value) => value.Text;

        public Label FromAvro(string value) => new(value);
    }
#pragma warning restore CA1815

#pragma warning disable CA1002, CA2227, MA0016 // a settable list, as generated types have
    [AvroSerializable]
    public partial class Tag
    {
        public Country Origin { get; set; } = new("US");

        [AvroConverter(typeof(LabelConverter))]
        public System.Collections.Generic.List<Label> Labels { get; set; } = [];
    }
#pragma warning restore CA1002, CA2227, MA0016
}
