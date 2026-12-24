using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AvroSharp.Generic;
using AvroSharp.Schemas;
using AvroSharp.Serialization;

namespace AvroSharp.Tool;

/// <summary>
/// A <c>--filter</c>: comparisons of fields with literals (<c>age >= 18 and customer.name != null</c>), joined with
/// <c>and</c>, <c>or</c>, <c>not</c> and parentheses. It is a language of its own, not code: nothing in it runs. It
/// is parsed first, for the fields it needs, and then bound to the schema, where a misspelt field or a literal of
/// another type is an error before any value is read.
/// </summary>
internal sealed class ValueFilter
{
    private static readonly string[] s_operators = ["==", "!=", "<=", ">=", "<", ">", "contains", "startswith"];

    private readonly string _text;
    private readonly List<Token> _tokens = [];
    private readonly Func<AvroSchema, Func<AvroValue, bool>> _bind;
    private readonly List<string> _paths = [];
    private int _position;
    private int _depth;

    public ValueFilter(string text)
    {
        _text = text;
        Tokenize();
        _bind = Or();
        if (Peek().Kind != TokenKind.End)
        {
            throw Error(Peek(), "expected 'and', 'or' or the end");
        }
    }

    private enum TokenKind
    {
        End,
        Name,
        QuotedName,
        String,
        Number,
        Symbol,
    }

    /// <summary>Gets the paths of the fields the filter compares.</summary>
    public IReadOnlyList<string> Paths => _paths;

    /// <summary>The test for values of a schema.</summary>
    public Func<AvroValue, bool> Bind(AvroSchema schema) => _bind(schema);

    private Func<AvroSchema, Func<AvroValue, bool>> Or()
    {
        var left = And();
        while (TryWord("or"))
        {
            var (a, b) = (left, And());
            left = schema =>
            {
                var (x, y) = (a(schema), b(schema));
                return value => x(value) || y(value);
            };
        }

        return left;
    }

    private Func<AvroSchema, Func<AvroValue, bool>> And()
    {
        var left = Not();
        while (TryWord("and"))
        {
            var (a, b) = (left, Not());
            left = schema =>
            {
                var (x, y) = (a(schema), b(schema));
                return value => x(value) && y(value);
            };
        }

        return left;
    }

    private Func<AvroSchema, Func<AvroValue, bool>> Not()
    {
        if (++_depth > 100)
        {
            throw Error(Peek(), "nested too deep");
        }

        Func<AvroSchema, Func<AvroValue, bool>> result;
        if (TryWord("not"))
        {
            var inner = Not();
            result = schema =>
            {
                var test = inner(schema);
                return value => !test(value);
            };
        }
        else if (TrySymbol("("))
        {
            result = Or();
            if (!TrySymbol(")"))
            {
                throw Error(Peek(), "expected ')'");
            }
        }
        else
        {
            result = Comparison();
        }

        _depth--;
        return result;
    }

