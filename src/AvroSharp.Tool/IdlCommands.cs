using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Text;
using AvroSharp.Idl;

namespace AvroSharp.Tool;

/// <summary>
/// <c>avrosharp idl</c> and <c>avrosharp idl2schemata</c>: Avro IDL to protocol or schema JSON, as avro-tools' commands of
/// the same names write it.
/// </summary>
internal static class IdlCommands
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static Command CreateIdl(TextReader input, TextWriter output, TextWriter error)
    {
        var inputArgument = InputArgument();
        var outputArgument = new Argument<string?>("output")
        {
            Description = "The file to write the JSON to. Omitted or -, it is printed.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var importDirectories = ImportDirectoryOption();
        var command = new Command(
            "idl",
            "Convert an Avro IDL file (.avdl) to JSON: a protocol (.avpr), or for a file in schema syntax (schema Type;) its main schema (.avsc).");
        command.Arguments.Add(inputArgument);
        command.Arguments.Add(outputArgument);
        command.Options.Add(importDirectories);
        command.SetAction(result =>
        {
            if (!TryParse(result.GetValue(inputArgument)!, result.GetValue(importDirectories), input, error, out var idl))
            {
                return Cli.Failure;
            }

            // As avro-tools: the protocol, else the main schema.
            var json = idl.Protocol?.ToJson(indented: true) ?? idl.MainSchema?.ToJson(indented: true);
            if (json is null)
            {
                Diagnostics.Error(error, "The IDL file declares neither a protocol nor a main schema (schema Type;): use idl2schemata for its named types.");
                return Cli.Failure;
            }

            return Write(result.GetValue(outputArgument), json, output, error);
        });
        return command;
    }

    public static Command CreateIdl2Schemata(TextReader input, TextWriter output, TextWriter error)
    {
        var inputArgument = InputArgument();
        var outputArgument = new Argument<string?>("output")
        {
            Description = "The folder to write a Name.avsc file to for each named type. It is created if it does not exist. Omitted, the current folder.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var importDirectories = ImportDirectoryOption();
        var command = new Command(
            "idl2schemata",
            "Write a schema file (.avsc) for each named type an Avro IDL file (.avdl) defines or imports, named by the type's name.");
        command.Arguments.Add(inputArgument);
        command.Arguments.Add(outputArgument);
        command.Options.Add(importDirectories);
        command.SetAction(result =>
        {
            if (!TryParse(result.GetValue(inputArgument)!, result.GetValue(importDirectories), input, error, out var idl))
            {
                return Cli.Failure;
            }

            var folder = result.GetValue(outputArgument) ?? ".";
            return WriteSchemata(idl, folder, output, error);
        });
        return command;
    }

    private static Argument<string> InputArgument()
    {
        var argument = new Argument<string>("input") { Description = "The Avro IDL file (.avdl), or - to read it from standard input." };
        argument.Validators.Add(result => InputFiles.RejectOptionLikeInputs(result, allowStandardInput: true));
        return argument;
    }

    private static Option<string[]> ImportDirectoryOption() => new("--import-dir", "-I")
    {
        Description = "A folder to look for imported files in when they are not found next to the file that imports them. Repeat the option for several.",
        AllowMultipleArgumentsPerToken = false,
    };

    private static bool TryParse(string path, string[]? importDirectories, TextReader input, TextWriter error, out AvroIdlFile idl)
    {
        var options = new AvroIdlOptions { ImportDirectories = importDirectories ?? [] };
        var name = string.Equals(path, "-", StringComparison.Ordinal) ? "<stdin>" : path;
        try
        {
            idl = string.Equals(path, "-", StringComparison.Ordinal) ? AvroIdl.Parse(input.ReadToEnd(), options) : AvroIdl.ParseFile(path, options);
        }
        catch (AvroSchemaException ex)
        {
            Diagnostics.SchemaError(error, name, ex);
            idl = null!;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Error(error, $"Cannot read '{path}': {ex.Message}");
            idl = null!;
            return false;
        }

        foreach (var warning in idl.Warnings)
        {
            Diagnostics.Warning(error, name, Diagnostics.IdlWarning, warning);
        }

        return true;
    }

    /// <summary>Writes a command's text to a file, or to the output without a path or for <c>-</c>.</summary>
    public static int Write(string? path, string text, TextWriter output, TextWriter error)
    {
        if (path is null || string.Equals(path, "-", StringComparison.Ordinal))
        {
            output.WriteLine(text.TrimEnd('\n'));
            return Cli.Success;
        }

        try
        {
            File.WriteAllText(path, text.TrimEnd('\n') + "\n", s_utf8);
            return Cli.Success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Error(error, $"Cannot write '{path}': {ex.Message}");
            return Cli.Failure;
        }
    }

    // One file per named type, named by its name without the namespace, as avro-tools does; two types with one name
    // would overwrite each other's file, so that is an error.
    private static int WriteSchemata(AvroIdlFile idl, string folder, TextWriter output, TextWriter error)
    {
        var byFile = new Dictionary<string, Schemas.NamedSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in idl.Types)
        {
            var file = type.Name.Name + ".avsc";
            if (byFile.TryGetValue(file, out var other))
            {
                Diagnostics.Error(error, $"The types '{other.FullName}' and '{type.FullName}' would both be written to {file}. No files written.");
                return Cli.Failure;
            }

            byFile.Add(file, type);
        }

        try
        {
            Directory.CreateDirectory(folder);
            foreach (var (file, type) in byFile)
            {
                File.WriteAllText(Path.Join(folder, file), type.ToJson(indented: true) + "\n", s_utf8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Error(error, $"Cannot write to '{folder}': {ex.Message}");
            return Cli.Failure;
        }

        output.WriteLine($"Wrote {byFile.Count} schema file(s) to {folder}.");
        return Cli.Success;
    }
}
