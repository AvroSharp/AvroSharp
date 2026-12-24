using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AvroSharp.Idl;

/// <summary>
/// Reads the tokens of an IDL file into an <see cref="IdlDocument"/>, by the grammar of Java's Idl.g4. Doc comments,
/// namespaces and the warnings for out-of-place doc comments follow Java's IdlReader.
/// </summary>
internal sealed class IdlParser
{
    private static readonly HashSet<string> s_invalidTypeNames = new(System.StringComparer.Ordinal)
    {
        "boolean", "int", "long", "float", "double", "bytes", "string", "null", "date", "time_ms", "timestamp_ms",
        "localtimestamp_ms", "uuid",
    };

    private readonly List<IdlToken> _tokens;
    private readonly string _source;
    private readonly IdlDocument _document = new();
    private readonly Stack<string?> _namespaces = new();
    private int _position;
    private int _docProcessed = -1;

    private IdlParser(List<IdlToken> tokens, string source)
    {
        _tokens = tokens;
        _source = source;
    }

    public static IdlDocument Parse(string text, string source)
    {
        var parser = new IdlParser(IdlLexer.Tokenize(text, source), source);
        parser.ParseFile();
        return parser._document;
    }

    private string? CurrentNamespace => _namespaces.Count == 0 ? null : _namespaces.Peek();

    private void ParseFile()
    {
        var start = _position;
        var first = Peek();
        var properties = Properties();
        if (Peek().Is("protocol"))
        {
            ParseProtocol(first, properties);
        }
        else
        {
            _position = start;
            ParseSchemaFile();
        }

        if (Peek().Kind != IdlTokenKind.End)
        {
            throw Unexpected(Peek());
        }
    }

    private void ParseProtocol(IdlToken start, List<IdlProperty> properties)
    {
        Next();
        var identifier = Identifier();
        var props = IdlProperties.Split(properties, allowNamespace: true, allowAliases: false, allowOrder: false);
        var @namespace = Namespace(identifier, props.Namespace);
        var name = TypeName(identifier);
        _namespaces.Push(@namespace);
        var doc = Doc(start);
        _document.Protocol = new IdlProtocolSyntax(name, @namespace, doc, props.Rest, Position(start));
        Expect("{");
        while (!Peek().Is("}"))
        {
            ParseItem(inProtocol: true);
        }

        Next();
        _namespaces.Pop();
    }

    private void ParseSchemaFile()
    {
        if (Peek().Is("namespace"))
        {
            Next();
            var identifier = Identifier();
            _namespaces.Push(ValidNamespace(identifier.Value, identifier));
            Expect(";");
        }

        if (Peek().Is("schema"))
        {
            Next();
            _document.MainSchema = FullType();
            Expect(";");
        }

        while (Peek().Kind != IdlTokenKind.End)
        {
            ParseItem(inProtocol: false);
        }
    }

    private void ParseItem(bool inProtocol)
    {
        var start = Peek();
        if (start.Is("import"))
        {
            _document.Items.Add(Import());
            return;
        }

        var properties = Properties();
        var keyword = Peek();
        if (IsNamedDeclaration())
        {
            _document.Items.Add(NamedDeclaration(start, keyword, properties));
        }
        else if (inProtocol)
        {
            _document.Items.Add(Message(start, properties));
        }
        else
        {
            throw Unexpected(keyword);
        }
    }

    private bool IsNamedDeclaration()
    {
        var keyword = Peek();
        var name = Peek(1);
        if (name.Kind != IdlTokenKind.Word)
        {
            return false;
        }

        var after = Peek(2);
        return keyword.Is("record") || keyword.Is("error") || keyword.Is("enum")
            ? after.Is("{")
            : keyword.Is("fixed") && after.Is("(") && Peek(3).Kind == IdlTokenKind.Integer && Peek(4).Is(")");
    }

    private IdlImportSyntax Import()
    {
        Next();
        var kindToken = Next();
        IdlImportKind kind;
        if (kindToken.Is("idl"))
        {
            kind = IdlImportKind.Idl;
        }
        else if (kindToken.Is("protocol"))
        {
            kind = IdlImportKind.Protocol;
        }
        else if (kindToken.Is("schema"))
        {
            kind = IdlImportKind.Schema;
        }
        else
        {
            throw Unexpected(kindToken);
        }

        var location = Next();
        if (location.Kind != IdlTokenKind.String)
        {
            throw Unexpected(location);
        }

        Expect(";");
        return new IdlImportSyntax(kind, location.Value, Position(location)) { WarningIndex = _document.Warnings.Count };
    }

