using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using AvroSharp.Schemas;

namespace AvroSharp.Idl;

/// <summary>
/// Writes a protocol or schemas as IDL, from their JSON. The text is read back and compared with what it was written
/// from, so whatever IDL can't express is an error.
/// </summary>
internal sealed class IdlWriter
{
    // The words with a meaning in IDL (the keywords of Java's grammar, and its number literals): in backticks they are names.
    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "protocol", "namespace", "import", "idl", "schema", "enum", "fixed", "error", "record", "array", "map", "union",
        "boolean", "int", "long", "float", "double", "string", "bytes", "null", "true", "false", "decimal", "date",
        "time_ms", "timestamp_ms", "local_timestamp_ms", "uuid", "void", "oneway", "throws", "NaN", "Infinity",
    };

    // What the JSON of a named type, a field or a message has besides custom properties.
    private static readonly HashSet<string> s_typeKeys = new(StringComparer.Ordinal) { "type", "name", "namespace", "doc", "aliases", "fields", "symbols", "default", "size", "items", "values" };
    private static readonly HashSet<string> s_fieldKeys = new(StringComparer.Ordinal) { "type", "name", "doc", "aliases", "default", "order" };
    private static readonly HashSet<string> s_messageKeys = new(StringComparer.Ordinal) { "doc", "request", "response", "errors", "one-way" };
    private static readonly HashSet<string> s_protocolKeys = new(StringComparer.Ordinal) { "protocol", "namespace", "doc", "types", "messages" };

    private readonly StringBuilder _text = new();

    // Every named type, in the order the JSON defines them: IDL declares each on its own.
    private readonly List<(string FullName, JsonElement Json, string? Enclosing)> _types = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private int _indent;

    public static string Write(AvroProtocol protocol)
    {
        using var document = JsonDocument.Parse(protocol.ToJson());
        var writer = new IdlWriter();
        writer.WriteProtocol(document.RootElement, protocol.Name, protocol.Namespace);
        var text = writer._text.ToString();
        IdlWriterCheck.Same(protocol.ToJson(), Read(text).Protocol!.ToJson());
        return text;
    }

    public static string Write(AvroSchema schema)
    {
        using var document = JsonDocument.Parse(schema.ToJson());
        var writer = new IdlWriter();
        writer.Collect(document.RootElement, null);
        var ns = schema is NamedSchema named ? NamespaceOf(named.FullName) : writer._types.Select(t => NamespaceOf(t.FullName)).FirstOrDefault();
        writer.WriteNamespace(ns);
        writer.Line("schema " + writer.TypeText(document.RootElement, null, ns, annotations: true) + ";");
        writer.WriteTypes(ns);
        var text = writer._text.ToString();
        IdlWriterCheck.Same(schema.ToJson(), Read(text).MainSchema!.ToJson());
        return text;
    }

    public static string Write(IEnumerable<NamedSchema> types)
    {
        var writer = new IdlWriter();
        var documents = new List<JsonDocument>();
        try
        {
            var written = new Dictionary<string, NamedSchema>(StringComparer.Ordinal);
            foreach (var type in types)
            {
                written[type.FullName] = type;
                documents.Add(JsonDocument.Parse(type.ToJson()));
                writer.Collect(documents[documents.Count - 1].RootElement, null);
            }

            var ns = writer._types.Select(t => NamespaceOf(t.FullName)).FirstOrDefault();
            writer.WriteNamespace(ns);
            writer.WriteTypes(ns);
            var text = writer._text.ToString();

            // Two definitions of one name differ here too: only the first was written.
            var file = Read(text);
            foreach (var pair in written)
            {
                _ = file.TryGetType(pair.Key, out var read);
                IdlWriterCheck.Same(pair.Value.ToJson(), read!.ToJson());
            }

            return text;
        }
        finally
        {
            documents.ForEach(document => document.Dispose());
        }
    }

    // Defaults were checked, or deliberately not, when the schema was made.
    private static AvroIdlFile Read(string text)
    {
        try
        {
            return AvroIdl.Parse(text, new AvroIdlOptions { SchemaOptions = new AvroSchemaParseOptions { ValidateDefaults = false } });
        }
        catch (AvroSchemaException ex)
        {
            throw new AvroSchemaException("The schema can't be written as Avro IDL, whose text for it is not valid: " + ex.Message, ex);
        }
    }

    private void WriteNamespace(string? ns)
    {
        if (ns is not null)
        {
            Line("namespace " + Identifier(ns, "namespace") + ";");
            _text.Append('\n');
        }
    }

    private void Collect(JsonElement element, string? enclosing) =>
        IdlJsonTypes.CollectDefinitions(element, enclosing, (fullName, json, @namespace) =>
        {
            if (_names.Add(fullName))
            {
                _types.Add((fullName, json, @namespace));
            }
        });

    private void WriteTypes(string? ns)
    {
        foreach (var type in _types)
        {
            if (_text.Length > 0 && !EndsWith("\n\n") && !EndsWith("{\n"))
            {
                _text.Append('\n');
            }

            WriteNamed(type.FullName, type.Json, ns);
        }
    }

    private bool EndsWith(string text) => _text.Length >= text.Length && string.Equals(_text.ToString(_text.Length - text.Length, text.Length), text, StringComparison.Ordinal);

    private void WriteProtocol(JsonElement json, string name, string? ns)
    {
        WriteDoc(json);
        if (ns is not null)
        {
            Line("@namespace(" + String(ns) + ")");
        }

        WriteProperties(json, s_protocolKeys);
        Line("protocol " + Identifier(name, "protocol") + " {");
        _indent++;
        if (json.TryGetProperty("types", out var types))
        {
            foreach (var type in types.EnumerateArray())
            {
                Collect(type, ns);
            }
        }

        WriteTypes(ns);
        if (json.TryGetProperty("messages", out var messages))
        {
            foreach (var message in messages.EnumerateObject())
            {
                if (!EndsWith("{\n"))
                {
                    _text.Append('\n');
                }

                WriteMessage(message.Name, message.Value, ns);
            }
        }

        _indent--;
        Line("}");
    }

    private void WriteMessage(string name, JsonElement json, string? ns)
    {
        WriteDoc(json);
        WriteProperties(json, s_messageKeys);
        var response = TypeText(json.GetProperty("response"), ns, ns, annotations: true);
        if (response[0] == '@')
        {
            throw Unsupported($"the annotated response type of the message '{name}': IDL takes the annotations there as the message's");
        }

        var line = new StringBuilder(string.Equals(response, "null", StringComparison.Ordinal) ? "void" : response)
            .Append(' ').Append(Identifier(name, "message")).Append('(');
        var separator = string.Empty;
        foreach (var parameter in json.GetProperty("request").EnumerateArray())
        {
            if (Text(parameter, "doc") is { } doc && !string.IsNullOrWhiteSpace(doc))
            {
                Line(line.Append(separator.TrimEnd()).ToString());
                line.Clear();
                _indent += 2;
                WriteDoc(parameter);
                _indent -= 2;
                separator = "    ";
            }

            line.Append(separator).Append(FieldText(parameter, ns, ns));
            separator = ", ";
        }

        line.Append(')');
        if (json.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
        {
            line.Append(" throws ").Append(string.Join(", ", errors.EnumerateArray().Select(e => Reference(e.GetString()!, ns, ns))));
        }

        if (json.TryGetProperty("one-way", out var oneWay) && oneWay.ValueKind == JsonValueKind.True)
        {
            line.Append(" oneway");
        }

        Line(line.Append(';').ToString());
    }

    private void WriteNamed(string fullName, JsonElement json, string? idlNamespace)
    {
        var ns = NamespaceOf(fullName);
        var name = Identifier(fullName.Substring(fullName.AsSpan().LastIndexOf('.') + 1), "type");
        WriteDoc(json);
        if (!string.Equals(ns, idlNamespace, StringComparison.Ordinal))
        {
            Line("@namespace(" + String(ns ?? string.Empty) + ")");
        }

        if (json.TryGetProperty("aliases", out var aliases))
        {
            Line("@aliases(" + Json(aliases) + ")");
        }

        WriteProperties(json, s_typeKeys);
        var type = Text(json, "type")!;
        switch (type)
        {
            case "fixed":
                Line($"fixed {name}({json.GetProperty("size").GetRawText()});");
                break;
            case "enum":
                Line($"enum {name} {{");
                _indent++;
                Line(string.Join(", ", json.GetProperty("symbols").EnumerateArray().Select(s => Identifier(s.GetString()!, "enum symbol"))));
                _indent--;
                Line(Text(json, "default") is { } symbol ? "} = " + Identifier(symbol, "enum symbol") + ";" : "}");
                break;
            default:
                Line($"{type} {name} {{");
                _indent++;
                foreach (var field in json.GetProperty("fields").EnumerateArray())
                {
                    WriteDoc(field);
                    Line(FieldText(field, ns, ns) + ";");
                }

                _indent--;
                Line("}");
                break;
        }
    }

    // A field or a parameter: its type with the type's annotations, its own annotations, its name and its default.
    private string FieldText(JsonElement field, string? jsonNamespace, string? idlNamespace)
    {
        var hasDefault = field.TryGetProperty("default", out var value);
        var text = new StringBuilder(FieldType(field.GetProperty("type"), hasDefault && value.ValueKind != JsonValueKind.Null, jsonNamespace, idlNamespace)).Append(' ');
        if (field.TryGetProperty("aliases", out var aliases))
        {
            text.Append("@aliases(").Append(Json(aliases)).Append(") ");
        }

        if (Text(field, "order") is { } order)
        {
            text.Append("@order(\"").Append(order).Append("\") ");
        }

        foreach (var property in field.EnumerateObject().Where(p => !s_fieldKeys.Contains(p.Name)))
        {
            text.Append(Annotation(property)).Append(' ');
        }

        text.Append(Identifier(Text(field, "name")!, "field"));
        return (hasDefault ? text.Append(" = ").Append(IsFloatName(value, field.GetProperty("type")) ? value.GetString() : Json(value)) : text).ToString();
    }

    // The JSON default "NaN" of a float or double is IDL's NaN: Java's reader doesn't take the string there.
    private static bool IsFloatName(JsonElement value, JsonElement type) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is "NaN" or "Infinity" or "-Infinity"
        && (type.ValueKind == JsonValueKind.Array && type.GetArrayLength() > 0 ? type[0] : type) is { ValueKind: JsonValueKind.String } first
        && first.GetString() is "float" or "double";

    // T? puts null first, unless the field's default is not null: then the default is T's, and null is last.
    private string FieldType(JsonElement type, bool nullLast, string? jsonNamespace, string? idlNamespace)
    {
        if (nullLast && type.ValueKind == JsonValueKind.Array && type.GetArrayLength() == 2)
        {
            return IsNull(type[1]) && Optional(type[0], jsonNamespace, idlNamespace) is { } optional ? optional : UnionText(type, jsonNamespace, idlNamespace);
        }

        return TypeText(type, jsonNamespace, idlNamespace, annotations: true);
    }

    private string TypeText(JsonElement type, string? jsonNamespace, string? idlNamespace, bool annotations)
    {
        switch (type.ValueKind)
        {
            case JsonValueKind.String:
                var name = type.GetString()!;
                return IdlJsonTypes.IsPrimitive(name) ? name : Reference(name, jsonNamespace, idlNamespace);
            case JsonValueKind.Array:
                return type.GetArrayLength() == 2 && IsNull(type[0]) && Optional(type[1], jsonNamespace, idlNamespace) is { } optional
                    ? optional
                    : UnionText(type, jsonNamespace, idlNamespace);
        }

        if (IdlJsonTypes.IsNamedDefinition(type))
        {
            return Reference(IdlJsonTypes.FullNameOf(type, jsonNamespace), null, idlNamespace);
        }

        if (Keyword(type) is { } keyword)
        {
            return keyword;
        }

        var kind = Text(type, "type")!;
        var text = string.Concat(annotations ? type.EnumerateObject().Where(p => !string.Equals(p.Name, "type", StringComparison.Ordinal) && !IsElement(p.Name, kind)).Select(p => Annotation(p) + " ") : []);
        return text + kind switch
        {
            "array" => "array<" + TypeText(type.GetProperty("items"), jsonNamespace, idlNamespace, annotations) + ">",
            "map" => "map<" + TypeText(type.GetProperty("values"), jsonNamespace, idlNamespace, annotations) + ">",
            _ => kind,
        };
    }

    private static bool IsElement(string property, string kind) =>
        (property is "items" && kind is "array") || (property is "values" && kind is "map");

    private string UnionText(JsonElement union, string? jsonNamespace, string? idlNamespace) =>
        union.GetArrayLength() == 0
            ? throw Unsupported("a union without branches")
            : "union { " + string.Join(", ", union.EnumerateArray().Select(branch => TypeText(branch, jsonNamespace, idlNamespace, annotations: true))) + " }";

    // T? for a type that IDL allows it on: a primitive, a logical type's keyword or a named type.
    private string? Optional(JsonElement type, string? jsonNamespace, string? idlNamespace)
    {
        if (type.ValueKind == JsonValueKind.Array || IsNull(type)
            || (type.ValueKind == JsonValueKind.Object && !IdlJsonTypes.IsNamedDefinition(type) && Keyword(type) is null))
        {
            return null;
        }

        return TypeText(type, jsonNamespace, idlNamespace, annotations: true) + "?";
    }

    private static bool IsNull(JsonElement type) =>
        type.ValueKind == JsonValueKind.String && string.Equals(type.GetString(), "null", StringComparison.Ordinal);

    // The keyword of a logical type that has no other attributes than the keyword gives it.
    private static string? Keyword(JsonElement type)
    {
        var count = type.EnumerateObject().Count();
        switch (Text(type, "type"), Text(type, "logicalType"))
        {
            case ("int", "date") when count == 2: return "date";
            case ("int", "time-millis") when count == 2: return "time_ms";
            case ("long", "timestamp-millis") when count == 2: return "timestamp_ms";
            case ("long", "local-timestamp-millis") when count == 2: return "local_timestamp_ms";
            case ("string", "uuid") when count == 2: return "uuid";
            case ("bytes", "decimal") when count == 4:
                return type.TryGetProperty("precision", out var precision) && type.TryGetProperty("scale", out var scale)
                    && precision.ValueKind == JsonValueKind.Number && precision.TryGetInt32(out var p) && p >= 0
                    && scale.ValueKind == JsonValueKind.Number && scale.TryGetInt32(out var s) && s >= 0
                    ? FormattableString.Invariant($"decimal({p}, {s})")
                    : null;
            default: return null;
        }
    }

    // A named type from where the IDL is: a name without a namespace means one in the enclosing namespace, or else in none.
    private string Reference(string name, string? jsonNamespace, string? idlNamespace)
    {
        var fullName = FullName(name, jsonNamespace);
        var ns = NamespaceOf(fullName);
        if (ns is null && idlNamespace is not null && _names.Contains(idlNamespace + "." + fullName))
        {
            throw Unsupported($"a reference to '{fullName}', which has no namespace, from the namespace '{idlNamespace}', which has a type of the same name");
        }

        return Identifier(string.Equals(ns, idlNamespace, StringComparison.Ordinal) ? fullName.Substring(fullName.AsSpan().LastIndexOf('.') + 1) : fullName, "type");
    }

    private string FullName(string name, string? jsonNamespace) =>
        !name.Contains('.', StringComparison.Ordinal) && jsonNamespace is not null && _names.Contains(jsonNamespace + "." + name)
            ? jsonNamespace + "." + name
            : name;

    private static string? NamespaceOf(string fullName)
    {
        var dot = fullName.AsSpan().LastIndexOf('.');
        return dot < 0 ? null : fullName.Substring(0, dot);
    }

    private void WriteProperties(JsonElement json, HashSet<string> known)
    {
        foreach (var property in json.EnumerateObject().Where(p => !known.Contains(p.Name)))
        {
            Line(Annotation(property));
        }
    }

    // An annotation's name is names joined by '.' or '-'.
    private static string Annotation(JsonProperty property)
    {
        _ = Identifier(property.Name.Replace('-', '.'), "property", property.Name);
        return "@" + (s_keywords.Contains(property.Name) ? "`" + property.Name + "`" : property.Name) + "(" + Json(property.Value) + ")";
    }

    // A name, or names joined by dots; in backticks when it is a keyword, which one with a dot never is.
    private static string Identifier(string name, string what, string? whole = null)
    {
        var segments = name.Split('.');
        for (var i = 0; i < segments.Length; i++)
        {
            if (!IdlNames.IsValid(segments[i]))
            {
                throw Unsupported($"the {what} name '{whole ?? name}'");
            }

        }

        return s_keywords.Contains(name) && whole is null ? "`" + name + "`" : name;
    }

    private void WriteDoc(JsonElement json)
    {
        if (Text(json, "doc") is not { } doc || string.IsNullOrWhiteSpace(doc))
        {
            return;
        }

        if (doc.Contains("*/", StringComparison.Ordinal))
        {
            throw Unsupported($"the doc of '{Text(json, "name") ?? Text(json, "protocol") ?? "a message"}', which contains '*/', the end of a comment");
        }

        if (doc.IndexOfAny(['\n', '\r', '\v', '\f', '\u0085', '\u2028', '\u2029']) < 0 && doc[0] > ' ' && doc[0] != '*')
        {
            Line("/** " + doc.TrimEnd() + " */");
            return;
        }

        // Each line after a star and a space, which readers remove; the line breaks stay as they are.
        Line("/**");
        var prefix = new string(' ', _indent * 2) + " * ";
        _text.Append(prefix);
        for (var i = 0; i < doc.Length; i++)
        {
            _text.Append(doc[i]);
            if (doc[i] is '\n' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029' || (doc[i] == '\r' && !(i + 1 < doc.Length && doc[i + 1] == '\n')))
            {
                _text.Append(prefix);
            }
        }

        _text.Append('\n');
        Line(" */");
    }

    private void Line(string text) => _text.Append(' ', _indent * 2).Append(text).Append('\n');

    private static string? Text(JsonElement json, string property) =>
        json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Json(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(", ", value.EnumerateObject().Select(p => String(p.Name) + ": " + Json(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(", ", value.EnumerateArray().Select(Json)) + "]",
        JsonValueKind.String => String(value.GetString()!),
        _ => value.GetRawText(),
    };

    private static string String(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var c in value)
        {
            _ = c switch
            {
                '"' or '\\' => text.Append('\\').Append(c),
                '\n' => text.Append("\\n"),
                '\r' => text.Append("\\r"),
                '\t' => text.Append("\\t"),
                < ' ' or (>= '\u007f' and <= '\u009f') or '\u2028' or '\u2029' => text.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture)),
                _ => text.Append(c),
            };
        }

        return text.Append('"').ToString();
    }

    private static AvroSchemaException Unsupported(string what) => new("Avro IDL can't express " + what + ".");
}

/// <summary>Compares the JSON a text of IDL was written from with the JSON it is read as.</summary>
internal static class IdlWriterCheck
{
    public static void Same(string expected, string actual)
    {
        using var left = JsonDocument.Parse(expected);
        using var right = JsonDocument.Parse(actual);
        if (Difference(left.RootElement, right.RootElement, "$") is { } path)
        {
            throw new AvroSchemaException($"The schema can't be written as Avro IDL: its JSON at {path} would be read back as something else.");
        }
    }

    // The path of the first difference. Members may be in another order, numbers written in another way, and a doc
    // without its trailing whitespace, which a comment can't keep.
    private static string? Difference(JsonElement left, JsonElement right, string path)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return path;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in left.EnumerateObject())
                {
                    var child = path + "." + property.Name;
                    var found = right.TryGetProperty(property.Name, out var other);
                    if (IsDoc(property))
                    {
                        if (!string.Equals(property.Value.GetString()!.TrimEnd(), found ? other.GetString()!.TrimEnd() : string.Empty, StringComparison.Ordinal))
                        {
                            return child;
                        }
                    }
                    else if (!found)
                    {
                        return child;
                    }
                    else if (Difference(property.Value, other, child) is { } difference)
                    {
                        return difference;
                    }
                }

                return right.EnumerateObject().Where(p => !left.TryGetProperty(p.Name, out _)).Select(p => path + "." + p.Name).FirstOrDefault();
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength())
                {
                    return path;
                }

                return Enumerable.Range(0, left.GetArrayLength())
                    .Select(i => Difference(left[i], right[i], FormattableString.Invariant($"{path}[{i}]")))
                    .FirstOrDefault(difference => difference is not null);
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal) ? null : path;
            case JsonValueKind.Number:
                return SameNumber(left, right) ? null : path;
            default:
                return null;
        }
    }

    private static bool IsDoc(JsonProperty property) =>
        string.Equals(property.Name, "doc", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.String;

    // Integers exactly, and others as the double that IDL reads.
    private static bool SameNumber(JsonElement left, JsonElement right) =>
        string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal)
        || (left.GetRawText().IndexOfAny(['.', 'e', 'E']) >= 0 && BitConverter.DoubleToInt64Bits(left.GetDouble()) == BitConverter.DoubleToInt64Bits(right.GetDouble()));
}
