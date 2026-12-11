using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Serialization;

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
#pragma warning restore CA1815
}
