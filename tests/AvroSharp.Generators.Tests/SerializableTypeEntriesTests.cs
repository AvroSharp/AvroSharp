using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;

namespace AvroSharp.Generators.Tests;

/// <summary><c>[AvroEntries]</c> (#308): dictionaries with keys that aren't strings, as arrays of key and value records.</summary>
public class SerializableTypeEntriesTests
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Linq; using AvroSharp.Serialization; using AvroSharp.Schemas; namespace B; ";

    [Test]
    public async Task EveryKeyType_RoundTrips()
    {
        const string Code = Usings + """
            public enum Color { Red, Green }
            [AvroSerializable] public partial record Item(string Name);
            [AvroSerializable] public partial class T
            {
                [AvroEntries] public Dictionary<int, Item> Ints { get; set; } = new();
                [AvroEntries] public Dictionary<long, string?> Longs { get; set; } = new();
                [AvroEntries] public IReadOnlyDictionary<Guid, List<int>> Guids { get; set; } = new Dictionary<Guid, List<int>>();
                [AvroEntries] public Dictionary<DateOnly, Dictionary<string, double>>? Dates { get; set; }
                [AvroEntries] public Dictionary<Color, DateTimeOffset> Colors { get; set; } = new();
                [AvroEntries] public Dictionary<int, T>? Children { get; set; }
                [AvroEntries] public Dictionary<int, int> Empty { get; set; } = new();
            }
            public static class Probe
            {
                public static string Run()
                {
                    var id = new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
                    var t = new T
                    {
                        Ints = { [int.MinValue] = new("a"), [7] = new("b") },
                        Longs = { [long.MaxValue] = null, [0] = "zero" },
                        Guids = new Dictionary<Guid, List<int>> { [id] = [1, 2] },
                        Dates = new() { [new DateOnly(2026, 12, 24)] = new() { ["x"] = 1.5 } },
                        Colors = { [Color.Green] = DateTimeOffset.UnixEpoch },
                        Children = new() { [3] = new T { Ints = { [1] = new("child") } } },
                    };
                    var refilled = new T { Ints = { [99] = new("old") } };
                    var reader = new AvroSharp.IO.AvroReader(t.ToAvroBytes());
                    refilled.ReadFrom(ref reader);
                    return string.Join("|", new[] { T.FromAvroBytes(t.ToAvroBytes()), T.FromAvroJson(t.ToAvroJson()), refilled }.Select(c =>
                        string.Join(";", c.Ints.Count, c.Ints[int.MinValue].Name, c.Longs[long.MaxValue] is null, c.Longs[0], c.Guids[id].Sum(), c.Dates![new(2026, 12, 24)]["x"] == 1.5, c.Colors[Color.Green].ToUnixTimeSeconds(), c.Children![3].Ints[1].Name, c.Children[3].Dates is null, c.Empty.Count)));
                }
            }
            """;

        const string Expected = "2;a;True;zero;3;True;0;child;True;0";
        await Assert.That(Run(Code)).IsEqualTo(Expected + "|" + Expected + "|" + Expected);
    }

    [Test]
    public async Task TheSchema_NamesTheRecordAfterTheMember_OrAsTheAttributeSays()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class Prices { [AvroEntries] public Dictionary<int, long> ById { get; set; } = new(); }
            [AvroSerializable] public partial class T
            {
                [AvroFlatten] public Prices Prices { get; set; } = new();
                public Prices More { get; set; } = new();
                [AvroEntries(Name = "Pair", Namespace = "x.y")] public Dictionary<int, long> Named { get; set; } = new();
            }
            public static class Probe
            {
                public static string Run()
                {
                    var t = T.FromAvroBytes(new T { Prices = { ById = { [1] = 2 } }, More = { ById = { [3] = 4 } }, Named = { [5] = 6 } }.ToAvroBytes());
                    return $"{t.Prices.ById[1]},{t.More.ById[3]},{t.Named[5]} {T.Schema.CanonicalForm}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("""
            2,4,6 {"name":"B.T","type":"record","fields":[{"name":"ById","type":{"type":"array","items":{"name":"B.PricesByIdEntry","type":"record","fields":[{"name":"key","type":"int"},{"name":"value","type":"long"}]}}},{"name":"More","type":{"name":"B.Prices","type":"record","fields":[{"name":"ById","type":{"type":"array","items":"B.PricesByIdEntry"}}]}},{"name":"Named","type":{"type":"array","items":{"name":"x.y.Pair","type":"record","fields":[{"name":"key","type":"int"},{"name":"value","type":"long"}]}}}]}
            """);
    }

    [Test]
    public async Task ValuesEvolve_AndTheLastOfADuplicateKeyWins()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class Item { public string Name { get; set; } = ""; [AvroDefault("5")] public int Added { get; set; } }
            [AvroSerializable] public partial record T([property: AvroEntries] Dictionary<long, Item> Items, [property: AvroEntries, AvroDefault("[{\"key\": 1, \"value\": 2}]")] Dictionary<int, int> New);
            public static class Probe
            {
                public static string Run()
                {
                    const string Old = "{\"type\":\"record\",\"name\":\"B.T\",\"fields\":[{\"name\":\"Items\",\"type\":{\"type\":\"array\",\"items\":{\"type\":\"record\",\"name\":\"TItemsEntry\",\"fields\":[{\"name\":\"key\",\"type\":\"int\"},{\"name\":\"value\",\"type\":{\"type\":\"record\",\"name\":\"Item\",\"fields\":[{\"name\":\"Gone\",\"type\":\"int\"},{\"name\":\"Name\",\"type\":\"string\"}]}}]}}}]}";
                    // Two entries with key 7: names a, then b.
                    var t = T.FromAvroBytes(new byte[] { 4, 14, 0, 2, 97, 14, 0, 2, 98, 0 }, AvroSchema.Parse(Old));
                    return $"{t.Items.Count},{t.Items[7].Name},{t.Items[7].Added},{t.New[1]}";
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("1,b,5,2");
    }

    /// <summary>The member's converter is for the values, also when the keys have its type.</summary>
    [Test]
    public async Task AConverter_ConvertsTheValuesOnly()
    {
        const string Code = Usings + """
            public readonly struct Hex : IAvroConverter<int, string>
            {
                public string ToAvro(int value) => value.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
                public int FromAvro(string value) => Convert.ToInt32(value, 16);
            }
            [AvroSerializable] public partial class T { [AvroEntries, AvroConverter(typeof(Hex))] public Dictionary<int, int> A { get; set; } = new(); }
            public static class Probe
            {
                public static string Run()
                {
                    var data = new T { A = { [1] = 255 } }.ToAvroBytes();
                    return Convert.ToHexString(data) + "," + T.FromAvroBytes(data).A[1];
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("020204464600,255");
    }

    /// <summary>A schema and data of Apache Avro Java 1.12.2's ReflectDatumWriter, for a class with Map&lt;Color, Integer&gt;, Map&lt;Integer, Item&gt; and Map&lt;Long, String&gt;.</summary>
    [Test]
    public async Task JavaReflectData_IsRead()
    {
        const string Code = Usings + """"
            public enum Color { RED, GREEN }
            [AvroSerializable] public partial class Item { public int n { get; set; } public string name { get; set; } = ""; }
            [AvroSerializable(Namespace = "Pairs")] public partial class Holder
            {
                [AvroEntries(Name = "Pair12e8d506b6e872a")] public Dictionary<Color, int> colors { get; set; } = new();
                [AvroEntries(Name = "Pair22979f0435850e5e")] public Dictionary<int, Item> items { get; set; } = new();
                [AvroEntries(Name = "PairLongString")] public Dictionary<long, string> names { get; set; } = new();
            }
            public static class Probe
            {
                public static string Run()
                {
                    var writer = AvroSchema.Parse("""
                        {"type":"record","name":"Holder","namespace":"Pairs","fields":[{"name":"colors","type":{"type":"array","items":{"type":"record","name":"Pair12e8d506b6e872a","namespace":"org.apache.avro.reflect","fields":[{"name":"key","type":{"type":"enum","name":"Color","namespace":"Pairs","symbols":["RED","GREEN"]}},{"name":"value","type":"int"}]},"java-class":"java.util.Map"}},{"name":"items","type":{"type":"array","items":{"type":"record","name":"Pair22979f0435850e5e","namespace":"org.apache.avro.reflect","fields":[{"name":"key","type":"int"},{"name":"value","type":{"type":"record","name":"Item","namespace":"Pairs","fields":[{"name":"n","type":"int"},{"name":"name","type":"string"}]}}]},"java-class":"java.util.Map"}},{"name":"names","type":{"type":"array","items":{"type":"record","name":"PairLongString","namespace":"org.apache.avro.reflect","fields":[{"name":"key","type":"long"},{"name":"value","type":"string"}]},"java-class":"java.util.Map"}}]}
                        """);
                    var data = Convert.FromHexString("02020A00040E020A736576656E01040A6D696E757300028080808080400662696700");
                    var h = Holder.FromAvroBytes(data, writer);
                    return $"{h.colors[Color.GREEN]},{h.items[7].name},{h.items[-1].n},{h.names[1L << 40]},{h.ToAvroBytes().AsSpan().SequenceEqual(data)}";
                }
            }
            """";

        await Assert.That(Run(Code)).IsEqualTo("5,seven,2,big,True");
    }

    [Test]
    [Arguments("[AvroEntries] public Dictionary<double, int> A { get; set; } = new();", "AVROGEN102", "takes int, long, Guid, DateOnly and enum keys")]
    [Arguments("public Dictionary<int, int> A { get; set; } = new();", "AVROGEN102", "Give the member [AvroEntries]")]
    [Arguments("[AvroEntries] public List<Dictionary<int, int>> A { get; set; } = new();", "AVROGEN102", "not for one inside another collection")]
    [Arguments("[AvroEntries] public Dictionary<string, int> A { get; set; } = new();", "AVROGEN112", "[AvroEntries] does not apply")]
    [Arguments("[AvroEntries] public int A { get; set; }", "AVROGEN112", "[AvroEntries] does not apply")]
    [Arguments("[AvroEntries(Name = \"T\")] public Dictionary<int, int> A { get; set; } = new();", "AVROGEN113", "The Avro name B.T is used by both")]
    [Arguments("[AvroEntries(Name = \"a b\")] public Dictionary<int, int> A { get; set; } = new();", "AVROGEN104", "a b")]
    public async Task AMemberItCannotMap_IsReported(string member, string id, string message)
    {
        var (_, diagnostics, _) = GeneratorHarness.RunTypes(Usings + "[AvroSerializable] public partial class T { " + member + " }");

        await Assert.That(diagnostics.Any(d => string.Equals(d.Id, id, StringComparison.Ordinal) && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains(message, StringComparison.Ordinal))).IsTrue();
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