    private IdlNamedSyntax NamedDeclaration(IdlToken start, IdlToken keyword, List<IdlProperty> properties)
    {
        Next();
        var identifier = Identifier();
        var props = IdlProperties.Split(properties, allowNamespace: true, allowAliases: true, allowOrder: false);
        var @namespace = Namespace(identifier, props.Namespace ?? CurrentNamespace);
        var kind = keyword.Text switch
        {
            "record" => IdlNamedKind.Record,
            "error" => IdlNamedKind.Error,
            "enum" => IdlNamedKind.Enum,
            _ => IdlNamedKind.Fixed,
        };

        var declaration = new IdlNamedSyntax(kind, TypeName(identifier), @namespace, Position(identifier))
        {
            Aliases = props.Aliases,
            Properties = props.Rest,
        };

        switch (kind)
        {
            case IdlNamedKind.Fixed:
                declaration.Doc = Doc(start);
                Expect("(");
                declaration.Size = (int)IntegerValue(Next(), int.MaxValue);
                Expect(")");
                Expect(";");
                break;
            case IdlNamedKind.Enum:
                EnumBody(declaration);
                declaration.Doc = Doc(start);
                break;
            default:
                declaration.Doc = Doc(start);
                _namespaces.Push(@namespace);
                RecordBody(declaration);
                _namespaces.Pop();
                break;
        }

        return declaration;
    }

    private void EnumBody(IdlNamedSyntax declaration)
    {
        Expect("{");
        while (!Peek().Is("}"))
        {
            // Doc comments and properties on symbols are read and ignored, as in Java.
            _ = Properties();
            var symbol = Identifier();
            declaration.Symbols.Add(ValidName(symbol, "enum symbol"));
            if (!Peek().Is(","))
            {
                break;
            }

            Next();
        }

        Expect("}");
        if (Peek().Is("="))
        {
            Next();
            declaration.DefaultSymbol = Identifier().Value;
            Expect(";");
        }
    }

    private void RecordBody(IdlNamedSyntax declaration)
    {
        Expect("{");
        while (!Peek().Is("}"))
        {
            var start = Peek();
            var defaultDoc = Doc(start);
            var type = FullType();
            declaration.Fields.Add(Variable(type, defaultDoc));
            while (Peek().Is(","))
            {
                Next();
                declaration.Fields.Add(Variable(type, defaultDoc));
            }

            Expect(";");
        }

        Next();
    }

    private IdlFieldSyntax Variable(IdlTypeSyntax type, string? defaultDoc)
    {
        var start = Peek();
        var doc = Doc(start) ?? defaultDoc;
        var props = IdlProperties.Split(Properties(), allowNamespace: false, allowAliases: true, allowOrder: true);
        var name = Identifier();
        var field = new IdlFieldSyntax(ValidName(name, "field name"), type, Position(name))
        {
            Doc = doc,
            Order = props.Order,
            Aliases = props.Aliases,
            Properties = props.Rest,
        };

        if (Peek().Is("="))
        {
            Next();
            field.Default = JsonValue();
            field.HasDefault = true;
        }

        return field;
    }

    private IdlMessageSyntax Message(IdlToken start, List<IdlProperty> properties)
    {
        var doc = Doc(start);
        var resultStart = Peek();
        IdlTypeSyntax? response = null;
        if (resultStart.Is("void"))
        {
            Next();
        }
        else
        {
            response = PlainType();
        }

        var name = Identifier();
        var message = new IdlMessageSyntax(ValidName(name, "message name"), response, Position(name))
        {
            Doc = doc,
            Properties = IdlProperties.Split(properties, allowNamespace: false, allowAliases: false, allowOrder: false).Rest,
        };

        Expect("(");
        while (!Peek().Is(")"))
        {
            var parameterStart = Peek();
            var defaultDoc = Doc(parameterStart);
            message.Request.Add(Variable(FullType(), defaultDoc));
            if (!Peek().Is(","))
            {
                break;
            }

            Next();
        }

        Expect(")");
        MessageTail(message, resultStart);
        return message;
    }

