using System.Threading.Tasks;

namespace AvroSharp.Generators.Tests;

/// <summary>
/// <c>[AvroSerializable]</c> class hierarchies as unions (<c>[AvroDerivedType]</c>, and <c>[AvroUnion]</c> on a member
/// of a base type) and <c>[AvroFlatten]</c> (#270).
/// </summary>
public class SerializableTypeHierarchyTests
{
    private const string Usings = "using System; using System.Linq; using System.Collections.Generic; using AvroSharp.Serialization; using AvroSharp.Schemas; namespace H; ";

    private const string Payments = """
        [AvroDerivedType(typeof(Card))]
        [AvroDerivedType(typeof(Cash))]
        public abstract class Payment { public int Cents { get; set; } }
        [AvroSerializable] public partial class Card : Payment { public string Number { get; set; } = ""; }
        [AvroSerializable] public partial class Cash : Payment { }
        static class Show
        {
            public static string Of(Payment? p) => p switch { Card c => "Card(" + c.Cents + "," + c.Number + ")", Cash c => "Cash(" + c.Cents + ")", null => "null", _ => "?" };
        }
        """;

    [Test]
    public async Task AMemberOfABaseType_IsAUnionOfItsDerivedTypes_AsMemberNullableListAndDictionary()
    {
        const string Code = Usings + Payments + """
            [AvroSerializable] public partial class Order
            {
                public Payment Payment { get; set; } = new Cash();
                public Payment? Refund { get; set; }
                public List<Payment> Splits { get; set; } = new();
                public Dictionary<string, Payment?> ByName { get; set; } = new();
            }
            public static class Probe
            {
                public static string Run()
                {
                    var order = new Order
                    {
                        Payment = new Card { Cents = 100, Number = "4111" },
                        Splits = { new Cash { Cents = 1 }, new Card { Cents = 2, Number = "5" } },
                        ByName = { ["a"] = new Cash { Cents = 3 }, ["b"] = null },
                    };
                    var read = Order.FromAvroBytes(order.ToAvroBytes());
                    var refund = Order.FromAvroBytes(new Order { Refund = new Cash { Cents = 9 } }.ToAvroBytes());
                    return Show.Of(read.Payment) + "|" + Show.Of(read.Refund) + "|" + string.Join(",", read.Splits.Select(Show.Of)) + "|"
                        + string.Join(",", read.ByName.OrderBy(e => e.Key).Select(e => e.Key + "=" + Show.Of(e.Value))) + "|" + Show.Of(refund.Refund) + "|" + Order.Schema.CanonicalForm;
                }
            }
            """;

        var result = Run(Code);

        const string Card = """{"name":"H.Card","type":"record","fields":[{"name":"Cents","type":"int"},{"name":"Number","type":"string"}]}""";
        const string Cash = """{"name":"H.Cash","type":"record","fields":[{"name":"Cents","type":"int"}]}""";
        await Assert.That(result).IsEqualTo(
            "Card(100,4111)|null|Cash(1),Card(2,5)|a=Cash(3),b=null|Cash(9)|"
            + """{"name":"H.Order","type":"record","fields":[{"name":"Payment","type":[""" + Card + "," + Cash + """]},{"name":"Refund","type":["null","H.Card","H.Cash"]},{"name":"Splits","type":{"type":"array","items":["H.Card","H.Cash"]}},{"name":"ByName","type":{"type":"map","values":["null","H.Card","H.Cash"]}}]}""");
    }

