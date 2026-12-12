using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AvroSharp.Schemas;

namespace AvroSharp.Idl;

/// <summary>
/// Turns an IDL file and its imports into the JSON of one protocol, which <see cref="AvroProtocol.Parse(ReadOnlySpan{byte}, AvroSchemaParseOptions?)"/>
/// reads: the types in the order they are declared (a type used before its declaration is defined where it is first
/// used), then the messages. A file of the schema syntax becomes a protocol without a name of its own, whose one
/// message returns the main schema.
/// </summary>
internal sealed partial class IdlCompiler : IDisposable
{
    internal const string MainMessage = "main";

    private readonly AvroIdlOptions _options;
    private readonly AvroSchemaParser _importParser;
    private readonly HashSet<string> _readLocations = new(StringComparer.Ordinal);
    private readonly List<object> _units = [];
    private readonly Dictionary<string, IdlDefinition> _definitions = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];

    private IdlCompiler(AvroIdlOptions options)
    {
        _options = options;
        _importParser = new AvroSchemaParser(IdlSchemaOptions.ForImports(options.SchemaOptions));
    }

    public static AvroIdlFile Compile(string text, string? path, AvroIdlOptions options)
    {
        using var compiler = new IdlCompiler(options);
        string? directory = null;
        if (path is not null)
        {
            var fullPath = Path.GetFullPath(path);
            compiler._readLocations.Add(fullPath);
            directory = Path.GetDirectoryName(fullPath);
        }

        var document = IdlParser.Parse(text, string.Empty);
        var messages = compiler.Load(document, directory, compiler._warnings);
        return compiler.Build(document, messages);
    }

    public void Dispose() => _writer?.Dispose();

    /// <summary>Reads the declarations and imports of a file, in order, and returns its messages with those it imports.</summary>
    private IdlMessages Load(IdlDocument document, string? directory, List<string> warnings)
    {
        var messages = new IdlMessages();
        var nextWarning = 0;
        foreach (var item in document.Items)
        {
            switch (item)
            {
                case IdlImportSyntax import:
                    // The warnings of an imported file come where it is imported, as Java's listener adds them.
                    for (; nextWarning < import.WarningIndex; nextWarning++)
                    {
                        warnings.Add(document.Warnings[nextWarning]);
                    }

                    Import(import, directory, document.Protocol is not null ? messages : null, warnings);
                    break;
                case IdlNamedSyntax named:
                    Define(named.FullName, new IdlDefinition(named), named.Position);
                    _units.Add(named);
                    break;
                case IdlMessageSyntax message:
                    messages.Put(message.Name, message);
                    break;
            }
        }

        for (; nextWarning < document.Warnings.Count; nextWarning++)
        {
            warnings.Add(document.Warnings[nextWarning]);
        }

        return messages;
    }

    private void Define(string fullName, IdlDefinition definition, IdlPosition position)
    {
        if (_definitions.TryGetValue(fullName, out var existing))
        {
            // An imported schema may repeat a type that another import defines; the parser checked they are the same.
            if (definition.Syntax is null && existing.Syntax is null)
            {
                return;
            }

            throw IdlErrors.At($"Can't redefine: {fullName}", position);
        }

        _definitions.Add(fullName, definition);
    }

    private void Import(IdlImportSyntax import, string? directory, IdlMessages? messages, List<string> warnings)
    {
        var (path, text) = FindImport(import, directory);
        if (!_readLocations.Add(path))
        {
            return;
        }

        switch (import.Kind)
        {
            case IdlImportKind.Idl:
                ImportIdl(import, text, path, messages, warnings);
                break;
            case IdlImportKind.Protocol:
                ImportProtocol(import, text, messages);
                break;
            default:
                ImportSchema(import, text);
                break;
        }
    }

    private void ImportIdl(IdlImportSyntax import, string text, string path, IdlMessages? messages, List<string> warnings)
    {
        var document = IdlParser.Parse(text, import.Location);
        var imported = new List<string>();
        var importedMessages = Load(document, Path.GetDirectoryName(path), imported);
        if (messages is not null && document.Protocol is not null)
        {
            messages.PutAll(importedMessages);
        }

        foreach (var warning in imported)
        {
            warnings.Add($"{import.Location} {char.ToLowerInvariant(warning[0])}{warning.Substring(1)}");
        }
    }

    private void ImportProtocol(IdlImportSyntax import, string text, IdlMessages? messages)
    {
        AvroProtocol protocol;
        try
        {
            protocol = AvroProtocol.Parse(text, _importParser.Options);
            foreach (var type in protocol.Types.Where(t => !_importParser.NamedSchemas.ContainsKey(t.FullName)))
            {
                _importParser.AddNamedSchemas(type);
            }
        }
        catch (AvroSchemaException ex)
        {
            throw IdlErrors.At($"Error importing {import.Location}: {ex.Message}", import.Position, ex);
        }

        using var json = JsonDocument.Parse(protocol.ToJson());
        var root = json.RootElement.Clone();
        var @namespace = protocol.Namespace;
        if (root.TryGetProperty("types", out var types))
        {
            AddJsonUnit(import, [.. types.EnumerateArray()], @namespace);
        }

        if (messages is not null && root.TryGetProperty("messages", out var list))
        {
            foreach (var message in list.EnumerateObject())
            {
                messages.Put(message.Name, new IdlJsonMessage(message.Value, @namespace));
            }
        }
    }

    private void ImportSchema(IdlImportSyntax import, string text)
    {
        AvroSchema schema;
        try
        {
            schema = _importParser.Parse(text);
        }
        catch (AvroSchemaException ex)
        {
            throw IdlErrors.At($"Error importing {import.Location}: {ex.Message}", import.Position, ex);
        }

        using var json = JsonDocument.Parse(schema.ToJson());
        AddJsonUnit(import, [json.RootElement.Clone()], null);
    }

    private void AddJsonUnit(IdlImportSyntax import, List<JsonElement> roots, string? @namespace)
    {
        var unit = new IdlJsonUnit(roots, @namespace, import.Position, []);
        foreach (var root in roots)
        {
            IdlJsonTypes.CollectDefinitions(root, @namespace, (fullName, element, enclosing) =>
            {
                Define(fullName, new IdlDefinition(element, enclosing), import.Position);
                unit.Names.Add(fullName);
            });
        }

        _units.Add(unit);
    }

    private (string Path, string Text) FindImport(IdlImportSyntax import, string? directory)
    {
        var candidates = new List<string>();
        if (Path.IsPathRooted(import.Location))
        {
            candidates.Add(import.Location);
        }
        else
        {
            if (directory is not null)
            {
                candidates.Add(Path.Join(directory, import.Location));
            }

            foreach (var importDirectory in _options.ImportDirectories)
            {
                candidates.Add(Path.Join(importDirectory, import.Location));
            }
        }

        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            string? text;
            try
            {
                text = ReadFile(fullPath, _options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw IdlErrors.At($"Error importing {import.Location}: {ex.Message}", import.Position, ex);
            }

            if (text is not null)
            {
                return (fullPath, text);
            }
        }

        throw IdlErrors.At($"Error importing {import.Location}: file not found", import.Position);
    }

    /// <summary>A file's text, through <see cref="AvroIdlOptions.ReadFile"/> when it is set; <see langword="null"/> when there is no such file.</summary>
    internal static string? ReadFile(string fullPath, AvroIdlOptions options) =>
        options.ReadFile is { } read ? read(fullPath) : File.Exists(fullPath) ? File.ReadAllText(fullPath) : null;
}