    private Func<AvroSchema, Func<AvroValue, bool>> Comparison()
    {
        var token = Next();
        if (token.Kind is not (TokenKind.Name or TokenKind.QuotedName))
        {
            throw Error(token, "expected a field");
        }

        var path = token.Text;
        _paths.Add(path);
        var next = Peek();
        if (next.Kind is not (TokenKind.Name or TokenKind.Symbol) || !s_operators.Contains(next.Text, StringComparer.Ordinal))
        {
            // A boolean field alone.
            return next.Kind == TokenKind.End || next.Text is "and" or "or" or ")"
                ? schema => FilterComparison.Create(new FieldPath(schema, path), "==", FilterLiteral.True)
                : throw Error(next, "expected ==, !=, <, <=, >, >=, contains or startswith");
        }

        _position++;
        var literal = Next();
        var value = literal.Kind switch
        {
            TokenKind.String => new FilterLiteral(literal.Text, null, null, literal.Text),
            TokenKind.Number when decimal.TryParse(literal.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => new FilterLiteral(null, number, null, literal.Text),
            TokenKind.Name when literal.Text is "true" or "false" => new FilterLiteral(null, null, literal.Text is "true", literal.Text),
            TokenKind.Name when literal.Text is "null" => FilterLiteral.Null,
            _ => throw Error(literal, "expected a number, a 'string', true, false or null"),
        };
        return schema => FilterComparison.Create(new FieldPath(schema, path), next.Text, value);
    }

    private Token Peek() => _tokens[_position];

    private Token Next() => _tokens[_position].Kind == TokenKind.End ? _tokens[_position] : _tokens[_position++];

    private bool TryWord(string word) => Try(TokenKind.Name, word);

    private bool TrySymbol(string symbol) => Try(TokenKind.Symbol, symbol);

    private bool Try(TokenKind kind, string text)
    {
        if (Peek().Kind != kind || !string.Equals(Peek().Text, text, StringComparison.Ordinal))
        {
            return false;
        }

        _position++;
        return true;
    }

    private AvroException Error(Token token, string message) =>
        new($"--filter: {message}, at {(token.Kind == TokenKind.End ? "the end" : $"'{_text[token.Start..]}'")}.");

    private void Tokenize()
    {
        var i = 0;
        while (true)
        {
            while (i < _text.Length && char.IsWhiteSpace(_text[i]))
            {
                i++;
            }

            if (i == _text.Length)
            {
                _tokens.Add(new Token(TokenKind.End, string.Empty, i));
                return;
            }

            _tokens.Add(NextToken(ref i));
        }
    }

    private Token NextToken(ref int i)
    {
        var start = i;
        var c = _text[i];
        if (c is '\'' or '"' or '`')
        {
            return Quoted(c, ref i);
        }

        if (char.IsAsciiDigit(c) || (c is '-' or '+' or '.' && i + 1 < _text.Length && (char.IsAsciiDigit(_text[i + 1]) || _text[i + 1] == '.')))
        {
            i++;
            while (i < _text.Length && (char.IsAsciiLetterOrDigit(_text[i]) || _text[i] == '.' || (_text[i] is '-' or '+' && _text[i - 1] is 'e' or 'E')))
            {
                i++;
            }

            return new Token(TokenKind.Number, _text[start..i], start);
        }

        if (char.IsLetter(c) || c == '_')
        {
            while (i < _text.Length && (char.IsLetterOrDigit(_text[i]) || _text[i] is '_' or '.'))
            {
                i++;
            }

            return new Token(TokenKind.Name, _text[start..i], start);
        }

        var symbol = Array.Find(["==", "!=", "<=", ">=", "<", ">", "(", ")"], s => string.CompareOrdinal(_text, start, s, 0, s.Length) == 0)
            ?? throw Error(new Token(TokenKind.Symbol, string.Empty, start), c == '=' ? "equality is ==" : "unexpected character");
        i += symbol.Length;
        return new Token(TokenKind.Symbol, symbol, start);
    }

    // A quote inside a string is doubled, as in SQL and CSV, so that a backslash is only a backslash.
    private Token Quoted(char quote, ref int i)
    {
        var start = i++;
        var text = new StringBuilder();
        while (i < _text.Length)
        {
            if (_text[i] == quote)
            {
                i++;
                if (i == _text.Length || _text[i] != quote)
                {
                    return new Token(quote == '`' ? TokenKind.QuotedName : TokenKind.String, text.ToString(), start);
                }
            }

            text.Append(_text[i++]);
        }

        throw Error(new Token(TokenKind.String, string.Empty, start), $"no closing {quote}");
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Start);
}

/// <summary>A literal of a filter: a string, a number, a boolean or, with none of them, null.</summary>
internal sealed record FilterLiteral(string? String, decimal? Number, bool? Boolean, string Text)
{
    public static FilterLiteral Null { get; } = new(null, null, null, "null");

    public static FilterLiteral True { get; } = new(null, null, true, "true");
}

/// <summary>One comparison of a filter, for the schema of its field. A null field is only equal to null, and compares as false otherwise.</summary>
internal static class FilterComparison
{
    public static Func<AvroValue, bool> Create(FieldPath field, string op, FilterLiteral literal)
    {
        var isNegated = op is "!=";
        if (ReferenceEquals(literal, FilterLiteral.Null))
        {
            return op is "==" or "!="
                ? value => field.Get(value).IsNull != isNegated
                : throw new AvroException($"--filter: null can be compared with == and != only, not with {op}.");
        }

        var test = CreateTest(field, op, literal);
        return value =>
        {
            var actual = field.Get(value);
            return actual.IsNull ? isNegated : test(actual);
        };
    }

