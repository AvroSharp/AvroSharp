using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AvroSharp.Generic;
using AvroSharp.Schemas;

namespace AvroSharp.Tool;

/// <summary>
/// The fields that <c>--fields id,customer.name</c> names, as a tree. A field is whole (no selection of its own) or has
/// the fields named inside it. A path goes through nullable fields, arrays and maps to the records in them.
/// </summary>
internal sealed class FieldSelection
{
    private readonly List<(string Name, FieldSelection? Fields)> _fields = [];

    public IReadOnlyList<(string Name, FieldSelection? Fields)> Fields => _fields;

    public static FieldSelection Of(IEnumerable<string> paths)
    {
        var selection = new FieldSelection();
        foreach (var path in paths)
        {
            selection.Add(path.Split('.'), 0);
        }

        return selection;
    }

    /// <summary>The paths of a comma-separated list, in its order.</summary>
    public static string[] ParsePaths(string text)
    {
        var paths = text.Split(',', StringSplitOptions.TrimEntries);
        if (paths.Any(path => path.Split('.').Any(name => name.Length == 0)))
        {
            throw new AvroException($"'{text}' is not a list of fields, such as id,customer.name.");
        }

        return paths.Distinct(StringComparer.Ordinal).ToArray();
    }

    public override string ToString() => "{" + string.Join(",", _fields.Select(field => field.Name + field.Fields)) + "}";

    // A field named whole and in part ("customer,customer.name") is whole.
    private void Add(string[] names, int position)
    {
        var index = _fields.FindIndex(field => string.Equals(field.Name, names[position], StringComparison.Ordinal));
        var isWhole = position == names.Length - 1;
        if (index < 0)
        {
            index = _fields.Count;
            _fields.Add((names[position], isWhole ? null : new FieldSelection()));
        }
        else if (isWhole)
        {
            _fields[index] = (names[position], null);
        }

        _fields[index].Fields?.Add(names, position + 1);
    }

    /// <summary>
    /// The values of a schema that a selection leaves: used as the reader's schema, so the other fields are skipped, not
    /// decoded. Records keep their name, doc and properties. A record that is needed in two forms, such as whole in
    /// one field and in part in another, is defined once for each, the second as <c>Name_2</c> with the name as its alias.
    /// </summary>
    public AvroSchema Project(AvroSchema schema)
    {
        if (schema is not RecordSchema)
        {
            throw new AvroException($"The values are not records but {schema.ToJson()}: they have no fields to choose.");
        }

        var projection = new Projection();
        projection.CollectWhole(schema, this);
        return AvroSchema.Parse(projection.Type(schema, this).ToJsonString(), new AvroSchemaParseOptions { ValidateNames = false, ValidateDefaults = false });
    }

    /// <summary>Leaves out of a value the fields that are not selected; <paramref name="schema"/> is the result's.</summary>
    public AvroValue Project(AvroValue value, AvroSchema schema)
    {
        switch (value.Kind)
        {
            case AvroValueKind.Record:
                var record = value.AsRecord();
                var result = new GenericRecord((RecordSchema)Unwrap(schema));
                for (var i = 0; i < _fields.Count; i++)
                {
                    var (name, fields) = _fields[i];
                    result[i] = fields is null ? record[name] : fields.Project(record[name], result.Schema.Fields[i].Schema);
                }

                return result;
            case AvroValueKind.Array:
                var items = ((ArraySchema)Unwrap(schema)).Items;
                return AvroValue.FromArray(value.AsArray().Select(item => Project(item, items)).ToArray());
            case AvroValueKind.Map:
                var values = ((MapSchema)Unwrap(schema)).Values;
                return AvroValue.FromMap(value.AsMap().ToDictionary(entry => entry.Key, entry => Project(entry.Value, values), StringComparer.Ordinal));
            default:
                return value;
        }
    }

