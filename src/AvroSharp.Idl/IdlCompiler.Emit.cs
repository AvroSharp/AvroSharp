using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AvroSharp.Schemas;

namespace AvroSharp.Idl;

internal sealed partial class IdlCompiler
{
    // The attributes Java's JsonProperties will not take as properties.
    private static readonly HashSet<string> s_schemaReserved = new(StringComparer.Ordinal)
    {
        "doc", "fields", "items", "name", "namespace", "size", "symbols", "values", "type", "aliases", "default",
    };

    private static readonly HashSet<string> s_fieldReserved = new(StringComparer.Ordinal) { "default", "doc", "name", "order", "type", "aliases" };

    private static readonly HashSet<string> s_protocolReserved = new(StringComparer.Ordinal) { "namespace", "protocol", "doc", "messages", "types", "errors" };

    private static readonly HashSet<string> s_messageReserved = new(StringComparer.Ordinal) { "doc", "response", "request", "errors", "one-way" };

    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly List<string> _path = [];
    private readonly Dictionary<string, IdlPosition> _locations = new(StringComparer.Ordinal);
    private Utf8JsonWriter _writer = null!;

    private AvroIdlFile Build(IdlDocument document, IdlMessages messages)
    {
        var root = document.Protocol?.Position ?? new IdlPosition(string.Empty, 1, 1);
        var buffer = new ArrayBufferWriter<byte>();
        using (_writer = new Utf8JsonWriter(buffer))
        {
            Emit(document, messages, root);
        }

        AvroProtocol protocol;
        try
        {
            protocol = AvroProtocol.Parse(buffer.WrittenSpan, IdlSchemaOptions.ForIdl(_options.SchemaOptions));
        }
        catch (AvroSchemaException ex)
        {
            throw IdlErrors.At(ex.Reason ?? ex.Message, Locate(ex.Path, root), ex);
        }

        var types = DeclarationOrder(protocol);
        if (document.Protocol is not null)
        {
            return new AvroIdlFile(protocol, mainSchema: null, types, _warnings);
        }

        var main = document.MainSchema is null ? null : protocol.Messages[0].Response;
        return new AvroIdlFile(protocol: null, main, types, _warnings);
    }

    // The types in the order they are declared and imported, as Java's IdlFile lists them; the protocol's own list
    // has a type used before its declaration where it is first used.
    private List<NamedSchema> DeclarationOrder(AvroProtocol protocol)
    {
        var byName = new Dictionary<string, NamedSchema>(StringComparer.Ordinal);
        foreach (var type in protocol.Types)
        {
            byName[type.FullName] = type;
        }

        var result = new List<NamedSchema>(byName.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in _units)
        {
            var names = unit is IdlNamedSyntax declaration ? [declaration.FullName] : ((IdlJsonUnit)unit).Names;
            foreach (var name in names)
            {
                if (seen.Add(name) && byName.TryGetValue(name, out var type))
                {
                    result.Add(type);
                }
            }
        }

        return result;
    }

    private void Emit(IdlDocument document, IdlMessages messages, IdlPosition root)
    {
        Mark(root);
        _writer.WriteStartObject();
        if (document.Protocol is { } protocol)
        {
            _writer.WriteString("protocol", protocol.Name);
            WriteOptional("namespace", protocol.Namespace);
            WriteOptional("doc", protocol.Doc);
            WriteProperties(protocol.Properties, s_protocolReserved);
        }
        else
        {
            _writer.WriteString("protocol", "IdlFile");
        }

        EmitTypes();
        Push("messages");
        _writer.WriteStartObject("messages");
        foreach (var message in messages.Items)
        {
            Push(message.Key);
            _writer.WritePropertyName(message.Key);
            if (message.Value is IdlMessageSyntax syntax)
            {
                WriteMessage(syntax);
            }
            else
            {
                WriteJsonMessage((IdlJsonMessage)message.Value);
            }

            Pop();
        }

        if (document.MainSchema is { } main)
        {
            Push(MainMessage);
            Mark(main.Position);
            _writer.WriteStartObject(MainMessage);
            _writer.WriteStartArray("request");
            _writer.WriteEndArray();
            WriteType("response", main, nullLast: false);
            _writer.WriteEndObject();
            Pop();
        }

        _writer.WriteEndObject();
        Pop();
        _writer.WriteEndObject();
    }

    private void EmitTypes()
    {
        Push("types");
        _writer.WriteStartArray("types");
        var index = 0;
        foreach (var unit in _units)
        {
            if (unit is IdlNamedSyntax declaration)
            {
                if (!_emitted.Contains(declaration.FullName))
                {
                    PushIndex(index++);
                    WriteDeclaration(declaration);
                    Pop();
                }
            }
            else
            {
                var json = (IdlJsonUnit)unit;
                foreach (var root in json.Roots)
                {
                    EmbedTopLevel(root, json.Namespace, json.Position, ref index);
                }
            }
        }

        _writer.WriteEndArray();
        Pop();
    }

