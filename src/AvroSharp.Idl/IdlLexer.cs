using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AvroSharp.Idl;

internal enum IdlTokenKind
{
    Word,
    String,
    Integer,
    Float,
    Symbol,
    DocComment,
    End,
}

/// <summary>A token of an IDL file. <see cref="Index"/> counts doc comments too, as Java's token stream does.</summary>
internal sealed class IdlToken(IdlTokenKind kind, string text, string value, int line, int column, int index)
{
    public IdlTokenKind Kind { get; } = kind;

    /// <summary>Gets the text as written: a word keeps its backticks.</summary>
    public string Text { get; } = text;

    /// <summary>Gets the value: a word without backticks, a string unescaped.</summary>
    public string Value { get; } = value;

    public int Line { get; } = line;

    public int Column { get; } = column;

    public int Index { get; } = index;

    /// <summary>Whether this is the keyword or symbol <paramref name="text"/>. A word in backticks is never a keyword.</summary>
    public bool Is(string text) => Kind is IdlTokenKind.Word or IdlTokenKind.Symbol && string.Equals(Text, text, System.StringComparison.Ordinal);
}

/// <summary>Splits an IDL file into tokens, following the lexer rules of Java's Idl.g4.</summary>
internal sealed class IdlLexer
{
    private readonly string _text;
    private readonly string _source;
    private readonly List<IdlToken> _tokens = [];
    private int _position;
    private int _line = 1;
    private int _lineStart;

    private IdlLexer(string text, string source)
    {
        _text = text;
        _source = source;
    }

    public static List<IdlToken> Tokenize(string text, string source)
    {
        var lexer = new IdlLexer(text, source);
        lexer.Run();
        return lexer._tokens;
    }

    private void Run()
    {
        while (true)
        {
            SkipWhitespace();
            if (_position >= _text.Length || _text[_position] == '\u001a')
            {
                Add(IdlTokenKind.End, string.Empty, string.Empty, _line, Column(_position));
                return;
            }

            if (!TryComment())
            {
                ReadToken();
            }
        }
    }

    private void ReadToken()
    {
        var c = _text[_position];
        if (c == '"')
        {
            ReadString();
        }
        else if (StartsNumber())
        {
            ReadNumber();
        }
        else if (c == '`' || IsIdentifierStart(_text, _position))
        {
            ReadWord();
        }
        else if ("(){}[]:;,@=.-?<>".Contains(c, System.StringComparison.Ordinal))
        {
            Add(IdlTokenKind.Symbol, c.ToString(), c.ToString(), _line, Column(_position));
            _position++;
        }
        else
        {
            throw Error($"Unexpected character '{c}'", _line, Column(_position));
        }
    }

    private void SkipWhitespace()
    {
        while (_position < _text.Length && _text[_position] is ' ' or '\t' or '\n' or '\r' or '\f')
        {
            Advance();
        }
    }

    private void Advance()
    {
        if (_text[_position] == '\n')
        {
            _line++;
            _lineStart = _position + 1;
        }

        _position++;
    }

    private bool TryComment()
    {
        if (At("//"))
        {
            while (_position < _text.Length && _text[_position] != '\n')
            {
                _position++;
            }

            return true;
        }

        if (!At("/*"))
        {
            return false;
        }

        var line = _line;
        var column = Column(_position);
        var start = _position;
        var end = _text.IndexOf("*/", _position + 2, System.StringComparison.Ordinal);
        if (end < 0)
        {
            throw Error("Unterminated comment", line, column);
        }

        // '/**/' is an empty comment, not a doc comment ('/**' then '*/' needs at least five characters).
        var isDoc = At("/**") && end > _position + 2;
        while (_position < end + 2)
        {
            Advance();
        }

        if (isDoc)
        {
            var text = _text.Substring(start, _position - start);
            Add(IdlTokenKind.DocComment, text, text, line, column);
        }

        return true;
    }

    private bool At(string text) => string.CompareOrdinal(_text, _position, text, 0, text.Length) == 0;

    private void ReadString()
    {
        var line = _line;
        var column = Column(_position);
        var start = _position;
        var value = new StringBuilder();
        _position++;
        while (true)
        {
            if (_position >= _text.Length || _text[_position] is '\n' or '\r')
            {
                throw Error("Unterminated string", line, column);
            }

            var c = _text[_position++];
            if (c == '"')
            {
                break;
            }

            value.Append(c == '\\' ? ReadEscape(line, column) : c);
        }

        Add(IdlTokenKind.String, _text.Substring(start, _position - start), value.ToString(), line, column);
    }

    private char ReadEscape(int line, int column)
    {
        if (_position >= _text.Length)
        {
            throw Error("Unterminated string", line, column);
        }

        var c = _text[_position++];
        switch (c)
        {
            case 'n': return '\n';
            case 'r': return '\r';
            case 'b': return '\b';
            case 'f': return '\f';
            case 't': return '\t';
            case '\\' or '\'' or '"': return c;
            case 'u':
                while (_position < _text.Length && _text[_position] == 'u')
                {
                    _position++;
                }

                if (_position + 4 <= _text.Length && IdlNumbers.TryParseDigits(_text, _position, _position + 4, 16, out var code))
                {
                    _position += 4;
                    return (char)code;
                }

                throw Error("Invalid unicode escape in string", line, column);
            case >= '0' and <= '7':
                // An octal escape: up to three digits, at most \377.
                var octal = c - '0';
                var max = c <= '3' ? 2 : 1;
                for (var i = 0; i < max && _position < _text.Length && _text[_position] is >= '0' and <= '7'; i++)
                {
                    octal = (octal * 8) + (_text[_position++] - '0');
                }

                return (char)octal;
            default:
                throw Error($"Invalid escape '\\{c}' in string", line, column);
        }
    }