    [Test]
    public async Task AnInterfaceWithOneDerivedType_IsAUnionOfOneBranch()
    {
        const string Code = Usings + """
            [AvroDerivedType(typeof(Circle))] public interface IShape { }
            [AvroSerializable] public partial class Circle : IShape { public double Radius { get; set; } }
            [AvroSerializable] public partial class Drawing { public IShape Shape { get; set; } = new Circle(); public IShape? Optional { get; set; } }
            public static class Probe
            {
                public static string Run()
                {
                    var read = Drawing.FromAvroBytes(new Drawing { Shape = new Circle { Radius = 2.5 }, Optional = new Circle { Radius = 1 } }.ToAvroBytes());
                    var none = Drawing.FromAvroBytes(new Drawing().ToAvroBytes());
                    return ((Circle)read.Shape).Radius + "," + ((Circle)read.Optional!).Radius + "," + (none.Optional is null) + "|" + Drawing.Schema.CanonicalForm;
                }
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("2.5,1,True|" + """{"name":"H.Drawing","type":"record","fields":[{"name":"Shape","type":[{"name":"H.Circle","type":"record","fields":[{"name":"Radius","type":"double"}]}]},{"name":"Optional","type":["null","H.Circle"]}]}""");
    }

    [Test]
    public async Task AValueOfAnotherDerivedType_IsAnErrorWhenWriting()
    {
        const string Code = Usings + Payments + """
            public class Voucher : Payment { }
            [AvroSerializable] public partial class Order { public Payment Payment { get; set; } = new Cash(); }
            public static class Probe
            {
                public static string Run()
                {
                    try
                    {
                        new Order { Payment = new Voucher() }.ToAvroBytes();
                        return "written";
                    }
                    catch (AvroSharp.AvroException ex)
                    {
                        return ex.Message;
                    }
                }
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("Field 'H.Order.Payment': a value of type H.Voucher matches no branch of its union.");
    }

    [Test]
    public async Task AvroUnion_OnAMemberOfABaseType_ListsItsOwnBranches()
    {
        const string Code = Usings + Payments + """
            [AvroSerializable] public partial class Till { [AvroUnion(typeof(Cash))] public Payment Takings { get; set; } = new Cash(); }
            public static class Probe
            {
                public static string Run() => Show.Of(Till.FromAvroBytes(new Till { Takings = new Cash { Cents = 5 } }.ToAvroBytes()).Takings) + "|" + Till.Schema.CanonicalForm;
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("Cash(5)|" + """{"name":"H.Till","type":"record","fields":[{"name":"Takings","type":[{"name":"H.Cash","type":"record","fields":[{"name":"Cents","type":"int"}]}]}]}""");
    }

    [Test]
    public async Task AHierarchyField_IsPutAndGot_AndResolvedFromAnotherSchemaVersion()
    {
        const string Code = Usings + Payments + """
            [AvroSerializable] public partial class Order { public Payment Payment { get; set; } = new Cash(); public Payment? Refund { get; set; } }
            public static class Probe
            {
                public static string Run()
                {
                    IAvroSpecificRecord record = new Order();
                    record.Put(0, new Card { Cents = 4, Number = "1" });
                    record.Put(1, null);
                    string mismatch;
                    try
                    {
                        record.Put(0, "text");
                        mismatch = "put";
                    }
                    catch (AvroSharp.AvroException)
                    {
                        mismatch = "mismatch";
                    }

                    // The writer's schema has only the payment, the cash first: resolved by branch name.
                    var v1 = AvroSchema.Parse("{\"type\":\"record\",\"name\":\"H.Order\",\"fields\":[{\"name\":\"Payment\",\"type\":[{\"type\":\"record\",\"name\":\"H.Cash\",\"fields\":[{\"name\":\"Cents\",\"type\":\"int\"}]},{\"type\":\"record\",\"name\":\"H.Card\",\"fields\":[{\"name\":\"Cents\",\"type\":\"int\"},{\"name\":\"Number\",\"type\":\"string\"}]}]}]}");
                    var data = new byte[] { 2, 6, 2, (byte)'7' };
                    var read = Order.FromAvroBytes(data, v1);
                    return Show.Of((Payment?)record.Get(0)) + "," + Show.Of((Payment?)record.Get(1)) + "," + mismatch + "|" + Show.Of(read.Payment) + "," + Show.Of(read.Refund);
                }
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("Card(4,1),null,mismatch|Card(3,7),null");
    }

    [Test]
    public async Task AFlattenedMember_PutsItsFieldsIntoTheRecord_NestedToo()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class Stamp { public long At { get; set; } }
            [AvroSerializable(FieldNames = AvroNaming.CamelCase)] public partial class Audit { public string CreatedBy { get; set; } = ""; [AvroFlatten] public Stamp Created { get; set; } = new(); }
            [AvroSerializable] public partial class Document
            {
                public string Title { get; set; } = "";
                [AvroFlatten] public Audit Audit { get; set; } = new();
                public int Pages { get; set; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var read = Document.FromAvroBytes(new Document { Title = "T", Audit = new Audit { CreatedBy = "ada", Created = new Stamp { At = 42 } }, Pages = 3 }.ToAvroBytes());
                    return read.Title + "," + read.Audit.CreatedBy + "," + read.Audit.Created.At + "," + read.Pages + "|" + Document.Schema.CanonicalForm;
                }
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("T,ada,42,3|" + """{"name":"H.Document","type":"record","fields":[{"name":"Title","type":"string"},{"name":"createdBy","type":"string"},{"name":"At","type":"long"},{"name":"Pages","type":"int"}]}""");
    }

    [Test]
    public async Task AFlattenedMember_IsCreatedByReaders_AndNullIsAnErrorWhenWriting()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class Audit { [AvroDefault("\"none\"")] public string CreatedBy { get; set; } = ""; }
            [AvroSerializable] public partial class Document
            {
                public Document() { }
                public Document(bool withoutAudit) { Audit = null!; }
                public string Title { get; set; } = "";
                [AvroFlatten] public Audit Audit { get; set; } = new();
            }
            public static class Probe
            {
                public static string Run()
                {
                    string written;
                    try
                    {
                        new Document(withoutAudit: true).ToAvroBytes();
                        written = "written";
                    }
                    catch (AvroSharp.AvroException ex)
                    {
                        written = ex.Message;
                    }

                    // Refilling a value whose flattened member is null, and reading data without the flattened field.
                    var reused = new Document(withoutAudit: true);
                    var bytes = new Document { Title = "a", Audit = new Audit { CreatedBy = "b" } }.ToAvroBytes();
                    var reader = new AvroSharp.IO.AvroReader(bytes);
                    ((IAvroReadable)reused).ReadFrom(ref reader);
                    var v1 = AvroSchema.Parse("{\"type\":\"record\",\"name\":\"H.Document\",\"fields\":[{\"name\":\"Title\",\"type\":\"string\"}]}");
                    var old = Document.FromAvroBytes(new byte[] { 2, (byte)'x' }, v1);
                    IAvroSpecificRecord put = new Document(withoutAudit: true);
                    put.Put(1, "c");
                    IAvroSpecificRecord got = new Document(withoutAudit: true);
                    return written + "|" + reused.Title + reused.Audit.CreatedBy + "|" + old.Title + "," + old.Audit.CreatedBy + "|" + put.Get(1) + "," + (got.Get(1) ?? "null");
                }
            }
            """;

        var result = Run(Code);

        await Assert.That(result).IsEqualTo("Member 'Document.Audit' is null, but its fields are flattened into the record, so it must have a value.|ab|x,none|c,null");
    }

    private static string Run(string code) =>
        (string)GeneratorHarness.LoadTypes(code).GetType("H.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
}
