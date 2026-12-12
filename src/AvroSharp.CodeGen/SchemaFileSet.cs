using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using AvroSharp.Idl;
using AvroSharp.Schemas;

namespace AvroSharp.CodeGen;

/// <summary>
/// A set of schema files parsed together, so a file may refer to named types that another file defines, whatever the
/// order of the files. Used by the source generator and the <c>avrosharp</c> tool.
/// </summary>
/// <remarks>
/// Files are parsed in ordinal path order with one parser; a file whose references are not defined yet is retried
/// after the others, until no more files can be parsed. Files that need each other's types are parsed by inlining
/// the definitions one needs from the others at their first use (#16). A type repeated identically in several files
/// (as schema sets written for Apache.Avro's one-file-at-a-time tooling often do) is accepted once.
/// </remarks>
/// <seealso cref="CSharpCodeGenerator"/>
public sealed class SchemaFileSet
{
    // The named types each file that could not be parsed declares, by full name: for errors that name a type such a
    // file defines (circular references between files, #131).
    private readonly Dictionary<string, string> _declaredInFailed;

    private SchemaFileSet(IReadOnlyList<AvroSchema> schemas, IReadOnlyDictionary<string, AvroSchema> schemasByPath, IReadOnlyDictionary<string, AvroSchemaException> errors, IReadOnlyDictionary<string, string> definedIn, Dictionary<string, string> declaredInFailed, IReadOnlyDictionary<string, IReadOnlyList<string>> warnings)
    {
        Warnings = warnings;
        Schemas = schemas;
        SchemasByPath = schemasByPath;
        Errors = errors;
        DefinedIn = definedIn;
        _declaredInFailed = declaredInFailed;
    }

    /// <summary>Gets the schemas of the files that parsed, in the order they parsed.</summary>
    public IReadOnlyList<AvroSchema> Schemas { get; }

    /// <summary>Gets the schema of each schema file (<c>.avsc</c>) that parsed, by path.</summary>
    public IReadOnlyDictionary<string, AvroSchema> SchemasByPath { get; }

    /// <summary>Gets the error of each file that could not be parsed, by path.</summary>
    public IReadOnlyDictionary<string, AvroSchemaException> Errors { get; }

    /// <summary>Gets the path of the file that first defined each named type, by full name.</summary>
    public IReadOnlyDictionary<string, string> DefinedIn { get; }

    /// <summary>Gets the warnings of each IDL file (<c>.avdl</c>) that has any, by path: see <see cref="AvroIdlFile.Warnings"/>.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Warnings { get; }

    /// <summary>
    /// Gets the error message of a file that could not be parsed. When the file defines again a type that another file
    /// defines differently, the message names that other file; when it uses a type that another file which could not
    /// be parsed defines, it names that file, and says whether the two files need each other's types.
    /// </summary>
    /// <param name="path">The file's path, as given to <c>Parse</c>.</param>
    /// <exception cref="KeyNotFoundException">The file parsed, or is not in the set.</exception>
    public string GetErrorMessage(string path)
    {
        var message = Errors[path].Message;
        foreach (var pair in DefinedIn)
        {
            if (message.Contains("'" + pair.Key + "' is already defined", StringComparison.Ordinal) && !string.Equals(pair.Value, path, StringComparison.Ordinal))
            {
                return message + $" It is also defined in {pair.Value}.";
            }
        }

        if (Undefined(message) is { } needed && _declaredInFailed.TryGetValue(needed, out var other) && !string.Equals(other, path, StringComparison.Ordinal))
        {
            // The other file failed too. If it needs one of this file's types, neither can be parsed first.
            var neededBack = Errors.TryGetValue(other, out var otherError) ? Undefined(otherError.Message) : null;
            return neededBack is not null && _declaredInFailed.TryGetValue(neededBack, out var back) && string.Equals(back, path, StringComparison.Ordinal)
                ? message + $" It is defined in {other}, which itself needs '{neededBack}' from this file. Files that need each other's types are parsed together, but these two have another error between them: check both."
                : message + $" It is defined in {other}, which could not be parsed either.";
        }

        return message;
    }