/// <summary>A named type an IDL file can use: a declaration in IDL, or a definition in an imported JSON file.</summary>
internal sealed class IdlDefinition
{
    public IdlDefinition(IdlNamedSyntax syntax) => Syntax = syntax;

    public IdlDefinition(JsonElement json, string? enclosingNamespace)
    {
        Json = json;
        EnclosingNamespace = enclosingNamespace;
    }

    public IdlNamedSyntax? Syntax { get; }

    public JsonElement Json { get; }

    public string? EnclosingNamespace { get; }
}

/// <summary>The named types of an imported .avsc or .avpr file, as JSON whose relative names are relative to <see cref="Namespace"/>.</summary>
internal sealed record IdlJsonUnit(List<JsonElement> Roots, string? Namespace, IdlPosition Position, List<string> Names);

/// <summary>A message of an imported protocol.</summary>
internal sealed record IdlJsonMessage(JsonElement Json, string? Namespace);

/// <summary>Messages by name, in the order first added: a later message of the same name replaces the earlier one in place.</summary>
internal sealed class IdlMessages
{
    private readonly List<string> _order = [];
    private readonly Dictionary<string, object> _messages = new(StringComparer.Ordinal);

    public IEnumerable<KeyValuePair<string, object>> Items
    {
        get
        {
            foreach (var name in _order)
            {
                yield return new(name, _messages[name]);
            }
        }
    }

    public void Put(string name, object message)
    {
        if (!_messages.ContainsKey(name))
        {
            _order.Add(name);
        }

        _messages[name] = message;
    }

    public void PutAll(IdlMessages other)
    {
        foreach (var item in other.Items)
        {
            Put(item.Key, item.Value);
        }
    }
}

/// <summary>Parse options derived from the caller's.</summary>
internal static class IdlSchemaOptions
{
    /// <summary>For imported .avsc and .avpr files: the caller's options, and a type may be defined again identically.</summary>
    public static AvroSchemaParseOptions ForImports(AvroSchemaParseOptions? options) => Copy(options, validateNames: options?.ValidateNames ?? true);

    /// <summary>
    /// For the JSON an IDL file becomes: names are not checked again, because IDL names may be in any script and the
    /// IDL reader has already checked them.
    /// </summary>
    public static AvroSchemaParseOptions ForIdl(AvroSchemaParseOptions? options) => Copy(options, validateNames: false);

    private static AvroSchemaParseOptions Copy(AvroSchemaParseOptions? options, bool validateNames)
    {
        options ??= AvroSchemaParseOptions.Default;
        return new AvroSchemaParseOptions
        {
            ValidateNames = validateNames,
            ValidateDefaults = options.ValidateDefaults,
            AllowComments = options.AllowComments,
            MaxDepth = options.MaxDepth,
            AllowIdenticalRedefinitions = true,
            LogicalTypes = options.LogicalTypes,
        };
    }
}