    /// <summary>The field of a record, or an error that lists the record's fields.</summary>
    public static int FindField(RecordSchema record, string name)
    {
        for (var i = 0; i < record.Fields.Count; i++)
        {
            if (string.Equals(record.Fields[i].Name, name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new AvroException($"The record {record.FullName} has no field '{name}'. Its fields: {string.Join(", ", record.Fields.Select(field => field.Name))}.");
    }

    /// <summary>A type's name as schemas write it: the logical type's, or else <c>int</c>, <c>string</c>, ...</summary>
    public static string TypeName(AvroSchema schema) => schema.LogicalType?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(schema.Type.ToString());

    /// <summary>The type of a union that has one besides null; any other schema itself.</summary>
    public static AvroSchema Unwrap(AvroSchema schema)
    {
        if (schema is not UnionSchema union)
        {
            return schema;
        }

        var branches = union.Branches.Where(branch => branch.Type != AvroSchemaType.Null).ToList();
        return branches.Count == 1 ? branches[0] : schema;
    }

    private sealed class Projection
    {
        private readonly HashSet<string> _whole = new(StringComparer.Ordinal);
        private readonly HashSet<string> _defined = new(StringComparer.Ordinal);

        // The name of each form of a record, by the record's name and the fields it keeps.
        private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

        /// <summary>Finds the named types that are needed whole: they keep their names.</summary>
        public void CollectWhole(AvroSchema schema, FieldSelection? selection)
        {
            switch (schema)
            {
                case RecordSchema record when selection is not null:
                    foreach (var (name, fields) in selection.Fields)
                    {
                        CollectWhole(record.Fields[FindField(record, name)].Schema, fields);
                    }

                    break;
                case RecordSchema record when _whole.Add(record.FullName):
                    foreach (var field in record.Fields)
                    {
                        CollectWhole(field.Schema, null);
                    }

                    break;
                case NamedSchema named when selection is null:
                    _whole.Add(named.FullName);
                    break;
                case ArraySchema array:
                    CollectWhole(array.Items, selection);
                    break;
                case MapSchema map:
                    CollectWhole(map.Values, selection);
                    break;
                case UnionSchema union when selection is null:
                    foreach (var branch in union.Branches)
                    {
                        CollectWhole(branch, null);
                    }

                    break;
                case UnionSchema when Unwrap(schema) is var inner && inner != schema:
                    CollectWhole(inner, selection);
                    break;
                default:
                    if (selection is not null)
                    {
                        throw new AvroException($"'{selection.Fields[0].Name}' can't be chosen from a value of type {(schema is UnionSchema ? "union with several types" : TypeName(schema))}: only records have fields.");
                    }

                    break;
            }
        }

        public JsonNode Type(AvroSchema schema, FieldSelection? selection)
        {
            switch (schema)
            {
                case NamedSchema named:
                    return Named(named, selection);
                case UnionSchema union:
                    return new JsonArray(union.Branches.Select(branch => Type(branch, branch.Type == AvroSchemaType.Null ? null : selection)).ToArray());
                default:
                    var json = JsonNode.Parse(schema.ToJson())!;
                    if (schema is ArraySchema array)
                    {
                        json["items"] = Type(array.Items, selection);
                    }
                    else if (schema is MapSchema map)
                    {
                        json["values"] = Type(map.Values, selection);
                    }

                    return json;
            }
        }

        private JsonNode Named(NamedSchema schema, FieldSelection? selection)
        {
            var name = selection is null ? schema.FullName : NameOf(schema.FullName, selection);
            if (!_defined.Add(name))
            {
                return JsonValue.Create(name);
            }

            var json = JsonNode.Parse(schema.ToJson())!.AsObject();
            var dot = name.LastIndexOf('.');
            json["name"] = name[(dot + 1)..];
            json["namespace"] = dot < 0 ? string.Empty : name[..dot];
            if (!string.Equals(name, schema.FullName, StringComparison.Ordinal))
            {
                var aliases = json["aliases"] as JsonArray ?? [];
                aliases.Add((JsonNode)schema.FullName);
                json["aliases"] = aliases;
            }

            if (schema is RecordSchema record)
            {
                json["fields"] = Fields(record, json["fields"]!.AsArray(), selection);
            }

            return json;
        }

        private JsonArray Fields(RecordSchema record, JsonArray source, FieldSelection? selection)
        {
            var result = new JsonArray();
            foreach (var (name, fields) in selection?.Fields ?? record.Fields.Select(field => (field.Name, default(FieldSelection))))
            {
                var index = FindField(record, name);
                var field = source[index]!.DeepClone().AsObject();
                field["type"] = Type(record.Fields[index].Schema, fields);

                // A default of the whole record isn't one of the part.
                if (fields is not null && field["default"] is not null)
                {
                    field.Remove("default");
                }

                result.Add((JsonNode)field);
            }

            return result;
        }

        private string NameOf(string fullName, FieldSelection selection)
        {
            var key = fullName + selection;
            if (!_names.TryGetValue(key, out var name))
            {
                name = fullName;
                for (var i = 2; _whole.Contains(name) || _names.ContainsValue(name); i++)
                {
                    name = FormattableString.Invariant($"{fullName}_{i}");
                }

                _names.Add(key, name);
            }

            return name;
        }
    }
}

/// <summary>A path to one value in a record, through nested records that may be null: <c>customer.name</c>.</summary>
internal sealed class FieldPath
{
    private readonly int[] _positions;

    public FieldPath(AvroSchema schema, string path)
    {
        var names = path.Split('.');
        _positions = new int[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            if (FieldSelection.Unwrap(schema) is not RecordSchema record)
            {
                throw new AvroException(i == 0
                    ? $"The values are not records but {schema.ToJson()}: they have no field '{path}'."
                    : $"'{string.Join('.', names.Take(i))}' is not a record, so it has no single value '{path}'.");
            }

            _positions[i] = FieldSelection.FindField(record, names[i]);
            schema = record.Fields[_positions[i]].Schema;
        }

        Path = path;
        Schema = FieldSelection.Unwrap(schema);
    }

    public string Path { get; }

    /// <summary>Gets the value's schema; for a nullable value, the one besides null.</summary>
    public AvroSchema Schema { get; }

    /// <summary>The value, or null when a record on the way to it is null.</summary>
    public AvroValue Get(AvroValue value)
    {
        foreach (var position in _positions)
        {
            if (value.IsNull)
            {
                return value;
            }

            value = value.AsRecord()[position];
        }

        return value;
    }
}