    private static Func<AvroValue, bool> CreateTest(FieldPath field, string op, FilterLiteral literal)
    {
        var schema = field.Schema;
        if (literal.Number is { } number && NumberTest(schema, op, number) is { } numberTest)
        {
            return numberTest;
        }

        if (literal.String is { } text && StringTest(field, op, text) is { } stringTest)
        {
            return stringTest;
        }

        if (literal.Boolean is { } boolean && schema.Type == AvroSchemaType.Boolean)
        {
            return op switch
            {
                "==" => value => value.AsBoolean() == boolean,
                "!=" => value => value.AsBoolean() != boolean,
                _ => throw new AvroException($"--filter: '{field.Path}' is a boolean, which can be compared with == and != only, not with {op}."),
            };
        }

        throw new AvroException($"--filter: '{field.Path}' is {Describe(schema)}, which can't be compared with {literal.Text}.");
    }

    private static Func<AvroValue, bool>? NumberTest(AvroSchema schema, string op, decimal number)
    {
        if (op is "contains" or "startswith")
        {
            return null;
        }

        if (LogicalText.IsDecimal(schema))
        {
            AvroDecimal expected = number;
            return value => Holds(op, LogicalText.ToDecimal(schema, value).CompareTo(expected));
        }

        switch (schema.Type)
        {
            case AvroSchemaType.Int:
                return value => Holds(op, ((decimal)value.AsInt32()).CompareTo(number));
            case AvroSchemaType.Long:
                return value => Holds(op, ((decimal)value.AsInt64()).CompareTo(number));
            case AvroSchemaType.Float:
                // As a float, so that 0.1 equals the float 0.1.
                var single = (float)number;
                return value => HoldsFloat(op, value.AsSingle(), single);
            case AvroSchemaType.Double:
                var expectedDouble = (double)number;
                return value => HoldsFloat(op, value.AsDouble(), expectedDouble);
            default:
                return null;
        }
    }

    private static Func<AvroValue, bool>? StringTest(FieldPath field, string op, string text)
    {
        var schema = field.Schema;
        if (LogicalText.IsTemporal(schema) && op is not ("contains" or "startswith"))
        {
            if (!LogicalText.TryParseTemporal(schema, text, out var expected))
            {
                throw new AvroException($"--filter: '{text}' is not a value of '{field.Path}', which is {Describe(schema)}.");
            }

            return schema.Type == AvroSchemaType.Int
                ? value => Holds(op, ((long)value.AsInt32()).CompareTo(expected))
                : value => Holds(op, value.AsInt64().CompareTo(expected));
        }

        switch (schema)
        {
            case { Type: AvroSchemaType.String }:
                return op switch
                {
                    "contains" => value => value.AsString().Contains(text, StringComparison.Ordinal),
                    "startswith" => value => value.AsString().StartsWith(text, StringComparison.Ordinal),
                    _ => value => Holds(op, string.CompareOrdinal(value.AsString(), text)),
                };
            case EnumSchema type when op is "==" or "!=":
                return type.Symbols.Contains(text, StringComparer.Ordinal)
                    ? value => string.Equals(value.AsEnumSymbol(), text, StringComparison.Ordinal) == (op is "==")
                    : throw new AvroException($"--filter: '{text}' is not a symbol of '{field.Path}', whose symbols are {string.Join(", ", type.Symbols)}.");
            default:
                return null;
        }
    }

    private static bool Holds(string op, int comparison) => op switch
    {
        "==" => comparison == 0,
        "!=" => comparison != 0,
        "<" => comparison < 0,
        "<=" => comparison <= 0,
        ">" => comparison > 0,
        _ => comparison >= 0,
    };

    // NaN is not equal to, less than or greater than any number.
    private static bool HoldsFloat(string op, double value, double expected) =>
        double.IsNaN(value) ? op is "!=" : Holds(op, value == expected ? 0 : value.CompareTo(expected));

    private static string Describe(AvroSchema schema) => schema switch
    {
        UnionSchema => "a union of several types",
        _ => "of type " + FieldSelection.TypeName(schema),
    };
}
