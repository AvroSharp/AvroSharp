using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AvroSharp.Idl.Tests;

/// <summary>
/// The IDL files of Java's IdlReader tests (lang/java/idl/src/test/idl), each against the protocol or schema Java's
/// reader produces for it. Java's TestIdlReader compares the same pairs; putOnClassPath is on its class path.
/// </summary>
public class JavaIdlConformanceTests
{
    [Test]
    [Arguments("baseball.avdl", "baseball.avpr")]
    [Arguments("comments.avdl", "comments.avpr")]
    [Arguments("cycle.avdl", "cycle.avpr")]
    [Arguments("echo.avdl", "echo.avpr")]
    [Arguments("forward_ref.avdl", "forward_ref.avpr")]
    [Arguments("import.avdl", "import.avpr")]
    [Arguments("interop.avdl", "interop.avpr")]
    [Arguments("leading_underscore.avdl", "leading_underscore.avpr")]
    [Arguments("mr_events.avdl", "mr_events.avpr")]
    [Arguments("namespaces.avdl", "namespaces.avpr")]
    [Arguments("nestedimport.avdl", "nestedimport.avpr")]
    [Arguments("reservedwords.avdl", "reservedwords.avpr")]
    [Arguments("schema_syntax_schema.avdl", "schema_syntax.avsc")]
    [Arguments("simple.avdl", "simple.avpr")]
    [Arguments("status_schema.avdl", "status.avsc")]
    [Arguments("unicode.avdl", "unicode.avpr")]
    [Arguments("union.avdl", "union.avpr")]
    [Arguments("uuid.avdl", "uuid.avpr")]
    public async Task Reads_like_Java(string input, string output)
    {
        var idl = AvroIdl.ParseFile(TestData.Idl("input/" + input), TestData.Options);

        var expected = Canonical(File.ReadAllText(TestData.Idl("output/" + output)));
        var actual = Canonical(Output(idl));

        await Assert.That(actual).IsEqualTo(expected);
    }

    // What Java's IdlFile.outputString writes: the protocol, else the main schema, else the named schemas.
    internal static string Output(AvroIdlFile idl) =>
        idl.Protocol?.ToJson()
        ?? idl.MainSchema?.ToJson()
        ?? "[" + string.Join(",", idl.Types.Select(t => t.ToJson())) + "]";

    /// <summary>JSON with its objects' members sorted and its numbers in one form, to compare JSON by meaning.</summary>
    internal static string Canonical(string json)
    {
        using var document = JsonDocument.Parse(json);
        var builder = new StringBuilder();
        Write(document.RootElement, builder);
        return builder.ToString();
    }

    private static void Write(JsonElement element, StringBuilder builder)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    builder.Append(first ? "\n" : ",\n").Append(JsonSerializer.Serialize(property.Name)).Append(": ");
                    Write(property.Value, builder);
                    first = false;
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    builder.Append(index++ == 0 ? string.Empty : ", ");
                    Write(item, builder);
                }

                builder.Append(']');
                break;
            case JsonValueKind.Number:
                builder.Append(element.GetDouble().ToString("R", CultureInfo.InvariantCulture));
                break;
            default:
                builder.Append(element.GetRawText());
                break;
        }
    }
}

internal static class TestData
{
    public static AvroIdlOptions Options { get; } = new() { ImportDirectories = [Idl("putOnClassPath")] };

    public static string Idl(string relativePath) =>
        Path.Combine(AppContext.BaseDirectory, "TestData", "idl", relativePath.Replace('/', Path.DirectorySeparatorChar));
}
