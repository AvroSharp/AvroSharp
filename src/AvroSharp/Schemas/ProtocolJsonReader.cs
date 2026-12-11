using System;
using System.Collections.Generic;
using System.Text.Json;

namespace AvroSharp.Schemas;

/// <summary>
/// Reads a protocol's JSON as Apache Avro Java's <c>Protocol.parse</c> does: its types, then its messages, whose
/// schemas may use the types and define more.
/// </summary>
internal sealed class ProtocolJsonReader(SchemaJsonReader reader, AvroSchemaParseOptions options)
{
    public AvroProtocol Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw reader.Fail("A protocol must be a JSON object.");
        }

        string? name = null;
        string? ns = null;
        string? doc = null;
        JsonElement types = default;
        JsonElement messages = default;
        Dictionary<string, JsonElement>? properties = null;
        foreach (var property in root.EnumerateObject())
        {
            if (property.NameEquals("protocol"u8))
            {
                name = String(property);
            }
            else if (property.NameEquals("namespace"u8))
            {
                ns = property.Value.ValueKind == JsonValueKind.Null ? null : String(property);
            }
            else if (property.NameEquals("doc"u8))
            {
                doc = property.Value.ValueKind == JsonValueKind.Null && options.Lenient ? null : String(property);
            }
            else if (property.NameEquals("types"u8))
            {
                types = property.Value;
            }
            else if (property.NameEquals("messages"u8))
            {
                messages = property.Value;
            }
            else
            {
                (properties ??= new(StringComparer.Ordinal))[property.Name] = property.Value.Clone();
            }
        }

        if (name is null)
        {
            throw reader.Fail("A protocol must have a 'protocol' attribute, its name.");
        }

        var typesNamespace = TypesNamespace(name, ns);
        var definitions = ReadTypes(types, typesNamespace);
        var list = ReadMessages(messages, typesNamespace);
        reader.Finish();
        try
        {
            return new AvroProtocol(name, ns, doc, definitions, list, properties, options.ValidateNames);
        }
        catch (AvroSchemaException ex)
        {
            throw reader.Fail(ex.Message, ex);
        }
    }

    // The namespace of the protocol's types: a dotted protocol name's, or the namespace attribute's.
    private string? TypesNamespace(string name, string? ns)
    {
        try
        {
            return new SchemaName(name, string.IsNullOrEmpty(ns) ? null : ns, options.ValidateNames).Namespace;
        }
        catch (AvroSchemaException ex)
        {
            reader.Enter("protocol");
            throw reader.Fail(ex.Message, ex);
        }
    }

    private List<NamedSchema> ReadTypes(JsonElement types, string? ns)
    {
        var definitions = new List<NamedSchema>();
        if (types.ValueKind == JsonValueKind.Undefined)
        {
            return definitions;
        }

        reader.Enter("types");
        if (types.ValueKind != JsonValueKind.Array)
        {
            throw reader.Fail("A protocol's 'types' must be an array.");
        }

        var index = 0;
        foreach (var type in types.EnumerateArray())
        {
            reader.EnterIndex(index++);
            if (type.ValueKind != JsonValueKind.Object)
            {
                throw reader.Fail("A protocol's types must be definitions of named types (JSON objects).");
            }

            if (reader.ReadIn(type, ns) is not NamedSchema named)
            {
                throw reader.Fail("A protocol's types must be named types: records, errors, enums or fixed types.");
            }

            definitions.Add(named);
            reader.Leave();
        }

        reader.Leave();
        return definitions;
    }

    private List<AvroProtocolMessage> ReadMessages(JsonElement messages, string? ns)
    {
        var list = new List<AvroProtocolMessage>();
        if (messages.ValueKind == JsonValueKind.Undefined)
        {
            return list;
        }

        reader.Enter("messages");
        if (messages.ValueKind != JsonValueKind.Object)
        {
            throw reader.Fail("A protocol's 'messages' must be an object.");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages.EnumerateObject())
        {
            reader.Enter(message.Name);
            if (!names.Add(message.Name))
            {
                throw reader.Fail($"The protocol has two messages named '{message.Name}'.");
            }

            list.Add(ReadMessage(message.Name, message.Value, ns));
            reader.Leave();
        }

        reader.Leave();
        return list;
    }

    private AvroProtocolMessage ReadMessage(string name, JsonElement element, string? ns)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw reader.Fail($"Message '{name}' must be a JSON object.");
        }

        string? doc = null;
        JsonElement request = default;
        JsonElement response = default;
        JsonElement errors = default;
        var oneWay = false;
        Dictionary<string, JsonElement>? properties = null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals("doc"u8))
            {
                doc = property.Value.ValueKind == JsonValueKind.Null && options.Lenient ? null : String(property);
            }
            else if (property.NameEquals("request"u8))
            {
                request = property.Value;
            }
            else if (property.NameEquals("response"u8))
            {
                response = property.Value;
            }
            else if (property.NameEquals("errors"u8))
            {
                errors = property.Value;
            }
            else if (property.NameEquals("one-way"u8))
            {
                if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    reader.Enter("one-way");
                    throw reader.Fail("The 'one-way' attribute must be true or false.");
                }

                oneWay = property.Value.ValueKind == JsonValueKind.True;
            }
            else
            {
                (properties ??= new(StringComparer.Ordinal))[property.Name] = property.Value.Clone();
            }
        }

        var parameters = ReadRequest(name, request, ns);
        var responseSchema = ReadResponse(name, response, ns);
        var errorSchemas = ReadErrors(errors, ns);
        try
        {
            return new AvroProtocolMessage(name, doc, parameters, responseSchema, errorSchemas, oneWay, properties);
        }
        catch (AvroSchemaException ex)
        {
            throw reader.Fail(ex.Message, ex);
        }
    }

    private AvroSchema ReadResponse(string name, JsonElement response, string? ns)
    {
        if (response.ValueKind == JsonValueKind.Undefined)
        {
            throw reader.Fail($"Message '{name}' must have a 'response'.");
        }

        reader.Enter("response");
        var schema = reader.ReadIn(response, ns);
        reader.Leave();
        return schema;
    }

    private List<RecordField> ReadRequest(string name, JsonElement request, string? ns)
    {
        if (request.ValueKind != JsonValueKind.Array)
        {
            if (request.ValueKind != JsonValueKind.Undefined)
            {
                reader.Enter("request");
            }

            throw reader.Fail($"Message '{name}' must have a 'request' array of parameters.");
        }

        reader.Enter("request");
        var parameters = new List<RecordField>(request.GetArrayLength());
        var index = 0;
        foreach (var parameter in request.EnumerateArray())
        {
            reader.EnterIndex(index++);
            parameters.Add(reader.ReadParameter(parameter, ns));
            reader.Leave();
        }

        reader.Leave();
        return parameters;
    }

    private List<RecordSchema> ReadErrors(JsonElement errors, string? ns)
    {
        var list = new List<RecordSchema>();
        if (errors.ValueKind == JsonValueKind.Undefined)
        {
            return list;
        }

        reader.Enter("errors");
        if (errors.ValueKind != JsonValueKind.Array)
        {
            throw reader.Fail("A message's 'errors' must be an array of error names.");
        }

        var index = 0;
        foreach (var error in errors.EnumerateArray())
        {
            reader.EnterIndex(index++);
            if (error.ValueKind != JsonValueKind.String)
            {
                throw reader.Fail("A message's 'errors' must be an array of error names.");
            }

            var errorName = error.GetString()!;
            if (reader.Resolve(errorName, ns) is not RecordSchema { IsError: true } record)
            {
                throw reader.Fail($"'{errorName}' is not an error.");
            }

            list.Add(record);
            reader.Leave();
        }

        reader.Leave();
        return list;
    }

    private string String(JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.String)
        {
            reader.Enter(property.Name);
            throw reader.Fail($"The '{property.Name}' attribute must be a string.");
        }

        return property.Value.GetString()!;
    }
}
