using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace AvroSharp.Idl;

/// <summary>Where something is in an IDL file: for the location of errors.</summary>
internal readonly record struct IdlPosition(string Source, int Line, int Column)
{
    public static IdlPosition Of(IdlToken token, string source) => new(source, token.Line, token.Column);
}

/// <summary>An <c>@name(value)</c> annotation.</summary>
internal sealed record IdlProperty(string Name, JsonNode? Value, IdlPosition Position);

/// <summary>A parsed IDL file, before its names are resolved.</summary>
internal sealed class IdlDocument
{
    public IdlProtocolSyntax? Protocol { get; set; }

    public IdlTypeSyntax? MainSchema { get; set; }

    public List<IdlItemSyntax> Items { get; } = [];

    public List<string> Warnings { get; } = [];
}

internal sealed class IdlProtocolSyntax(string name, string? @namespace, string? doc, List<IdlProperty> properties, IdlPosition position)
{
    public string Name { get; } = name;

    public string? Namespace { get; } = @namespace;

    public string? Doc { get; } = doc;

    public List<IdlProperty> Properties { get; } = properties;

    public IdlPosition Position { get; } = position;
}

internal abstract class IdlItemSyntax(IdlPosition position)
{
    public IdlPosition Position { get; } = position;
}

internal enum IdlImportKind
{
    Idl,
    Protocol,
    Schema,
}

internal sealed class IdlImportSyntax(IdlImportKind kind, string location, IdlPosition position) : IdlItemSyntax(position)
{
    public IdlImportKind Kind { get; } = kind;

    public string Location { get; } = location;

    /// <summary>Gets or sets how many warnings the file had before this import.</summary>
    public int WarningIndex { get; set; }
}

internal enum IdlNamedKind
{
    Record,
    Error,
    Enum,
    Fixed,
}

/// <summary>A record, error, enum or fixed declaration.</summary>
internal sealed class IdlNamedSyntax(IdlNamedKind kind, string name, string? @namespace, IdlPosition position) : IdlItemSyntax(position)
{
    public IdlNamedKind Kind { get; } = kind;

    public string Name { get; } = name;

    public string? Namespace { get; } = @namespace;

    public string FullName => Namespace is null ? Name : Namespace + "." + Name;

    public string? Doc { get; set; }

    public List<string> Aliases { get; set; } = [];

    public List<IdlProperty> Properties { get; set; } = [];

    public List<IdlFieldSyntax> Fields { get; } = [];

    public List<string> Symbols { get; } = [];

    public string? DefaultSymbol { get; set; }

    public int Size { get; set; }
}

/// <summary>A record field or a message parameter.</summary>
internal sealed class IdlFieldSyntax(string name, IdlTypeSyntax type, IdlPosition position)
{
    public string Name { get; } = name;

    public IdlTypeSyntax Type { get; } = type;

    public IdlPosition Position { get; } = position;

    public string? Doc { get; set; }

    public JsonNode? Default { get; set; }

    public bool HasDefault { get; set; }

    public string? Order { get; set; }

    public List<string> Aliases { get; set; } = [];

    public List<IdlProperty> Properties { get; set; } = [];
}

internal sealed class IdlMessageSyntax(string name, IdlTypeSyntax? response, IdlPosition position) : IdlItemSyntax(position)
{
    public string Name { get; } = name;

    /// <summary>Gets the response type, or <see langword="null"/> for <c>void</c>.</summary>
    public IdlTypeSyntax? Response { get; } = response;

    public string? Doc { get; set; }

    public List<IdlProperty> Properties { get; set; } = [];

    public List<IdlFieldSyntax> Request { get; } = [];

    public List<IdlReference> Errors { get; } = [];

    public bool OneWay { get; set; }
}

/// <summary>A name used as a type, with the namespace it is relative to.</summary>
internal sealed record IdlReference(string Name, string? Namespace, IdlPosition Position);

internal enum IdlTypeKind
{
    Primitive,
    Reference,
    Array,
    Map,
    Union,
}

/// <summary>A type: a primitive (or a logical type on one), a reference to a named type, an array, map or union.</summary>
internal sealed class IdlTypeSyntax(IdlTypeKind kind, IdlPosition position)
{
    public IdlTypeKind Kind { get; } = kind;

    public IdlPosition Position { get; } = position;

    /// <summary>Gets or sets the primitive type name, for <see cref="IdlTypeKind.Primitive"/>.</summary>
    public string? Primitive { get; set; }

    /// <summary>Gets or sets the attributes a primitive keyword brings, such as <c>logicalType</c> for <c>date</c>.</summary>
    public List<KeyValuePair<string, JsonNode?>> Implied { get; set; } = [];

    public IdlReference? Reference { get; set; }

    /// <summary>Gets the item type of an array, the value type of a map, or the branches of a union.</summary>
    public List<IdlTypeSyntax> Children { get; } = [];

    /// <summary>Gets or sets a value indicating whether the type was written <c>T?</c>: a union of null and the type.</summary>
    public bool Optional { get; set; }

    public List<IdlProperty> Properties { get; set; } = [];
}
