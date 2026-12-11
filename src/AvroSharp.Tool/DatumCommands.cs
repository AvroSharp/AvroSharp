using System;
using System.CommandLine;

namespace AvroSharp.Tool;

/// <summary>
/// <c>avrosharp datum tojson|fromjson</c>: one value in the Avro binary encoding, without a container file, to and from
/// the Avro JSON encoding, as avro-tools fragtojson and jsontofrag do. The work is in <see cref="FileActions"/>.
/// </summary>
internal static class DatumCommands
{
    public static Command Create(ToolConsole console)
    {
        var actions = new FileActions(console);
        var command = new Command(
            "datum",
            "Convert values in the Avro binary encoding, without a container file (a Kafka message, a single-object encoded message), to and from the Avro JSON encoding, as avro-tools fragtojson and jsontofrag do.");
        command.Subcommands.Add(ToJson(actions));
        command.Subcommands.Add(FromJson(actions));
        return command;
    }

    private static Command ToJson(FileActions actions)
    {
        var input = new Argument<string>("input") { Description = "The binary data: values one after another, or messages with --framing. A file, or - for standard input." };
        input.Validators.Add(result => InputFiles.RejectOptionLikeInputs(result, allowStandardInput: true));
        var schema = new DatumSchemaOptions();
        var pretty = new Option<bool>("--pretty", "-p") { Description = "Indent each value, instead of one value per line." };
        var framing = FramingOption("The header each value starts with, which is checked and skipped: none (the default), single-object (C3 01 and the schema's CRC-64 fingerprint, which must be --schema's), or confluent (a zero byte and a 4-byte schema ID, which isn't checked).");
        var command = new Command(
            "tojson",
            "Print values in the Avro binary encoding in the Avro JSON encoding, one per line, as avro-tools fragtojson does (which indents them unless --no-pretty is given).");
        command.Arguments.Add(input);
        schema.AddTo(command);
        command.Options.Add(pretty);
        command.Options.Add(framing);
        command.SetAction(result => actions.DatumToJson(result.GetValue(input)!, schema.Get(result), result.GetValue(pretty), FileActions.ParseFraming(result.GetValue(framing)!)));
        return command;
    }

    private static Command FromJson(FileActions actions)
    {
        var json = new Argument<string>("json") { Description = "A file of JSON values in the Avro JSON encoding, one after another, or - for standard input." };
        json.Validators.Add(result => InputFiles.RejectOptionLikeInputs(result, allowStandardInput: true));
        var schema = new DatumSchemaOptions();
        var framing = FramingOption("The header written before each value: none (the default), single-object (C3 01 and the schema's CRC-64 fingerprint), or confluent (a zero byte and the 4-byte --schema-id).");
        var schemaId = new Option<int?>("--schema-id") { Description = "The schema registry ID that --framing confluent writes." };
        var output = new Option<string>("--output", "-o")
        {
            Description = "The file to write, or - for standard output (the default).",
            DefaultValueFactory = _ => FileActions.Standard,
        };
        var command = new Command(
            "fromjson",
            "Write JSON values in the Avro JSON encoding in the Avro binary encoding, one after another, without a container file, as avro-tools jsontofrag does.");
        command.Arguments.Add(json);
        schema.AddTo(command);
        command.Options.Add(framing);
        command.Options.Add(schemaId);
        command.Options.Add(output);
        command.Validators.Add(result =>
        {
            // In a validator, an option not on the command line reads as null, not as its default.
            var confluent = string.Equals(result.GetValue(framing), FileActions.ConfluentFraming, StringComparison.Ordinal);
            if (confluent && result.GetValue(schemaId) is null)
            {
                result.AddError("--framing confluent needs --schema-id.");
            }
            else if (!confluent && result.GetValue(schemaId) is not null)
            {
                result.AddError("--schema-id needs --framing confluent.");
            }
        });
        command.SetAction(result => actions.DatumFromJson(result.GetValue(json)!, schema.Get(result), FileActions.ParseFraming(result.GetValue(framing)!), result.GetValue(schemaId), result.GetValue(output)!));
        return command;
    }

    private static Option<string> FramingOption(string description)
    {
        var framing = new Option<string>("--framing", "-f")
        {
            Description = description,
            DefaultValueFactory = _ => FileActions.NoFraming,
        };
        framing.AcceptOnlyFromAmong(FileActions.NoFraming, FileActions.SingleObjectFraming, FileActions.ConfluentFraming);
        return framing;
    }

    /// <summary>The schema: a file with <c>--schema</c>, or the JSON itself with <c>--schema-json</c>.</summary>
    private sealed class DatumSchemaOptions
    {
        private readonly Option<string?> _file = new("--schema", "-s") { Description = "The schema file (.avsc). This or --schema-json is required." };

        private readonly Option<string?> _json = new("--schema-json") { Description = "The schema itself, as JSON, as avro-tools takes an inline schema." };

        public void AddTo(Command command)
        {
            command.Options.Add(_file);
            command.Options.Add(_json);
            command.Validators.Add(result =>
            {
                var (file, json) = (result.GetValue(_file), result.GetValue(_json));
                if (file is null && json is null)
                {
                    result.AddError("Option '--schema' or '--schema-json' is required.");
                }
                else if (file is not null && json is not null)
                {
                    result.AddError("--schema and --schema-json can't both be given.");
                }
            });
        }

        public DatumSchema Get(ParseResult result) => new(result.GetValue(_file), result.GetValue(_json));
    }
}

/// <summary>A schema given on the command line: a file's path, or the JSON itself.</summary>
internal sealed record DatumSchema(string? Path, string? Json);
