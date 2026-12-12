using System;
using System.Text.RegularExpressions;

namespace AvroSharp.Idl;

internal static class IdlErrors
{
    /// <summary>An error in an IDL file. <paramref name="source"/> is empty for the file being read, the import's location otherwise.</summary>
    public static AvroSchemaException At(string message, string source, int line, int column, Exception? inner = null) =>
        new(source.Length == 0 ? message : $"{source}: {message}", path: null, line, column, inner);

    public static AvroSchemaException At(string message, IdlPosition position, Exception? inner = null) =>
        At(message, position.Source, position.Line, position.Column, inner);
}

/// <summary>Doc comments as Java's IdlReader reads them: the text between <c>/**</c> and <c>*/</c>, without its indents.</summary>
internal static class IdlDocComments
{
    // Java's \R (a line break), \h (horizontal whitespace) and '.' (any character but a line terminator).
    private const string LineBreak = @"(?:\r\n|[\n\u000B\f\r\u0085  ])";
    private const string Blank = @"[\t   ᠎ -   　]";
    private const string Any = @"[^\n\r\u0085  ]";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    private static readonly Regex s_starIndent = new(
        $@"\A(?<stars>\*{{1,2}}){Any}*(?:{LineBreak}{Blank}*\k<stars>{Any}*)*\z", RegexOptions.CultureInvariant, s_timeout);

    private static readonly Regex s_whitespaceIndent = new(
        $@"\A{Any}*{LineBreak}(?<indent>{Blank}*){Any}*(?:{LineBreak}\k<indent>{Any}*)*\z", RegexOptions.CultureInvariant, s_timeout);

    public static string Read(string comment)
    {
        var text = TrimJava(comment.Substring(3, comment.Length - 5));
        var star = s_starIndent.Match(text);
        if (star.Success)
        {
            var stars = Regex.Escape(star.Groups["stars"].Value);
            return Regex.Replace(text, $@"(?:\A|({LineBreak}){Blank}*){stars}{Blank}?", "$1", RegexOptions.CultureInvariant, s_timeout);
        }

        var whitespace = s_whitespaceIndent.Match(text);
        if (whitespace.Success && whitespace.Groups["indent"].Length > 0)
        {
            var indent = Regex.Escape(whitespace.Groups["indent"].Value);
            return Regex.Replace(text, $@"({LineBreak}){indent}", "$1", RegexOptions.CultureInvariant, s_timeout);
        }

        return text;
    }

    // Java's String.trim: every character up to U+0020 is trimmed.
    private static string TrimJava(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && text[start] <= ' ')
        {
            start++;
        }

        while (end > start && text[end - 1] <= ' ')
        {
            end--;
        }

        return text.Substring(start, end - start);
    }
}
