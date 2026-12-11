using System;
using System.Collections.Generic;
using System.Text.Json;

namespace AvroSharp.Idl;

// Imported .avsc and .avpr files, written into the protocol's JSON. Their JSON (as AvroSharp writes it) uses names
// relative to the enclosing namespace; here every name is written in full, so it means the same in any place.
internal sealed partial class IdlCompiler
{
    private void EmbedTopLevel(JsonElement element, string? @namespace, IdlPosition position, ref int index)
    {
        if (IdlJsonTypes.IsNamedDefinition(element))
        {
            var fullName = IdlJsonTypes.FullNameOf(element, @namespace);
            if (!_emitted.Contains(fullName))
            {
                PushIndex(index++);
                Mark(position);
                WriteJsonNamed(element, fullName);
                Pop();
            }

            return;
        }

        foreach (var child in IdlJsonTypes.Children(element))
        {
            EmbedTopLevel(child, @namespace, position, ref index);
        }
    }

    private void WriteJsonType(JsonElement element, string? @namespace)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var name = element.GetString()!;
                if (IdlJsonTypes.IsPrimitive(name))
                {
                    _writer.WriteStringValue(name);
                }
                else
                {
                    WriteReference(ResolveJson(name, @namespace));
                }

                break;
            case JsonValueKind.Array:
                _writer.WriteStartArray();
                foreach (var branch in element.EnumerateArray())
                {
                    WriteJsonType(branch, @namespace);
                }

                _writer.WriteEndArray();
                break;
            default:
                WriteJsonObject(element, @namespace);
                break;
        }
    }

    private void WriteJsonObject(JsonElement element, string? @namespace)
    {
        if (IdlJsonTypes.IsNamedDefinition(element))
        {
            var fullName = IdlJsonTypes.FullNameOf(element, @namespace);
            if (_emitted.Contains(fullName))
            {
                _writer.WriteStringValue(fullName);
            }
            else
            {
                WriteJsonNamed(element, fullName);
            }

            return;
        }

        _writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            _writer.WritePropertyName(property.Name);
            if (property.Name is "items" or "values")
            {
                WriteJsonType(property.Value, @namespace);
            }
            else
            {
                property.Value.WriteTo(_writer);
            }
        }

        _writer.WriteEndObject();
    }

    private void WriteJsonNamed(JsonElement element, string fullName)
    {
        _emitted.Add(fullName);
        var dot = fullName.AsSpan().LastIndexOf('.');
        var @namespace = dot < 0 ? null : fullName.Substring(0, dot);
        _writer.WriteStartObject();
        _writer.WriteString("name", fullName.AsSpan(dot + 1));
        _writer.WriteString("namespace", @namespace ?? string.Empty);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name is "name" or "namespace")
            {
                continue;
            }

            _writer.WritePropertyName(property.Name);
            if (string.Equals(property.Name, "fields", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.Array)
            {
                _writer.WriteStartArray();
                foreach (var field in property.Value.EnumerateArray())
                {
                    WriteJsonField(field, @namespace);
                }

                _writer.WriteEndArray();
            }
            else
            {
                property.Value.WriteTo(_writer);
            }
        }

        _writer.WriteEndObject();
    }

    private void WriteJsonField(JsonElement field, string? @namespace)
    {
        _writer.WriteStartObject();
        foreach (var property in field.EnumerateObject())
        {
            _writer.WritePropertyName(property.Name);
            if (string.Equals(property.Name, "type", StringComparison.Ordinal))
            {
                WriteJsonType(property.Value, @namespace);
            }
            else
            {
                property.Value.WriteTo(_writer);
            }
        }

        _writer.WriteEndObject();
    }

    private void WriteJsonMessage(IdlJsonMessage message)
    {
        _writer.WriteStartObject();
        foreach (var property in message.Json.EnumerateObject())
        {
            _writer.WritePropertyName(property.Name);
            switch (property.Name)
            {
                case "request" when property.Value.ValueKind == JsonValueKind.Array:
                    _writer.WriteStartArray();
                    foreach (var parameter in property.Value.EnumerateArray())
                    {
                        WriteJsonField(parameter, message.Namespace);
                    }

                    _writer.WriteEndArray();
                    break;
                case "response":
                    WriteJsonType(property.Value, message.Namespace);
                    break;
                case "errors" when property.Value.ValueKind == JsonValueKind.Array:
                    _writer.WriteStartArray();
                    foreach (var error in property.Value.EnumerateArray())
                    {
                        _writer.WriteStringValue(ResolveJson(error.GetString() ?? string.Empty, message.Namespace));
                    }

                    _writer.WriteEndArray();
                    break;
                default:
                    property.Value.WriteTo(_writer);
                    break;
            }
        }

        _writer.WriteEndObject();
    }

    // A relative name in JSON means the type in the enclosing namespace, or else the one in the null namespace.
    private string ResolveJson(string name, string? @namespace)
    {
        if (!name.Contains('.', StringComparison.Ordinal) && @namespace is not null && _definitions.ContainsKey(@namespace + "." + name))
        {
            return @namespace + "." + name;
        }

        return name;
    }
}

internal static class IdlJsonTypes
{
    private static readonly HashSet<string> s_primitives = new(StringComparer.Ordinal)
    {
        "null", "boolean", "int", "long", "float", "double", "bytes", "string",
    };

    public static bool IsPrimitive(string name) => s_primitives.Contains(name);

    public static bool IsNamedDefinition(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.GetString() is "record" or "error" or "enum" or "fixed";

    public static string FullNameOf(JsonElement element, string? enclosingNamespace)
    {
        var name = element.GetProperty("name").GetString()!;
        if (name.Contains('.', StringComparison.Ordinal))
        {
            return name;
        }

        var @namespace = element.TryGetProperty("namespace", out var ns) && ns.ValueKind == JsonValueKind.String
            ? ns.GetString()
            : enclosingNamespace;
        return string.IsNullOrEmpty(@namespace) ? name : @namespace + "." + name;
    }

    /// <summary>The types directly inside an array, map, union or record, with nothing else.</summary>
    public static IEnumerable<JsonElement> Children(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var branch in element.EnumerateArray())
            {
                yield return branch;
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("items", out var items))
            {
                yield return items;
            }

            if (element.TryGetProperty("values", out var values))
            {
                yield return values;
            }

            if (element.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fields.EnumerateArray())
                {
                    if (field.ValueKind == JsonValueKind.Object && field.TryGetProperty("type", out var type))
                    {
                        yield return type;
                    }
                }
            }
        }
    }

    /// <summary>Calls <paramref name="define"/> for every named type defined in <paramref name="element"/>, with its full name.</summary>
    public static void CollectDefinitions(JsonElement element, string? @namespace, Action<string, JsonElement, string?> define)
    {
        var inner = @namespace;
        if (IsNamedDefinition(element))
        {
            var fullName = FullNameOf(element, @namespace);
            define(fullName, element, @namespace);
            var dot = fullName.AsSpan().LastIndexOf('.');
            inner = dot < 0 ? null : fullName.Substring(0, dot);
        }

        foreach (var child in Children(element))
        {
            CollectDefinitions(child, inner, define);
        }
    }
}