    private void MessageTail(IdlMessageSyntax message, IdlToken resultStart)
    {
        if (Peek().Is("oneway"))
        {
            Next();
            if (message.Response is not null)
            {
                throw IdlErrors.At($"One-way message'{message.Name}' must return void", Position(resultStart));
            }

            message.OneWay = true;
        }
        else if (Peek().Is("throws"))
        {
            Next();
            do
            {
                var error = Identifier();
                message.Errors.Add(new IdlReference(error.Value, CurrentNamespace, Position(error)));
            }
            while (TryNext(","));
        }

        Expect(";");
    }

    private IdlTypeSyntax FullType()
    {
        var start = Peek();
        var properties = Properties();
        var type = PlainType();
        if (properties.Count > 0)
        {
            if (type.Kind == IdlTypeKind.Reference)
            {
                throw IdlErrors.At("Type references may not be annotated", Position(start));
            }

            type.Properties = properties;
        }

        return type;
    }

    private IdlTypeSyntax PlainType()
    {
        var token = Peek();
        if ((token.Is("array") || token.Is("map")) && Peek(1).Is("<"))
        {
            Next();
            Next();
            var collection = new IdlTypeSyntax(token.Is("array") ? IdlTypeKind.Array : IdlTypeKind.Map, Position(token));
            collection.Children.Add(FullType());
            Expect(">");
            return collection;
        }

        if (token.Is("union") && Peek(1).Is("{"))
        {
            Next();
            Next();
            var union = new IdlTypeSyntax(IdlTypeKind.Union, Position(token));
            do
            {
                union.Children.Add(FullType());
            }
            while (TryNext(","));

            Expect("}");
            return union;
        }

        var type = PrimitiveType() ?? ReferenceType();
        type.Optional = TryNext("?");
        return type;
    }

    private IdlTypeSyntax ReferenceType()
    {
        var name = Identifier();
        return new IdlTypeSyntax(IdlTypeKind.Reference, Position(name))
        {
            Reference = new IdlReference(name.Value, CurrentNamespace, Position(name)),
        };
    }

    private IdlTypeSyntax? PrimitiveType()
    {
        var token = Peek();
        if (token.Kind != IdlTokenKind.Word || token.Text.Contains('`', System.StringComparison.Ordinal))
        {
            return null;
        }

        (string Type, string? Logical)? primitive = token.Text switch
        {
            "boolean" or "int" or "long" or "float" or "double" or "bytes" or "string" or "null" => (token.Text, null),
            "date" => ("int", "date"),
            "time_ms" => ("int", "time-millis"),
            "timestamp_ms" => ("long", "timestamp-millis"),
            "local_timestamp_ms" => ("long", "local-timestamp-millis"),
            "uuid" => ("string", "uuid"),
            "decimal" when Peek(1).Is("(") => ("bytes", "decimal"),
            _ => null,
        };

        if (primitive is not { } p)
        {
            return null;
        }

        Next();
        var type = new IdlTypeSyntax(IdlTypeKind.Primitive, Position(token)) { Primitive = p.Type };
        if (p.Logical is { } logical)
        {
            type.Implied.Add(new("logicalType", (JsonNode)logical));
        }

        if (string.Equals(p.Logical, "decimal", System.StringComparison.Ordinal))
        {
            Expect("(");
            type.Implied.Add(new("precision", (JsonNode)IntegerValue(Next(), int.MaxValue)));
            type.Implied.Add(new("scale", (JsonNode)(TryNext(",") ? IntegerValue(Next(), int.MaxValue) : 0)));
            Expect(")");
        }

        return type;
    }

    private string? Doc(IdlToken start) => IdlDocCommentScanner.Read(_tokens, start, ref _docProcessed, _document.Warnings);

    private List<IdlProperty> Properties()
    {
        var properties = new List<IdlProperty>();
        while (Peek().Is("@"))
        {
            Next();
            var name = Identifier();
            Expect("(");
            var valueToken = Peek();
            var value = JsonValue();
            Expect(")");
            properties.Add(new IdlProperty(name.Value, value, Position(valueToken)));
        }

        return properties;
    }

    private string? Namespace(IdlToken identifier, string? @namespace)
    {
        var text = identifier.Value;
        var dot = text.AsSpan().LastIndexOf('.');
        return ValidNamespace(dot < 0 ? @namespace : text.Substring(0, dot), identifier);
    }

    private string? ValidNamespace(string? @namespace, IdlToken at)
    {
        if (string.IsNullOrEmpty(@namespace))
        {
            return null;
        }

        foreach (var segment in @namespace!.Split('.'))
        {
            if (!IdlNames.IsValid(segment))
            {
                throw IdlErrors.At($"Illegal name: {segment}", Position(at));
            }
        }

        return @namespace;
    }

