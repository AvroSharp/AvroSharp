# Code generation: the AvroSharp.Generators source generator

[AvroSharp.Generators](https://www.nuget.org/packages/AvroSharp.Generators) turns Avro schema files (`.avsc`), Avro IDL files (`.avdl`) and protocol files (`.avpr`) into C# types with serializers, while your project builds. The generated code has no reflection or runtime schema lookups, and works with Native AOT and trimming. The [`avrosharp` command-line tool](cli.md) produces the same code outside the build. The generator also writes schemas and serializers for your own C# types marked `[AvroSerializable]` ([below](#from-c-types-avroserializable)); the tool doesn't.

On this page:
- [Set up a project](#set-up-a-project)
- [What is generated](#what-is-generated)
- [Using the generated types](#using-the-generated-types)
- [MSBuild properties](#msbuild-properties)
- [Type mapping](#type-mapping)
- [Schema evolution](#schema-evolution)
- [Migrating from avrogen: the Apache.Avro compatibility mode](#migrating-from-avrogen-the-apacheavro-compatibility-mode)
- [From C# types: `[AvroSerializable]`](#from-c-types-avroserializable)
- [Diagnostics](#diagnostics)
- [Requirements](#requirements)
- [Using the generator from source](#using-the-generator-from-source)

## Set up a project

Reference the package, and pass your schema files to the compiler as `AdditionalFiles`:

```xml
<ItemGroup>
  <PackageReference Include="AvroSharp.Generators" Version="..." />
  <AdditionalFiles Include="Schemas\**\*.avsc" />
</ItemGroup>
```

That is all. The package brings in the [AvroSharp](https://www.nuget.org/packages/AvroSharp) runtime package. The types appear as you edit the schemas; no build step or checked-in code is needed. See [the GeneratorPackage sample](https://github.com/AvroSharp/AvroSharp/tree/main/samples/GeneratorPackage) for a complete project with every setting, and [GeneratedTypes](https://github.com/AvroSharp/AvroSharp/tree/main/samples/GeneratedTypes) for container files and schema evolution.

Schema files may refer to named types that other files define, in any order, and two files may need each other's types: each is parsed with the definitions it needs from the other. A type defined identically in several files, as schema sets written for Apache's tooling often are, is generated once.

### Avro IDL and protocol files

`.avdl` and `.avpr` files are `AdditionalFiles` too. The generator generates the records, errors, enums and fixed types they declare or import; a protocol's messages get no code, since .NET has no Avro RPC. IDL is read by [AvroSharp.Idl](https://github.com/AvroSharp/AvroSharp/tree/main/src/AvroSharp.Idl), as Java's IDL reader reads it.

```xml
<ItemGroup>
  <AdditionalFiles Include="Schemas\**\*.avdl;Schemas\**\*.avsc" />
</ItemGroup>
```

- **Imports** (`import idl`, `import protocol`, `import schema`) are found only among the `AdditionalFiles`: the generator reads no other file, so that a change to an imported file generates the code again. A schema file that an IDL file imports is generated once, as a type of that schema file (its per-file settings apply).
- **Schema files may use the types of IDL and protocol files**, by full name.
- **Errors** in an IDL file are AVROGEN001 at their line and column; doc comments out of place, which Java's reader warns about, are AVROGEN007.
- `@avrosharp.converter("Acme.CountryConverter")` before a field's type names its [converter](#converters-for-logical-types), as `"avrosharp.converter"` does in JSON.

## What is generated

Each named type becomes one C# type:

| Avro | C# |
|---|---|
| `record` | a `partial class`, with a property per field and serializers |
| `enum` | a C# `enum` |
| `fixed` | a class that wraps exactly its number of bytes |

The C# namespace is the Avro namespace. Types without one go into the namespace in `AvroSharpNamespace`, or the global namespace.

Each record gets:
- `Write(ref AvroWriter, T)` and `Read(ref AvroReader)`: serializers that call [`AvroWriter`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroWriter.html)/[`AvroReader`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroReader.html) directly, in schema order;
- `ToAvroBytes()`, `FromAvroBytes(...)`, `TryWriteAvroBytes(Span<byte>, out int)` and `WriteAvroBytes(IBufferWriter<byte>)`;
- `ReadFrom(ref AvroReader)`, which fills an existing instance and reuses its lists, dictionaries and records;
- `FromAvroBytes(bytes, writerSchema)`, which reads data written with another version of the schema;
- `ToAvroJson()`, `WriteAvroJson(Utf8JsonWriter)` and `FromAvroJson(...)`: the [Avro JSON encoding](getting-started/json.md), exactly as the generic `GenericDatumJsonWriter` writes it and `GenericDatumJsonReader` reads it. It goes through the binary encoding, so it costs more than `ToAvroBytes`;
- a static `Schema`, and the interfaces [`IAvroSpecificRecord`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSpecificRecord.html), [`IAvroWritable`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroWritable.html) and [`IAvroReadable`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroReadable.html). On .NET 8 and later, with C# 11 or later, also [`IAvroSerializable<T>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSerializable-1.html).

`new Order()` gives every field that has a schema default its default, as reading data that lacks the field would. A union field's default is a value of the first branch it fits, which need not be the union's first branch, as Avro 1.12 says.

**Hooks:** each record declares three `partial` methods that your part of the type may implement. One you don't implement compiles to nothing, calls included:
- `OnCreated()`, at the end of `new Order()`, once the fields have their defaults;
- `OnSerializing()`, before the value is written, binary or JSON;
- `OnDeserialized()`, after a value is read, also from another version of the schema, before it is returned. Readers don't run `OnCreated()`.

Apache.Avro's own `SpecificDatumReader`, in the compatibility mode, sets fields through `Put` and runs none of them.

## Using the generated types

```csharp
byte[] bytes = order.ToAvroBytes();
var copy = shop.Order.FromAvroBytes(bytes);

// Into your own buffer writer.
var writer = new AvroWriter(bufferWriter);
shop.Order.Write(ref writer, order);
writer.Flush();

// Without allocating: into caller memory, or into a reused buffer writer.
Span<byte> buffer = stackalloc byte[512];
if (order.TryWriteAvroBytes(buffer, out var written)) { /* buffer[..written] */ }

// One instance for a stream of values: its collections are filled again.
var reader = new AvroReader(data);
order.ReadFrom(ref reader);
```

On .NET 8 and later, the APIs that take a type need no delegates, through [`IAvroSerializable<T>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSerializable-1.html): [`AvroSerializer`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.AvroSerializer.html), [`AvroFileWriter`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileWriter.html), [`AvroFileReader`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileReader.html) and [`AvroMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroMessage.html):

```csharp
byte[] same = AvroSerializer.Serialize(order);
using var file = AvroFileWriter.Create<shop.Order>(stream);
using var input = AvroFileReader.Open<shop.Order>(stream);           // resolves other schema versions
byte[] message = AvroMessage.ToArray(order);                          // single-object encoding
```

On every target, pass the serializers instead: [`AvroFileWriter.Create<Order>(stream, Order.Schema, Order.Write)`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileWriter.Create.html) and [`AvroFileReader.Open<Order>(stream, _ => Order.Read)`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileReader.Open.html). The [guide](../README.md) shows [container files](../README.md#object-container-files), [single-object messages](../README.md#single-object-encoding), [schema registries](../README.md#schema-registries) and [streams](../README.md#streams-of-objects) with generated types.

## MSBuild properties

Set these in the project file (or a `Directory.Build.props`). Each one has the same values as the [`avrosharp gen`](cli.md) option of the same name and the [`CodeGenOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.CodeGen.CodeGenOptions.html) property of the same name. Values are case-insensitive, and a value the generator doesn't recognize is a warning (AVROGEN006), and the default is used, instead of being ignored silently. The C# version, nullable annotations and `DateOnly` come from the project.

| Property | Values | Effect |
|---|---|---|
| `AvroSharpNamespace` | a C# namespace | The namespace of types that have no Avro namespace (`--namespace`). |
| `AvroSharpNamespaceMap` | `avro.ns:CSharp.Ns` entries, separated by `;` or `,`, or written one per line | Puts types of an Avro namespace, or of a namespace under it, into another C# namespace, as avrogen's `--namespace` does (`--namespace-map`). The longest matching entry wins. An entry that is not two namespaces around a colon is a warning (AVROGEN006) and is ignored; an Avro namespace mapped twice keeps its first entry. Not with `AvroSharpApacheCompatible`. |
| `AvroSharpTypeOverrides` | `avro.full.Name=CSharp.Type` entries, separated by `;` or `,`, or written one per line | Uses an existing C# type for a record instead of generating it (`--type-override`). See [existing types for records](#existing-types-for-records-type-overrides). An entry that is not valid is a warning (AVROGEN006) and is ignored; a record overridden twice keeps its first entry. Not with `AvroSharpApacheCompatible`. |
| `AvroSharpLogicalTypeConverters` | `logical-type=Converter.Name` entries, separated by `;` or `,`, or written one per line | Reads and writes every value of a logical type through a converter of yours (`--logical-type-converter`). See [converters for logical types](#converters-for-logical-types). An entry that is not valid is a warning (AVROGEN006) and is ignored; a logical type given twice keeps its first entry. Not with `AvroSharpApacheCompatible`. |
| `AvroSharpPropertyNames` | `pascal`, `avro` | `pascal` (the default) converts field names to PascalCase: `customer_name` becomes `CustomerName`, `USER_ID` becomes `UserId`. `avro` keeps the field names as written, as Apache's `avrogen` does, escaping C# keywords (`@class`). |
| `AvroSharpLogicalTypes` | `native`, `raw`, `extended` | `native` (the default) maps logical types to .NET types. `raw` keeps logical types as their underlying types (`int`, `long`, `string`, `byte[]`) instead of `DateOnly`, `Guid`, `decimal` and the others. `extended` is `native`, plus AvroSharp's types for what .NET's can't hold: `AvroDecimal`, `AvroDuration` and `AvroNanoTimestamp` (see [the type mapping](#type-mapping)). For one schema, set `"avrosharp.logicalType"` on it instead (see below). |
| `AvroSharpApacheCompatible` | `true`, `false` | `true` turns on the [Apache.Avro compatibility mode](#migrating-from-avrogen-the-apacheavro-compatibility-mode). |
| `AvroSharpRequiredMembers` | `true`, `false` | `true` makes fields without a schema default `required` members, so `new Order { ... }` that leaves one unset doesn't compile (`--required-members`). Only on .NET 7 and later with C# 11 or later; elsewhere they stay plain properties, so the same code compiles for every target. Readers set them through a constructor of their own. |
| `AvroSharpTypeKind` | `class`, `record` | `record` makes records C# `record class`es (`--type-kind`): value equality and `with`, member by member, so lists, dictionaries and byte arrays compare by reference. Needs C# 9. |
| `AvroSharpAccessibility` | `public`, `internal` | `internal` makes the generated types internal (`--accessibility`), for a library that keeps its Avro types to itself. A public type with a field of an internal type is an error (AVROGEN003) that names both. |
| `AvroSharpCollectionType` | `list`, `array`, `readonlylist` | The C# type of Avro arrays, nested ones too (`--collection-type`): `List<T>` (the default), `T[]` or `IReadOnlyList<T>`. Readers fill a list and copy it to an array once complete, and only reuse a record's `List<T>` (`ReadFrom`). Writers take a `List<T>` or an array from its memory. Not with `AvroSharpApacheCompatible`, whose readers put lists into the fields. |
| `AvroSharpUnionTypes` | `object`, `struct`, `union` | The C# type of unions with more than one branch besides `null` (`--union-types`): `object?` (the default), a struct generated in the record, with a case for each branch (see [union structs](#union-structs)), or that struct as a C# 15 union type (see [C# union types](#c-union-types)). `AvroSharpApacheCompatible` keeps `object?`. |
| `AvroSharpSealedTypes` | `true`, `false` | `false` leaves records and fixed types unsealed (`--unsealed`), so you can derive from them. Readers still create the generated type, and writers write only its fields. |
| `AvroSharpWriteBlockSizes` | `true`, `false` | `true` makes the serializers write each array and map that has items as one block with its size in bytes (`--write-block-sizes`), as `GenericDatumWriterOptions.WriteBlockSizes` does, so a reader whose schema leaves the field out skips it without decoding it. Writing costs a copy of each array's and map's encoding. Readers take either encoding whatever this is. Needs C# 8. A project's setting only. |

```xml
<PropertyGroup>
  <AvroSharpNamespace>Acme.Events</AvroSharpNamespace>
  <AvroSharpNamespaceMap>com.acme.events:Acme.Events;com.acme.common:Acme.Common</AvroSharpNamespaceMap>
  <AvroSharpPropertyNames>avro</AvroSharpPropertyNames>
</PropertyGroup>
```

**Per file:** `AvroSharpNamespace`, `AvroSharpLogicalTypes`, `AvroSharpPropertyNames`, `AvroSharpApacheCompatible`, `AvroSharpRequiredMembers`, `AvroSharpTypeKind`, `AvroSharpAccessibility`, `AvroSharpSealedTypes`, `AvroSharpCollectionType` and `AvroSharpUnionTypes` can also be set on schema files, as `AdditionalFiles` metadata. A file's setting overrides the project's for the types that file defines. Types from different files still refer to each other by their own C# names. A value the generator doesn't recognize is a warning (AVROGEN006) that names the file. The namespace map, the C# version and nullable annotations stay the project's.

```xml
<ItemGroup>
  <AdditionalFiles Include="Schemas/**/*.avsc" />
  <AdditionalFiles Update="Schemas/legacy/*.avsc" AvroSharpNamespace="Acme.Legacy" AvroSharpApacheCompatible="true" />
</ItemGroup>
```

**Mixing the Apache.Avro compatibility mode with other files.** AvroSharp's own serializers read and write every combination. Apache.Avro's `SpecificDatumWriter<T>` and `SpecificDatumReader<T>` accept a type only when the files of the records and fixed types it reaches are in the mode too. That means its fields' types, and the types inside their arrays, maps and unions, all the way down:

| A record in the mode, with a field of… | Apache.Avro's specific writer and reader |
|---|---|
| a record or fixed type from a file in the mode | work |
| a record or fixed type from a file not in the mode | fail, both ways: Apache.Avro needs its own `ISpecificRecord` and `SpecificFixed` there |
| an enum from a file not in the mode | work: Apache.Avro maps enums by their symbols, which the C# enum keeps |
| a logical type, with `AvroSharpLogicalTypes=raw` or `extended` on the file | work: the mode always uses Apache.Avro's .NET types for logical types (`DateTime`, `TimeSpan`, `Guid`, Apache's `Avro.AvroDecimal`), and the file's `AvroSharpLogicalTypes` doesn't apply to it. `"avrosharp.logicalType": "raw"` on one schema is an error there (AVROGEN003). |

A record that isn't in the mode can have fields of types that are. Apache.Avro can't read or write that record, but it can read and write those types on their own. To move a group of types to AvroSharp one file at a time, start with the types that nothing else in the mode uses.

### Existing types for records: type overrides

A record of the schema files can be read and written with a C# type that already exists, instead of a generated one. For example, a type generated in a shared contracts project, or a class of yours marked [`[AvroSerializable]`](#from-c-types-avroserializable):

```xml
<PropertyGroup>
  <AvroSharpTypeOverrides>com.acme.common.Address=Acme.Contracts.Address</AvroSharpTypeOverrides>
</PropertyGroup>
```

- **What is generated:** the record is not, and neither are the types that only it uses, such as an enum of its fields. Records that use it get properties of the existing type: `public global::Acme.Contracts.Address ShipTo { get; set; }`.
- **What the type needs:** to be a class with the static members of [`IAvroSerializable<T>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSerializable-1.html): `Schema`, `Write(ref AvroWriter, T)` and `Read(ref AvroReader)`. Generated and `[AvroSerializable]` types have them on every target. Types generated in the Apache.Avro compatibility mode don't: there `Schema` is Apache.Avro's.
- **The schema must match:** the type's `Schema` must have the record's [Parsing Canonical Form](https://avro.apache.org/docs/1.12.0/specification/#parsing-canonical-form-for-schemas): the same name, fields, field types and order. Docs, defaults and aliases may differ. It's checked the first time generated code reads or writes the type, and a mismatch throws `AvroSchemaException` (inside a `TypeInitializationException`), naming both forms.
- **Reading:** the existing type is always read into a new instance, also by `ReadFrom`. Data written with an older schema is resolved to the record's schema in the schema files before the type reads it.
- **The generated classes:** each override gets an internal class in the namespace `AvroSharp.Generated.TypeOverrides` that reads and writes the type. Code in a namespace that starts with `AvroSharp.` then finds that namespace for a name `Generated`: write `global::Generated...` for a namespace of your own called `Generated`.
- **Errors:** an override of a name that isn't a record of the schema files (an enum or a fixed type, or a name no file defines) is an error (AVROGEN003). The overrides are the project's: they can't be set per file. Not with `AvroSharpApacheCompatible`, whose readers create records by the schema's full name.

### Converters for logical types

A logical type can be read and written as a C# type of yours, through a converter. It can be a logical type of your own, which otherwise keeps its underlying type, or one of the specification's, whose built-in mapping the converter replaces.

```json
{"name": "origin", "type": {"type": "string", "logicalType": "iso-country"}}
```

```csharp
public readonly struct CountryConverter : IAvroConverter<Country, string>
{
    public string ToAvro(Country value) => value.Code;

    public Country FromAvro(string value) => Country.Parse(value);
}
```

```xml
<PropertyGroup>
  <AvroSharpLogicalTypeConverters>iso-country=Acme.CountryConverter</AvroSharpLogicalTypeConverters>
</PropertyGroup>
```

- **What is generated:** every value of the logical type has the converter's type, in fields, arrays, maps and unions with `null`: `public global::Acme.Country Origin { get; set; }`, `public global::Acme.Country? Via { get; set; }`. A schema that also has `"avrosharp.logicalType": "raw"` keeps its underlying type.
- **The converter:** a `struct` that implements [`IAvroConverter<TValue, TAvro>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroConverter-2.html) once. Generated code calls it on `default(TConverter)`, which the JIT inlines, so there's no allocation and no interface call. Keep any state it needs in statics.
- **`TAvro`:** the type the value would have without the converter. That is the logical type's built-in .NET type, such as `decimal` for `decimal` or `DateTimeOffset` for `timestamp-micros`, or else its underlying type (`int`, `long`, `float`, `double`, `bool`, `string`, or `byte[]` for `bytes` and `fixed`). Either works for one of the specification's logical types: `IAvroConverter<TimeSpan, long>` on `timestamp-micros` takes the raw microseconds.
- **Values:** nulls never reach a converter: the `null` branch of a union is read and written as null. A field's default goes through `FromAvro`, as data does. An exception from the converter is not caught.
- **Errors (AVROGEN003):**
  - The converter isn't in the project or its references.
  - The converter isn't a struct, or doesn't implement `IAvroConverter<,>` exactly once.
  - Its `TAvro` is neither of the types above.
  - The logical type is on a record, enum, array, map or union.

  One of the specification's logical types that isn't valid for its schema, such as `date` on a `string`, is ignored as the specification says, so it gets no converter either. The converters are the project's: they can't be set per file. Not with `AvroSharpApacheCompatible`.

**In code instead of the project file:** `[assembly: AvroLogicalTypeConverter("iso-country", typeof(Acme.CountryConverter))]` does the same for the schema files, unless `AvroSharpLogicalTypeConverters` names another converter for that logical type. It also converts members of `[AvroSerializable]` types (see below).

**One value instead of a logical type:** a schema can name its converter, next to the type, as `"avrosharp.logicalType": "raw"` is written:

```json
{"name": "price", "type": {"type": "bytes", "logicalType": "decimal", "precision": 9, "scale": 2, "avrosharp.converter": "Acme.MoneyConverter"}}
{"name": "route", "type": {"type": "array", "items": {"type": "string", "avrosharp.converter": "Acme.CountryConverter"}}}
```

- **Where it goes:** on the schema of the values to convert: a field's type, an array's `items`, a map's `values`, or the non-null branch of a union. The value needs no logical type.
- **Precedence:** a converter the schema names comes before a converter of its logical type, and applies with `"avrosharp.logicalType": "raw"` too, which then picks the underlying type for `TAvro`.
- **Finding it:** the generator looks the name up in the project and its references, with the same checks as above (AVROGEN003). `avrosharp gen` and `AvroSharp.CodeGen` have no compilation: give them each converter the schemas name, with `--converter Acme.MoneyConverter:Acme.Money:struct` or `CodeGenOptions.Converters`. A name the schemas use that isn't there is an error.
- **Other readers:** Avro libraries ignore a property they don't know, so the schema stays valid everywhere; its Parsing Canonical Form, and so its fingerprint, leaves the property out.

**`[AvroSerializable]` types:**

```csharp
[assembly: AvroLogicalTypeConverter("iso-country", typeof(Acme.CountryConverter))]

[AvroSerializable]
public partial class Order
{
    public Country Origin { get; set; }                  // {"type":"string","logicalType":"iso-country",...}

    [AvroConverter(typeof(MoneyConverter)), AvroDecimal(9, 2)]
    public Money Price { get; set; }                     // {"type":"bytes","logicalType":"decimal",...}

    [AvroConverter(typeof(CountryConverter))]
    public List<Country> Route { get; set; } = [];       // an array of strings
}
```

- **`[AvroConverter]`** on a member of the converter's `TValue`, or a list or dictionary of it, nullable or not. The member's Avro type is `TAvro`'s, with the member's other attributes, such as `[AvroDecimal]` for a `decimal` or `[AvroLogicalType]` for a `DateTimeOffset`.
- **`[assembly: AvroLogicalTypeConverter]`** converts every member of its `TValue` without the attribute. A primitive `TAvro` gets the attribute's logical type in the schema. A `TAvro` with a logical type of its own, such as `DateTimeOffset`, must have that one: change it with `[AvroLogicalType]`.
- **The schema** names the converter with `"avrosharp.converter"`, as above, so `Schema` shows how each value is read.
- **Errors (AVROGEN119):** a converter that isn't a struct or doesn't implement `IAvroConverter<,>` once, one for another type than the member's, one whose `TAvro` isn't a primitive, `byte[]` or a type with a built-in logical type, and a type that two assembly attributes convert.

The C# version and the target framework come from the project: with C# 7.3 (netstandard2.0 and .NET Framework projects) the code has no nullable annotations, and on targets without `DateOnly`/`TimeOnly` it uses `DateTime` and `TimeSpan`. The generated code needs C# 7.2 or later: with C# 7.0 or 7.1 the generator reports AVROGEN003 and generates nothing.

## Type mapping

| Avro | C# |
|---|---|
| `null` | `object?`, always `null` |
| `boolean`, `int`, `long`, `float`, `double` | `bool`, `int`, `long`, `float`, `double` |
| `bytes`, `string` | `byte[]`, `string` |
| `array`, `map` | `List<T>`, `Dictionary<string, T>` |
| a union of `null` and one type | that type, nullable |
| other unions | `object?`, or a struct with `AvroSharpUnionTypes=struct` or `union` (see [union structs](#union-structs)) |
| `date` | `DateOnly` (`DateTime` without `DateOnly`) |
| `time-millis`, `time-micros` | `TimeOnly` (`TimeSpan` without `TimeOnly`) |
| `timestamp-millis`, `timestamp-micros` | `DateTimeOffset` |
| `local-timestamp-millis`, `local-timestamp-micros` | `DateTime` |
| `uuid` (on `string` or `fixed(16)`) | `Guid` |
| `decimal` with a precision up to 28 | `decimal`, written exactly or rejected, never rounded |
| other logical types (`duration`, `timestamp-nanos`, `local-timestamp-nanos`, `big-decimal`, wider decimals) | their underlying type, with its meaning in the property's documentation; with `AvroSharpLogicalTypes=extended`, the types below |

With `AvroSharpLogicalTypes=extended` (new in 1.3.0), the logical types that .NET's types can't hold get AvroSharp's, in `AvroSharp.Serialization`. The others map as above.

| Avro | C# with `extended` |
|---|---|
| `decimal` with a precision above 28 | `AvroDecimal`: an unscaled `BigInteger` and a scale. Written exactly at the schema's scale (`1.5` as `1.50` at scale 2), or rejected when it has more digits after the point that aren't zero, or more digits in all, than the schema allows |
| `big-decimal` | `AvroDecimal`, with its own scale, in Java's encoding: the unscaled integer as `bytes`, then the scale as an `int`, inside the value's `bytes` |
| `duration` | `AvroDuration`: `Months`, `Days` and `Milliseconds`, each a `uint` |
| `timestamp-nanos`, `local-timestamp-nanos` | `AvroNanoTimestamp`: nanoseconds since the Unix epoch, as a `long`. `FromDateTimeOffset`, `ToDateTimeOffset`, `FromDateTime` and `ToDateTime` convert it; `ToDateTimeOffset` and `ToDateTime` drop the digits below 100 ns, rounding toward the past |

`AvroDecimal` converts from `decimal` implicitly and to `decimal` explicitly; the explicit conversion throws `OverflowException` rather than rounding. Two `AvroDecimal`s are equal when their values are, whatever their scales (`1.0 == 1.00`). `Parse` and `ToString` use the invariant plain notation (`-12.3400`). It has no arithmetic: convert to `decimal`, or use `Unscaled` and `Scale`. The generic model and the JSON encoding keep these values' underlying types, as with `native`; `AvroLogicalValues` converts them: `AvroDecimalFromBytes`, `BytesFromDecimal`, `FixedBytesFromDecimal`, `BigDecimalFromBytes`, `BytesFromBigDecimal`, `DurationFromBytes`, `BytesFromDuration`, and `DecimalFromBytes` for a `decimal`.

### Union structs

A union with more than one branch besides `null` is an `object?` property by default: reading boxes a value type, and a value of a type the union doesn't have only fails when it is written. With `AvroSharpUnionTypes=struct` (new in 1.3.0), the record has a `readonly struct` for each such union instead, which holds a value of one branch without boxing or allocating. A field `payment` of `["null", "Card", "string"]` in the record `Order` becomes:

```csharp
public Order.PaymentUnion Payment { get; set; }

order.Payment = card;                                   // implicit conversions from each branch's type
order.Payment = "cash";
order.Payment = Order.PaymentUnion.Null;                // also default(Order.PaymentUnion)

var text = order.Payment.Match(
    () => "none",
    card => "card " + card.Number,
    cash => cash);
if (order.Payment.TryGetCard(out var paidBy)) { … }
```

- **Members:** for each branch, `Is{Case}`, `As{Case}` (it throws `InvalidOperationException` for another branch), `TryGet{Case}`, `From{Case}`, and an implicit conversion from its type (except from an interface, such as `IReadOnlyList<T>`, or a converter's type). Then `Match` and `Switch` with a delegate per branch in schema order, `Index` (the branch's index in the union), `Value` (the value boxed), and equality by branch and value.
- **Null:** with a `null` branch, `IsNull` and `Null`, and `default` is `null`. Without one, `default` has no value: writing it fails, as writing a record field that was never set does, and `Index` is -1.
- **Case names:** a named type's C# name (`Card`), a logical type's name (`TimestampMillis`, `Date`), or the Avro type's (`String`, `Long`, `Bytes`, `Array`, `Map`). Two branches with the same name get their full names.
- **Struct names:** `{Property}Union`, with `Item` for an array's items and `Value` for a map's values (`TagsItemUnion`), and the case's name for a union in another's branch. A name a property already has gets a `_`.
- **Unchanged:** schema evolution, defaults, the JSON encoding and `Get`/`Put` (which take and give the branch's value) work as with `object?`. Each union has its own struct, even when two fields have equal unions.
- **Not here:** with `AvroSharpApacheCompatible`, in `[AvroSerializable]` types (whose members keep the types you declare), and for a schema file that is a union itself.

The generator reports a union whose branches map to the same C# type (for example a `uuid` string and a `uuid` fixed, both `Guid`) as an error, and suggests `AvroSharpLogicalTypes=raw`.

### C# union types

`AvroSharpUnionTypes=union` (new in 1.4.0) generates the same struct as a C# 15 [union type](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/union), so the language's own patterns look at the branches:

```csharp
var text = order.Payment switch
{
    Card card => "card " + card.Number,
    string cash => cash,
    null => "none",
};
if (order.Payment is Card paidBy) { … }
```

- **Checked by the compiler:** a `switch` that misses a branch is a warning (CS8509), and one that misses `null` too (CS8655). A union without a `null` branch needs no `null` arm.
- **No boxing:** patterns call the struct's `TryGetValue` and `HasValue`, not `Value`.
- **Members:** all those of [union structs](#union-structs), plus a public constructor per branch, `HasValue`, and `TryGetValue` for each branch's type. In a union with `null`, the constructors take `null` too.
- **Differences to know:** patterns look into the union, so `order.Payment is null` is true for the `null` branch, and testing it for the struct itself (`order.Payment is Order.PaymentUnion`) does not compile (CS8121).
- **Requirements:** C# 15, and `System.Runtime.CompilerServices.UnionAttribute`, which .NET 11 has. For an older target framework, declare the attribute in the project, as an `internal sealed class` in that namespace. AVROGEN008 says which of the two is missing. In a project that targets several frameworks, set the property for those that have both, or declare the attribute.

To keep one logical type's underlying type, add `"avrosharp.logicalType": "raw"` to its schema, as in `{"type":"long","logicalType":"timestamp-millis","avrosharp.logicalType":"raw"}`. That property becomes a `long`, and the other fields keep their .NET types. `"native"` does the opposite under `AvroSharpLogicalTypes=raw`: that one schema keeps its .NET type. `"extended"` gives one schema AvroSharp's type, as `AvroSharpLogicalTypes=extended` does. Any other value is an error (AVROGEN003). This is for values that .NET's types can't hold but Java reads, such as a `timestamp-millis` of `Long.MaxValue` used as a "never" sentinel. A generated type with a `DateTimeOffset` property fails on such a value, and the error says how to read it. Custom properties are not part of the canonical form, so the schema's fingerprint doesn't change. The setting is not available with `AvroSharpApacheCompatible`.

## Schema evolution

A generated type reads data written with any compatible version of its schema, following the specification's resolution rules: added fields take their defaults, removed fields are skipped, fields match by name or alias, and numbers are promoted.

```csharp
var upgraded = shop.Order.FromAvroBytes(oldBytes, writerSchema);
```

The plan for each writer schema is built once and cached per type. Container files and single-object messages record the writer schema, so their readers resolve it without code: [`AvroFileReader.Open<Order>(stream)`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileReader.Open.html) reads a file an older version wrote.

## Migrating from avrogen: the Apache.Avro compatibility mode

With `<AvroSharpApacheCompatible>true</AvroSharpApacheCompatible>`, in a project that references Apache.Avro, the generated types work with both libraries, so code can move one call site at a time. [AvroSharp and Apache.Avro](apache-avro.md#moving-from-apacheavro) describes the migration.

- Code written for `avrogen` classes compiles unchanged. Property names are avrogen's (the Avro field names) unless `AvroSharpPropertyNames` says otherwise, and types have avrogen's static `_SCHEMA` and instance `Schema` (Apache's `Avro.Schema`). AvroSharp's schema is `AvroSharpSchema`.
- Records also implement `Avro.Specific.ISpecificRecord`, and fixed types derive from `Avro.Specific.SpecificFixed`, so Apache's `SpecificDatumWriter<T>`/`SpecificDatumReader<T>` accept them.
- Logical types use Apache's .NET types: `DateTime`, `TimeSpan`, `Guid`, `Avro.AvroDecimal`.

Apache.Avro 1.12.2 has limits in this mode, which the tests pin: its specific writer cannot write a `decimal` on `fixed`, it rejects `uuid` on `fixed`, and it reads `local-timestamp` values as UTC instants in local time.

## From C# types: `[AvroSerializable]`

The same package also works the other way round: mark a `partial` class, struct or record with [`[AvroSerializable]`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.AvroSerializableAttribute.html), and the generator writes its schema and serializers from its members.

```csharp
[AvroSerializable(Namespace = "acme.orders")]
public partial class Order
{
    public long Id { get; set; }
    public string Customer { get; set; } = "";
    public string? Note { get; set; }                  // ["null","string"], default null
    public List<OrderLine> Lines { get; set; } = [];  // OrderLine is [AvroSerializable] too
    public Status Status { get; set; }                 // a C# enum
    public DateTimeOffset PlacedAt { get; set; }       // long, timestamp-micros

    [AvroDecimal(18, 2)] public decimal Total { get; set; }
    [AvroName("legacy_ref"), AvroAlias("ref")] public string? Reference { get; set; }
    [AvroIgnore] public decimal CachedTax { get; set; }
}
```

**What the type gets:** the members a type generated from a `.avsc` file has:
- `Schema` and `SchemaJson`;
- `ToAvroBytes`, `FromAvroBytes` (also from another version of the schema), `Write` and `Read`;
- `ToAvroJson`, `WriteAvroJson` and `FromAvroJson`;
- `IAvroWritable`, `IAvroReadable` (for types whose members can all be assigned), and `IAvroSerializable<T>` on .NET 8 and later.

So [`AvroSerializer`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.AvroSerializer.html), container files, single-object messages and the registry readers take it as they take generated types. The serializers are the same code as the `.avsc` path's, so they're as fast, with no reflection.

**The fields** are the type's public settable properties and public fields, in declaration order, inherited ones first. `[AvroIgnore]` leaves one out.

**Immutable types** (new in 1.4.0): positional records, primary constructors, and `init`-only members work too:

```csharp
[AvroSerializable] public partial record OrderLine(string Sku, int Quantity);

[AvroSerializable]
public partial record Order([property: AvroName("id")] long OrderId, IReadOnlyList<OrderLine> Lines)
{
    public string? Note { get; init; }
}
```

- **Reading:** the fields are read first, and the value is created from them at the end, with the primary constructor and an object initializer. So a primary constructor runs with the data's values.
- **Parameters:** each parameter of a primary constructor needs a field: a public property of the same name (ignoring case) and type, which may be get-only. A parameter with a default value needs none, and then gets that default. Another parameter without a field is an error (AVROGEN108).
- **Attributes** of a positional parameter need the `property:` target, as above. A parameter's C# default isn't the field's default in the schema; that is `[property: AvroDefault]`.
- **Filling an instance again** isn't possible: these types don't have `ReadFrom` (`IAvroReadable`), and `Put` throws `NotSupportedException` for a member that can only be set at creation.
- **`required` members** work in settable types as well.

**Structs** and record structs work like classes, also as `T?`, in collections, and as branches of `[AvroUnion]` and `[AvroDerivedType]` on an interface. Three things differ:
- They are created from their fields after reading, as immutable types are, so they don't have `ReadFrom` either.
- `Put` through `IAvroSpecificRecord` changes the boxed copy.
- `[AvroFlatten]` needs a class (AVROGEN120).

**Field names** are the member names as written, as Apache Avro's Java reflection and Apache.Avro's `[AvroField]` matching use them.
- `[AvroSerializable(FieldNames = AvroNaming.CamelCase)]` writes `OrderId` as `orderId`.
- `[assembly: AvroSerializableDefaults(FieldNames = AvroNaming.CamelCase)]` does that for the whole assembly.
- If the schemas are read by Java or other languages, set camelCase for the assembly, since their field names are camelCase by convention.
- `[AvroName]` renames one field or enum symbol.

**Types:**

| C# | Avro |
|---|---|
| `bool`, `int`, `long`, `float`, `double`, `string`, `byte[]` | `boolean`, `int`, `long`, `float`, `double`, `string`, `bytes` |
| `T?`, or a reference type annotated `?` | `["null", T]`, with a default of `null` |
| `sbyte`, `byte`, `short`, `ushort`; `uint` | `int`; `long`. See [narrow integers and enum values](#narrow-integers-and-enum-values). |
| a C# enum | `enum`, by the members' names. `[AvroEnumDefault]` on a member sets the enum's default. |
| an `[AvroSerializable]` class or struct | `record` |
| `List<T>`, `T[]`, `IReadOnlyList<T>` | `array`. The interface holds a `List<T>` after reading. |
| `Dictionary<string, T>`, `IReadOnlyDictionary<string, T>` | `map` |
| the same with `int`, `long`, `Guid`, `DateOnly` or enum keys, with `[AvroEntries]` | an `array` of records with a `key` and a `value`. See [dictionaries with other keys](#dictionaries-with-other-keys-avroentries). |
| `Guid` | `string` with `uuid`, or `fixed(16)` with `uuid` under `[AvroFixed(16)]` |
| `decimal` with `[AvroDecimal(precision, scale)]` | `bytes` with `decimal`, or `fixed` with `[AvroFixed(size)]` |
| `DateOnly`, `TimeOnly`, `DateTimeOffset` | `date`, `time-micros`, `timestamp-micros`. `[AvroLogicalType("timestamp-millis")]` and others change it. |
| `DateTime` | Needs `[AvroLogicalType("local-timestamp-micros")]` (or `-millis`): a `DateTime`'s `Kind` leaves UTC and local time ambiguous, so a UTC timestamp is a `DateTimeOffset`. |
| `byte[]` with `[AvroFixed(size)]` | `fixed` |
| `long`, `int` or `string` with `[AvroLogicalType("timestamp-millis")]` (and the others) | that logical type, with the raw value kept (`"avrosharp.logicalType": "raw"`), for values .NET's types can't hold |
| `object` with `[AvroUnion(typeof(A), typeof(B))]` | a union of those records (`null` first when the member is `object?`) |
| a base class or interface with `[AvroDerivedType(typeof(A))]`, `[AvroDerivedType(typeof(B))]` | a union of those records. See [class hierarchies](#class-hierarchies-as-unions). |
| a type of yours with `[AvroConverter(typeof(C))]`, or that `[assembly: AvroLogicalTypeConverter]` converts | the converter's `TAvro`, through the converter. See [converters](#converters-for-logical-types). |

**Other attributes:**
- `[AvroDefault("json")]`: a field's default, as Avro JSON, which readers of older data use.
- `[AvroAlias]`: names from earlier versions.
- `[AvroDoc]`: a `doc`. The XML `<summary>` is used when the project builds documentation.
- `[AvroFieldPosition(n)]`: a field's position, needed only when the fields are declared in more than one file of a partial type. (Avro's own `"order"` is a field's sort order, something else.)

### Class hierarchies as unions

`[AvroDerivedType]` on a base class or interface lists its derived `[AvroSerializable]` types, like System.Text.Json's `[JsonDerivedType]`. Each member of the base type is then a union of those records, in the order of the attributes. That covers the member itself, a nullable one (with `null` first), and a list's items or a dictionary's values. A value is written as the branch of its runtime type, and read as the type its branch names. The base needs no `[AvroSerializable]` of its own, and its members are fields of each derived record, first.

```csharp
[AvroDerivedType(typeof(Card))]
[AvroDerivedType(typeof(Cash))]
public abstract class Payment { public int Cents { get; set; } }

[AvroSerializable] public partial class Card : Payment { public string Number { get; set; } = ""; }
[AvroSerializable] public partial class Cash : Payment { }

[AvroSerializable] public partial class Order
{
    public Payment Payment { get; set; } = new Cash();   // ["Card", "Cash"]
    public Payment? Refund { get; set; }                 // ["null", "Card", "Cash"]
    public List<Payment> Splits { get; set; } = [];      // {"type": "array", "items": ["Card", "Cash"]}

    [AvroUnion(typeof(Cash))] public Payment Takings { get; set; } = new Cash();   // ["Cash"]
}
```

- **`[AvroUnion]` on a member of a base type** lists that member's own branches, instead of the base's list.
- **A value of a type that isn't listed** is an error when writing, as it is for an `object` union.
- **A type listed after one it derives from** is an error (AVROGEN110). The value would be written as the earlier type, so list the more derived type first.

### Narrow integers and enum values

- **Narrow integers:** Avro has only `int` and `long`, so a `short` is written as an `int`. Reading a number outside the member's range throws an `AvroDataException`. An `[AvroDefault]` outside it is an error (AVROGEN106).
- **In the schema,** `"avrosharp.type": "short"` next to the `int` says which C# type the member has. It isn't part of the canonical form or the fingerprint, and other Avro libraries ignore it.
- **No mapping:** `ulong` and `char` have none (AVROGEN102). Neither has a list or array interface of `byte`, which would be a number for each byte: use `byte[]` for Avro's `bytes`.
- **Enums** are written by name, so their members can have any values, such as HTTP status codes. Of two members with the same value, the first is written. A value without a member throws when writing.
- **`[Flags]` enums** whose values aren't 0, 1, 2 and so on are an error (AVROGEN116): a combination of flags has no symbol. Use a number member.

### Dictionaries with other keys: `[AvroEntries]`

An Avro map has only string keys. `[AvroEntries]` on a dictionary member with `int`, `long`, `Guid`, `DateOnly` or enum keys writes it as an array of records with the fields `key` and `value`. Apache Avro's Java reflection writes a `Map<Integer, T>` in the same form.

```csharp
[AvroSerializable] public partial class Catalog
{
    [AvroEntries] public Dictionary<int, string> Names { get; set; } = new();   // {"type": "array", "items": {"type": "record", "name": "CatalogNamesEntry", ...}}
}
```

- **The member itself:** the dictionary is the member, which may be nullable. One inside a list or another dictionary can't have such keys (AVROGEN102). The values can be anything a list can hold.
- **The record's name** is the type's name, the member's and `Entry`: `CatalogNamesEntry`. `[AvroEntries(Name = "...", Namespace = "...")]` changes it.
- **Reading Java's data:** Avro matches records by name, and Java names each of these records itself, for example `PairLongString` or `Pair22979f0435850e5e`. Copy the name from Java's schema into `Name`, or the data is refused because the names differ.
- **Entries with the same key** are not an error: the last one is kept, as in a map.
- **Schema changes** of the values resolve as anywhere else.

### Flattening a member: `[AvroFlatten]`

`[AvroFlatten]` on a member whose type is an `[AvroSerializable]` class puts that type's fields into the record, in the member's place, instead of a field that holds a nested record. It works like avro-rs's `#[avro(flatten)]`. The fields keep their names, as the flattened type gives them (`[AvroName]`, `FieldNames`), and flattening nests.

```csharp
[AvroSerializable] public partial class Audit { public string CreatedBy { get; set; } = ""; public DateTimeOffset CreatedAt { get; set; } }

[AvroSerializable] public partial class Document
{
    public string Title { get; set; } = "";
    [AvroFlatten] public Audit Audit { get; set; } = new();   // fields: Title, CreatedBy, CreatedAt
}
```

- **Not nullable:** the member may not be nullable. Writing a value whose flattened member is `null` throws.
- **Readers** create the member with its type's parameterless constructor, which must be accessible, when the member is `null`.
- **Two fields with one name** are an error (AVROGEN105). So is an attribute that describes the member's own field, such as `[AvroName]` or `[AvroDefault]` (AVROGEN112). Put those on the flattened type's members.

**Not yet supported** (each is an error that says so): generic types, structs, enums with values other than 0, 1, 2 and so on, other collection types, and narrow integer types such as `short`. [The design](design.md#655-scope-of-the-first-version-and-what-comes-later) lists what comes later.

Inside the type, `AvroTypeInfo` names the generated static property, so the non-generic `AvroSharp.Serialization.AvroTypeInfo` class needs its full name there.

### Finding a type's serializers: `AvroTypes`

[`AvroTypes`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.AvroTypes.html) gives a type's schema and its read and write functions, by type argument (`AvroTypes.Get<Order>()`) or by `Type` (`AvroTypes.TryGet(type, out var info)`), without reflection. It's for integrations and generic code, and for code that has only a `Type`.

**What's registered:**
- Every generated type, from `.avsc` files or `[AvroSerializable]`. On .NET 5 and later with C# 9 or later, a type registers itself when its assembly loads. Elsewhere, call `AvroTypes.Register(Order.AvroTypeInfo)` once.
- The primitives: `bool`, `int`, `long`, `float`, `double`, `string` and `byte[]`.

## Diagnostics

| ID | Severity | Meaning |
|---|---|---|
| AVROGEN001 | Error | A schema file is not a valid Avro schema. The location is the file, line and column. |
| AVROGEN002 | Error | The project does not reference the AvroSharp runtime package. |
| AVROGEN003 | Error | Code generation failed, for example for a union of two branches with the same C# type, or because the project uses C# 7.0 or 7.1. |
| AVROGEN004 | Error | `AvroSharpApacheCompatible` is set, but the project does not reference Apache.Avro. |
| AVROGEN005 | Info | A property or type was renamed to avoid a clash with another member or a C# rule (for example `user_id` and `userId` in one record). |
| AVROGEN006 | Warning | An `AvroSharp…` MSBuild property has a value the generator doesn't recognize, for example `AvroSharpLogicalTypes` set to `rwa`. The message names the property and the value used instead. Also reported for an `AvroSharpNamespaceMap`, `AvroSharpTypeOverrides` or `AvroSharpLogicalTypeConverters` entry that is not valid or repeats a name. |
| AVROGEN007 | Warning | An Avro IDL file has a doc comment (`/** ... */`) where it documents nothing, as Java's IDL reader warns. |
| AVROGEN008 | Error | `AvroSharpUnionTypes` is `union`, but the project has no C# union types: its C# version is below 15, or its target framework has no `UnionAttribute` (see [C# union types](#c-union-types)). |

The `[AvroSerializable]` generator reports these at the code. On an error, the type gets no generated code:

| ID | Severity | Meaning |
|---|---|---|
| AVROGEN101 | Error | The type is not a `partial` class, struct or record, or it is abstract, static or a `ref struct`. |
| AVROGEN102 | Error | A member's type has no Avro mapping, or is not the type its field is read as. The message names the type to use. |
| AVROGEN103 | Error | A `decimal` member has no `[AvroDecimal]`. |
| AVROGEN104 | Error | A name is not a valid Avro name. |
| AVROGEN105 | Error | Two members have the same Avro field name. |
| AVROGEN106 | Error | An `[AvroDefault]` is not JSON, or not a value of the field's schema. |
| AVROGEN107 | Error | The type, or a type it is nested in, is generic or `private`, or a type it is nested in is not `partial`. |
| AVROGEN108 | Error | A parameter of the type's primary constructor has no field and no default value. |
| AVROGEN109 | Error | The fields are declared in more than one file without `[AvroFieldPosition(n)]` on each. |
| AVROGEN110 | Error | `[AvroUnion]` is not on an `object` member or a member of a base type of its branches. Or a union's list (`[AvroUnion]`, or a base's `[AvroDerivedType]`) has a type that is not an `[AvroSerializable]` class deriving from the member's type, has one type twice, or has a type after one it derives from. |
| AVROGEN111 | Error | A member uses a class that is not `[AvroSerializable]`, or whose attribute has errors. |
| AVROGEN112 | Error | An Avro attribute doesn't apply to the member it's on, so the schema would not be the one it asks for. |
| AVROGEN113 | Error | Two C# types define the same Avro name. |
| AVROGEN114 | Error | A `DateTime` member has no logical type. |
| AVROGEN116 | Error | A `[Flags]` enum's values are not 0, 1, 2 and so on, in declaration order. |
| AVROGEN117 | Error | A member has the name of one the generator adds, such as `Schema` or `Write`. |
| AVROGEN118 | Error | Code generation failed; the message says why. |
| AVROGEN119 | Error | A member's converter (`[AvroConverter]`, or `[assembly: AvroLogicalTypeConverter]` for its type) doesn't fit: it isn't a struct, doesn't implement `IAvroConverter<,>` once, converts another type, or converts from a type that isn't an Avro primitive, `byte[]` or a built-in logical type. |
| AVROGEN120 | Error | `[AvroFlatten]` is on a member that is nullable, is not of an `[AvroSerializable]` class, would flatten a type into itself, or whose type has no accessible parameterless constructor. |

## Requirements

- **To build:** the generator needs the .NET 10 SDK, or Visual Studio 2026 or later, because it runs AvroSharp inside the compiler ([#20](https://github.com/AvroSharp/AvroSharp/issues/20)). Older SDKs cannot load it; [the design notes](design.md) record what fails.
- **To run:** the generated code works on every target AvroSharp supports: .NET 8, 10 and 11, .NET Standard 2.0 and 2.1, and so .NET Framework.
- **C# version:** the generated code needs C# 7.2 or later. The generator reports AVROGEN003 for a project on C# 7.0 or 7.1. For the [command-line tool's](cli.md) `--language-version` and [`CodeGenOptions.LanguageVersion`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.CodeGen.CodeGenOptions.LanguageVersion.html), 7 means C# 7.2 or later.

A build with an older SDK can use the [command-line tool](cli.md) instead, and compile the generated files as ordinary sources.

## Using the generator from source

A package reference is the supported way. A project in the same repository as a build of the generator can reference its project instead, as this repository's samples, tests and benchmarks do ([`build/UseLocalGenerator.targets`](https://github.com/AvroSharp/AvroSharp/blob/main/build/UseLocalGenerator.targets)): as an `Analyzer` project reference, with the generator's own dependencies (`AvroSharp.dll` and `AvroSharp.CodeGen.dll`) added as analyzers, and the package's `build/AvroSharp.Generators.props` and `.targets` imported, which pass the `AvroSharp*` properties to the compiler. The package does all of this itself. [The GeneratorPackage sample](https://github.com/AvroSharp/AvroSharp/tree/main/samples/GeneratorPackage#building-the-generator-from-source) has the details and caveats.