    private void WriteDeclaration(IdlNamedSyntax declaration)
    {
        _emitted.Add(declaration.FullName);
        Mark(declaration.Position);
        _writer.WriteStartObject();
        _writer.WriteString("type", declaration.Kind switch
        {
            IdlNamedKind.Record => "record",
            IdlNamedKind.Error => "error",
            IdlNamedKind.Enum => "enum",
            _ => "fixed",
        });
        _writer.WriteString("name", declaration.Name);
        _writer.WriteString("namespace", declaration.Namespace ?? string.Empty);
        WriteOptional("doc", declaration.Doc);
        WriteStrings("aliases", declaration.Aliases);
        WriteProperties(declaration.Properties, s_schemaReserved);
        switch (declaration.Kind)
        {
            case IdlNamedKind.Enum:
                WriteStrings("symbols", declaration.Symbols, always: true);
                WriteOptional("default", declaration.DefaultSymbol);
                break;
            case IdlNamedKind.Fixed:
                _writer.WriteNumber("size", declaration.Size);
                break;
            default:
                WriteFields("fields", declaration.Fields);
                break;
        }

        _writer.WriteEndObject();
    }

    private void WriteFields(string name, List<IdlFieldSyntax> fields)
    {
        Push(name);
        _writer.WriteStartArray(name);
        for (var i = 0; i < fields.Count; i++)
        {
            PushIndex(i);
            WriteField(fields[i]);
            Pop();
        }

        _writer.WriteEndArray();
        Pop();
    }

    private void WriteField(IdlFieldSyntax field)
    {
        Mark(field.Position);
        _writer.WriteStartObject();
        _writer.WriteString("name", field.Name);

        // An optional type (T?) puts null last when the default is not null, so that the default matches the first branch.
        WriteType("type", field.Type, nullLast: field.HasDefault && field.Default is not null);
        WriteOptional("doc", field.Doc);
        if (field.HasDefault)
        {
            _writer.WritePropertyName("default");
            WriteNode(field.Default);
        }

        WriteOptional("order", field.Order);
        WriteStrings("aliases", field.Aliases);
        WriteProperties(field.Properties, s_fieldReserved);
        _writer.WriteEndObject();
    }

    private void WriteMessage(IdlMessageSyntax message)
    {
        Mark(message.Position);
        _writer.WriteStartObject();
        WriteOptional("doc", message.Doc);
        WriteProperties(message.Properties, s_messageReserved);
        WriteFields("request", message.Request);
        if (message.Response is null)
        {
            _writer.WriteString("response", "null");
        }
        else
        {
            WriteType("response", message.Response, nullLast: false);
        }

        if (message.Errors.Count > 0)
        {
            _writer.WriteStartArray("errors");
            foreach (var error in message.Errors)
            {
                _writer.WriteStringValue(Resolve(error));
            }

            _writer.WriteEndArray();
        }

        if (message.OneWay)
        {
            _writer.WriteBoolean("one-way", true);
        }

        _writer.WriteEndObject();
    }

    private void WriteType(string property, IdlTypeSyntax type, bool nullLast)
    {
        Push(property);
        _writer.WritePropertyName(property);
        WriteType(type, nullLast);
        Pop();
    }

    private void WriteType(IdlTypeSyntax type, bool nullLast)
    {
        if (!type.Optional)
        {
            WriteBareType(type);
            return;
        }

        _writer.WriteStartArray();
        if (!nullLast)
        {
            _writer.WriteStringValue("null");
        }

        PushIndex(nullLast ? 0 : 1);
        WriteBareType(type);
        Pop();
        if (nullLast)
        {
            _writer.WriteStringValue("null");
        }

        _writer.WriteEndArray();
    }

    private void WriteBareType(IdlTypeSyntax type)
    {
        switch (type.Kind)
        {
            case IdlTypeKind.Primitive:
                WritePrimitive(type);
                break;
            case IdlTypeKind.Reference:
                WriteReference(Resolve(type.Reference!));
                break;
            case IdlTypeKind.Array or IdlTypeKind.Map:
                _writer.WriteStartObject();
                _writer.WriteString("type", type.Kind == IdlTypeKind.Array ? "array" : "map");
                WriteType(type.Kind == IdlTypeKind.Array ? "items" : "values", type.Children[0], nullLast: false);
                WriteProperties(type.Properties, s_schemaReserved);
                _writer.WriteEndObject();
                break;
            default:
                // Properties on a union are dropped, as Java writes a union as a JSON array.
                _writer.WriteStartArray();
                for (var i = 0; i < type.Children.Count; i++)
                {
                    PushIndex(i);
                    WriteType(type.Children[i], nullLast: false);
                    Pop();
                }

                _writer.WriteEndArray();
                break;
        }
    }

