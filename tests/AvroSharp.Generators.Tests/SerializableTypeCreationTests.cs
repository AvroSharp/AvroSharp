using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;

namespace AvroSharp.Generators.Tests;

/// <summary><c>[AvroSerializable]</c> types that are created from their fields (#305): positional records, primary constructors and init-only members.</summary>
public class SerializableTypeCreationTests
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Linq; using AvroSharp.Serialization; using AvroSharp.Schemas; namespace B; ";

    [Test]
    public async Task APositionalRecord_RoundTrips_WithItsAttributes()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial record Line(string Sku, int Quantity);
            [AvroSerializable] public partial record Order([property: AvroName("id")] long Id, Guid Key, string? Note, List<Line> Lines, Line First, Dictionary<string, Line?> Extra)
            {
                public int @event { get; set; }
                public string Tag { get; init; } = "initial";
            }
            public static class Probe
            {
                public static string Run()
                {
                    var order = new Order(7, new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), null, [new("a", 1), new("b", 2)], new("c", 3), new() { ["x"] = null, ["y"] = new("d", 4) }) { @event = 5, Tag = "t" };
                    var copy = Order.FromAvroBytes(order.ToAvroBytes());
                    var json = Order.FromAvroJson(order.ToAvroJson());
                    var names = string.Join(",", ((RecordSchema)Order.Schema).Fields.Select(f => f.Name));
                    return string.Join("|", names, Same(order, copy), Same(order, json), order is IAvroReadable, order is IAvroWritable);
                }

                private static bool Same(Order a, Order b) => a.Lines.SequenceEqual(b.Lines) && b.Extra["x"] is null && a.Extra["y"] == b.Extra["y"]
                    && a == b with { Lines = a.Lines, Extra = a.Extra };
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("id,Key,Note,Lines,First,Extra,event,Tag|True|True|False|True");
    }

    /// <summary>A class's primary constructor sets get-only properties, matched ignoring case; one without a parameter is no field.</summary>
    [Test]
    public async Task AClassWithAPrimaryConstructor_BindsItsParameters()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class Point(int x, int @class, string label = "unset")
            {
                public int X { get; } = x;
                public int Class { get; private set; } = @class;
                public string Label => label;
                public int Sum => X + Class;
            }
            [AvroSerializable] public partial class Options(int size, bool verbose = true) { public int Size { get; } = size; [AvroIgnore] public bool Verbose { get; } = verbose; }
            public static class Probe
            {
                public static string Run()
                {
                    var p = Point.FromAvroBytes(new Point(3, 4, "l").ToAvroBytes());
                    var o = Options.FromAvroBytes(new Options(9, false).ToAvroBytes());
                    return $"{p.X},{p.Class},{p.Label}|{((RecordSchema)Point.Schema).Fields.Count}|{o.Size},{o.Verbose}|{((RecordSchema)Options.Schema).Fields.Count}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("3,4,l|3|9,True|1");
    }

    [Test]
    public async Task InitOnlyAndRequiredMembers_AreSet_InheritedOnesToo()
    {
        const string Code = Usings + """
            public abstract record Entity(long Id) { public string Source { get; init; } = "none"; }
            [AvroSerializable] public partial record Customer(long Id, string Name) : Entity(Id);
            [AvroSerializable] public partial class Settings { public required string Name { get; init; } public int Level { get; set; } = 3; public DateTimeOffset? Since { get; init; } }
            [AvroSerializable] public partial class Mutable { public required string Name { get; set; } public required int Count { get; set; } }
            public static class Probe
            {
                public static string Run()
                {
                    var c = Customer.FromAvroBytes(new Customer(1, "Ada") { Source = "web" }.ToAvroBytes());
                    var s = Settings.FromAvroBytes(new Settings { Name = "n", Since = DateTimeOffset.UnixEpoch }.ToAvroBytes());
                    var m = Mutable.FromAvroBytes(new Mutable { Name = "m", Count = 2 }.ToAvroBytes());
                    return $"{c.Id},{c.Source},{c.Name}|{s.Name},{s.Level},{s.Since == DateTimeOffset.UnixEpoch}|{m.Name},{m.Count},{m is IAvroReadable}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("1,web,Ada|n,3,True|m,2,True");
    }

    /// <summary>Fields of another order, a promotion, a field the type lacks, a schema default, and an enum remapped.</summary>
    [Test]
    public async Task OlderData_IsResolved_IntoTheConstructor()
    {
        const string Code = Usings + """
            public enum Tier { [AvroEnumDefault] Unknown, Gold }
            [AvroSerializable] public partial record Member(string Name, long Visits, [property: AvroDefault("5")] int Level, Tier Tier, string? Note) { [AvroDefault("[1, 2]")] public List<int> Seen { get; init; } = []; }
            public static class Probe
            {
                public static string Run()
                {
                    var v1 = (RecordSchema)AvroSchema.Parse("{\"type\":\"record\",\"name\":\"B.Member\",\"fields\":[{\"name\":\"Gone\",\"type\":\"string\"},{\"name\":\"Visits\",\"type\":\"int\"},{\"name\":\"Tier\",\"type\":{\"type\":\"enum\",\"name\":\"B.Tier\",\"symbols\":[\"Iron\",\"Gold\"]}},{\"name\":\"Name\",\"type\":\"string\"}]}");
                    var record = new AvroSharp.Generic.GenericRecord(v1) { ["Gone"] = "x", ["Visits"] = 41, ["Name"] = "Grace", ["Tier"] = AvroSharp.Generic.AvroValue.FromEnum((EnumSchema)v1.GetField("Tier").Schema, "Gold") };
                    var m = Member.FromAvroBytes(AvroSharp.Generic.GenericDatumWriter.Create(v1).WriteToArray(record), v1);
                    return $"{m.Name},{m.Visits},{m.Level},{m.Tier},{m.Note is null},{string.Join("+", m.Seen)}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("Grace,41,5,Gold,True,1+2");
    }

    [Test]
    public async Task ContainerFiles_Unions_Recursion_AndFlattening_Work()
    {
        const string Code = Usings + """
            [AvroDerivedType(typeof(Leaf)), AvroDerivedType(typeof(Pair))] public abstract record Node;
            [AvroSerializable] public partial record Leaf(int Value) : Node;
            [AvroSerializable] public partial record Pair(Node Left, Node? Right) : Node;
            [AvroSerializable] public partial class Audit { public string By { get; set; } = ""; }
            [AvroSerializable] public partial record Document(string Title, [property: AvroFlatten] Audit Audit, Node Root);
            [AvroSerializable] public partial class Holder { public Leaf Leaf { get; set; } = new(0); }
            public static class Probe
            {
                public static string Run()
                {
                    var stream = new System.IO.MemoryStream();
                    using (var writer = AvroSharp.Containers.AvroFileWriter.Create<Document>(stream, new() { LeaveOpen = true }))
                    {
                        writer.Write(new Document("a", new Audit { By = "me" }, new Pair(new Leaf(1), new Pair(new Leaf(2), null))));
                        writer.Write(new Document("b", new Audit { By = "you" }, new Leaf(3)));
                    }

                    stream.Position = 0;
                    using var reader = AvroSharp.Containers.AvroFileReader.Open<Document>(stream);
                    var all = reader.ReadAll().ToList();
                    var holder = new Holder();
                    var data = new AvroSharp.IO.AvroReader(new Holder { Leaf = new Leaf(8) }.ToAvroBytes());
                    holder.ReadFrom(ref data);
                    return string.Join(";", all.Select(d => d.Title + d.Audit.By + d.Root)) + "|" + holder.Leaf.Value;
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("amePair { Left = Leaf { Value = 1 }, Right = Pair { Left = Leaf { Value = 2 }, Right =  } };byouLeaf { Value = 3 }|8");
    }

    /// <summary>Get works on every field; Put only on those that can be assigned after the value is created.</summary>
    [Test]
    public async Task Put_SetsOnlyWhatCanBeSet()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial record T(int A) { public int B { get; set; } public int C { get; init; } }
            public static class Probe
            {
                public static string Run()
                {
                    var t = new T(1) { B = 2, C = 3 };
                    t.Put(1, 20);
                    return $"{t.Get(0)},{t.Get(1)},{t.Get(2)}|{Error(() => t.Put(0, 1))}|{Error(() => t.Put(2, 1))}";
                }

                private static string Error(Action action)
                {
                    try { action(); return "none"; } catch (NotSupportedException ex) { return ex.Message; }
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("1,20,3|B.T.A can only be set when the value is created.|B.T.C can only be set when the value is created.");
    }

    /// <summary>More fields than one method reads: the fields pass between the methods by reference.</summary>
    [Test]
    public async Task ALargeRecord_IsReadInParts()
    {
        var parameters = string.Join(", ", Enumerable.Range(0, 150).Select(i => string.Create(CultureInfo.InvariantCulture, $"int F{i}")));
        var values = string.Join(", ", Enumerable.Range(0, 150));
        var code = Usings + $$"""
            [AvroSerializable] public partial record Large({{parameters}});
            public static class Probe
            {
                public static string Run()
                {
                    var large = new Large({{values}});
                    var older = AvroSchema.Parse(Large.SchemaJson.Replace("\"F0\"", "\"Other\"").Replace("{\"name\":\"F149\",\"type\":\"int\"}", "{\"name\":\"F149\",\"type\":\"int\"},{\"name\":\"F0\",\"type\":\"int\"}"));
                    var data = large.ToAvroBytes().Concat(new byte[] { 0 }).ToArray();
                    return (Large.FromAvroBytes(large.ToAvroBytes()) == large) + "," + (Large.FromAvroBytes(data, older) == large);
                }
            }
            """;

        await Assert.That(Run(code)).IsEqualTo("True,True");
    }

    /// <summary>Arrays and read-only interfaces, in immutable and settable types, nested in each other, nullable, and resolved.</summary>
    [Test]
    public async Task ArraysAndReadOnlyInterfaces_AreCollections()
    {
        const string Code = Usings + """
            public enum Color { Red, Green }
            [AvroSerializable] public partial record Item(int N);
            [AvroDerivedType(typeof(Dog))] public abstract class Animal { }
            [AvroSerializable] public partial class Dog : Animal { public string Name { get; set; } = ""; }
            [AvroSerializable] public partial record Bag(int[] Numbers, IReadOnlyList<Item> Items, IReadOnlyDictionary<string, Item> ByName, string?[] Names, Color[] Colors, byte[][] Blobs,
                IReadOnlyList<long>? Maybe, long[][] Grid, IReadOnlyDictionary<string, IReadOnlyList<double>> Nested, Guid[] Keys, IReadOnlyList<Animal>? Pets, List<int[]> Rows);
            [AvroSerializable] public partial class Plain { public double[] Values { get; set; } = []; public IReadOnlyDictionary<string, int> Counts { get; set; } = new Dictionary<string, int>(); public IReadOnlyList<string> Tags { get; set; } = []; }
            public static class Probe
            {
                public static string Run()
                {
                    var bag = new Bag([1, -2], new[] { new Item(3) }, new Dictionary<string, Item> { ["k"] = new(4) }, ["a", null], [Color.Green], [[1, 2], []], null, [[5], [6, 7]],
                        new Dictionary<string, IReadOnlyList<double>> { ["d"] = new[] { 1.5 } }, [Guid.Empty], [new Dog { Name = "Rex" }], [[8, 9]]);
                    var b = Bag.FromAvroBytes(bag.ToAvroBytes());
                    var plain = new Plain { Values = [1, 2.5], Counts = new Dictionary<string, int> { ["x"] = 1 }, Tags = ["t"] };
                    var data = new AvroSharp.IO.AvroReader(plain.ToAvroBytes());
                    var again = new Plain { Tags = new[] { "old" } };
                    again.ReadFrom(ref data);
                    var older = AvroSchema.Parse(Plain.SchemaJson.Replace("double", "int"));
                    var promoted = Plain.FromAvroBytes(new byte[] { 2, 6, 0, 0, 0 }, older);
                    again.Put(0, new[] { 9.0 });
                    return string.Join("|", string.Join(",", b.Numbers), b.Items[0].N, b.ByName["k"].N, b.Names[0] + (b.Names[1] is null), b.Colors[0], b.Blobs[0].Length + b.Blobs[1].Length,
                        b.Maybe is null, b.Grid[1][1], b.Nested["d"][0].ToString(System.Globalization.CultureInfo.InvariantCulture), b.Keys.Length, ((Dog)b.Pets![0]).Name, b.Rows[0][1],
                        again.Values[0], again.Counts["x"], again.Tags.Single(), promoted.Values[0]);
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("1,-2|3|4|aTrue|Green|2|True|7|1.5|1|Rex|9|9|1|t|3");
    }

    [Test]
    public async Task NestedTypes_Work_InEveryKindOfType()
    {
        const string Code = Usings + """
            public static partial class Outer
            {
                [AvroSerializable] public partial record Order(Line[] Lines, State State) { public enum Color { Red } }
                [AvroSerializable] public sealed partial class Line { public int N { get; set; } public @struct.Deep? Deep { get; set; } }
                public enum State { New, Old }
                public partial record struct @struct { internal partial interface I { [AvroSerializable] internal partial class InInterface { public int X { get; init; } } } [AvroSerializable] public partial class Deep { public string? Text { get; set; } } }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var o = Outer.Order.FromAvroBytes(new Outer.Order([new() { N = 1, Deep = new() { Text = "deep" } }], Outer.State.Old).ToAvroBytes());
                    var i = Outer.@struct.I.InInterface.FromAvroBytes(new Outer.@struct.I.InInterface { X = 5 }.ToAvroBytes());
                    return $"{o.Lines[0].N},{o.Lines[0].Deep!.Text},{o.State},{i.X}|{((RecordSchema)Outer.Order.Schema).FullName}|{AvroTypes.TryGet(typeof(Outer.Line), out _)}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("1,deep,Old,5|B.Order|True");
    }

    [Test]
    [Arguments("[AvroSerializable] public partial class T(int a) { public int B { get; set; } }")]
    [Arguments("[AvroSerializable] public partial class T(int a) { public long A { get; } = a; }")]
    [Arguments("[AvroSerializable] public partial record T([property: AvroIgnore] int A);")]
    public async Task AParameterWithoutAField_IsAnError(string code)
    {
        var (sources, diagnostics, _) = GeneratorHarness.RunTypes(Usings + code);

        await Assert.That(diagnostics.Single().Id).IsEqualTo("AVROGEN108");
        await Assert.That(sources).IsEmpty();
    }

    [Test]
    [Arguments("[AvroSerializable] public partial record U(int X); [AvroSerializable] public partial class T { [AvroFlatten] public U A { get; set; } = new(1); }", "AVROGEN120")]
    [Arguments("[AvroSerializable] public partial record T(int AvroFieldValues);", "AVROGEN117")]
    public async Task OtherLimits_AreErrors(string code, string id)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunTypes(Usings + code);

        await Assert.That(diagnostics.Single().Id).IsEqualTo(id);
    }

    // Compiled without a warning too, nullable ones included.
    private static string Run(string code)
    {
        var (_, generated, compiled) = GeneratorHarness.RunTypes(code);
        var problems = generated.Concat(compiled).Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }

        return (string)GeneratorHarness.LoadTypes(code).GetType("B.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
    }
}