    // The type an "is not a defined type" error names, or null.
    private static string? Undefined(string message)
    {
        const string Marker = "' is not a defined type";
        var end = message.IndexOf(Marker, StringComparison.Ordinal);
        var start = end > 0 ? message.LastIndexOf('\'', end - 1) : -1;
        return start >= 0 ? message.Substring(start + 1, end - start - 1) : null;
    }

    // The full names of the named types a schema's JSON declares, found without resolving references.
    private static List<string> Declared(string json)
    {
        var names = new List<string>();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            Walk(document.RootElement, enclosingNamespace: null, names);
        }
        catch (System.Text.Json.JsonException)
        {
            // Not JSON: its parse error says so, and it declares nothing another file could need.
        }

        return names;
    }

    private static void Walk(System.Text.Json.JsonElement element, string? enclosingNamespace, List<string> names)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, enclosingNamespace, names);
                }

                break;
            case System.Text.Json.JsonValueKind.Object:
                var ns = enclosingNamespace;
                if (element.TryGetProperty("type", out var type) && type.ValueKind == System.Text.Json.JsonValueKind.String
                    && type.GetString() is "record" or "error" or "enum" or "fixed"
                    && element.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var name = nameElement.GetString()!;
                    if (!name.Contains('.', StringComparison.Ordinal) && element.TryGetProperty("namespace", out var nsElement) && nsElement.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        ns = nsElement.GetString();
                    }

                    var fullName = name.Contains('.', StringComparison.Ordinal) || string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                    names.Add(fullName);
                    var dot = fullName.LastIndexOf('.');
                    ns = dot < 0 ? null : fullName[..dot];
                }

                foreach (var property in element.EnumerateObject())
                {
                    Walk(property.Value, ns, names);
                }

                break;
        }
    }

    /// <summary>Parses schema files together.</summary>
    /// <param name="files">The files: a path, which identifies the file in errors, and its JSON.</param>
    /// <param name="cancellationToken">A token to cancel the parsing.</param>
    public static SchemaFileSet Parse(IEnumerable<(string Path, string Json)> files, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        return Finish(new Parsing(files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList(), cancellationToken));
    }

    /// <summary>
    /// Parses schema files, Avro IDL files (<c>.avdl</c>) and protocol files (<c>.avpr</c>) together. Schema files may
    /// use the named types of IDL and protocol files; an IDL file's imports are read from <paramref name="files"/>, or
    /// with <paramref name="readFile"/>.
    /// </summary>
    /// <param name="files">The files: a path, whose extension says what the file is, and its text.</param>
    /// <param name="readFile">
    /// Reads a file an IDL file imports that is not in <paramref name="files"/>: given its full path, it returns its
    /// text, or <see langword="null"/> when there is no such file. <see langword="null"/> finds imports only in
    /// <paramref name="files"/>.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the parsing.</param>
    /// <remarks>
    /// A type that several files define identically, such as a schema file that an IDL file imports and that is in
    /// the set as well, is accepted once. IDL and protocol files give no entry in <see cref="SchemasByPath"/>.
    /// </remarks>
    public static SchemaFileSet Parse(IEnumerable<(string Path, string Text)> files, Func<string, string?>? readFile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var sorted = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var parsing = new Parsing(sorted.Where(f => !IsProtocolFile(f.Path)).ToList(), cancellationToken);
        var byFullPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in sorted)
        {
            byFullPath.TryAdd(Path.GetFullPath(file.Path), file.Text);
        }

        string? Read(string fullPath) => byFullPath.TryGetValue(fullPath, out var text) ? text : readFile?.Invoke(fullPath);

        // Schema files first, so a type that one defines and an IDL file imports is defined in the schema file; then
        // the IDL and protocol files; then the schema files that use their types.
        parsing.RetryPending();
        foreach (var file in sorted.Where(f => IsProtocolFile(f.Path)))
        {
            parsing.ParseProtocolFile(file, Read);
        }

        return Finish(parsing);
    }

    private static bool IsProtocolFile(string path) =>
        path.EndsWith(".avdl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avpr", StringComparison.OrdinalIgnoreCase);

    private static SchemaFileSet Finish(Parsing parsing)
    {
        while (parsing.Pending.Count > 0)
        {
            parsing.RetryPending();

            // Files left need each other's types (#16): parse one with the definitions it needs from the others
            // inlined, after which the others parse on their own.
            if (!parsing.TryInlineOne())
            {
                break;
            }
        }

        var declaredInFailed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in parsing.Pending)
        {
            foreach (var name in Declared(file.Json))
            {
                declaredInFailed.TryAdd(name, file.Path);
            }
        }

        return new SchemaFileSet(parsing.Schemas, parsing.SchemasByPath, parsing.Errors, parsing.DefinedIn, declaredInFailed, parsing.Warnings);
    }

    /// <summary>The state of one <c>Parse</c>: one parser for every file, and what each file gave.</summary>
    private sealed class Parsing(List<(string Path, string Json)> pending, CancellationToken cancellationToken)
    {
        private readonly AvroSchemaParser _parser = new(new AvroSchemaParseOptions { AllowIdenticalRedefinitions = true });

        public List<(string Path, string Json)> Pending { get; } = pending;

        public List<AvroSchema> Schemas { get; } = [];

        public Dictionary<string, AvroSchema> SchemasByPath { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, AvroSchemaException> Errors { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> DefinedIn { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, IReadOnlyList<string>> Warnings { get; } = new(StringComparer.Ordinal);

        // An IDL or protocol file: its named types, each parsed again from its JSON with the parser of every file, so
        // that a type defined identically elsewhere is accepted, a different one is an error, and schema files can
        // use them.
        public void ParseProtocolFile((string Path, string Text) file, Func<string, string?> read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<NamedSchema> types;
            try
            {
                if (file.Path.EndsWith(".avdl", StringComparison.OrdinalIgnoreCase))
                {
                    var idl = AvroIdl.ParseFile(file.Path, new AvroIdlOptions { ReadFile = read });
                    types = idl.Types;
                    if (idl.Warnings.Count > 0)
                    {
                        Warnings[file.Path] = idl.Warnings;
                    }
                }
                else
                {
                    types = AvroProtocol.Parse(file.Text).Types;
                }

                foreach (var type in types)
                {
                    var schema = _parser.Parse(type.ToJson());
                    Schemas.Add(schema);
                    foreach (var name in _parser.NamedSchemas.Keys.Where(name => !DefinedIn.ContainsKey(name)).ToList())
                    {
                        DefinedIn[name] = file.Path;
                    }
                }
            }
            catch (AvroSchemaException ex)
            {
                Errors[file.Path] = ex;
            }
        }

        // Parses the pending files, again and again while any parses: a file may need a type a later file defines.
        public void RetryPending()
        {
            for (var progress = true; progress && Pending.Count > 0;)
            {
                progress = false;
                foreach (var file in Pending.ToList())
                {
                    progress |= TryParse(file, file.Json, inlinedFrom: null);
                }
            }
        }

        // Parses the first pending file that does with the other files' definitions it needs inlined.
        public bool TryInlineOne()
        {
            var definitions = SchemaFileCycles.Definitions(Pending);
            foreach (var file in Pending.ToList())
            {
                if (SchemaFileCycles.Inline(file.Json, file.Path, definitions, _parser.NamedSchemas.ContainsKey, []) is { } json
                    && TryParse(file, json, definitions))
                {
                    return true;
                }
            }

            return false;
        }

        // Parses a file, or its JSON with other files' definitions inlined; records what it defined, and in which file.
        private bool TryParse((string Path, string Json) file, string json, Dictionary<string, (string Path, System.Text.Json.Nodes.JsonObject Definition)>? inlinedFrom)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var schema = _parser.Parse(json);
                Schemas.Add(schema);
                SchemasByPath[file.Path] = schema;
                foreach (var name in _parser.NamedSchemas.Keys.Where(name => !DefinedIn.ContainsKey(name)).ToList())
                {
                    DefinedIn[name] = inlinedFrom is not null && inlinedFrom.TryGetValue(name, out var source) ? source.Path : file.Path;
                }

                Pending.Remove(file);
                Errors.Remove(file.Path);
                return true;
            }
            catch (AvroSchemaException ex)
            {
                // A file parsed with inlined definitions keeps the error of its own text.
                if (inlinedFrom is null)
                {
                    Errors[file.Path] = ex;
                }

                return false;
            }
        }
    }
}