    private string TypeName(IdlToken identifier)
    {
        var text = identifier.Value;
        var name = text.Substring(text.AsSpan().LastIndexOf('.') + 1);
        if (!IdlNames.IsValid(name) || s_invalidTypeNames.Contains(name))
        {
            throw IdlErrors.At($"Illegal name: {name}", Position(identifier));
        }

        return name;
    }

    private string ValidName(IdlToken identifier, string what) =>
        IdlNames.IsValid(identifier.Value)
            ? identifier.Value
            : throw IdlErrors.At($"Illegal {what}: {identifier.Value}", Position(identifier));

    private long IntegerValue(IdlToken token, long max)
    {
        if (token.Kind != IdlTokenKind.Integer || IdlNumbers.ParseInteger(token.Text) is not { } value || value < 0 || value > max)
        {
            throw IdlErrors.At($"Expected a non-negative integer but found '{token.Text}'", Position(token));
        }

        return value;
    }

    private IdlToken Identifier()
    {
        var token = Next();
        return token.Kind == IdlTokenKind.Word ? token : throw Unexpected(token);
    }

    private IdlToken Peek(int ahead = 0)
    {
        var index = _position;
        for (var seen = 0; ; index++)
        {
            var token = _tokens[index];
            if (token.Kind == IdlTokenKind.DocComment)
            {
                continue;
            }

            if (seen == ahead || token.Kind == IdlTokenKind.End)
            {
                return token;
            }

            seen++;
        }
    }

    private IdlToken Next()
    {
        var token = Peek();
        _position = token.Index + (token.Kind == IdlTokenKind.End ? 0 : 1);
        return token;
    }

    private bool TryNext(string symbol)
    {
        if (!Peek().Is(symbol))
        {
            return false;
        }

        Next();
        return true;
    }

    private void Expect(string symbol)
    {
        var token = Next();
        if (!token.Is(symbol))
        {
            throw IdlErrors.At($"Expected '{symbol}' but found {Describe(token)}", Position(token));
        }
    }

    private AvroSchemaException Unexpected(IdlToken token) => IdlErrors.At($"Unexpected {Describe(token)}", Position(token));

    private static string Describe(IdlToken token) => token.Kind == IdlTokenKind.End ? "the end of the file" : $"'{token.Text}'";

    private IdlPosition Position(IdlToken token) => IdlPosition.Of(token, _source);

