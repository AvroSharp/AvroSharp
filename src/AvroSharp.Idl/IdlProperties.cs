using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AvroSharp.Idl;

/// <summary>The annotations on a declaration, with <c>@namespace</c>, <c>@aliases</c> and <c>@order</c> taken out where they have a meaning.</summary>
internal sealed class IdlProperties
{
    public string? Namespace { get; private set; }

    public List<string> Aliases { get; } = [];

    public string? Order { get; private set; }

    public List<IdlProperty> Rest { get; } = [];

    public static IdlProperties Split(List<IdlProperty> properties, bool allowNamespace, bool allowAliases, bool allowOrder)
    {
        var result = new IdlProperties();
        foreach (var property in properties)
        {
            if (allowNamespace && string.Equals(property.Name, "namespace", System.StringComparison.Ordinal))
            {
                result.Namespace = AsString(property) ?? throw IdlErrors.At("@namespace(...) must contain a String value", property.Position);
            }
            else if (allowAliases && string.Equals(property.Name, "aliases", System.StringComparison.Ordinal))
            {
                result.Aliases.Clear();
                result.Aliases.AddRange(ReadAliases(property));
            }
            else if (allowOrder && string.Equals(property.Name, "order", System.StringComparison.Ordinal))
            {
                result.Order = ReadOrder(property);
            }
            else
            {
                // A repeated annotation replaces the earlier value, as a JSON object's last duplicate does in Java.
                var index = result.Rest.FindIndex(p => string.Equals(p.Name, property.Name, System.StringComparison.Ordinal));
                if (index >= 0)
                {
                    result.Rest[index] = property;
                }
                else
                {
                    result.Rest.Add(property);
                }
            }
        }

        return result;
    }

    private static string? AsString(IdlProperty property) =>
        property.Value is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static List<string> ReadAliases(IdlProperty property)
    {
        const string Message = "@aliases(...) must contain an array of String values";
        if (property.Value is not JsonArray array)
        {
            throw IdlErrors.At(Message, property.Position);
        }

        var aliases = new List<string>(array.Count);
        foreach (var item in array)
        {
            aliases.Add(item is JsonValue value && value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>()
                : throw IdlErrors.At(Message, property.Position));
        }

        return aliases;
    }

    // Ascending is the default, and is not written.
    private static string? ReadOrder(IdlProperty property)
    {
        var text = AsString(property) ?? throw IdlErrors.At("@order(...) must contain a String value", property.Position);
        return text.ToUpperInvariant() switch
        {
            "ASCENDING" => null,
            "DESCENDING" => "descending",
            "IGNORE" => "ignore",
            _ => throw IdlErrors.At("@order(...) must contain \"ASCENDING\", \"DESCENDING\" or \"IGNORE\"", property.Position),
        };
    }
}

/// <summary>Finds the doc comment of a declaration, and warns about the doc comments no declaration takes.</summary>
internal static class IdlDocCommentScanner
{
    /// <summary>
    /// Returns the doc comment right before <paramref name="start"/>: the last of the doc comments between it and the
    /// token before. Earlier doc comments since the last call are out of place, and each adds a warning.
    /// </summary>
    public static string? Read(List<IdlToken> tokens, IdlToken start, ref int processed, List<string> warnings)
    {
        IdlToken? doc = null;
        var searchEnd = start.Index;
        if (start.Index > 0 && tokens[start.Index - 1].Kind == IdlTokenKind.DocComment)
        {
            doc = tokens[start.Index - 1];
            searchEnd = doc.Index - 1;
        }

        for (var i = processed + 1; i <= searchEnd; i++)
        {
            var token = tokens[i];
            if (token.Kind == IdlTokenKind.DocComment)
            {
                warnings.Add($"Line {token.Line}, char {token.Column}: Ignoring out-of-place documentation comment.{System.Environment.NewLine}"
                    + "Did you mean to use a multiline comment ( /* ... */ ) instead?");
            }
        }

        processed = start.Index;
        return doc is null ? null : IdlDocComments.Read(doc.Text);
    }
}
