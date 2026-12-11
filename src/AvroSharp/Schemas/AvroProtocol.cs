using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;

namespace AvroSharp.Schemas;

/// <summary>
/// An Avro protocol (<c>.avpr</c>): named types and the messages that use them, as in Apache Avro Java's
/// <c>Protocol</c>. AvroSharp has no Avro RPC; protocols are read for their types, by code generation and the tool,
/// and written back.
/// </summary>
/// <seealso cref="AvroProtocolMessage"/>
public sealed class AvroProtocol
{
    private static readonly IReadOnlyDictionary<string, JsonElement> s_noProperties = new Dictionary<string, JsonElement>(0, StringComparer.Ordinal);

    private readonly Dictionary<string, NamedSchema> _types = new(StringComparer.Ordinal);

    /// <summary>Initializes a protocol.</summary>
    /// <param name="name">The protocol's name; a dotted name gives its namespace too.</param>
    /// <param name="namespace">The protocol's namespace, the enclosing namespace of its types, or <see langword="null"/>.</param>
    /// <param name="doc">Its documentation, or <see langword="null"/>.</param>
    /// <param name="types">Its named types. The named types they contain, and those the messages use, are added after them.</param>
    /// <param name="messages">Its messages, in order.</param>
    /// <param name="properties">Custom properties, or <see langword="null"/>.</param>
    /// <exception cref="AvroSchemaException">
    /// The name is not valid, two messages have one name, or two different types have one full name.
    /// </exception>
    public AvroProtocol(
        string name,
        string? @namespace,
        string? doc,
        IEnumerable<NamedSchema> types,
        IEnumerable<AvroProtocolMessage> messages,
        IReadOnlyDictionary<string, JsonElement>? properties = null)
        : this(name, @namespace, doc, types, messages, properties, validateNames: true)
    {
    }

    internal AvroProtocol(
        string name,
        string? @namespace,
        string? doc,
        IEnumerable<NamedSchema> types,
        IEnumerable<AvroProtocolMessage> messages,
        IReadOnlyDictionary<string, JsonElement>? properties,
        bool validateNames)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(messages);

        // As Java: an empty namespace is none.
        var protocolName = new SchemaName(name, string.IsNullOrEmpty(@namespace) ? null : @namespace, validateNames);
        Name = protocolName.Name;
        Namespace = protocolName.Namespace;
        FullName = protocolName.FullName;
        Doc = doc;
        Properties = properties is null || properties.Count == 0 ? s_noProperties : properties;
        Messages = [.. messages.Select(m => m ?? throw new ArgumentException("A message is null.", nameof(messages)))];

        var ordered = new List<NamedSchema>();
        foreach (var type in types)
        {
            Collect(type ?? throw new ArgumentException("A type is null.", nameof(types)), ordered);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in Messages)
        {
            if (!names.Add(message.Name))
            {
                throw new AvroSchemaException($"Protocol '{FullName}' has two messages named '{message.Name}'.");
            }

            foreach (var parameter in message.Request)
            {
                Collect(parameter.Schema, ordered);
            }

            Collect(message.Response, ordered);
            foreach (var error in message.Errors)
            {
                Collect(error, ordered);
            }
        }