    private JsonNode? JsonValue()
    {
        var token = Next();
        switch (token.Kind)
        {
            case IdlTokenKind.String:
                return token.Value;
            case IdlTokenKind.Integer:
                return IdlNumbers.ParseInteger(token.Text) is { } integer
                    ? integer
                    : throw IdlErrors.At($"Invalid integer '{token.Text}'", Position(token));
            case IdlTokenKind.Float:
                try
                {
                    return IdlNumbers.ParseFloat(token.Text, out var number) is { } text
                        ? (JsonNode)text
                        : IdlNumbers.ToJson(number);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
                {
                    throw IdlErrors.At($"Invalid number '{token.Text}'", Position(token), ex);
                }
        }

        if (token.Is("true") || token.Is("false"))
        {
            return token.Is("true");
        }

        if (token.Is("null"))
        {
            return null;
        }

        if (token.Is("{"))
        {
            return JsonObject();
        }

        return token.Is("[") ? JsonArray() : throw Unexpected(token);
    }

    private JsonObject JsonObject()
    {
        var result = new JsonObject();
        if (TryNext("}"))
        {
            return result;
        }

        do
        {
            var name = Next();
            if (name.Kind != IdlTokenKind.String)
            {
                throw Unexpected(name);
            }

            Expect(":");
            result[name.Value] = JsonValue();
        }
        while (TryNext(","));

        Expect("}");
        return result;
    }

    private JsonArray JsonArray()
    {
        var result = new JsonArray();
        if (TryNext("]"))
        {
            return result;
        }

        do
        {
            result.Add(JsonValue());
        }
        while (TryNext(","));

        Expect("]");
        return result;
    }
}

/// <summary>Names as Java's IdlReader checks them: a letter or underscore, then letters, digits and underscores, in any script.</summary>
internal static class IdlNames
{
    public static bool IsValid(string name)
    {
        if (name.Length == 0 || !(name[0] == '_' || char.IsLetter(name, 0)))
        {
            return false;
        }

        for (var i = char.IsSurrogatePair(name, 0) ? 2 : 1; i < name.Length; i += char.IsSurrogatePair(name, i) ? 2 : 1)
        {
            if (name[i] != '_' && !char.IsLetterOrDigit(name, i))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Number literals as Java reads them: Long.decode and Double.parseDouble.</summary>
internal static class IdlNumbers
{
    public static long? ParseInteger(string text)
    {
        var negative = text[0] == '-';
        var start = negative ? 1 : 0;
        var end = text.Length;
        if (text[end - 1] is 'l' or 'L')
        {
            end--;
        }

        var isHex = end - start > 2 && text[start] == '0' && text[start + 1] is 'x' or 'X';
        var parsed = isHex
            ? TryParseDigits(text, start + 2, end, 16, out var magnitude)
            : TryParseDigits(text, start, end, end - start > 1 && text[start] == '0' ? 8 : 10, out magnitude);

        if (!parsed || magnitude > (negative ? 9223372036854775808UL : long.MaxValue))
        {
            return null;
        }

        return unchecked(negative ? (long)(0UL - magnitude) : (long)magnitude);
    }

    /// <summary>Reads the digits of <paramref name="text"/> from <paramref name="start"/> to <paramref name="end"/> in base 8, 10 or 16.</summary>
    public static bool TryParseDigits(string text, int start, int end, int radix, out ulong value)
    {
        value = 0;
        if (start >= end)
        {
            return false;
        }

        for (var i = start; i < end; i++)
        {
            var c = text[i];
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => radix,
            };

            if (digit >= radix || value > (ulong.MaxValue - (ulong)digit) / (ulong)radix)
            {
                return false;
            }

            value = (value * (ulong)radix) + (ulong)digit;
        }

        return true;
    }

    /// <summary>Reads a floating point literal. A NaN or an infinity is returned as the string Java writes for it.</summary>
    public static string? ParseFloat(string text, out double value)
    {
        var body = text.TrimStart('+', '-');
        var negative = text[0] == '-';
        if (body is "NaN")
        {
            value = double.NaN;
            return "NaN";
        }

        if (body is "Infinity")
        {
            value = negative ? double.NegativeInfinity : double.PositiveInfinity;
            return negative ? "-Infinity" : "Infinity";
        }

        if (body.Length > 1 && body[body.Length - 1] is 'f' or 'F' or 'd' or 'D' && !body.StartsWith("0x", System.StringComparison.OrdinalIgnoreCase))
        {
            body = body.Substring(0, body.Length - 1);
        }

        value = body.StartsWith("0x", System.StringComparison.OrdinalIgnoreCase)
            ? ParseHexFloat(body.Substring(2))
            : double.Parse(body, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (negative)
        {
            value = -value;
        }

        return double.IsInfinity(value) ? (value > 0 ? "Infinity" : "-Infinity") : null;
    }

    // System.Text.Json writes -0.0 as -0, which JSON readers take for the integer 0.
    public static JsonNode ToJson(double value) =>
        value == 0 && System.BitConverter.DoubleToInt64Bits(value) != 0 ? JsonNode.Parse("-0.0")! : (JsonNode)value;

    // 0x1.8p3: hexadecimal digits with an optional point, then a binary exponent.
    private static double ParseHexFloat(string text)
    {
        if (text.Length > 0 && text[text.Length - 1] is 'f' or 'F' or 'd' or 'D')
        {
            text = text.Substring(0, text.Length - 1);
        }

        var p = text.IndexOfAny(['p', 'P']);
        var mantissa = text.Substring(0, p);
        var exponentStart = text[p + 1] is '+' or '-' ? p + 2 : p + 1;
        _ = TryParseDigits(text, exponentStart, text.Length, 10, out var magnitude);
        var exponent = text[p + 1] == '-' ? -(double)magnitude : magnitude;
        double value = 0;
        foreach (var c in mantissa)
        {
            if (c == '.')
            {
                continue;
            }

            _ = TryParseDigits(c.ToString(), 0, 1, 16, out var digit);
            value = (value * 16) + digit;
        }

        var point = mantissa.AsSpan().IndexOf('.');
        var fraction = point < 0 ? 0 : mantissa.Length - point - 1;
        return value * System.Math.Pow(2, exponent - (4.0 * fraction));
    }
}
