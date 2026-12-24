using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AvroSharp.Generators.Tests;

/// <summary><c>AvroSharpUnionTypes=struct</c> (#14): a struct per union with more than one branch besides null.</summary>
public class UnionStructTests
{
    private const string Order = """
        {"type":"record","name":"Order","namespace":"shop","fields":[
          {"name":"payment","type":["null",{"type":"record","name":"Card","fields":[{"name":"number","type":"string"}]},"string"]},
          {"name":"amount","type":["int","long","double"],"default":5},
          {"name":"tags","type":{"type":"array","items":["string","long"]},"default":[]},
          {"name":"extras","type":{"type":"map","values":["null","boolean","bytes"]},"default":{}},
          {"name":"nested","type":["null",{"type":"array","items":["int","string"]},{"type":"enum","name":"Kind","symbols":["A","B"]}],"default":null},
          {"name":"when","type":[{"type":"int","logicalType":"date"},"string",{"type":"fixed","name":"Code","size":2}],"default":"x"},
          {"name":"payment_union","type":"string","default":""}
        ]}
        """;

    // Compiled with the generated code: uses the structs as a project would, and returns text to compare.
    private const string Probe = """
        using System;
        using System.Linq;

        public static class Probe
        {
            public static string Use()
            {
                var order = new shop.Order { Payment = new shop.Card { Number = "4111" }, Amount = 7L };
                order.Tags.Add("a");
                order.Tags.Add(2L);
                order.Extras["x"] = shop.Order.ExtrasValueUnion.Null;
                order.Extras["y"] = true;
                order.Extras["z"] = new byte[] { 1, 2 };
                order.Nested = new System.Collections.Generic.List<shop.Order.NestedArrayItemUnion> { 1, "two" };
                order.When = new DateOnly(2026, 12, 11);

                var copy = shop.Order.FromAvroBytes(order.ToAvroBytes());
                var payment = copy.Payment.Match(() => "none", card => "card " + card.Number, text => "text " + text);
                var amount = copy.Amount.IsLong && copy.Amount.AsLong == 7L && copy.Amount.Index == 1;
                var tags = string.Join(",", copy.Tags.Select(t => t.Match(s => "s:" + s, l => "l:" + l)));
                var extras = string.Join(",", copy.Extras.OrderBy(e => e.Key).Select(e => e.Key + "=" + (e.Value.IsNull ? "null" : e.Value.IsBoolean ? e.Value.AsBoolean.ToString() : e.Value.AsBytes.Length.ToString())));
                var nested = copy.Nested.AsArray.Count == 2 && copy.Nested.AsArray[1].AsString == "two";
                var when = copy.When.TryGetDate(out var date) && date == new DateOnly(2026, 12, 11);
                return string.Join("|", payment, amount, tags, extras, nested, when, copy.ToAvroJson().Contains("\"shop.Card\""));
            }

            public static string Defaults()
            {
                var order = new shop.Order();
                return string.Join("|", order.Payment.IsNull, order.Amount.IsInt, order.Amount.AsInt, order.Nested.IsNull, order.When.AsString, order.Payment == default);
            }

            public static string Errors()
            {
                var errors = new System.Collections.Generic.List<string>();
                try { _ = new shop.Order().Amount.AsLong; } catch (InvalidOperationException ex) { errors.Add(ex.Message); }
                try { shop.Order.PaymentUnion.FromString(null!); } catch (ArgumentNullException) { errors.Add("null"); }
                try { new shop.Order { Amount = default }.ToAvroBytes(); } catch (AvroSharp.AvroException ex) { errors.Add(ex.Message); }
                try { _ = default(shop.Order.AmountUnion).Match(i => i, l => 0, d => 0); } catch (InvalidOperationException ex) { errors.Add(ex.Message); }
                return string.Join("|", errors);
            }

            public static string Generic()
            {
                AvroSharp.Serialization.IAvroSpecificRecord order = new shop.Order { Amount = 2.5 };
                var before = order.Get(1);
                order.Put(1, 9L);
                var put = ((shop.Order)order).Amount.AsLong;
                order.Put(0, null);
                var mismatch = "";
                try { order.Put(1, "text"); } catch (AvroSharp.AvroException ex) { mismatch = ex.Message; }
                return string.Join("|", before, put, ((shop.Order)order).Payment.IsNull, mismatch.Contains("AmountUnion"));
            }

            public static string Equality()
            {
                shop.Order.AmountUnion a = 1L, b = 1L, c = 1, d = double.NaN, e = double.NaN;
                return string.Join("|", a == b, a.Equals(c), a.GetHashCode() == b.GetHashCode(), d == e, a.ToString(), default(shop.Order.PaymentUnion).ToString().Length);
            }
        }
        """;

