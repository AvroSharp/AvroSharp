using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary><c>[AvroSerializable]</c> structs (#305).</summary>
public class SerializableTypeStructTests
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Linq; using AvroSharp; using AvroSharp.Serialization; using AvroSharp.Schemas; namespace B; ";

    [Test]
    public async Task EveryKindOfStruct_RoundTrips()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial struct Point { public int X { get; set; } public int Y; }
            [AvroSerializable] public readonly partial record struct Money(long Cents, string Currency);
            [AvroSerializable] public partial record struct Pair(Point A, Point? B);
            [AvroSerializable] public readonly partial struct Range(int from, int to) { public int From { get; } = from; public int To { get; } = to; public int Length => To - From; }
            [AvroSerializable] public partial struct Named { public required string Name { get; init; } public List<Point> Points { get; set; } [AvroIgnore] public required int Ignored { get; set; } }
            [AvroSerializable] public partial struct Initialized { public Initialized() { } public int A { get; set; } = 5; public string B { get; set; } = "b"; }
            [AvroSerializable] public partial struct Empty { }
            [AvroSerializable] public partial class Holder
            {
                public Point One { get; set; }
                public Point? None { get; set; }
                public Point? Some { get; set; }
                public List<Money> Many { get; set; } = new();
                public Money?[] Maybe { get; set; } = [];
                public Dictionary<string, Point> Map { get; set; } = new();
                [AvroEntries] public Dictionary<int, Money> Entries { get; set; } = new();
                public Pair Pair { get; set; }
                public Range Range { get; set; }
                public Named Named { get; set; }
                public Initialized Initialized { get; set; }
                public Empty Empty { get; set; }
                [AvroUnion(typeof(Point), typeof(Money))] public object? Any { get; set; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var p = new Point { X = 1, Y = 2 };
                    var h = new Holder
                    {
                        One = p, Some = p, Many = [new(5, "EUR"), new(6, "USD")], Maybe = [null, new(7, "x")], Map = { ["k"] = p }, Entries = { [9] = new(8, "y") }, Pair = new(p, null), Range = new(3, 10),
                        Named = new() { Name = "n", Points = [p, p], Ignored = 4 }, Initialized = new() { A = 6 }, Any = new Money(1, "z"),
                    };
                    var reused = new Holder { Many = [new(1, "old")] };
                    var reader = new AvroSharp.IO.AvroReader(h.ToAvroBytes());
                    reused.ReadFrom(ref reader);
                    return string.Join("|", new[] { Holder.FromAvroBytes(h.ToAvroBytes()), Holder.FromAvroJson(h.ToAvroJson()), reused }.Select(c =>
                        $"{c.One.X}{c.One.Y},{c.None is null},{c.Some!.Value.Y},{string.Join("+", c.Many.Select(m => m.Cents + m.Currency))},{c.Maybe[0] is null},{c.Maybe[1]!.Value.Cents},{c.Map["k"].X},{c.Entries[9].Currency},{c.Pair.A.Y},{c.Pair.B is null},{c.Range.Length},{c.Named.Name}{c.Named.Points.Count}{c.Named.Ignored},{c.Initialized.A}{c.Initialized.B},{c.Any}"));
                }
            }
            """;

        const string Expected = "12,True,2,5EUR+6USD,True,7,1,y,2,True,7,n20,6b,Money { Cents = 1, Currency = z }";
        await Assert.That(Run(Code)).IsEqualTo(Expected + "|" + Expected + "|" + Expected);
    }

    [Test]
    public async Task AStructOnItsOwn_WorksWithEveryApi()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial record struct Tick(long At, double Price) { [AvroDefault("\"none\"")] public string Note { get; set; } = "none"; }
            public static class Probe
            {
                public static string Run()
                {
                    var tick = new Tick(1, 2.5) { Note = "a" };
                    var stream = new System.IO.MemoryStream();
                    using (var writer = AvroSharp.Containers.AvroFileWriter.Create<Tick>(stream, new() { LeaveOpen = true }))
                    {
                        writer.Write(tick);
                        writer.Write(tick with { At = 2 });
                    }

                    stream.Position = 0;
                    using var reader = AvroSharp.Containers.AvroFileReader.Open<Tick>(stream);
                    var all = reader.ReadAll().ToList();
                    var older = AvroSchema.Parse("{\"type\":\"record\",\"name\":\"B.Tick\",\"fields\":[{\"name\":\"Gone\",\"type\":\"int\"},{\"name\":\"Price\",\"type\":\"float\"},{\"name\":\"At\",\"type\":\"int\"}]}");
                    var resolved = Tick.FromAvroBytes(new byte[] { 0, 0, 0, 0x20, 0x40, 6 }, older);
                    var message = Tick.FromAvroBytes(AvroSerializer.Serialize(tick));
                    IAvroSpecificRecord boxed = tick;
                    boxed.Put(0, 7L);
                    return $"{all.Count},{all[1].At},{all[0] == tick}|{resolved.At},{resolved.Price == 2.5},{resolved.Note}|{message == tick}|{boxed.Get(0)}|{AvroTypes.TryGet(typeof(Tick), out _)}|{boxed is IAvroReadable}|{Error(() => default(Tick).ToAvroBytes())}";
                }

                private static string Error(Action action)
                {
                    try { action(); return "none"; } catch (AvroException ex) { return ex.Message.Split('.')[0]; }
                }
            }
            """;

        var result = Run(Code);
        await Assert.That(result).StartsWith("2,2,True|3,True,none|True|7|True|False|");
        await Assert.That(result).DoesNotEndWith("none");
    }

    /// <summary>An interface's structs and classes as a union.</summary>
    [Test]
    public async Task AnInterfaceUnion_TakesStructs()
    {
        const string Code = Usings + """
            [AvroDerivedType(typeof(Circle))] [AvroDerivedType(typeof(Label))] public interface IShape { }
            [AvroSerializable] public partial record struct Circle(int R) : IShape;
            [AvroSerializable] public partial record Label(string Text) : IShape;
            [AvroSerializable] public partial record Drawing(List<IShape> Shapes, IShape? Last);
            public static class Probe
            {
                public static string Run()
                {
                    var d = Drawing.FromAvroBytes(new Drawing([new Circle(3), new Label("t")], new Circle(4)).ToAvroBytes());
                    return string.Join("+", d.Shapes) + "," + d.Last;
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("Circle { R = 3 }+Label { Text = t },Circle { R = 4 }");
    }

    [Test]
    [Arguments(LanguageVersion.CSharp7_3)]
    [Arguments(LanguageVersion.CSharp8)]
    [Arguments(LanguageVersion.CSharp10)]
    public async Task AStruct_CompilesWithOlderCSharp(LanguageVersion version)
    {
        const string Code = "using System.Collections.Generic; using AvroSharp.Serialization; namespace B { [AvroSerializable] public partial struct P { public int X { get; set; } public string S; } "
            + "[AvroSerializable] public partial class T { public P A { get; set; } public P? B { get; set; } public List<P> C { get; set; } } }";
        var (sources, generated, compiled) = GeneratorHarness.RunTypes(version, Code);

        await Assert.That(sources.Length).IsEqualTo(2);
        await Assert.That(generated.Concat(compiled).Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
    }

    [Test]
    [Arguments("[AvroSerializable] public struct T { public int A { get; set; } }", "AVROGEN101")]
    [Arguments("[AvroSerializable] public ref partial struct T { public int A { get; set; } }", "AVROGEN101")]
    [Arguments("[AvroSerializable] public partial struct T<U> { public int A { get; set; } }", "AVROGEN107")]
    [Arguments("public struct P { public int X { get; set; } } [AvroSerializable] public partial class T { public P A { get; set; } }", "AVROGEN102")]
    [Arguments("[AvroSerializable] public partial struct P { public int X { get; set; } } [AvroSerializable] public partial class T { [AvroFlatten] public P A { get; set; } }", "AVROGEN120")]
    public async Task AStructItCannotMap_IsReported(string code, string id)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunTypes(Usings + code);

        await Assert.That(diagnostics.Select(d => d.Id)).Contains(id);
    }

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
