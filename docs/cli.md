# The avrosharp command-line tool

`avrosharp` ([AvroSharp.Tool](https://www.nuget.org/packages/AvroSharp.Tool)) generates C# from Avro schema files, prints schemas' canonical forms and fingerprints, checks schema compatibility, works with container files (JSON and text to and from Avro, concatenation, sampling, recompression, random data and repair), and converts single binary-encoded values, such as Kafka messages, to and from JSON. It is a `dotnet tool`, like Apache.Avro's `avrogen`, and runs on .NET 8 or later.

On this page:
- [Install](#install)
- [gen: C# from schema files](#gen-c-from-schema-files)
- [schema canonical](#schema-canonical)
- [schema fingerprint](#schema-fingerprint)
- [schema compat](#schema-compat)
- [schema toidl](#schema-toidl)
- [file: container files](#file-container-files)
- [datum: values without a container](#datum-values-without-a-container)
- [Errors and exit codes](#errors-and-exit-codes)
- [In a build or CI](#in-a-build-or-ci)
- [Coming from avrogen](#coming-from-avrogen)

## Install

```shell
dotnet tool install --global AvroSharp.Tool
avrosharp --help
```

Or per repository, in a tool manifest, so everyone uses the same version:

```shell
dotnet new tool-manifest            # once per repository
dotnet tool install AvroSharp.Tool
dotnet tool run avrosharp --help    # or: dotnet avrosharp --help
```

With the .NET 10 SDK, `dnx` runs it once without installing it:

```shell
dnx AvroSharp.Tool gen schemas/ -o Generated/
```

Every command has `--help`: `avrosharp gen --help`, `avrosharp schema fingerprint --help`.

## gen: C# from schema files

```shell
avrosharp gen <inputs>... --output <folder> [options]
```

`gen` writes the same code as the [AvroSharp.Generators source generator](code-generation.md), which needs no tool at all. Use the tool when the generated code should be checked in, reviewed, or built by something other than MSBuild, or by an SDK older than .NET 10. The project that compiles the code references the [AvroSharp](https://www.nuget.org/packages/AvroSharp) package.

**Inputs** are schema files (`.avsc`), Avro IDL files (`.avdl`) and protocol files (`.avpr`), or folders searched with their subfolders for them. All of them are parsed together, so a schema may use named types that another file defines, in any order, including the types of IDL and protocol files. An IDL file's imports are read next to it; a protocol's messages get no code:

```shell
avrosharp gen schemas/ -o Generated/
avrosharp gen common.avsc orders/order.avsc orders/refund.avsc -o Generated/
```

**Output** is one `.g.cs` file per named type, in folders for its C# namespace (the Avro namespace, unless `-m` maps it):

```text
Generated/com/example/events/Order.g.cs
Generated/com/example/events/Status.g.cs
```

With `--flat`, all files go into the output folder, named by full name (`Generated/com.example.events.Order.g.cs`). Other files in the output folder are left alone.

**Options**, which match the [generator's MSBuild properties](code-generation.md#msbuild-properties) and set the [`CodeGenOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.CodeGen.CodeGenOptions.html) of the same name:

| Option | Meaning |
|---|---|
| `-o`, `--output <folder>` | Where the files go (required). Created if it doesn't exist. |
| `--flat` | All files in the output folder, named by the type's full name, instead of namespace folders. |
| `-n`, `--namespace <name>` | The C# namespace for types that have no Avro namespace. Without it they go in the global namespace. |
| `-m`, `--namespace-map <avro:csharp>` | Another C# namespace for an Avro namespace and the namespaces under it, as avrogen's `--namespace a:b`. Repeatable; the longest match wins. Only the C# namespace changes, not the schema. Not with `--apache-compatible`. |
| `--type-override <avro=csharp>` | Use an existing C# type for a record instead of generating it, such as `--type-override com.acme.Address=Acme.Contracts.Address`. Neither the record nor the types only it uses are generated. The type needs the static `Schema`, `Write` and `Read` of `IAvroSerializable<T>`, which generated and `[AvroSerializable]` types have, and the record's canonical form, checked at run time. Repeatable. Not with `--apache-compatible`. See [type overrides](code-generation.md#existing-types-for-records-type-overrides). |
| `--logical-type-converter <name=Converter:ValueType[:struct][:from=Type]>` | Generate every value of a logical type as `ValueType`, through `Converter`, a struct that implements `IAvroConverter<ValueType, Type>`, such as `--logical-type-converter iso-country=Acme.CountryConverter:Acme.Country`. Add `:struct` when `ValueType` is a value type, so that a union with `null` makes it `ValueType?`. `Type` is the logical type's built-in .NET type, or its underlying type when it has none; `:from=` names the underlying type instead, such as `from=long` for `timestamp-micros`. Repeatable. Not with `--apache-compatible`. See [converters for logical types](code-generation.md#converters-for-logical-types). |
| `--converter <Converter:ValueType[:struct][:from=Type]>` | A converter that the schemas name with `"avrosharp.converter"`, and its value type, such as `--converter Acme.MoneyConverter:Acme.Money:struct`. `:struct` and `:from=` as for `--logical-type-converter`. A converter the schemas name that isn't given is an error. Repeatable. Not with `--apache-compatible`. |
| `--logical-types native\|raw\|extended` | `native` (default): .NET types for logical types (`DateOnly`, `DateTimeOffset`, `Guid`, `decimal`…). `raw`: their underlying Avro types. `extended`: `native`, plus `AvroDecimal`, `AvroDuration` and `AvroNanoTimestamp` for what .NET's types can't hold (see [the type mapping](code-generation.md#type-mapping)). |
| `--property-names pascal\|avro` | `pascal` (default): PascalCase properties. `avro`: the Avro field names as written, as avrogen does. Defaults to `avro` with `--apache-compatible`. |
| `--apache-compatible` | The types also work with Apache.Avro's `SpecificDatumWriter`/`Reader` and with code written for avrogen classes. The project then needs Apache.Avro. See the [compatibility mode](code-generation.md#migrating-from-avrogen-the-apacheavro-compatibility-mode). |
| `--no-nullable` | No nullable reference type annotations, so the code compiles as C# 7.3 (netstandard2.0 and .NET Framework projects). |
| `--no-date-only` | For targets without `DateOnly` and `TimeOnly`: `date` becomes `DateTime`, and `time-*` `TimeSpan`. |
| `--required-members` | Fields without a schema default become `required` members, on .NET 7 and later with C# 11 or later. |
| `--type-kind class\|record` | `class` (default), or `record`: C# record classes, with value equality (C# 9 or later). |
| `--accessibility public\|internal` | `public` (default), or `internal` types. A public type may not have a field of an internal one. |
| `--unsealed` | Records and fixed types are not `sealed`, so they can be derived from. |
| `--collection-type list\|array\|readonlylist` | Avro arrays as `List<T>` (default), `T[]` or `IReadOnlyList<T>`. Not with `--apache-compatible`. |
| `--union-types object\|struct\|union` | Unions with more than one branch besides `null` as `object?` (default), as a struct generated in the record with a case for each branch (see [union structs](code-generation.md#union-structs)), or as that struct made a C# 15 union type (see [C# union types](code-generation.md#c-union-types)). `--apache-compatible` keeps `object?`. |
| `--write-block-sizes` | The serializers write each array and map with its size in bytes, so readers whose schema leaves it out skip it without decoding it. Writing costs a copy of each array's encoding. C# 8 or later. |
| `--language-version <n>` | The major C# version the code may use (7 or later, default 14). 7 means C# 7.2 or later, and implies `--no-nullable`. With 11 or later, .NET 8+ targets also get [`IAvroSerializable<T>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSerializable-1.html). |

Examples:

```shell
# Avro namespaces com.acme and com.acme.* become Acme.Events and Acme.Events.*
avrosharp gen schemas/ -o Generated/ -m com.acme:Acme.Events

# For a netstandard2.0 library on C# 7.3
avrosharp gen schemas/ -o Generated/ --no-nullable --no-date-only --language-version 7

# Replacing avrogen output in an existing Apache.Avro project
avrosharp gen schemas/ -o Generated/ --apache-compatible
```

**Nothing is written if any schema is invalid**, so a failed run never leaves a half-updated folder. A property renamed to avoid a clash is reported as `info AVROGEN005`, and a doc comment out of place in an IDL file as `warning AVROGEN007`.

## idl and idl2schemata: Avro IDL to JSON

```shell
avrosharp idl service.avdl service.avpr          # the protocol; printed when no output is given
avrosharp idl event.avdl                          # a file in schema syntax (schema Event;) gives its main schema
cat service.avdl | avrosharp idl -
avrosharp idl2schemata service.avdl schemas/      # schemas/Order.avsc, schemas/Status.avsc, ...
```

As avro-tools' `idl` and `idl2schemata`, from [AvroSharp.Idl](https://github.com/AvroSharp/AvroSharp/tree/main/src/AvroSharp.Idl), which reads IDL as Java's IDL reader does. `idl` writes the protocol, or the main schema of a file in the schema syntax. `idl2schemata` writes a file for each named type the IDL file declares or imports, named by the type's name without its namespace (an error if two types share one); each file defines every type it uses. Imports are looked up next to the importing file, then in each `--import-dir` (`-I`) folder, where avro-tools looks on its class path. Errors are reported as `path(line,column): error AVROGEN001: message`.

## schema canonical

Prints a schema's [Parsing Canonical Form](https://avro.apache.org/docs/1.12.0/specification/#parsing-canonical-form-for-schemas): the form that fingerprints are computed from, and that tells whether two schemas are the same for reading. It is the schema's [`CanonicalForm`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchema.CanonicalForm.html).

```shell
avrosharp schema canonical user.avsc
cat user.avsc | avrosharp schema canonical -
```

## schema fingerprint

Prints a fingerprint of the canonical form, as [`SchemaFingerprint`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.SchemaFingerprint.html) computes it.

```shell
avrosharp schema fingerprint user.avsc                                # CRC-64-AVRO, as hex bytes
avrosharp schema fingerprint user.avsc --format decimal               # as Java's SchemaNormalization.parsingFingerprint64 returns it
avrosharp schema fingerprint user.avsc --algorithm sha256 --format base64
```

| Option | Values |
|---|---|
| `-a`, `--algorithm` | `crc64` (default): the 64-bit CRC-64-AVRO (Rabin) fingerprint that single-object encoding and schema stores use. `md5`, `sha256`: those digests of the canonical form. |
| `-f`, `--format` | `hex` (default): the bytes as Avro writes them (CRC-64 little-endian, as in single-object encoding). `base64`: the same bytes. `decimal`: the CRC-64 as a signed 64-bit number, as Java prints it (with `crc64` only). |

**`schema canonical` and `schema fingerprint`** take several files or folders, and then print one `path: result` line each. A schema that uses types from other files names those files with `-r`/`--reference`, which are parsed but not printed:

```shell
avrosharp schema fingerprint orders/ -r common.avsc
```

## schema compat

Checks whether data written with one schema can be read with another, and prints every reason it can't, one line each with its path into the data. The writer's schema comes first:

```shell
avrosharp schema compat v1.avsc v2.avsc
```

```text
Incompatible.
  $.note: The reader's field 'shop.Order.note' is not in the writer's record shop.Order and has no default value.
```

With `--level` (`-l`), the last schema is a new version, and the others are earlier versions, oldest first. The levels are Confluent Schema Registry's:
- `backward`: the new schema reads the latest earlier version's data;
- `forward`: the latest earlier version reads the new schema's data;
- `full`: both;
- each with a `-transitive` version, which checks every earlier version.

```shell
avrosharp schema compat --level backward-transitive v1.avsc v2.avsc v3.avsc
```

The options:
- `--json` prints the result as JSON (below);
- `--warnings-as-errors` (or `--strict`) fails on warnings: differences that the specification allows but that can change the values read, such as a decimal's scale. The verdict stays what it is;
- `--allow-partial` passes when only some values can't be read: an enum symbol, or a union branch, that the reader lacks;
- `-r` names files that define shared named types.

The check is [`AvroSchemaCompatibility`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchemaCompatibility.html), the same as in code ([Schema evolution](getting-started/schema-evolution.md#every-reason-with-where-it-is)).

The JSON output, for scripts:
- `formatVersion` is 1. A change that would break a script that parses it gets a new number; new properties may be added without one.
- Two schemas give `writer`, `reader`, `verdict` (`compatible`, `partial` or `incompatible`), `compatible` (whether the check passes, after the options), `incompatibilities` and `warnings`.
- Each issue has `kind` (camelCase, such as `missingDefault` or `decimalChanged`), `path`, `message`, and `otherPaths` when the same issue is at other paths too.
- With `--level`, there are `level`, `schema` (the new version), `verdict`, `compatible`, and `checks`. Each check has `previous` (the earlier version's file), `index` (its position, from 0), `direction` (`backward` or `forward`) and that pair's result.

## schema toidl

Writes schemas or a protocol as Avro IDL, the other way from `idl`:

```shell
avrosharp schema toidl event.avsc -o event.avdl       # schema Event; and every type it uses
avrosharp schema toidl service.avpr -o service.avdl   # protocol Service { ... }
avrosharp schema toidl schemas/ -o types.avdl         # several schemas: one IDL file with all their named types
avrosharp schema toidl order.avsc -r common.avsc      # printed; common.avsc defines types order.avsc uses
```

Reading the file back gives the same schema or protocol; the tool checks this before it writes the file. The only change is whitespace at the end of a doc. What IDL can't express is an error that names it, such as a doc that contains `*/`, a property name with a space, or an annotated response type (`{"type": "long", "logicalType": "timestamp-micros"}`) of a message. It is [`AvroIdl.Write`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Idl.AvroIdl.Write.html) of [AvroSharp.Idl](https://github.com/AvroSharp/AvroSharp/tree/main/src/AvroSharp.Idl#writing-idl) in code.

## file: container files

The `file` commands work with Avro object container files (`.avro`), as Apache Avro Java's avro-tools does. They read every codec of the specification, and `-` as a file means standard input; `-o -` writes to standard output.

| Command | What it does |
|---|---|
| `file tojson <file>` | Prints the values in the Avro JSON encoding, one per line, as avro-tools prints them. `--pretty` indents each value; `--reader-schema s.avsc` resolves them to another schema version; `--fields` and `--filter` [choose fields and values](#fields-and-filters). |
| `file fromjson <json> -s s.avsc -o out.avro` | Writes JSON values (as `tojson` prints them, one after another) to a file. |
| `file tocsv <file>` | Writes the records as [CSV](#csv), to standard output or `-o out.csv`; also with `--fields` and `--filter`. |
| `file fromcsv <csv> -s s.avsc -o out.avro` | Writes the rows of a [CSV](#csv) file as records. |
| `file totext <file>` | Writes the values of a file whose schema is `"bytes"` as lines: each value's bytes as they are, then the platform's line separator, as avro-tools does. `-o out.txt` writes a file instead of standard output. |
| `file fromtext <text> -o out.avro` | Writes each line of a text file as a `"bytes"` value. A line ends at `\n`, `\r` or `\r\n`, which are not kept. Unlike avro-tools, which drops it, a last line without a line end is written too. |
| `file getschema <file>` | Prints the file's schema. |
| `file getmeta <file>` | Prints the header metadata, one `key<TAB>value` line per entry; `--key k` prints one value. |
| `file count <file>...` | Prints the number of objects, from the blocks' counts, without decoding them; with `--filter`, the number that match. |
| `file cat <file>... -o out.avro` | Writes the files' objects to one file. `--offset n` skips objects first, and `--limit n` stops after that many. `--samplerate r` (0 to 1) writes that share of them, spread evenly, as avro-tools picks them: the first after the offset, then one each time the rate adds up to a whole one, so `0.5` writes the 1st, 2nd, 4th, 6th... and `0` only the first. `--limit` counts the objects written. `--filter` comes before all three, and `--fields` writes only those fields. |
| `file concat <file>... -o out.avro` | Concatenates files of one schema block by block, without decoding: blocks of the first file's codec are copied byte for byte, and other blocks are recompressed. The output has the first file's codec and metadata. |
| `file recodec <file> -c zstandard -o out.avro` | Writes the blocks with another codec, keeping the metadata. |
| `file random -s s.avsc -n 1000 -o out.avro` | Writes random objects of a schema ([`AvroRandomData`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.AvroRandomData.html)); `--seed` repeats them. |
| `file repair <file> -o out.avro` | Copies the blocks of a damaged file that read whole, skipping the rest up to the next sync marker, and reports what it kept and skipped. |

The commands that write files take `-c`/`--codec` (`null`, `deflate`, `snappy`, `zstandard` or `zstd`, `bzip2`, `xz`) and `-l`/`--level`. `fromjson`, `fromcsv`, `fromtext`, `recodec` and `random` write `null` by default, and `cat` the first file's codec. Each codec has its own default level; unlike avro-tools, `xz` needs no `--level`.

```shell
avrosharp file tojson events.avro | head
avrosharp file recodec events.avro --codec zstandard -o events.zst.avro
avrosharp file concat 2026-11-*.avro -o november.avro
avrosharp file random --schema order.avsc --count 10000 --seed 1 -o orders.avro
avrosharp file cat events.avro --samplerate 0.01 -o sample.avro       # about 1 in 100
avrosharp file fromtext access.log -c zstd -o access.avro
```

The files `fromjson`, `cat`, `concat`, `recodec`, `random` and `repair` write are read by Java's avro-tools 1.12.2. Its `tojson` prints the same text as `file tojson`, but for bytes and fixed values: Java writes their characters as they are, and AvroSharp escapes those outside ASCII (`ÿ`). Both read back as the same values.

### Fields and filters

```shell
avrosharp file tojson orders.avro --fields id,customer.name
avrosharp file count orders.avro --filter "status == 'PAID' and total >= 100"
avrosharp file cat orders.avro --filter "created >= '2026-12-01' and customer != null" -o december.avro
```

`--fields` (on `tojson`, `tocsv` and `cat`) keeps only the fields it names, in its order. A path such as `customer.name` goes into nested records, also those that may be null and those in arrays and maps. The other fields are skipped, not decoded. The file `cat` writes has a schema of those fields: the records keep their names, docs and properties. A record that is needed in two forms, such as `billing.city,shipping.zip` of one `Address`, becomes a type for each, the second named `Address_2` with `Address` as its alias. A field of which only a part is kept loses its default.

`--filter` (on `tojson`, `tocsv`, `cat` and `count`) keeps the objects for which it holds. It is a small language of comparisons, not code:
- **Comparisons:** `==`, `!=`, `<`, `<=`, `>`, `>=`, and `contains` and `startswith` for strings, with the field on the left. A boolean field can stand alone.
- **Joined** with `and`, `or`, `not` and parentheses; `and` goes before `or`.
- **Literals:** numbers, `'strings'` or `"strings"` (a quote inside is written twice), `true`, `false` and `null`. Enums compare with their symbols, dates and times with ISO 8601 text (`'2026-12-24'`, `'2026-12-24T18:00:00Z'`) or their number, and decimals with numbers.
- **Null:** a null field equals only `null`. Every other comparison with it is false, except `!=`, which is true.
- **Paths** go through nested records, not into arrays, maps or unions of several types; those can only be compared with `null`. A field whose name is a word of the language goes in backticks: `` `not` == 1 ``.

A misspelt field, a symbol the enum doesn't have or a literal of another type is an error before anything is read.

### CSV

```shell
avrosharp file tocsv orders.avro --fields id,customer.name,total -o orders.csv
avrosharp file fromcsv orders.csv --schema order.avsc -c zstd -o orders.avro
```

`tocsv` writes UTF-8 with a header line (unless `--no-header`) and a column for each field, or for each of `--fields`; `fromcsv` reads it back to the same values:

| Value | Cell |
|---|---|
| `null` | Empty. An empty string is `""`. Programs that save CSV often drop those quotes, and the string is then read as null, or as an empty string where null isn't allowed. |
| string, enum, number, boolean | As it is, in quotes when it has a comma, a quote, a line end, or a space at an end. |
| date, time, timestamp | ISO 8601: `2026-12-24`, `18:00:00.000`, `2026-12-24T18:00:00.000Z` (local timestamps without the `Z`). `fromcsv` also takes other offsets, no seconds, and the plain number. A value outside the years 1 to 9999 is written as its number. |
| decimal, uuid | `12.50`, `123e4567-e89b-12d3-a456-426614174000`. |
| bytes, fixed | A character for each byte, as in Avro's JSON. |
| array, map, record, union of several types | Its Avro JSON. For a value inside a record, use `--fields customer.name`. |

`fromcsv` matches the header's names to the schema's fields, in any order. A field without a column gets its default; one without a default, or a column that isn't a field, is an error. With `--no-header`, the columns are the schema's fields in order. An error names the line and the column, and then no file is written.

**Compared with Python's `avro cat` and `avro write`:** Python's `--filter` is Python code, this one isn't; `--fields` there takes top-level fields only; its CSV has no header unless `--header` is given.

## datum: values without a container

The `datum` commands convert values in the Avro binary encoding that aren't in a container file, such as a Kafka message's payload or a file of single-object encoded messages, to and from the Avro JSON encoding. They are avro-tools' `fragtojson` and `jsontofrag`, and use [`GenericDatumReader`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.GenericDatumReader.html), `GenericDatumWriter`, and their JSON counterparts.

```shell
avrosharp datum tojson payload.bin --schema user.avsc                          # as avro-tools fragtojson --no-pretty
avrosharp datum tojson message.bin --schema user.avsc --framing confluent --pretty
avrosharp datum fromjson user.json --schema-json '"string"' -o payload.bin       # as avro-tools jsontofrag
avrosharp datum fromjson user.json --schema user.avsc --framing confluent --schema-id 42 > message.bin
```

| Command | What it does |
|---|---|
| `datum tojson <input> -s s.avsc` | Reads binary values one after another until the input ends, and prints each in the Avro JSON encoding on a line. `--pretty` indents them (avro-tools' `fragtojson` indents unless `--no-pretty` is given). |
| `datum fromjson <json> -s s.avsc` | Reads JSON values one after another, and writes each in the binary encoding, back to back, to standard output or to `-o file`. |

| Option | Meaning |
|---|---|
| `-s`, `--schema <file>` | The schema file. |
| `--schema-json <json>` | The schema itself, as avro-tools' inline schema argument. One of `--schema` and `--schema-json` is required. |
| `-f`, `--framing none\|single-object\|confluent` | The header before each value. `none` (default): values back to back. `single-object`: [single-object encoding](https://avro.apache.org/docs/1.12.0/specification/#single-object-encoding)'s `C3 01` and the schema's 8-byte CRC-64 fingerprint ([`AvroMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroMessage.html)); `tojson` fails when the fingerprint isn't the schema's. `confluent`: Confluent Schema Registry's zero byte and 4-byte big-endian schema ID ([`AvroRegistryFraming.Confluent`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroRegistryFraming.html)); `tojson` skips the ID without checking it. |
| `--schema-id <id>` | `fromjson`: the ID that `--framing confluent` writes (required with it). |

Data that ends inside a value or header, or that the schema can't read, fails with the number of the value (or message) and the byte it starts at, such as `error: Value 2 (at byte 5): Unexpected end of Avro data...`. An empty input has no values: `tojson` prints nothing, where avro-tools prints an empty line. The input is read whole before it is converted.

## migrate: from avrogen's classes to the source generator

`migrate` moves a project from avrogen's checked-in classes to the [source generator](code-generation.md) in the [Apache.Avro compatibility mode](code-generation.md#migrating-from-avrogen-the-apacheavro-compatibility-mode). That is the second step of [migrating from Apache.Avro](migrating-from-apache-avro.md#the-plan): code written for the classes compiles unchanged, and Apache.Avro's `SpecificDatumWriter<T>` and `SpecificDatumReader<T>` still take them.

```shell
avrosharp migrate src/Orders/Orders.csproj --dry-run    # print the changes
avrosharp migrate src/Orders/Orders.csproj              # make them
avrosharp migrate --schemas ../contracts                # the schemas avrogen read are elsewhere
```

What it changes:

- **The project file:**
  - a `PackageReference` to `AvroSharp.Generators`, at the tool's version (with central package management, a `PackageVersion` in `Directory.Packages.props` instead);
  - `AvroSharpApacheCompatible`;
  - an `AdditionalFiles` item for each folder of `.avsc` files;
  - a `PackageReference` to `Apache.Avro.Tools` is removed.
- **avrogen's classes:** each `.cs` file whose header says it was generated by avrogen is deleted when every type it declares is a type of the schema files, by full name, so that the generator writes it instead. A file that declares another name, for example because avrogen ran with `--namespace`, is kept with warning AVROMIG101. Generate those with `--namespace-map` (`AvroSharpNamespaceMap`) instead, then delete them by hand.

| Option | Meaning |
|---|---|
| `<project>` | The project file, or a folder with one. Defaults to the current folder. |
| `--schemas <folder>` | A folder of the `.avsc` files avrogen was run on, when they are not under the project's folder. Repeatable. |
| `--dry-run` | Prints the changes without making them. |

The project file keeps its layout, indentation and line breaks. An `Exec` task that runs avrogen is reported (AVROMIG100), not removed. Then build: the [AvroSharp.Migration](https://www.nuget.org/packages/AvroSharp.Migration) analyzers take over the call sites.

## Errors and exit codes

Schema errors are reported in the compiler's format, `path(line,column): error AVROGEN001: message`, so editors and CI logs link them to the schema. The `file` and `datum` commands report theirs as `error: message`. A file a command writes appears only when it succeeds: an existing file is replaced then, and left as it was when the command fails.

| Exit code | Meaning |
|---|---|
| 0 | Success; for `schema compat`, compatible. |
| 1 | The command failed: an invalid schema, a missing file, or output that could not be written. |
| 2 | The command line is not valid: an unknown command or option, or a missing or invalid argument. |
| 3 | `schema compat`: partially compatible. The reader can be created, but some values can't be read. |
| 4 | `schema compat`: incompatible, or warnings with `--warnings-as-errors`. |

Errors go to standard error; results and informational messages go to standard output, except that `file repair` reports what it kept, and `file random` the seed it chose, on standard error, so standard output can carry the file (`-o -`). The `file` commands read their inputs once, from start to end, so an input can be `-` (a pipe): `fromjson` holds one JSON value at a time, `repair` one block, and the others what the reader buffers. `datum tojson` reads its input whole, and `datum fromjson` one JSON value at a time.

## In a build or CI

To check in generated code and keep it in step with the schemas, regenerate in CI and fail when anything changed:

```shell
dotnet tool restore
dotnet avrosharp gen schemas/ -o src/Generated/
git diff --exit-code src/Generated/
```

To compare schemas across services, compare fingerprints:

```shell
test "$(avrosharp schema fingerprint a.avsc)" = "$(avrosharp schema fingerprint b.avsc)"
```

## Coming from avrogen

| avrogen | avrosharp |
|---|---|
| `avrogen -s schema.avsc out/` | `avrosharp gen schema.avsc -o out/` |
| `avrogen -p protocol.avpr out/` | `avrosharp gen protocol.avpr -o out/` (types only; no RPC interface) |
| `avro-tools idl` + `avrogen` | `avrosharp gen service.avdl -o out/` |
| `--namespace a:b` | `-m a:b` (or `--namespace-map a:b`) |
| classes for Apache.Avro | the same with `--apache-compatible`; without it, classes for AvroSharp |
| checked-in avrogen classes | `avrosharp migrate`: the source generator in the compatibility mode instead ([migrate](#migrate-from-avrogens-classes-to-the-source-generator)) |

[AvroSharp and Apache.Avro](apache-avro.md) covers moving a codebase over.