    [Test]
    public async Task UnionStructs_RoundTripEveryShape()
    {
        await Assert.That(Call("Use")).IsEqualTo("card 4111|True|s:a,l:2|x=null,y=True,z=2|True|True|True");
    }

    [Test]
    public async Task UnionStructs_HaveTheSchemasDefaults()
    {
        await Assert.That(Call("Defaults")).IsEqualTo("True|True|5|True|x|True");
    }

    [Test]
    public async Task UnionStructs_RejectWhatTheirSchemaDoesnt()
    {
        await Assert.That(Call("Errors")).IsEqualTo(
            "The union holds Int, not Long.|null|Field 'shop.Order.amount': its union has no value, and no null branch.|The union has no value.");
    }

    [Test]
    public async Task UnionStructs_WorkThroughGetAndPut()
    {
        await Assert.That(Call("Generic")).IsEqualTo("2.5|9|True|True");
    }

    [Test]
    public async Task UnionStructs_CompareByBranchAndValue()
    {
        await Assert.That(Call("Equality")).IsEqualTo("True|False|True|True|1|0");
    }

    [Test]
    public async Task UnionStructs_NameAroundTheRecordsMembers_AndCompileInCSharp73()
    {
        var (sources, diagnostics, compile) = Run(LanguageVersion.CSharp7_3, []);
        var code = string.Concat(sources.Select(s => s.SourceText.ToString()));

        await Assert.That(diagnostics).IsEmpty();
        await Assert.That(compile.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString())).IsEmpty();

        // payment_union is a property, so the struct of payment takes another name.
        await Assert.That(code).Contains("public global::shop.Order.PaymentUnion_ Payment { get; set; }");
        await Assert.That(code).Contains("public readonly struct PaymentUnion_ ");
        await Assert.That(code).Contains("public global::shop.Order.AmountUnion Amount { get; set; }");
        await Assert.That(code).Contains("Amount = global::shop.Order.AmountUnion.FromInt(5);");
        await Assert.That(code).Contains("global::System.Collections.Generic.List<global::shop.Order.TagsItemUnion> Tags");
        await Assert.That(code).Contains("global::System.Collections.Generic.Dictionary<string, global::shop.Order.ExtrasValueUnion> Extras");
        await Assert.That(code).Contains("public readonly struct NestedArrayItemUnion ");
        await Assert.That(code).DoesNotContain("object? Payment");
    }

    [Test]
    public async Task Object_IsTheDefault_AndApacheCompatibleKeepsIt()
    {
        var plain = GeneratorHarness.Run([("order.avsc", Order)]);
        var apache = GeneratorHarness.Run([("order.avsc", Order)], apacheCompatible: true, referenceApache: true, unionTypes: "struct");

        await Assert.That(plain.Sources.First(s => s.HintName.StartsWith("shop.Order", StringComparison.Ordinal)).SourceText.ToString()).Contains("public object? Amount { get; set; }");
        await Assert.That(apache.GeneratorDiagnostics).IsEmpty();
        await Assert.That(apache.Sources.First(s => s.HintName.StartsWith("shop.Order", StringComparison.Ordinal)).SourceText.ToString()).Contains("public object? amount { get; set; }");
    }

    [Test]
    public async Task AnUnknownValue_IsAWarning()
    {
        var (_, diagnostics, _) = GeneratorHarness.RunWithProperties(
            [("order.avsc", Order)],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["AvroSharpUnionTypes"] = "class" });

        await Assert.That(diagnostics.Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo("AvroSharpUnionTypes is 'class', which is not object or struct or union; object is used.");
    }

    private static string Call(string method)
    {
        var assembly = GeneratorHarness.GenerateAndLoad([("order.avsc", Order.Replace("payment_union", "other", StringComparison.Ordinal))], extraSource: Probe, unionTypes: "struct");
        return (string)assembly.GetType("Probe")!.GetMethod(method)!.Invoke(null, null)!;
    }

    private static (System.Collections.Immutable.ImmutableArray<GeneratedSourceResult> Sources, System.Collections.Immutable.ImmutableArray<Diagnostic> Diagnostics, System.Collections.Immutable.ImmutableArray<Diagnostic> Compile) Run(LanguageVersion version, string[] symbols)
    {
        var compilation = GeneratorHarness.CreateCompilation(true, false, version, symbols, "internal static class Placeholder { }");
        var driver = GeneratorHarness.CreateDriver([("order.avsc", Order)], languageVersion: version, preprocessorSymbols: symbols, unionTypes: "struct")
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (driver.GetRunResult().Results.Single().GeneratedSources, diagnostics, output.GetDiagnostics());
    }
}