    private bool StartsNumber()
    {
        var c = _text[_position];
        if (c is >= '0' and <= '9')
        {
            return true;
        }

        var next = _position + 1 < _text.Length ? _text[_position + 1] : '\0';
        return c switch
        {
            '.' => next is >= '0' and <= '9',
            '-' or '+' => next is >= '0' and <= '9' or '.' || At(c + "NaN") || At(c + "Infinity"),
            'N' => IsWholeWord("NaN"),
            'I' => IsWholeWord("Infinity"),
            _ => false,
        };
    }

    // 'NaN' and 'Infinity' are floating point literals, as in Java's lexer, unless they start a longer word.
    private bool IsWholeWord(string word) =>
        At(word) && (_position + word.Length >= _text.Length || !IsIdentifierPart(_text, _position + word.Length));

    private void ReadNumber()
    {
        var line = _line;
        var column = Column(_position);
        var start = _position;
        if (_text[_position] is '-' or '+')
        {
            _position++;
        }

        if (At("NaN") || At("Infinity"))
        {
            _position += At("NaN") ? 3 : 8;
            Add(IdlTokenKind.Float, _text.Substring(start, _position - start), _text.Substring(start, _position - start), line, column);
            return;
        }

        var isFloat = false;
        while (_position < _text.Length && IsNumberChar(_text[_position], ref isFloat))
        {
            _position++;
        }

        var text = _text.Substring(start, _position - start);
        var isHex = text.TrimStart('-', '+').StartsWith("0x", System.StringComparison.OrdinalIgnoreCase);
        isFloat |= !isHex && text.IndexOfAny(['e', 'E', 'f', 'F', 'd', 'D']) >= 0;
        Add(isFloat ? IdlTokenKind.Float : IdlTokenKind.Integer, text, text, line, column);
    }

    private bool IsNumberChar(char c, ref bool isFloat)
    {
        if (c is '.' or 'p' or 'P')
        {
            isFloat = true;
            return true;
        }

        // A sign belongs to the number only right after an exponent marker.
        if (c is '+' or '-')
        {
            var previous = _text[_position - 1];
            return previous is 'p' or 'P' || (previous is 'e' or 'E' && !IsHexContext());
        }

        return c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';
    }

    private bool IsHexContext()
    {
        var i = _position - 1;
        while (i > 0 && _text[i] is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F' or '.')
        {
            i--;
        }

        return _text[i] is 'x' or 'X';
    }

    private void ReadWord()
    {
        var line = _line;
        var column = Column(_position);
        var start = _position;
        var value = new StringBuilder();
        while (true)
        {
            ReadIdentifierPart(value, line, column);

            // Parts are joined by '.' or '-': 'avro.java.string' and 'my-property' are one word each.
            if (_position + 1 < _text.Length && _text[_position] is '.' or '-'
                && (_text[_position + 1] == '`' || IsIdentifierStart(_text, _position + 1)))
            {
                value.Append(_text[_position]);
                _position++;
                continue;
            }

            break;
        }

        Add(IdlTokenKind.Word, _text.Substring(start, _position - start), value.ToString(), line, column);
    }

    private void ReadIdentifierPart(StringBuilder value, int line, int column)
    {
        var quoted = _text[_position] == '`';
        if (quoted)
        {
            _position++;
        }

        if (_position >= _text.Length || !IsIdentifierStart(_text, _position))
        {
            throw Error("Invalid identifier", line, column);
        }

        var start = _position;
        _position += char.IsSurrogatePair(_text, _position) ? 2 : 1;
        while (_position < _text.Length && IsIdentifierPart(_text, _position))
        {
            _position += char.IsSurrogatePair(_text, _position) ? 2 : 1;
        }

        value.Append(_text, start, _position - start);
        if (quoted)
        {
            if (_position >= _text.Length || _text[_position] != '`')
            {
                throw Error("Unterminated quoted identifier", line, column);
            }

            _position++;
        }
    }

    // XID_Start and XID_Continue, approximated by the Unicode categories they are made of.
    internal static bool IsIdentifierStart(string text, int index) =>
        text[index] == '_' || char.GetUnicodeCategory(text, index) is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;

    internal static bool IsIdentifierPart(string text, int index) =>
        IsIdentifierStart(text, index) || char.GetUnicodeCategory(text, index) is UnicodeCategory.DecimalDigitNumber
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.ConnectorPunctuation;

    private int Column(int position) => position - _lineStart + 1;

    private void Add(IdlTokenKind kind, string text, string value, int line, int column) =>
        _tokens.Add(new IdlToken(kind, text, value, line, column, _tokens.Count));

    private AvroSchemaException Error(string message, int line, int column) => IdlErrors.At(message, _source, line, column);
}