    private void WritePrimitive(IdlTypeSyntax type)
    {
        if (type.Implied.Count == 0 && type.Properties.Count == 0)
        {
            _writer.WriteStringValue(type.Primitive);
            return;
        }

        // An annotation replaces what the keyword implies: '@logicalType("x") date' is an int with logical type x.
        var attributes = new List<KeyValuePair<string, JsonNode?>>(type.Implied);
        foreach (var property in type.Properties)
        {
            if (s_schemaReserved.Contains(property.Name))
            {
                throw IdlErrors.At($"Can't set reserved property: {property.Name}", property.Position);
            }

            var index = attributes.FindIndex(a => string.Equals(a.Key, property.Name, StringComparison.Ordinal));
            var attribute = new KeyValuePair<string, JsonNode?>(property.Name, property.Value);
            if (index >= 0)
            {
                attributes[index] = attribute;
            }
            else
            {
                attributes.Add(attribute);
            }
        }

        _writer.WriteStartObject();
        _writer.WriteString("type", type.Primitive);
        foreach (var attribute in attributes)
        {
            _writer.WritePropertyName(attribute.Key);
            WriteNode(attribute.Value);
        }

        _writer.WriteEndObject();
    }

    /// <summary>Writes a named type: its name once defined, otherwise its definition, which a later declaration then skips.</summary>
    private void WriteReference(string fullName)
    {
        if (_emitted.Contains(fullName))
        {
            _writer.WriteStringValue(fullName);
            return;
        }

        var definition = _definitions[fullName];
        if (definition.Syntax is { } syntax)
        {
            WriteDeclaration(syntax);
        }
        else
        {
            WriteJsonNamed(definition.Json, fullName);
        }
    }

    private string Resolve(IdlReference reference)
    {
        var name = reference.Name;
        if (!name.Contains('.', StringComparison.Ordinal) && reference.Namespace is { } @namespace)
        {
            var qualified = @namespace + "." + name;
            if (_definitions.ContainsKey(qualified))
            {
                return qualified;
            }

            // Like the JSON parsers, fall back to the null namespace.
            return _definitions.ContainsKey(name) ? name : throw IdlErrors.At($"Undefined name: {qualified}", reference.Position);
        }

        return _definitions.ContainsKey(name) ? name : throw IdlErrors.At($"Undefined name: {name}", reference.Position);
    }

    private void WriteProperties(List<IdlProperty> properties, HashSet<string> reserved)
    {
        foreach (var property in properties)
        {
            if (reserved.Contains(property.Name))
            {
                throw IdlErrors.At($"Can't set reserved property: {property.Name}", property.Position);
            }

            _writer.WritePropertyName(property.Name);
            WriteNode(property.Value);
        }
    }

    private void WriteNode(JsonNode? node)
    {
        if (node is null)
        {
            _writer.WriteNullValue();
        }
        else
        {
            node.WriteTo(_writer);
        }
    }

    private void WriteOptional(string name, string? value)
    {
        if (value is not null)
        {
            _writer.WriteString(name, value);
        }
    }

    private void WriteStrings(string name, List<string> values, bool always = false)
    {
        if (values.Count == 0 && !always)
        {
            return;
        }

        _writer.WriteStartArray(name);
        foreach (var value in values)
        {
            _writer.WriteStringValue(value);
        }

        _writer.WriteEndArray();
    }

    // The JSON path of what is being written, as AvroSchemaException.Path writes it, and where in the IDL each part came from.
    private void Push(string property)
    {
        if (AvroNames.IsValidName(property.AsSpan()))
        {
            _path.Add("." + property);
            return;
        }

        var segment = new StringBuilder("['");
        foreach (var c in property)
        {
            if (c is '\'' or '\\')
            {
                segment.Append('\\');
            }

            segment.Append(c);
        }

        _path.Add(segment.Append("']").ToString());
    }

    private void PushIndex(int index) => _path.Add("[" + index.ToString(CultureInfo.InvariantCulture) + "]");

    private void Pop() => _path.RemoveAt(_path.Count - 1);

    private void Mark(IdlPosition position) => _locations["$" + string.Concat(_path)] = position;

    /// <summary>The IDL position of the deepest marked part of a JSON path.</summary>
    private IdlPosition Locate(string? path, IdlPosition root)
    {
        if (path is null)
        {
            return root;
        }

        for (var end = path.Length; end > 0; end--)
        {
            if ((end == path.Length || path[end] is '.' or '[') && _locations.TryGetValue(path.Substring(0, end), out var position))
            {
                return position;
            }
        }

        return root;
    }
}
