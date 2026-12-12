# AvroSharp.Migration

Analyzers and code fixes that move code from Apache.Avro (the `Apache.Avro` NuGet package) to [AvroSharp](https://github.com/AvroSharp/AvroSharp). They do the mechanical part of the [migration guide](https://avrosharp.github.io/AvroSharp/docs/migrating-from-apache-avro.html). Visual Studio and Rider show them as lightbulbs, with "fix all in solution", and `dotnet format analyzers` applies them from the command line.

**[Migration guide](https://avrosharp.github.io/AvroSharp/docs/migrating-from-apache-avro.html)** · **[Documentation](https://avrosharp.github.io/AvroSharp/)**

## Rules

The rules report only in projects that reference both Apache.Avro and AvroSharp. They are information (`Info`), so they don't fail the build.

| Rule | Finds | Becomes |
|---|---|---|
| AVROMIG001 | `Schema.Parse(json)` | `AvroSchema.Parse(json)`. A cast to `RecordSchema` (or another schema type) and the declared type it is assigned to become AvroSharp's types too. |
| AVROMIG002 | `SchemaNormalization.ParsingFingerprint64(schema)` | `schema.Fingerprint64`: the same number. |
| AVROMIG003 | `SpecificDatumWriter<T>.Write(value, new BinaryEncoder(stream))`, for a `T` that AvroSharp generates | `var avroBytes = value.ToAvroBytes();` and `stream.Write(avroBytes, 0, avroBytes.Length);`: the same bytes. |
| AVROMIG004 | `SpecificDatumReader<T>.Read(null, new BinaryDecoder(new MemoryStream(bytes)))`, for a `T` that AvroSharp generates, read with its own schema | `T.FromAvroBytes(bytes)` |
| AVROMIG005 | `DataFileWriter<T>.OpenWriter(new SpecificDatumWriter<T>(T._SCHEMA), stream[, codec][, leaveOpen])`, for a generated `T`, in a local used only for `Append`, `Flush`, `Sync`, `Close` and `Dispose` | `AvroFileWriter.Create<T>(stream, T.AvroSharpSchema, T.Write[, new AvroFileWriterOptions { Codec = ..., LeaveOpen = ... }])`, with `Append` → `Write` and `Close` → `Dispose`. The null and deflate codecs only: the others are in AvroSharp.Codecs. |
| AVROMIG006 | `DataFileReader<T>.OpenReader(...)`, for a generated `T` | Reported only: `AvroFileReader.Open` and `ReadAll()` replace it and its `HasNext`/`Next` loop. |

A call that isn't in one of these shapes keeps its diagnostic, without a fix, and the guide covers it. Examples are an encoder in a variable, or a reader created with another writer schema, which resolves and needs `T.FromAvroBytes(bytes, writerSchema)` with an `AvroSchema`. The fixes leave the writer and reader variables in place, unused.

Generated types are those of the [source generator](https://www.nuget.org/packages/AvroSharp.Generators) in the Apache.Avro compatibility mode (`AvroSharpApacheCompatible`), which replaces avrogen's classes without code changes. That is the guide's second step, and the one these fixes start from.

## Applying them

```shell
dotnet add package AvroSharp.Migration
dotnet format analyzers --diagnostics AVROMIG001 --severity info
dotnet format analyzers --diagnostics AVROMIG002 --severity info
dotnet format analyzers --diagnostics AVROMIG003 --severity info
dotnet format analyzers --diagnostics AVROMIG004 --severity info
dotnet format analyzers --diagnostics AVROMIG005 --severity info
```

Run one rule at a time. Given several, `dotnet format` applies them one after another but finds the code to fix only once, before the first. A rule whose code an earlier rule moved is then skipped ("didn't return a Fix All action"). Running the same command again also finishes the job.

The analyzers load in the .NET 8 SDK and Visual Studio 2022 17.8 or later. The package is a development dependency: nothing of it ships with your application. Remove it once the migration is done.
