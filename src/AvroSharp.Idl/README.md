# AvroSharp.Idl

Avro IDL (`.avdl` files) for [AvroSharp](https://github.com/AvroSharp/AvroSharp), in the [`AvroSharp.Idl`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.html) namespace. It reads IDL as Apache Avro's Java `IdlReader` (1.12) does, and gives AvroSharp's own [`AvroProtocol`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroProtocol.html) and [`AvroSchema`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchema.html) objects. It uses only AvroSharp's public API.

**[Documentation](https://avrosharp.github.io/AvroSharp/)** · [Apache Avro's IDL language](https://avro.apache.org/docs/1.12.0/idl-language/)

## Reading a file

```csharp
using AvroSharp.Idl;
using AvroSharp.Schemas;

var idl = AvroIdl.ParseFile("service.avdl");

AvroProtocol? protocol = idl.Protocol;       // protocol Name { ... }
AvroSchema? main = idl.MainSchema;            // schema ...; (the schema syntax)
IReadOnlyList<NamedSchema> types = idl.Types; // every named type, declared or imported
foreach (var warning in idl.Warnings)         // doc comments that document nothing
{
    Console.WriteLine(warning);
}
```

[`AvroIdl.Parse`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.AvroIdl.Parse.html) reads IDL text instead of a file. [`AvroIdlOptions.ReadFile`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.AvroIdlOptions.ReadFile.html) reads files from somewhere other than the file system.

To generate C# from IDL, pass `.avdl` files to the [AvroSharp.Generators](https://www.nuget.org/packages/AvroSharp.Generators) source generator as `AdditionalFiles`, or to `avrosharp gen`. `avrosharp idl` and `avrosharp idl2schemata` ([AvroSharp.Tool](https://www.nuget.org/packages/AvroSharp.Tool)) write the JSON, as avro-tools does.

## What is read

Both forms of a file: a protocol, and the schema syntax (`namespace`, `schema` and named types without a protocol). In them:

- records, errors, enums (with a default symbol), fixed types, arrays, maps, unions and `T?` (a union with `null`, which goes last when the field's default is not `null`, as in Java);
- the logical type keywords `date`, `time_ms`, `timestamp_ms`, `local_timestamp_ms`, `uuid` and `decimal(p, s)`, and any logical type through annotations: `@logicalType("timestamp-micros") long`;
- annotations (`@name(json)`) on types, fields, messages and the protocol, with `@namespace`, `@aliases` and `@order` where Java takes them;
- doc comments (`/** ... */`), with their indents and leading stars removed as Java removes them, and Java's warnings for doc comments out of place;
- messages with parameters and their defaults, `void`, `oneway` and `throws`;
- imports: `import idl`, `import protocol` (`.avpr`) and `import schema` (`.avsc`), looked up next to the importing file and then in [`AvroIdlOptions.ImportDirectories`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.AvroIdlOptions.ImportDirectories.html) (where Java looks on the class path). Each file is read once; an imported protocol's messages join the importing protocol's;
- names in any script (`record Структура`), and keywords as names in backticks (`` `error` ``);
- types used before they are declared, and records that refer to each other.

An error is an `AvroSchemaException` with the line and column in the IDL file. An error in an imported file starts with the file's location. Defaults are checked against their types, unless [`AvroSchemaParseOptions.ValidateDefaults`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchemaParseOptions.ValidateDefaults.html) is off in [`AvroIdlOptions.SchemaOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.AvroIdlOptions.SchemaOptions.html).

The test suite reads the IDL files of Java's own IdlReader tests and compares the results with the protocols and schemas Java produces for them.

## Differences from Java

- A name is resolved in the enclosing namespace, then in the null namespace, as the JSON parsers do; Java's IDL reader looks only in the enclosing namespace.
- An imported `.avsc` file can use the types of files imported before it, not the types declared in IDL.
- A message's annotations don't stop it from returning a named type. Java's reader reports "Type references may not be annotated" there.
