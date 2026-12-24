using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AvroSharp.Tool;

/// <summary>A cell of a CSV row. A quoted empty cell is an empty string, and one that is not quoted is null.</summary>
internal readonly record struct CsvCell(string Text, bool IsQuoted)
{
    public bool IsNull => Text.Length == 0 && !IsQuoted;
}

/// <summary>Reads and writes CSV as RFC 4180 describes it, a row at a time, with commas and double quotes.</summary>
internal static class CsvText
{
    // Spaces at the ends and a byte order mark are quoted too, so that no reader trims or drops them.
    private static readonly System.Buffers.SearchValues<char> s_quoted = System.Buffers.SearchValues.Create(",\"\r\n\ufeff");

    public static void WriteRow(TextWriter output, IEnumerable<string?> cells)
    {
        var isFirst = true;
        foreach (var cell in cells)
        {
            if (!isFirst)
            {
                output.Write(',');
            }

            isFirst = false;
            if (cell is null)
            {
                continue;
            }

            if (cell.Length == 0 || cell[0] == ' ' || cell[^1] == ' ' || cell.AsSpan().ContainsAny(s_quoted))
            {
                output.Write('"');
                output.Write(cell.Replace("\"", "\"\"", StringComparison.Ordinal));
                output.Write('"');
            }
            else
            {
                output.Write(cell);
            }
        }

        output.Write('\n');
    }

    /// <summary>
    /// The rows, each with the line it starts at. A row ends at <c>\n</c>, <c>\r\n</c> or <c>\r</c>; an empty line is a row
    /// of one null cell.
    /// </summary>
    public static IEnumerable<(int Line, List<CsvCell> Cells)> ReadRows(TextReader input)
    {
        var line = 1;
        while (input.Peek() >= 0)
        {
            var start = line;
            var cells = new List<CsvCell>();
            int end;
            do
            {
                cells.Add(ReadCell(input, ref line, out end));
            }
            while (end == ',');

            if (end == '\r' && input.Peek() == '\n')
            {
                _ = input.Read();
            }

            line++;
            yield return (start, cells);
        }
    }

    // Reads a cell and the character that ends it: a comma, a line end or -1.
    private static CsvCell ReadCell(TextReader input, ref int line, out int end)
    {
        var text = new StringBuilder();
        end = input.Read();
        if (end != '"')
        {
            while (end is not (-1 or ',' or '\r' or '\n'))
            {
                text.Append((char)end);
                end = input.Read();
            }

            return new CsvCell(text.ToString(), IsQuoted: false);
        }

        var start = line;
        while (true)
        {
            var c = input.Read();
            if (c == '"')
            {
                c = input.Read();
                if (c != '"')
                {
                    end = c;
                    return c is -1 or ',' or '\r' or '\n'
                        ? new CsvCell(text.ToString(), IsQuoted: true)
                        : throw new AvroException($"Line {line}: '{(char)c}' after the closing quote of a cell. A quote inside a quoted cell is written twice.");
                }
            }
            else if (c < 0)
            {
                throw new AvroException($"Line {start}: a quoted cell that starts here has no closing quote.");
            }
            else if (c == '\n' || (c == '\r' && input.Peek() != '\n'))
            {
                line++;
            }

            text.Append((char)c);
        }
    }
}
