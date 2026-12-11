using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>Maps Avro names to C# identifiers and literals.</summary>
internal sealed class CSharpNames(CodeGenOptions options)
{
    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    };

    // Contextual keywords, which are identifiers except where some construct gives them a meaning: as a type name
    // (var, record, file, scoped, required, partial, _) or a namespace segment (nameof) they break the generated code
    // (#131). Escaping any identifier with @ is always legal, so these are escaped too.
    private static readonly HashSet<string> s_contextualKeywords = new(StringComparer.Ordinal)
    {
        "_", "add", "alias", "allows", "and", "ascending", "args", "async", "await", "by", "descending", "dynamic",
        "equals", "extension", "field", "file", "from", "get", "global", "group", "init", "into", "join", "let",
        "managed", "nameof", "nint", "not", "notnull", "nuint", "on", "or", "orderby", "partial", "record", "remove",
        "required", "scoped", "select", "set", "unmanaged", "value", "var", "when", "where", "with", "yield",
    };

    // The C# name of each named type, by Avro full name, when it is not the Avro name (Generate assigns them).
    private readonly Dictionary<string, string> _typeNames = new(StringComparer.Ordinal);

    // C# types that exist already (the attribute-driven generator's): their namespaces, by Avro full name. A null value is the global namespace.
    private readonly Dictionary<string, string?> _declaredNamespaces = new(StringComparer.Ordinal);

    /// <summary>
    /// Escapes a C# keyword, reserved or contextual, with <c>@</c>. Avro names are already valid C# identifier
    /// characters.
    /// </summary>
    public static string Identifier(string name) => s_keywords.Contains(name) || s_contextualKeywords.Contains(name) ? "@" + name : name;

    /// <summary>Gives a named type a C# name other than its Avro name.</summary>
    public void SetTypeName(NamedSchema schema, string name) => _typeNames[schema.FullName] = name;

    /// <summary>Maps a named type to a C# type that exists already, which code generated for other types refers to.</summary>
    public void SetDeclaredType(string avroFullName, string? csharpNamespace, string name)
    {
        _typeNames[avroFullName] = name;
        _declaredNamespaces[avroFullName] = csharpNamespace;
    }

    // The class that reads and writes each overridden record (CodeGenOptions.TypeOverrides), by Avro full name.
    private readonly Dictionary<string, string> _serializerHosts = new(StringComparer.Ordinal);

    /// <summary>
    /// Maps a record to an existing C# type (<see cref="CodeGenOptions.TypeOverrides"/>), which generated code reads
    /// and writes through <paramref name="host"/>, a generated class, instead of the type's own generated members.
    /// </summary>
    public void SetOverride(string avroFullName, string csharpFullName, string host)
    {
        var dot = csharpFullName.LastIndexOf('.');
        SetDeclaredType(avroFullName, dot < 0 ? null : csharpFullName[..dot], csharpFullName[(dot + 1)..]);
        _serializerHosts[avroFullName] = host;
    }

    /// <summary>
    /// Gets the fully qualified name of the class with a record's <c>WriteCore</c>, <c>ReadCore</c> and
    /// <c>ValueSerializer</c>: its own type, or for an overridden record the class generated for it.
    /// </summary>
    public string SerializerHost(NamedSchema schema) => _serializerHosts.TryGetValue(schema.FullName, out var host) ? host : TypeName(schema);

    /// <summary>Gets a named type's C# name, unqualified and escaped.</summary>
    public string SimpleName(NamedSchema schema) =>
        Identifier(_typeNames.TryGetValue(schema.FullName, out var name) ? name : schema.Name.Name);

    /// <summary>
    /// Converts <c>first_name</c>, <c>firstName</c> or <c>FIRST_NAME</c> to <c>FirstName</c>. A segment in capitals
    /// (<c>USER</c>, <c>ID</c>, <c>HTTP2</c>) is title-cased; a segment with lower-case letters keeps its inner capitals.
    /// </summary>
    public static string Pascal(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (var part in name.Split('_').Where(part => part.Length > 0))
        {
            var rest = part[1..];
            if (part.Any(char.IsLetter) && !part.Any(char.IsLower))
            {
#pragma warning disable CA1308 // An identifier in capitals becomes title case, not a normalized comparison key.
                rest = rest.ToLowerInvariant();
#pragma warning restore CA1308
            }

            result.Append(char.ToUpperInvariant(part[0])).Append(rest);
        }

        return result.Length == 0 || char.IsDigit(result[0]) ? "Field" + result : result.ToString();
    }

    /// <summary>A C# string literal.</summary>
    public static string Literal(string value)
    {
        var result = new StringBuilder(value.Length + 2).Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"':
                    result.Append("\\\"");
                    break;
                case '\\':
                    result.Append("\\\\");
                    break;
                case '\n':
                    result.Append("\\n");
                    break;
                case '\r':
                    result.Append("\\r");
                    break;
                case '\t':
                    result.Append("\\t");
                    break;
                default:
                    if (c < ' ' || char.IsSurrogate(c) || c > '~')
                    {
                        result.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        result.Append(c);
                    }

                    break;
            }
        }

        return result.Append('"').ToString();
    }

    /// <summary>Escapes text for an XML documentation comment.</summary>
    public static string Xml(string text) =>
        text.ReplaceOrdinal("&", "&amp;").ReplaceOrdinal("<", "&lt;").ReplaceOrdinal(">", "&gt;");

    /// <summary>
    /// Splits schema text (a <c>doc</c>) into lines that are safe inside <c>//</c> or <c>///</c> comments. C# ends a
    /// comment at any of its line terminators (\r, \n, U+0085, U+2028, U+2029), so each one starts a new line here;
    /// otherwise the text after it would be compiled as code. Other control characters, which are not valid in XML
    /// documentation, are dropped.
    /// </summary>
    /// <param name="text">The schema text.</param>
    public static IEnumerable<string> CommentLines(string text)
    {
        var line = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                yield return line.ToString();
                line.Clear();
            }
            else if (c == '\t' || !char.IsControl(c))
            {
                line.Append(c);
            }
        }

        yield return line.ToString();
    }

    /// <summary>
    /// Gets or sets each type's namespace for types without an Avro namespace, when its options are its own (per file);
    /// <see langword="null"/> from it, or no function, means <see cref="CodeGenOptions.Namespace"/>.
    /// </summary>
    public Func<NamedSchema, string?>? DefaultNamespace { get; set; }

    /// <summary>Gets the C# namespace for a named type, or <see langword="null"/> for the global namespace.</summary>
    public string? Namespace(NamedSchema schema)
    {
        if (_declaredNamespaces.TryGetValue(schema.FullName, out var declared))
        {
            return declared;
        }

        var ns = string.IsNullOrEmpty(schema.Name.Namespace) ? (DefaultNamespace?.Invoke(schema) ?? options.Namespace) : Map(schema.Name.Namespace!);
        return string.IsNullOrEmpty(ns) ? null : string.Join(".", ns!.Split('.').Select(Identifier));
    }

    /// <summary>Applies <see cref="CodeGenOptions.NamespaceMap"/>: the longest key that is the namespace or its prefix.</summary>
    private string Map(string avroNamespace)
    {
        if (options.NamespaceMap is not { Count: > 0 } mapping)
        {
            return avroNamespace;
        }

        string? best = null;
        foreach (var key in mapping.Keys)
        {
            var matches = string.Equals(avroNamespace, key, StringComparison.Ordinal)
                || (avroNamespace.StartsWith(key, StringComparison.Ordinal) && avroNamespace[key.Length] == '.');
            if (matches && (best is null || key.Length > best.Length))
            {
                best = key;
            }
        }

        return best is null ? avroNamespace : mapping[best] + avroNamespace[best.Length..];
    }

    /// <summary>Gets the fully qualified C# name of a named type.</summary>
    public string TypeName(NamedSchema schema)
    {
        var ns = Namespace(schema);
        return "global::" + (ns is null ? string.Empty : ns + ".") + SimpleName(schema);
    }
}
