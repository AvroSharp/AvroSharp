using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;

namespace AvroSharp.Generators.Tests;

/// <summary>Members of <c>[AvroSerializable]</c> types whose C# type and Avro type differ (#305): enums with any values, and narrow integers.</summary>
public class SerializableTypeValueTests
{
    private const string Usings = "using System; using System.Collections.Generic; using System.Linq; using AvroSharp; using AvroSharp.Serialization; using AvroSharp.Schemas; namespace B; ";

    [Test]
    public async Task EnumsWithAnyValues_GoByName()
    {
        const string Code = Usings + """
            public enum Status { Unknown = -1, [AvroName("OK")] Ok = 200, Success = 200, @default = 404 }
            public enum Big : ulong { Max = ulong.MaxValue, Zero = 0 }
            public enum Wide : long { A, B }
            [AvroSerializable] public partial class T
            {
                public Status One { get; set; } = Status.Unknown;
                public Status? Maybe { get; set; }
                public List<Status> Many { get; set; } = new();
                public Dictionary<string, Status?> Map { get; set; } = new();
                [AvroEntries] public Dictionary<Status, int> Keys { get; set; } = new();
                public Big Big { get; set; }
                public Wide Wide { get; set; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var t = new T { One = Status.Success, Maybe = Status.@default, Many = [Status.Unknown, Status.Ok], Map = { ["n"] = null, ["d"] = Status.@default }, Keys = { [Status.Ok] = 1 }, Big = Big.Max, Wide = Wide.B };
                    var symbols = string.Join(",", ((EnumSchema)((RecordSchema)T.Schema).Fields[0].Schema).Symbols);
                    return string.Join("|", new[] { T.FromAvroBytes(t.ToAvroBytes()), T.FromAvroJson(t.ToAvroJson()) }.Select(c =>
                        $"{(int)c.One},{(int)c.Maybe!},{string.Join("+", c.Many.Select(m => (int)m))},{c.Map["n"] is null},{(int)c.Map["d"]!},{c.Keys[Status.Success]},{c.Big},{c.Wide}"))
                        + "|" + symbols + "|" + t.ToAvroBytes()[0] + "|" + Error(() => new T { One = (Status)7 }.ToAvroBytes()) + "|" + Error(() => new T { Wide = (Wide)(1L << 32) }.ToAvroBytes());
                }

                private static string Error(Action action)
                {
                    try { action(); return "none"; } catch (AvroException ex) { return ex.Message; }
                }
            }
            """;

        const string Values = "200,404,-1+200,True,404,1,Max,B";
        await Assert.That(Run(Code)).IsEqualTo(Values + "|" + Values + "|Unknown,OK,Success,default|2|Field 'B.T.One': the enum value 7 has no symbol.|Field 'B.T.Wide': the enum value 4294967296 has no symbol.");
    }

    [Test]
    public async Task EnumsWithAnyValues_AreResolvedByName()
    {
        const string Code = Usings + """"
            public enum Status { [AvroEnumDefault] Other = 5, Ok = 200, Missing = 404 }
            [AvroSerializable] public partial record T(Status A, List<Status> B, [property: AvroDefault("\"Missing\"")] Status Added);
            public static class Probe
            {
                public static string Run()
                {
                    var old = AvroSchema.Parse("""{"type":"record","name":"B.T","fields":[{"name":"A","type":{"type":"enum","name":"Status","symbols":["Missing","Gone","Ok"]}},{"name":"B","type":{"type":"array","items":"Status"}}]}""");
                    var t = T.FromAvroBytes(new byte[] { 0, 4, 2, 4, 0 }, old);
                    return $"{t.A},{string.Join("+", t.B)},{t.Added}";
                }
            }
            """";

        await Assert.That(Run(Code)).IsEqualTo("Missing,Other+Ok,Missing");
    }

    /// <summary>An enum with the values 0, 1, 2 and so on keeps the code it had: a cast.</summary>
    [Test]
    public async Task APositionalEnum_IsCast()
    {
        var (sources, _, _) = GeneratorHarness.RunTypes(Usings + "public enum E : byte { A, B } [AvroSerializable] public partial class T { public E A { get; set; } }");

        await Assert.That(sources.Single().SourceText.ToString()).Contains("CheckEnumOrdinal((int)value.A, 2");
    }

    [Test]
    public async Task NarrowIntegers_RoundTrip()
    {
        const string Code = Usings + """
            public readonly struct Percent : IAvroConverter<string, short>
            {
                public short ToAvro(string value) => short.Parse(value);
                public string FromAvro(short value) => value.ToString();
            }
            [AvroSerializable] public partial class T
            {
                public sbyte A { get; set; }
                public byte B { get; set; }
                public short C { get; set; }
                public ushort D { get; set; }
                public uint E { get; set; }
                public short? F { get; set; }
                public List<short> G { get; set; } = new();
                public uint[] H { get; set; } = [];
                public Dictionary<string, byte?> I { get; set; } = new();
                [AvroConverter(typeof(Percent))] public string J { get; set; } = "0";
                [AvroDefault("7")] public byte? K { get; set; }
            }
            public static class Probe
            {
                public static string Run()
                {
                    var t = new T { A = sbyte.MinValue, B = byte.MaxValue, C = short.MinValue, D = ushort.MaxValue, E = uint.MaxValue, F = -2, G = [1, -1], H = [uint.MaxValue], I = { ["x"] = 3, ["n"] = null }, J = "42" };
                    return string.Join("|", new[] { T.FromAvroBytes(t.ToAvroBytes()), T.FromAvroJson(t.ToAvroJson()) }.Select(c =>
                        $"{c.A},{c.B},{c.C},{c.D},{c.E},{c.F},{string.Join("+", c.G)},{c.H[0]},{c.I["x"]},{c.I["n"] is null},{c.J},{c.K is null}")) + "|"
                        + string.Join(",", ((RecordSchema)T.Schema).Fields.Take(5).Select(f => f.Schema.CanonicalForm));
                }
            }
            """;

        const string Values = "-128,255,-32768,65535,4294967295,-2,1+-1,4294967295,3,True,42,True";
        await Assert.That(Run(Code)).IsEqualTo(Values + "|" + Values + "|\"int\",\"int\",\"int\",\"int\",\"long\"");
    }

    [Test]
    public async Task ANumberOutsideTheRange_IsAnError_AlsoFromAnotherSchema()
    {
        const string Code = Usings + """
            [AvroSerializable] public partial class T { public short A { get; set; } }
            [AvroSerializable] public partial class U { public uint A { get; set; } }
            public static class Probe
            {
                public static string Run()
                {
                    var old = AvroSchema.Parse("{\"type\":\"record\",\"name\":\"B.U\",\"fields\":[{\"name\":\"Gone\",\"type\":\"int\"},{\"name\":\"A\",\"type\":\"int\"}]}");
                    return $"{Error(() => T.FromAvroBytes(new byte[] { 0x80, 0x80, 0x04 }))}|{Error(() => U.FromAvroBytes(new byte[] { 1 }))}|{U.FromAvroBytes(new byte[] { 0, 6 }, old).A}|{Error(() => U.FromAvroBytes(new byte[] { 0, 1 }, old))}";
                }

                private static string Error(Action action)
                {
                    try { action(); return "none"; } catch (AvroDataException ex) { return ex.Message; }
                }
            }
            """;

        await Assert.That(Run(Code)).IsEqualTo("The number 32768 is outside the range of short.|The number -1 is outside the range of uint.|3|The number -1 is outside the range of uint.");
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
