using System;
using System.Collections.Generic;
using System.IO;
using AvroSharp.Schemas;

namespace AvroSharp.Idl;

/// <summary>
/// Reads and writes Avro IDL (<c>.avdl</c> files). It reads it as Apache Avro's Java <c>IdlReader</c> (1.12) does: a protocol
/// (<c>protocol Name { ... }</c>), or the schema syntax (<c>namespace</c>, <c>schema</c> and named types without a
/// protocol), with imports of IDL, protocol (<c>.avpr</c>) and schema (<c>.avsc</c>) files.
/// </summary>
/// <example>
/// <code>
/// var idl = AvroIdl.ParseFile("service.avdl");
/// AvroProtocol protocol = idl.Protocol!;
/// foreach (var warning in idl.Warnings) Console.WriteLine(warning);
/// </code>
/// </example>
/// <remarks>
/// Names may be in any script, as in Java's IDL (a letter or an underscore, then letters, digits and underscores).
/// A type may be used before it is declared. An error is an <see cref="AvroSchemaException"/> with the line and
/// column in the IDL file; an error in an imported file names that file.
/// </remarks>
public static class AvroIdl
{
    /// <summary>Reads IDL text. Imports are looked up in <see cref="AvroIdlOptions.ImportDirectories"/>.</summary>
    /// <param name="idl">The IDL text.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The protocol, or the main schema, and the named types the text declares and imports.</returns>
    /// <exception cref="AvroSchemaException">The IDL is not valid, or an import cannot be read.</exception>
    public static AvroIdlFile Parse(string idl, AvroIdlOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(idl);
        return IdlCompiler.Compile(idl, path: null, options ?? AvroIdlOptions.Default);
    }

    /// <summary>
    /// Reads an IDL file. Imports are looked up next to the file that imports them, then in
    /// <see cref="AvroIdlOptions.ImportDirectories"/>.
    /// </summary>
    /// <param name="path">The path of the <c>.avdl</c> file.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The protocol, or the main schema, and the named types the file declares and imports.</returns>
    /// <exception cref="AvroSchemaException">The IDL is not valid, or an import cannot be read.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="FileNotFoundException">There is no such file.</exception>
    public static AvroIdlFile ParseFile(string path, AvroIdlOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        options ??= AvroIdlOptions.Default;
        var fullPath = Path.GetFullPath(path);
        var text = IdlCompiler.ReadFile(fullPath, options) ?? throw new FileNotFoundException($"Could not find the file '{fullPath}'.", fullPath);
        return IdlCompiler.Compile(text, path, options);
    }

    /// <summary>Writes a protocol as IDL: <c>protocol Name { ... }</c>, with its types and then its messages.</summary>
    /// <param name="protocol">The protocol.</param>
    /// <returns>The IDL text, which <see cref="Parse"/> reads as an equal protocol, except for whitespace at the end of a doc.</returns>
    /// <exception cref="AvroSchemaException">IDL can't express part of the protocol; the message names it.</exception>
    public static string Write(AvroProtocol protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        return IdlWriter.Write(protocol);
    }

    /// <summary>Writes a schema as IDL in the schema syntax: <c>schema Name;</c>, then every named type it uses.</summary>
    /// <param name="schema">The schema, which becomes the file's <see cref="AvroIdlFile.MainSchema"/>.</param>
    /// <returns>The IDL text, which <see cref="Parse"/> reads as an equal schema, except for whitespace at the end of a doc.</returns>
    /// <exception cref="AvroSchemaException">IDL can't express part of the schema; the message names it.</exception>
    public static string Write(AvroSchema schema)
    {
        ArgumentNullException.ThrowIfNull(schema);
        return IdlWriter.Write(schema);
    }

    /// <summary>Writes named types as IDL in the schema syntax, without a main schema, each type once.</summary>
    /// <param name="types">The types. Those they use are written too.</param>
    /// <returns>The IDL text, whose <see cref="AvroIdlFile.Types"/> are equal to the types, except for whitespace at the end of a doc.</returns>
    /// <exception cref="AvroSchemaException">IDL can't express part of a type, or two types with one name differ.</exception>
    public static string Write(IEnumerable<NamedSchema> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        return IdlWriter.Write(types);
    }
}

/// <summary>Options for <see cref="AvroIdl"/>.</summary>
public sealed class AvroIdlOptions
{
    /// <summary>Gets the default options.</summary>
    public static AvroIdlOptions Default { get; } = new();

    /// <summary>
    /// Gets the directories an import is looked up in, in order, after the directory of the importing file. Java's
    /// reader looks on the class path there.
    /// </summary>
    public IReadOnlyList<string> ImportDirectories { get; init; } = [];

    /// <summary>
    /// Gets the options for the schemas: <see cref="AvroSchemaParseOptions.ValidateDefaults"/> and
    /// <see cref="AvroSchemaParseOptions.LogicalTypes"/> apply to the IDL, and all of them to imported
    /// <c>.avsc</c> and <c>.avpr</c> files. IDL names follow the IDL rules whatever
    /// <see cref="AvroSchemaParseOptions.ValidateNames"/> says.
    /// </summary>
    public AvroSchemaParseOptions? SchemaOptions { get; init; }

    /// <summary>
    /// Gets a function that reads files instead of the file system: given a full path, it returns the file's text, or
    /// <see langword="null"/> when there is no such file. <see cref="AvroIdl.ParseFile"/> reads the file it is given,
    /// and every import, through it. A source generator, for example, gives the text of its additional files this way.
    /// </summary>
    public Func<string, string?>? ReadFile { get; init; }
}

/// <summary>What an IDL file defines: a protocol, or a main schema, and its named types.</summary>
public sealed class AvroIdlFile
{
    private readonly Dictionary<string, NamedSchema> _byName;

    internal AvroIdlFile(AvroProtocol? protocol, AvroSchema? mainSchema, IReadOnlyList<NamedSchema> types, List<string> warnings)
    {
        Protocol = protocol;
        MainSchema = mainSchema;
        Types = types;
        Warnings = warnings.AsReadOnly();
        _byName = new Dictionary<string, NamedSchema>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            _byName[type.FullName] = type;
        }
    }

    /// <summary>Gets the protocol, when the file declares one (<c>protocol Name { ... }</c>).</summary>
    public AvroProtocol? Protocol { get; }

    /// <summary>Gets the main schema, when the file has the schema syntax and a <c>schema</c> declaration.</summary>
    public AvroSchema? MainSchema { get; }

    /// <summary>
    /// Gets every named type the file declares or imports, in the order they are declared and imported, as Java's
    /// <c>IdlFile</c> lists them. (The protocol's <see cref="AvroProtocol.Types"/> has a type used before its
    /// declaration where it is first used, where its JSON defines it.)
    /// </summary>
    public IReadOnlyList<NamedSchema> Types { get; }

    /// <summary>
    /// Gets the warnings: doc comments (<c>/** ... */</c>) in places where they document nothing, worded as Java's
    /// reader words them. Those of an imported file start with its location.
    /// </summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>Finds a named type by its full name.</summary>
    /// <param name="fullName">The full name, such as <c>org.example.User</c>.</param>
    /// <param name="schema">The type, when found.</param>
    /// <returns>Whether the file declares or imports the type.</returns>
    public bool TryGetType(string fullName, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NamedSchema? schema)
    {
        ArgumentNullException.ThrowIfNull(fullName);
        return _byName.TryGetValue(fullName, out schema);
    }
}
