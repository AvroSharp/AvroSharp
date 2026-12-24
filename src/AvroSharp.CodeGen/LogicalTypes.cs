using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>The C# type of a logical type and the statements that convert it at the serializer's edge.</summary>
/// <param name="Type">The fully qualified C# type.</param>
/// <param name="Write">Builds the statement that writes a value, given the expression that holds it.</param>
/// <param name="Read">The expression that reads a value.</param>
/// <param name="IsValueType">Whether <paramref name="Type"/> is a value type; only a <c>byte[]</c> fixed is not.</param>
internal sealed record LogicalValue(string Type, Func<string, string> Write, string Read, bool IsValueType = true);

/// <summary>Chooses the <see cref="LogicalValue"/> for a schema under the configured <see cref="LogicalTypeMapping"/>.</summary>
internal static class LogicalTypes
{
    private const string Values = "global::AvroSharp.Serialization.AvroLogicalValues";
    private const string Support = "global::AvroSharp.Serialization.Generated.AvroGeneratedCode";

    // The logical types of the specification. A schema keeps any other "logicalType" in its properties, which is how a
    // converter finds a logical type of your own; one of these that isn't valid for its schema is ignored, as the
    // specification says, so it gets no converter either.
    private static readonly HashSet<string> s_specified = new(StringComparer.Ordinal)
    {
        "decimal", "big-decimal", "uuid", "date", "time-millis", "time-micros", "timestamp-millis", "timestamp-micros",
        "timestamp-nanos", "local-timestamp-millis", "local-timestamp-micros", "local-timestamp-nanos", "duration",
    };

