using System.Linq;
using System.Threading.Tasks;
using AvroSharp.Generic;
using AvroSharp.Serialization;

namespace AvroSharp.Generators.Consumer.Tests
{
    /// <summary>
    /// Type overrides (#18) as a project sets them: AvroSharpTypeOverrides in the project file makes Shipment use the
    /// [AvroSerializable] Address below for consumer.shared.Address, which is then not generated from address.avsc.
    /// </summary>
    public class TypeOverrideTests
    {
        [Test]
        public async Task TheOverriddenRecord_IsReadAndWritten_WithTheExistingType()
        {
            var shipment = new consumer.Shipment
            {
                Id = 7,
                To = new Overrides.Address { Street = "Elm", Kind = consumer.shared.AddressKind.WORK },
                Stops = [new Overrides.Address { Street = "Oak" }],
            };

            var bytes = shipment.ToAvroBytes();
            var copy = consumer.Shipment.FromAvroBytes(bytes);
            var generic = GenericDatumReader.Create(consumer.Shipment.Schema).Read(bytes).AsRecord();

            await Assert.That(copy.To.Street).IsEqualTo("Elm");
            await Assert.That(copy.To.Kind).IsEqualTo(consumer.shared.AddressKind.WORK);
            await Assert.That(copy.Stops.Single().Street).IsEqualTo("Oak");
            await Assert.That(copy.ReturnTo).IsNull();
            await Assert.That(generic["to"].AsRecord()["street"].AsString()).IsEqualTo("Elm");
        }

        [Test]
        public async Task TheOverriddenRecord_IsNotGenerated()
        {
            var assembly = typeof(consumer.Shipment).Assembly;

            await Assert.That(assembly.GetType("consumer.shared.Address")).IsNull();
            await Assert.That(typeof(consumer.Shipment).GetProperty("To")!.PropertyType).IsEqualTo(typeof(Overrides.Address));
        }
    }
}

namespace consumer.shared
{
    /// <summary>The enum of address.avsc, which is not generated since only the overridden record uses it.</summary>
    public enum AddressKind
    {
        HOME,
        WORK,
    }
}

namespace Overrides
{
    /// <summary>The existing type for consumer.shared.Address: its schema has address.avsc's canonical form.</summary>
    [AvroSerializable(Name = "Address", Namespace = "consumer.shared", FieldNames = AvroNaming.CamelCase)]
    public partial class Address
    {
        public string Street { get; set; } = "";

        public consumer.shared.AddressKind Kind { get; set; }
    }
}
