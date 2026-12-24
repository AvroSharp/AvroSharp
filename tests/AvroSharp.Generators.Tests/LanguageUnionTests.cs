using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions.Enums;

namespace AvroSharp.Generators.Tests;

/// <summary><c>AvroSharpUnionTypes=union</c> (#304): the union structs as C# 15 union types.</summary>
public class LanguageUnionTests
{
    // "Value" is a branch whose TryGetValue the struct has already, and the list one that has no implicit conversion.
    private const string Order = """
        {"type":"record","name":"Order","namespace":"shop","fields":[
          {"name":"payment","type":["null",{"type":"record","name":"Card","fields":[{"name":"number","type":"string"}]},"string","int"]},
          {"name":"amount","type":["int","long","double"],"default":5},
          {"name":"tags","type":{"type":"array","items":["string","long"]},"default":[]},
          {"name":"other","type":[{"type":"record","name":"Value","fields":[]},{"type":"array","items":"int"}]}
        ]}
        """;

    private const string Probe = GeneratorHarness.UnionAttribute + """

        public static class Probe
        {
            public static string Payment(shop.Order.PaymentUnion payment) => payment switch
            {
                shop.Card card => "card " + card.Number,
                string text => "text " + text,
                int number => "int " + number,
                null => "none",
            };

            // No null arm, and no warning: the union has no null branch.
            public static double Amount(shop.Order.AmountUnion amount) => amount switch { int i => i, long l => l, double d => d };

            public static string Use()
            {
                string? nothing = null;
                var order = new shop.Order { Payment = new shop.Card { Number = "4111" }, Amount = 7L, Other = new shop.Value() };
                order.Tags.Add("a");
                order.Tags.Add(2L);
                var copy = shop.Order.FromAvroBytes(order.ToAvroBytes());
                var tags = string.Join(",", System.Linq.Enumerable.Select(copy.Tags, t => t is string s ? "s:" + s : t is long l ? "l:" + l : "?"));
                order.Other = new System.Collections.Generic.List<int> { 1, 2 };
                var list = order.Other is System.Collections.Generic.List<int> ints ? ints.Count : -1;
                return string.Join("|", Payment(copy.Payment), Payment("cash"), Payment(3), Payment(default), Payment(new shop.Order.PaymentUnion(nothing)),
                    Amount(copy.Amount), tags, copy.Other is shop.Value, copy.Other.TryGetValue(out shop.Value _), list, copy.Payment.HasValue, order.Payment is null);
            }

            public static long Allocated()
            {
                Sum();
                var before = System.GC.GetAllocatedBytesForCurrentThread();
                Sum();
                return System.GC.GetAllocatedBytesForCurrentThread() - before;
            }

            private static double Sum()
            {
                var sum = 0.0;
                for (var i = 0; i < 1000; i++)
                {
                    sum += Amount(i) + Amount((long)i) + Amount((double)i);
                }

                return sum;
            }
        }
        """;

    [Test]
    public async Task ASwitch_MatchesTheBranches()
    {
        await Assert.That(Call("Use")).IsEqualTo("card 4111|text cash|int 3|none|none|7|s:a,l:2|True|True|2|True|False");
    }

    [Test]
    public async Task MatchingValueTypes_AllocatesNothing()
    {
        await Assert.That(Call("Allocated")).IsEqualTo(0L);
    }

    /// <summary>Unlike the struct, the compiler checks a switch: each branch, and null only where the union has it.</summary>
    [Test]
    [Arguments("int number => 1, string text => 2, null => 3", "CS8509")]
    [Arguments("int number => 1, string text => 2, shop.Card card => 3", "CS8655")]
    [Arguments("int number => 1, string text => 2, shop.Card card => 3, null => 4", null)]
    public async Task ASwitch_MustCoverEveryBranch(string arms, string? warning)
    {
        var source = GeneratorHarness.UnionAttribute + "\n#nullable enable\npublic static class Probe { public static int Of(shop.Order order) => order.Payment switch { " + arms + " }; }";
        var (_, diagnostics, compiled) = GeneratorHarness.Run([("order.avsc", Order)], extraSource: source, unionTypes: "union");

        await Assert.That(diagnostics).IsEmpty();
        var found = compiled.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.Id).ToArray();
        await Assert.That(found).IsEquivalentTo(warning is null ? [] : new[] { warning }, CollectionOrdering.Matching);
    }

#if !NET11_0_OR_GREATER
    [Test]
    public async Task WithoutTheAttribute_ItIsAnError()
    {
        var (_, diagnostics, _) = GeneratorHarness.Run([("order.avsc", Order)], unionTypes: "union");

        var error = diagnostics.Single(d => string.Equals(d.Id, "AVROGEN008", StringComparison.Ordinal));
        await Assert.That(error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains(".NET 11 does");
    }
#endif

    [Test]
    public async Task WithAnOlderCSharp_ItIsAnError()
    {
        var (_, diagnostics, _) = GeneratorHarness.Run([("order.avsc", Order)], languageVersion: LanguageVersion.CSharp14, extraSource: GeneratorHarness.UnionAttribute, unionTypes: "union");

        var error = diagnostics.Single(d => string.Equals(d.Id, "AVROGEN008", StringComparison.Ordinal));
        await Assert.That(error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("LangVersion");
    }

    private static object Call(string method) =>
        GeneratorHarness.GenerateAndLoad([("order.avsc", Order)], extraSource: Probe, unionTypes: "union").GetType("Probe")!.GetMethod(method)!.Invoke(null, null)!;
}