    // C#'s keywords for types, which a converter's types may be written as.
    private static readonly HashSet<string> s_keywordTypes = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal", "char", "string", "object",
    };

    // System.Decimal holds 28-29 significant digits; larger precisions keep their bytes.
    private const int MaxDecimalPrecision = 28;

    /// <summary>
    /// The schema property that sets one logical type's mapping, as <see cref="CodeGenOptions.LogicalTypes"/> sets every
    /// one's: <c>"raw"</c> keeps its underlying type, for values that .NET's types can't hold (a <c>timestamp-millis</c>
    /// of <c>Long.MaxValue</c>, which Java reads), and <c>"native"</c> maps it to its .NET type under a raw default.
    /// Custom properties are not part of the canonical form, so the schema's fingerprint is unchanged.
    /// </summary>
    public const string MappingProperty = "avrosharp.logicalType";

    /// <summary>
    /// The schema property that names a converter for the schema's values (<see cref="CodeGenOptions.Converters"/>),
    /// whatever their logical type.
    /// </summary>
    public const string ConverterProperty = "avrosharp.converter";

    /// <summary>
    /// The schema property with the C# type of a declared member that is narrower than its Avro type, such as
    /// <c>"short"</c> on an <c>int</c> (<see cref="CodeGenOptions.NarrowIntegers"/>).
    /// </summary>
    public const string TypeProperty = "avrosharp.type";

    /// <summary>Gets the mapping a schema sets with <see cref="MappingProperty"/>, or <see langword="null"/> when it sets none.</summary>
    /// <exception cref="AvroException">The property is not <c>"raw"</c> or <c>"native"</c>.</exception>
    public static LogicalTypeMapping? MappingOf(AvroSchema schema)
    {
        if (!schema.Properties.TryGetValue(MappingProperty, out var value))
        {
            return null;
        }

        var text = value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
        return string.Equals(text, "raw", StringComparison.Ordinal) ? LogicalTypeMapping.Raw
            : string.Equals(text, "native", StringComparison.Ordinal) ? LogicalTypeMapping.Native
            : string.Equals(text, "extended", StringComparison.Ordinal) ? LogicalTypeMapping.Extended
            : throw new AvroException($"\"{MappingProperty}\" must be \"raw\", \"native\" or \"extended\", not {value.GetRawText()}.");
    }

    /// <summary>Gets the mapping for <paramref name="schema"/>, or <see langword="null"/> when it keeps its underlying type.</summary>
    public static LogicalValue? For(AvroSchema schema, CodeGenOptions options)
    {
        // A fixed held as a byte[] in a C# type the user declared ([AvroFixed]) is read and written as one, like a
        // logical value, rather than through a generated wrapper type.
        if (schema is FixedSchema { LogicalType: null } bytesFixed && options.ByteArrayFixed?.Contains(bytesFixed.FullName, StringComparer.Ordinal) == true)
        {
            var size = bytesFixed.Size.ToString(CultureInfo.InvariantCulture);
            var field = CSharpNames.Literal(bytesFixed.FullName);
            return new("byte[]", e => $"global::AvroSharp.Serialization.Generated.AvroGeneratedCode.WriteFixedBytes(ref writer, {e}, {size}, {field});", $"global::AvroSharp.Serialization.Generated.AvroGeneratedCode.ReadFixedBytes(ref reader, {size})", IsValueType: false);
        }

        if (Converted(schema, options) is { } converted)
        {
            return converted;
        }

        return BuiltIn(schema, options);
    }

    /// <summary>
    /// Gets the name of a schema's logical type: one the runtime knows and found valid, or one of your own, which the
    /// schema keeps among its properties. <see langword="null"/> when it has none.
    /// </summary>
    public static string? LogicalTypeName(AvroSchema schema)
    {
        if (schema.LogicalType is { } logical)
        {
            return logical.Name;
        }

        return schema.Properties.TryGetValue("logicalType", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            && value.GetString() is { } name && !s_specified.Contains(name)
            ? name
            : null;
    }

    /// <summary>Gets whether a converter, of the schema's own or of its logical type, gives the schema's C# type.</summary>
    public static bool IsConverted(AvroSchema schema, CodeGenOptions options) => Converted(schema, options) is not null;

    // A value through a converter of its logical type (CodeGenOptions.LogicalTypeConverters), around the value the
    // generated code would otherwise read and write.
    private static LogicalValue? Converted(AvroSchema schema, CodeGenOptions options)
    {
        CodeGenConverter converter;
        string subject;
        if (NamedConverter(schema) is { } named)
        {
            converter = options.Converters?.FirstOrDefault(c => string.Equals(WithoutGlobal(c.Converter), named, StringComparison.Ordinal))
                ?? throw new InvalidOperationException(
                    $"A schema names the converter {named} with \"{ConverterProperty}\", which the options don't define: add it to CodeGenOptions.Converters (avrosharp gen --converter).");
            subject = $"The converter {named}";
        }
        else if (options.LogicalTypeConverters is { Count: > 0 } converters && LogicalTypeName(schema) is { } name
            && converters.TryGetValue(name, out var byName) && MappingOf(schema) != LogicalTypeMapping.Raw)
        {
            converter = byName;
            subject = $"The converter {converter.Converter} for the logical type '{name}'";
        }
        else
        {
            return null;
        }

        var raw = Underlying(schema) ?? throw new InvalidOperationException(
            $"{subject} is on {KindOf(schema)}, which a converter can't convert: converters are for primitive, bytes and fixed values.");
        var builtIn = BuiltIn(schema, options);
        LogicalValue inner;
        if (converter.AvroType is not { } avroType)
        {
            inner = builtIn ?? raw;
        }
        else if (builtIn is not null && string.Equals(QualifiedType(avroType), builtIn.Type, StringComparison.Ordinal))
        {
            inner = builtIn;
        }
        else if (string.Equals(QualifiedType(avroType), raw.Type, StringComparison.Ordinal))
        {
            inner = raw;
        }
        else
        {
            var expected = builtIn is null ? raw.Type : builtIn.Type + " or " + raw.Type;
            throw new InvalidOperationException(
                $"{subject} converts from {avroType}, but the generated code holds these values as {expected}.");
        }

        var arguments = $"<{QualifiedType(converter.Converter)}, {QualifiedType(converter.ValueType)}, {inner.Type}>";
        return new(
            QualifiedType(converter.ValueType),
            e => inner.Write($"{Support}.ToAvro{arguments}({e})"),
            $"{Support}.FromAvro{arguments}({inner.Read})",
            converter.ValueTypeIsStruct);
    }

    private static string KindOf(AvroSchema schema) => schema switch
    {
        RecordSchema => "a record",
        EnumSchema => "an enum",
        ArraySchema => "an array",
        MapSchema => "a map",
        UnionSchema => "a union",
        _ => "null",
    };

    // The converter a schema names with "avrosharp.converter", without global::, or null when it names none.
    private static string? NamedConverter(AvroSchema schema)
    {
        if (!schema.Properties.TryGetValue(ConverterProperty, out var value))
        {
            return null;
        }

        return value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString() is { Length: > 0 } name
            ? WithoutGlobal(name.Trim())
            : throw new AvroException($"\"{ConverterProperty}\" must be a converter's full C# name, not {value.GetRawText()}.");
    }

    private static string WithoutGlobal(string name) => name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name;

    /// <summary>A C# type as generated code writes it: a keyword or a <c>byte[]</c> as is, any other name after <c>global::</c>.</summary>
    internal static string QualifiedType(string type)
    {
        var name = type.Trim();
        var element = name.EndsWith("[]", StringComparison.Ordinal) ? name[..^2] : name;
        return name.StartsWith("global::", StringComparison.Ordinal) || s_keywordTypes.Contains(element) ? name : "global::" + name;
    }

    // The value as its underlying Avro type, which a converter may take instead of the built-in mapping.
    private static LogicalValue? Underlying(AvroSchema schema)
    {
        if (schema is FixedSchema fixedSchema)
        {
            var size = fixedSchema.Size.ToString(CultureInfo.InvariantCulture);
            var name = CSharpNames.Literal(fixedSchema.FullName);
            return new("byte[]", e => $"{Support}.WriteFixedBytes(ref writer, {e}, {size}, {name});", $"{Support}.ReadFixedBytes(ref reader, {size})", IsValueType: false);
        }

        return schema.Type switch
        {
            AvroSchemaType.Boolean => new("bool", e => $"writer.WriteBoolean({e});", "reader.ReadBoolean()"),
            AvroSchemaType.Int => new("int", e => $"writer.WriteInt({e});", "reader.ReadInt()"),
            AvroSchemaType.Long => new("long", e => $"writer.WriteLong({e});", "reader.ReadLong()"),
            AvroSchemaType.Float => new("float", e => $"writer.WriteFloat({e});", "reader.ReadFloat()"),
            AvroSchemaType.Double => new("double", e => $"writer.WriteDouble({e});", "reader.ReadDouble()"),
            AvroSchemaType.String => new("string", e => $"writer.WriteString({e});", "reader.ReadString()", IsValueType: false),
            AvroSchemaType.Bytes => new("byte[]", e => $"writer.WriteBytes({e});", "reader.ReadBytes()", IsValueType: false),
            _ => null,
        };
    }

    // A number held as a narrower C# integer: writing widens it implicitly, reading checks the range.
    private static LogicalValue? Narrow(AvroSchema schema)
    {
        var type = schema.Properties.TryGetValue(TypeProperty, out var value) ? value.GetString() : null;
        return type switch
        {
            "sbyte" => Narrowed("Int", "SByte"),
            "byte" => Narrowed("Int", "Byte"),
            "short" => Narrowed("Int", "Int16"),
            "ushort" => Narrowed("Int", "UInt16"),
            "uint" => Narrowed("Long", "UInt32"),
            _ => null,
        };

        LogicalValue Narrowed(string avro, string name) => new(type!, e => $"writer.Write{avro}({e});", $"{Support}.Read{name}(ref reader)");
    }

    // The mapping of a logical type the runtime knows, under the options, or null for its underlying type.
    private static LogicalValue? BuiltIn(AvroSchema schema, CodeGenOptions options)
    {
        if (schema.LogicalType is not { } logical)
        {
            return options.NarrowIntegers ? Narrow(schema) : null;
        }

        var own = MappingOf(schema);

        // Apache.Avro's specific reader calls Put with its own .NET types, so the compatibility mode always uses them,
        // and a schema can't keep its underlying type there.
        if (options.ApacheCompatible)
        {
            return own == LogicalTypeMapping.Raw
                ? throw new AvroException($"\"{MappingProperty}\": \"raw\" is not available with AvroSharpApacheCompatible: Apache.Avro's reader sets {logical.Name} fields to its own .NET type.")
                : Apache(schema, logical);
        }

        var mapping = own ?? options.LogicalTypes;
        if (mapping == LogicalTypeMapping.Raw)
        {
            return null;
        }

        if (mapping == LogicalTypeMapping.Extended && Extended(schema, logical) is { } extended)
        {
            return extended;
        }

        var dateOnly = options.TargetHasDateOnly;
        return logical.Kind switch
        {
            AvroLogicalTypeKind.Date => dateOnly
                // Day numbers count from 0001-01-01; 1970-01-01 is day 719,162. No DateTime or division either way.
                ? new("global::System.DateOnly", e => $"writer.WriteInt({e}.DayNumber - 719162);", $"global::System.DateOnly.FromDayNumber(global::AvroSharp.Serialization.Generated.AvroGeneratedCode.DayNumberFromDays(reader.ReadInt()))")
                : new("global::System.DateTime", e => $"writer.WriteInt({Values}.DaysFromDate({e}));", $"{Values}.DateFromDays(reader.ReadInt())"),
            AvroLogicalTypeKind.TimeMillis => Time(dateOnly, "Milliseconds", "Int"),
            AvroLogicalTypeKind.TimeMicros => Time(dateOnly, "Microseconds", "Long"),
            AvroLogicalTypeKind.TimestampMillis => Instant("global::System.DateTimeOffset", "Timestamp", "Milliseconds"),
            AvroLogicalTypeKind.TimestampMicros => Instant("global::System.DateTimeOffset", "Timestamp", "Microseconds"),
            AvroLogicalTypeKind.LocalTimestampMillis => Instant("global::System.DateTime", "LocalTimestamp", "Milliseconds"),
            AvroLogicalTypeKind.LocalTimestampMicros => Instant("global::System.DateTime", "LocalTimestamp", "Microseconds"),
            AvroLogicalTypeKind.Uuid => schema is FixedSchema
                ? new("global::System.Guid", e => $"{Values}.WriteUuidFixed(ref writer, {e});", $"{Values}.ReadUuidFixed(ref reader)")
                : new("global::System.Guid", e => $"{Values}.WriteUuidString(ref writer, {e});", $"{Values}.ReadUuidString(ref reader)"),
            AvroLogicalTypeKind.Decimal when logical is DecimalLogicalType { Precision: <= MaxDecimalPrecision } dec => Decimal(schema, dec),
            _ => null,
        };
    }

    // AvroSharp's types for what .NET's can't hold (LogicalTypeMapping.Extended, #166); null for the others, which map
    // as Native.
    private static LogicalValue? Extended(AvroSchema schema, AvroLogicalType logical)
    {
        const string Types = "global::AvroSharp.Serialization.";
        const string Nanos = Types + "AvroNanoTimestamp";
        return logical.Kind switch
        {
            AvroLogicalTypeKind.Decimal when logical is DecimalLogicalType { Precision: > MaxDecimalPrecision } dec => AvroDecimal(schema, dec),
            AvroLogicalTypeKind.BigDecimal =>
                new(Types + "AvroDecimal", e => $"{Values}.WriteBigDecimal(ref writer, {e});", $"{Values}.ReadBigDecimal(ref reader)"),
            AvroLogicalTypeKind.Duration =>
                new(Types + "AvroDuration", e => $"{Values}.WriteDuration(ref writer, {e});", $"{Values}.ReadDuration(ref reader)"),
            AvroLogicalTypeKind.TimestampNanos or AvroLogicalTypeKind.LocalTimestampNanos =>
                new(Nanos, e => $"writer.WriteLong({e}.NanosecondsSinceEpoch);", $"new {Nanos}(reader.ReadLong())"),
            _ => null,
        };
    }

    private static LogicalValue AvroDecimal(AvroSchema schema, DecimalLogicalType dec)
    {
        const string Type = "global::AvroSharp.Serialization.AvroDecimal";
        var scale = dec.Scale.ToString(CultureInfo.InvariantCulture);
        var precision = dec.Precision.ToString(CultureInfo.InvariantCulture);
        if (schema is FixedSchema fixedSchema)
        {
            var size = fixedSchema.Size.ToString(CultureInfo.InvariantCulture);
            return new(Type, e => $"{Values}.WriteAvroDecimalFixed(ref writer, {e}, {scale}, {precision}, {size});", $"{Values}.ReadAvroDecimalFixed(ref reader, {scale}, {size})");
        }

        return new(Type, e => $"{Values}.WriteAvroDecimalBytes(ref writer, {e}, {scale}, {precision});", $"{Values}.ReadAvroDecimalBytes(ref reader, {scale})");
    }

    /// <summary>
    /// Apache.Avro 1.12.2's mapping (its <c>LogicalType.GetCSharpType</c>): <c>DateTime</c> for dates and (UTC)
    /// timestamps, <c>TimeSpan</c> for times, <c>Guid</c> for string UUIDs, <c>AvroDecimal</c> for decimals of any
    /// precision. Apache has no conversion for nanosecond timestamps, and rejects <c>uuid</c> on <c>fixed</c>; those
    /// keep their underlying type.
    /// </summary>
    private static LogicalValue? Apache(AvroSchema schema, AvroLogicalType logical) => logical.Kind switch
    {
        AvroLogicalTypeKind.Date => new("global::System.DateTime", e => $"writer.WriteInt({Values}.DaysFromDate({e}));", $"{Values}.DateFromDays(reader.ReadInt())"),
        AvroLogicalTypeKind.TimeMillis => Time(timeOnly: false, "Milliseconds", "Int"),
        AvroLogicalTypeKind.TimeMicros => Time(timeOnly: false, "Microseconds", "Long"),
        AvroLogicalTypeKind.TimestampMillis => ApacheTimestamp("Milliseconds"),
        AvroLogicalTypeKind.TimestampMicros => ApacheTimestamp("Microseconds"),
        AvroLogicalTypeKind.LocalTimestampMillis => ApacheTimestamp("Milliseconds", local: true),
        AvroLogicalTypeKind.LocalTimestampMicros => ApacheTimestamp("Microseconds", local: true),
        AvroLogicalTypeKind.Uuid when schema is not FixedSchema =>
            new("global::System.Guid", e => $"{Values}.WriteUuidString(ref writer, {e});", $"{Values}.ReadUuidString(ref reader)"),
        // A decimal on fixed stays the fixed type: Apache's reader reuses the field's current value as a SpecificFixed
        // and then puts an AvroDecimal (Put accepts both). Apache's writer cannot write it at all: it converts the
        // AvroDecimal to a GenericFixed and then rejects that for not being a SpecificFixed (a known deviation).
        AvroLogicalTypeKind.Decimal when schema is not FixedSchema && logical is DecimalLogicalType dec => ApacheDecimal(schema, dec),
        _ => null,
    };

    /// <summary>
    /// Apache's timestamp conversions (measured on Apache.Avro 1.12.2): a DateTime is written with ToUniversalTime
    /// (Unspecified counts as local time) and read as UTC. A <c>local-timestamp</c> is handled the same way but read
    /// as local time (Kind Local), although the specification says it has no time zone.
    /// </summary>
    private static LogicalValue ApacheTimestamp(string unit, bool local = false) => new(
        "global::System.DateTime",
        e => $"writer.WriteLong({Values}.{unit}FromTimestamp(new global::System.DateTimeOffset({e}.ToUniversalTime())));",
        $"{Values}.TimestampFrom{unit}(reader.ReadLong()).UtcDateTime{(local ? ".ToLocalTime()" : string.Empty)}");

    private static LogicalValue ApacheDecimal(AvroSchema schema, DecimalLogicalType dec)
    {
        const string Decimals = "global::AvroSharp.Generated.ApacheDecimals";
        var scale = dec.Scale.ToString(CultureInfo.InvariantCulture);
        if (schema is FixedSchema fixedSchema)
        {
            var size = fixedSchema.Size.ToString(CultureInfo.InvariantCulture);
            return new("global::Avro.AvroDecimal", e => $"{Decimals}.WriteFixed(ref writer, {e}, {scale}, {size});", $"{Decimals}.ReadFixed(ref reader, {scale}, {size})");
        }

        return new("global::Avro.AvroDecimal", e => $"{Decimals}.WriteBytes(ref writer, {e}, {scale});", $"{Decimals}.ReadBytes(ref reader, {scale})");
    }

    private static LogicalValue Time(bool timeOnly, string unit, string wire) => timeOnly
        ? new("global::System.TimeOnly", e => $"writer.Write{wire}({Values}.{unit}FromTime({e}.ToTimeSpan()));", $"global::System.TimeOnly.FromTimeSpan({Values}.TimeFrom{unit}(reader.Read{wire}()))")
        : new("global::System.TimeSpan", e => $"writer.Write{wire}({Values}.{unit}FromTime({e}));", $"{Values}.TimeFrom{unit}(reader.Read{wire}())");

    private static LogicalValue Instant(string type, string kind, string unit) =>
        new(type, e => $"writer.WriteLong({Values}.{unit}From{kind}({e}));", $"{Values}.{kind}From{unit}(reader.ReadLong())");

    private static LogicalValue Decimal(AvroSchema schema, DecimalLogicalType dec)
    {
        var scale = dec.Scale.ToString(CultureInfo.InvariantCulture);
        var precision = dec.Precision.ToString(CultureInfo.InvariantCulture);
        if (schema is FixedSchema fixedSchema)
        {
            var size = fixedSchema.Size.ToString(CultureInfo.InvariantCulture);
            return new("decimal", e => $"{Values}.WriteDecimalFixed(ref writer, {e}, {scale}, {precision}, {size});", $"{Values}.ReadDecimalFixed(ref reader, {scale}, {size})");
        }

        return new("decimal", e => $"{Values}.WriteDecimalBytes(ref writer, {e}, {scale}, {precision});", $"{Values}.ReadDecimalBytes(ref reader, {scale})");
    }
}
