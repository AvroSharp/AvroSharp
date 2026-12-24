using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using AvroSharp.Serialization;

namespace AvroSharp.Tool;

/// <summary>
/// The values of one CSV column as text, and back: numbers, booleans, strings and enum symbols as they are, dates and
/// times in ISO 8601, decimals and UUIDs as text, bytes as in Avro's JSON (a character for each byte), and arrays,
/// maps, records and unions of several types as Avro JSON.
/// </summary>
internal sealed class CsvColumn
{
    private readonly AvroSchema _schema;
    private readonly bool _isNullable;
    private readonly bool _isJson;
    private readonly GenericDatumJsonWriter _writer;
    private readonly GenericDatumJsonReader _reader;

    /// <summary>Makes the column of a field.</summary>
    /// <param name="name">The column's name, for errors.</param>
    /// <param name="schema">The values' schema.</param>
    public CsvColumn(string name, AvroSchema schema)
    {
        Name = name;
        _schema = FieldSelection.Unwrap(schema);
        _isNullable = schema.Type == AvroSchemaType.Null || (schema is UnionSchema union && union.Branches.Any(branch => branch.Type == AvroSchemaType.Null));
        _isJson = _schema.Type is AvroSchemaType.Array or AvroSchemaType.Map or AvroSchemaType.Record or AvroSchemaType.Union;
        _writer = GenericDatumJsonWriter.Create(_schema);
        _reader = GenericDatumJsonReader.Create(_schema);
    }

    public string Name { get; }

    /// <summary>The cell's text; null for a null value.</summary>
    public string? Format(AvroValue value)
    {
        if (value.IsNull)
        {
            return null;
        }

        if (LogicalText.IsTemporal(_schema))
        {
            return LogicalText.FormatTemporal(_schema, _schema.Type == AvroSchemaType.Int ? value.AsInt32() : value.AsInt64());
        }

        if (LogicalText.IsDecimal(_schema))
        {
            return LogicalText.ToDecimal(_schema, value).ToString();
        }

        switch (value.Kind)
        {
            case AvroValueKind.String when !_isJson:
                return value.AsString();
            case AvroValueKind.Enum when !_isJson:
                return value.AsEnumSymbol();
            case AvroValueKind.Float when !_isJson:
                return value.AsSingle().ToString("R", CultureInfo.InvariantCulture);
            case AvroValueKind.Double when !_isJson:
                return value.AsDouble().ToString("R", CultureInfo.InvariantCulture);
            case AvroValueKind.Fixed when !_isJson && _schema.LogicalType?.Kind == AvroLogicalTypeKind.Uuid:
                return new Guid(value.AsFixed().Bytes.Span, bigEndian: true).ToString("D");
            default:
                var json = _writer.WriteToString(value);
                return _isJson || json[0] != '"' ? json : JsonNode.Parse(json)!.GetValue<string>();
        }
    }

    /// <summary>The value of a cell.</summary>
    /// <exception cref="AvroException">The text is not a value of the column's type.</exception>
    public AvroValue Parse(CsvCell cell)
    {
        // An empty cell is null where null is allowed, and otherwise an empty string for a string.
        if (cell.IsNull && _isNullable)
        {
            return AvroValue.Null;
        }

        try
        {
            if (TryParse(cell.Text, out var value))
            {
                return value;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException or AvroException)
        {
            throw Invalid(cell, ex);
        }

        throw Invalid(cell, null);
    }

    private bool TryParse(string text, out AvroValue value)
    {
        if (LogicalText.IsTemporal(_schema))
        {
            var isTemporal = LogicalText.TryParseTemporal(_schema, text, out var number);
            value = _schema.Type == AvroSchemaType.Int ? AvroValue.FromInt32(checked((int)number)) : AvroValue.FromInt64(number);
            return isTemporal;
        }

        if (LogicalText.IsDecimal(_schema))
        {
            var isDecimal = AvroDecimal.TryParse(text, out var number);
            value = isDecimal ? LogicalText.FromDecimal(_schema, number) : default;
            return isDecimal;
        }

        return TryParsePlain(text, out value);
    }

    private bool TryParsePlain(string text, out AvroValue value)
    {
        bool isValid;
        switch (_schema.Type)
        {
            case AvroSchemaType.String:
                value = text;
                return true;
            case AvroSchemaType.Boolean:
                isValid = bool.TryParse(text, out var boolean);
                value = boolean;
                return isValid;
            case AvroSchemaType.Int:
                isValid = int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var int32);
                value = int32;
                return isValid;
            case AvroSchemaType.Long:
                isValid = long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var int64);
                value = int64;
                return isValid;
            case AvroSchemaType.Float:
                isValid = float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var single);
                value = single;
                return isValid;
            case AvroSchemaType.Double:
                isValid = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number);
                value = number;
                return isValid;
            case AvroSchemaType.Fixed when _schema.LogicalType?.Kind == AvroLogicalTypeKind.Uuid && Guid.TryParse(text, out var uuid):
                value = new GenericFixed((FixedSchema)_schema, uuid.ToByteArray(bigEndian: true));
                return true;
            case AvroSchemaType.Null:
                value = default;
                return false;
            default:
                value = _reader.Read(_isJson ? text : JsonValue.Create(text).ToJsonString());
                return true;
        }
    }

    private AvroException Invalid(CsvCell cell, Exception? inner)
    {
        var text = cell.Text.Length > 60 ? cell.Text[..60] + "..." : cell.Text;
        var type = FieldSelection.TypeName(_schema);
        var what = cell.IsNull ? "an empty cell" : $"'{text}'";
        return new AvroException($"column '{Name}': {what} is not a value of type {type}{(_isJson ? ", which is written as Avro JSON" : string.Empty)}.{(inner is null ? string.Empty : " " + inner.Message)}", inner);
    }
}
