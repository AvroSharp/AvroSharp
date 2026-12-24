# AvroSharp and Apache.Avro

[Apache.Avro](https://www.nuget.org/packages/Apache.Avro) is the Apache Software Foundation's C# library for Avro. AvroSharp is an independent implementation of the same [specification](https://avro.apache.org/docs/1.12.0/specification/), written from the specification for current .NET. The two read and write the same bytes: AvroSharp's interop tests check it against Apache.Avro 1.12.2 in both directions, and against files that Apache Avro Java wrote.

This page covers what AvroSharp does differently, where Apache.Avro is the better fit, and how to move code over.

On this page:
- [At a glance](#at-a-glance)
- [Speed and allocations](#speed-and-allocations)
- [Generated code instead of reflection](#generated-code-instead-of-reflection)
- [Following the specification](#following-the-specification)
- [Hostile input](#hostile-input)
- [More of the Avro ecosystem in one library](#more-of-the-avro-ecosystem-in-one-library)
- [When Apache.Avro is the better fit](#when-apacheavro-is-the-better-fit)
- [Moving from Apache.Avro](#moving-from-apacheavro)

## At a glance

| | AvroSharp | Apache.Avro 1.12.2 |
|---|---|---|
| Speed | faster on every benchmark: records 1.95–6.18×, container reads up to 22×, schema parsing up to 2.07× ([benchmarks](benchmarks.md)) | the baseline |
| Allocations | no more than Apache.Avro on any benchmark; a container file written with under 6 KB (except with xz) | 5.7 MB for the same container file |
| Code generation | a source generator: types are generated while the project builds ([guide](code-generation.md)); or the `avrosharp` tool ([CLI](cli.md)) | the `avrogen` tool |
| Serializers | generated, with no reflection; Native AOT and trimming compatible, checked by a Native AOT build in CI | specific reader and writer driven by the schema and reflection at run time |
| Codecs | null, deflate, snappy, zstandard, bzip2, xz: two packages, fully managed | null and deflate, and a satellite package per codec |
| Schema registries | Confluent, Confluent GUID, Apicurio and AWS Glue framing, with no client dependency; serializers for Confluent.Kafka, KafkaFlow, Azure Schema Registry and AWS Glue in add-on packages, new in 1.0.0 ([integrations](integrations.md)) | not included; Confluent's and Microsoft's Avro serializers are built on it |
| Specification | follows it where Apache.Avro 1.12.2 deviates ([details](#following-the-specification)) | five deviations pinned by AvroSharp's tests |
| Hostile input | bounded memory and nesting for malformed or hostile data and schemas; fuzzed nightly | — |
| Targets | .NET 8, 10 and 11, .NET Standard 2.0 and 2.1 (so .NET Framework) | .NET Standard 2.0 and 2.1 |
| License | MIT | Apache 2.0 |
| Maturity | 1.0: stable, following semantic versioning | the long-standing reference implementation |

## Speed and allocations

A release requires every AvroSharp benchmark to be faster than its Apache.Avro counterpart and to allocate no more ([the performance gate](benchmarks.md#the-performance-gate)). On the last full run written up (i7-12800H, .NET 10):

- **Generated records** read 3.95× and write 6.18× faster; the generic model reads 1.95× and writes 3.93× faster.
- **Container files** read 2.9–7.4× faster with the fast codecs, and up to 22× with xz; writes are 3.5–10× faster.
- **Reading an older schema version** is 2.72× faster with generated code.
- **Writes allocate close to nothing**: under 6 KB for a whole container file, against 5.7 MB (xz takes 777 KB).

Where the gain comes from:
- **Generated serializers** call the writer and reader directly, in schema order, with no schema walk, boxing or virtual calls per value.
- **Spans and buffer writers**: [`AvroWriter`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroWriter.html) and [`AvroReader`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroReader.html) work over `Span<byte>`, `IBufferWriter<byte>` and `ReadOnlySequence<byte>`, with pooled buffers and no per-value streams.
- **A value type for generic data**: [`AvroValue`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.AvroValue.html) holds any Avro value without boxing, and arrays of primitives are stored as the primitives.
- **Fast primitives**: varints decoded and encoded without a loop per byte where the CPU allows, and bulk array reads, each kept only if it beats Apache.Avro on every tested CPU, with one exception for single-value writes on Zen+ CPUs ([rules](benchmarks.md#rules-for-fast-paths)).

The [benchmarks page](benchmarks.md) has the full table and how to run it yourself.

## Generated code instead of reflection

AvroSharp's [source generator](code-generation.md) turns `.avsc` files into C# types as the project builds: there is no separate generation step to run and no generated code to check in, and the types update as the schemas change. Each record gets serializers that write and read its fields directly, so they work with Native AOT and trimming; CI publishes a Native AOT app and fails on any trim or AOT warning.

Generated types also get what hand-written code usually adds around Avro:
- `ToAvroBytes()`/`FromAvroBytes()`, and writing into caller memory without allocating (`TryWriteAvroBytes`);
- reading into an existing instance, reusing its collections (`ReadFrom`);
- schema defaults applied by the constructor;
- `DateOnly`, `TimeOnly`, `DateTimeOffset`, `Guid` and `decimal` for logical types, with decimals written exactly or rejected, never rounded;
- [`IAvroSerializable<T>`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Serialization.IAvroSerializable-1.html) on .NET 8 and later, so files, streams and messages take the type with no delegates.

The generator also works the other way round. A `partial` class you wrote, marked [`[AvroSerializable]`](code-generation.md#from-c-types-avroserializable), gets its schema and the same serializers from its members. Apache.Avro's reflect API does that job at run time: `ReflectWriter<T>` and `ReflectReader<T>` read and write existing classes, against a schema you write, by reflection. With `[AvroSerializable]` the schema comes from the class, and the code is generated at compile time. On the order record of the benchmarks, that's 4.7× faster reads and 7.2× faster writes than Apache.Avro ([the run](reviews/2026-10-01-attribute-generator.md)).

## Following the specification

AvroSharp follows the Avro 1.12 specification, and matches Apache Avro Java where the specification leaves a choice. Where Apache.Avro 1.12.2 (C#) differs from the specification, AvroSharp's tests pin Apache's behavior, so a change in a later Apache release is noticed:

| Case | Specification and AvroSharp | Apache.Avro 1.12.2 |
|---|---|---|
| `uuid` on `fixed(16)` | a valid logical type (1.12) | rejects the schema |
| `fixed` of size 0 | valid | rejects it |
| a `fixed` with a logical type, in canonical form | the fixed definition stays | the definition is dropped, leaving only the name |
| the empty namespace `""` inside a namespace | the null namespace | inherits the enclosing namespace |
| a null-namespace type referenced from inside a namespace | found, as in Java | an undefined name |

Also checked against Java:
- **Canonical form and fingerprints** pass all 34 of Apache's test vectors.
- **[`ToJson()`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchema.ToJson.html)** writes a schema as Java's `Schema.toString()` does, byte for byte (attribute order, and numbers as Java prints them), so registering AvroSharp's text finds the version a Java client registered.
- **Schema resolution** picks union branches by full name, then by unqualified name, then by promotion, as Java does, and applies reader aliases before names.
- **Container files** from Java, in every codec, are read, and Java reads the ones AvroSharp writes.
- **A container file's schema** is read as Java reads it, without validating names or defaults: a field named `user-id`, or a `"default": null` on a `string` field, is common in files that Java and older tools wrote, and the data is readable. Java's other leniencies there are accepted too: a `"doc"` or an enum's `"default"` of `null`, and a `namespace` that is not a string. Schemas given to `AvroSchema.Parse` are still validated.
- **Sort order:** [`AvroValueComparer`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.AvroValueComparer.html) and [`AvroBinaryComparer`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.AvroBinaryComparer.html) compare values and encoded data in the specification's order, honoring a field's `"order"`. The tests check them against Java's `BinaryData.compare` on every pair of 250 records. Java's `GenericData.compare` differs from the specification and from its own `BinaryData.compare` in two ways, and AvroSharp doesn't copy them: it compares `bytes` as signed values (`0x80` before `0x7F`), and a `java.lang.String` by UTF-16 code units (U+1F600 before U+E000). Apache.Avro (C#) has no comparer.
- **Logical types don't take part in schema resolution,** as in Java. A decimal of another scale or precision is read with the reader's, so `1.23` written with scale 2 reads as `0.123` with scale 3. The specification says such decimals don't match, but Java reads them, so AvroSharp does too, and files Java reads stay readable. [`AvroSchemaCompatibility`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroSchemaCompatibility.html) warns about it (`DecimalChanged`), and fails it with `WarningsAsErrors`.

## Hostile input

Avro data often comes from outside the process: files, messages, and schemas embedded in them. AvroSharp bounds what malformed or hostile input can make it do, and reports it as [`AvroDataException`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.AvroDataException.html) or [`AvroSchemaException`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.AvroSchemaException.html):
- **Memory:** every length is checked against the remaining input before anything is allocated; container blocks, schemas in file headers, stream objects and zero-size values have limits.
- **Nesting:** records, arrays and maps are limited in depth, and the thread's stack is checked, so a hostile schema cannot overflow the stack.
- **Codecs:** a corrupt block ends in `InvalidDataException`, never in a library's internal exception.
- **Fuzzing:** [libFuzzer targets](../fuzz/README.md) cover the readers, and run every night.

The limits are options ([`GenericDatumReaderOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.GenericDatumReaderOptions.html), [`AvroFileReaderOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileReaderOptions.html), [`AvroStreamOptions`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Streams.AvroStreamOptions.html)) with defaults that fit ordinary data.

## More of the Avro ecosystem in one library

- **Every codec in the specification**: `null` and `deflate` in AvroSharp, and snappy, zstandard, bzip2 and xz in [AvroSharp.Codecs](https://www.nuget.org/packages/AvroSharp.Codecs), on fully managed libraries with no native binaries.
- **Schema registries**: Confluent (4-byte ID and GUID), Apicurio and AWS Glue wire framing ([`AvroRegistryMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroRegistryMessage.html)), with an ID resolver you supply ([`IAvroSchemaIdResolver`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.IAvroSchemaIdResolver.html)), and no registry client dependency ([guide](../README.md#schema-registries)). Serializers for Confluent.Kafka, KafkaFlow, Azure Schema Registry and AWS Glue, without Apache.Avro, are add-on packages, new in 1.0.0 ([integrations](integrations.md)).
- **Single-object encoding** ([`AvroMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroMessage.html)) with a schema store ([`AvroSchemaStore`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroSchemaStore.html)) selecting the writer schema by fingerprint ([guide](../README.md#single-object-encoding)).
- **Streams of objects** without a container, for sockets and pipes ([guide](../README.md#streams-of-objects)).
- **Asynchronous container files**, with no synchronous I/O, and pipelined reading that decompresses the next block while the current one is decoded.
- **JSON encoding** of the generic model, checked against Apache.Avro's JSON encoder and decoder.
- **Java's generic helpers**: records with defaults and a builder ([`GenericRecordBuilder`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.GenericRecordBuilder.html), like Java's `GenericRecordBuilder`), validation without writing ([`GenericDatumWriter.Validate`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.GenericDatumWriter.Validate.html)), deep copies, and random values of a schema for tests ([`AvroRandomData`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Generic.AvroRandomData.html), like Java's `RandomData`).
- **Protocols** (`.avpr`) as Java reads and writes them ([`AvroProtocol`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.AvroProtocol.html)), for their types; there is no RPC.
- **Avro IDL** (`.avdl`), which Apache.Avro for C# can't read: [AvroSharp.Idl](https://github.com/AvroSharp/AvroSharp/tree/main/src/AvroSharp.Idl) reads it as Java's IDL reader does, imports included, and writes it.
- **Canonical forms and fingerprints** (CRC-64-AVRO, MD5, SHA-256: [`SchemaFingerprint`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Schemas.SchemaFingerprint.html)), also from the command line ([CLI](cli.md#schema-fingerprint)).

## When Apache.Avro is the better fit

- **You serialize classes you can't change.** Apache.Avro's reflect API works with any class, at run time. AvroSharp's `[AvroSerializable]` needs a `partial` class it can add to, and doesn't support `init`-only members or primary constructors yet.
- **You want the Apache Software Foundation's implementation**, maintained alongside the other Avro languages.

## Moving from Apache.Avro

[Migrating from Apache.Avro](migrating-from-apache-avro.md) maps the APIs one by one, with code for both libraries. The two libraries interoperate on the wire, so services can move one at a time. Within one codebase:

1. **Generate types that work with both.** Reference `AvroSharp.Generators` and set `<AvroSharpApacheCompatible>true</AvroSharpApacheCompatible>`. The generated classes replace avrogen's: code written for them compiles unchanged (the same property names, `_SCHEMA` and `Schema`), and Apache's `SpecificDatumWriter<T>`/`SpecificDatumReader<T>` still accept them. See [the compatibility mode](code-generation.md#migrating-from-avrogen-the-apacheavro-compatibility-mode).
2. **Move call sites one at a time** to AvroSharp's serializers: `order.ToAvroBytes()`, [`AvroFileWriter.Create<Order>(stream)`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileWriter.Create.html), [`AvroFileReader.Open<Order>(stream)`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Containers.AvroFileReader.Open.html), [`AvroMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroMessage.html), [`AvroRegistryMessage`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.Messages.AvroRegistryMessage.html).
3. **Drop the compatibility mode and the Apache.Avro reference** when nothing uses Apache's API any more. The types then use .NET types for logical types (`DateOnly`, `decimal`) and, by default, PascalCase properties; set `AvroSharpPropertyNames` to `avro` to keep the field names.

If you check in generated code, the [`avrosharp` tool](cli.md#coming-from-avrogen) takes the place of `avrogen`, with `--apache-compatible` for step 1.

---

Apache Avro, Avro and Apache are trademarks of The Apache Software Foundation. AvroSharp is an independent project and is not endorsed by or affiliated with the Apache Software Foundation.