        Types = ordered;
    }

    /// <summary>Gets the protocol's simple name.</summary>
    public string Name { get; }

    /// <summary>Gets the protocol's namespace, or <see langword="null"/>.</summary>
    public string? Namespace { get; }

    /// <summary>Gets the protocol's full name.</summary>
    public string FullName { get; }

    /// <summary>Gets the protocol's documentation, or <see langword="null"/>.</summary>
    public string? Doc { get; }

    /// <summary>Gets every named type of the protocol, in the order they are defined.</summary>
    public IReadOnlyList<NamedSchema> Types { get; }

    /// <summary>Gets the messages, in order.</summary>
    public IReadOnlyList<AvroProtocolMessage> Messages { get; }

    /// <summary>Gets the custom properties.</summary>
    public IReadOnlyDictionary<string, JsonElement> Properties { get; }

    /// <summary>Parses a protocol from its JSON (an <c>.avpr</c> file).</summary>
    /// <param name="json">The protocol JSON.</param>
    /// <param name="options">Parse options for its schemas, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="AvroSchemaException">The JSON is malformed, or the protocol or one of its schemas is invalid.</exception>
    public static AvroProtocol Parse(string json, AvroSchemaParseOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return AvroSchemaParser.ParseText(json, options ?? AvroSchemaParseOptions.Default, ParseCore);
    }

    /// <summary>Parses a protocol from its UTF-8 encoded JSON (an <c>.avpr</c> file).</summary>
    /// <param name="utf8Json">The protocol JSON as UTF-8 bytes.</param>
    /// <param name="options">Parse options for its schemas, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="AvroSchemaException">The JSON is malformed, or the protocol or one of its schemas is invalid.</exception>
    public static AvroProtocol Parse(ReadOnlySpan<byte> utf8Json, AvroSchemaParseOptions? options = null) =>
        AvroSchemaParser.ParseBytes(utf8Json, options ?? AvroSchemaParseOptions.Default, ParseCore);

    /// <summary>Finds a named type of the protocol, by its full name or by a name relative to the protocol's namespace.</summary>
    /// <param name="name">The type's name.</param>
    /// <param name="schema">The type, when found.</param>
    /// <returns>Whether the protocol has the type.</returns>
    public bool TryGetType(string name, [NotNullWhen(true)] out NamedSchema? schema)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Namespace is not null && name.IndexOf('.', StringComparison.Ordinal) < 0 && _types.TryGetValue(Namespace + "." + name, out schema))
        {
            return true;
        }

        return _types.TryGetValue(name, out schema);
    }

    /// <summary>
    /// Writes the protocol's JSON, as Apache Avro Java's <c>Protocol.toString</c> writes it: each named type is
    /// defined once, in <c>types</c> or where it is first used, and referred to by name afterwards.
    /// </summary>
    /// <param name="indented">Whether to indent the JSON.</param>
    /// <returns>The protocol JSON.</returns>
    public string ToJson(bool indented = false) => SchemaJsonWriter.ToJson(this, indented);

    /// <summary>Returns the protocol's compact JSON.</summary>
    /// <returns>The protocol JSON.</returns>
    public override string ToString() => ToJson();

    private void Collect(AvroSchema schema, List<NamedSchema> ordered)
    {
        switch (schema)
        {
            case NamedSchema named when _types.TryGetValue(named.FullName, out var existing):
                if (!ReferenceEquals(existing, named) && !string.Equals(CanonicalFormWriter.WriteByName(existing), CanonicalFormWriter.WriteByName(named), StringComparison.Ordinal))
                {
                    throw new AvroSchemaException($"Protocol '{FullName}' has two different types named '{named.FullName}'.");
                }

                return;
            case RecordSchema record:
                _types.Add(record.FullName, record);
                ordered.Add(record);
                foreach (var field in record.Fields)
                {
                    Collect(field.Schema, ordered);
                }

                break;
            case NamedSchema named:
                _types.Add(named.FullName, named);
                ordered.Add(named);
                break;
            case ArraySchema array:
                Collect(array.Items, ordered);
                break;
            case MapSchema map:
                Collect(map.Values, ordered);
                break;
            case UnionSchema union:
                foreach (var branch in union.Branches)
                {
                    Collect(branch, ordered);
                }

                break;
            default:
                break;
        }
    }

    private static AvroProtocol ParseCore(AvroSchemaParseOptions options, ReadOnlyMemory<byte> utf8Json) =>
        AvroSchemaParser.ParseDocument(utf8Json, options, new Dictionary<string, NamedSchema>(StringComparer.Ordinal), "protocol", (reader, root) => new ProtocolJsonReader(reader, options).Read(root));
}
