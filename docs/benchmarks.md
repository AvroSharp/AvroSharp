# Benchmarks

AvroSharp is measured against [Apache.Avro](https://www.nuget.org/packages/Apache.Avro) 1.12.2 with [BenchmarkDotNet](https://benchmarkdotnet.org/), on the same schemas and the same data. Being faster on every benchmark, and allocating no more, is a release gate: [the performance gate](#the-performance-gate) checks it.

On this page:
- [Results](#results)
- [What is measured](#what-is-measured)
- [Running the benchmarks](#running-the-benchmarks)
- [The performance gate](#the-performance-gate)
- [Rules for fast paths](#rules-for-fast-paths)
- [Confluent Schema Registry serializers](#confluent-schema-registry-serializers)
- [Recorded runs](#recorded-runs)

## Results

The last full run of the suite written up: an Intel Core i7-12800H, Windows 11, .NET 10, on the 0.1.1 library code (2026-09-28). **Faster** is Apache.Avro's mean time divided by AvroSharp's: 2.00× means AvroSharp takes half the time. The [full report](reviews/2026-09-28-benchmarks.md) has every case, with times and allocations.

| Area | Faster than Apache.Avro |
|---|---|
| Records, generated code | read **3.95×**, write **6.18×** |
| Records, generic model | read 1.95×, write 3.93× |
| Schema evolution (reading an older schema version) | generated 2.72×, generic 1.32× |
| Container reads (null, deflate, snappy, zstandard) | generated 5.98–7.36×, generic 2.90–3.72× |
| Container reads, xz | generated 22.39×, generic 10.91–11.72× |
| Container reads, bzip2 | 1.63–2.11× |
| Container writes (null, deflate, snappy, zstandard, xz) | generated 5.19–10.35×, generic 3.46–6.44× |
| Container writes, bzip2 | 1.04–1.05× (both libraries compress with SharpZipLib) |
| Showcase scenarios (telemetry, counters, primitive arrays) | read 1.73–4.42×, write 3.77–20.20× |
| Varint decode / encode | 1.42–3.16× / 1.09–4.52× |
| Binary encoding (longs, strings, mixed values) | 1.19–1.98× |
| Bulk long reads | 2.02–3.27× |
| Schema parsing | 1.08–1.58× |

- **Every one of the 94 AvroSharp rows is faster than Apache.Avro, and none allocates more.** Writes allocate close to nothing: under 6 KB for a whole container file, against 5.7 MB for Apache.Avro, except xz at 777 KB.
- **Generated code is about twice as fast as the generic model** for records, resolution and container reads.

Changes since that run, measured on the same machine and recorded in the [changelog](../CHANGELOG.md):
- **Primitive arrays in the generic model** are stored as the primitives themselves (#23): reading an array of 1,000 items is 6.6–16.6× faster than Apache.Avro, up from 1.7–2.8×.
- **Schema parsing** of a small schema is 2.07× faster than Apache.Avro, up from 1.08× (#103).
- **Varint encode** of 3-byte values is 1.52× faster than Apache.Avro, up from 1.09× (#102).
- **Wide records** (140 fields): a generated read takes 525 ns, against 729 ns before (#113).
- **Types with `[AvroSerializable]`** (#31) run the same serializers as generated code. On an EPYC 7543 a record reads 4.7–4.8× and writes 7.2–7.4× faster than Apache.Avro, as fast as the type generated from `.avsc` ([the run](reviews/2026-10-01-attribute-generator.md)).

The performance review ([#135](https://github.com/AvroSharp/AvroSharp/issues/135)), measured on an EPYC 7543, made decimal writes 2.9× faster (62 µs per 1,024 `decimal(18,4)` values on bytes, against 94 µs for Apache.Avro), made `uuid` strings faster than Apache.Avro both ways, and made schema parsing 9–13% faster and the resolving generic reader 9–10% faster. The [changelog](../CHANGELOG.md) has the details.

For 1.0.0-rc.1 the gate passed on an EPYC 7543 with .NET 8, 9 and 10: 330 of 330 comparisons were faster than Apache.Avro and allocated no more. For 1.0.0 it ran on an i7-12800H, the EPYC 7543 and a Ryzen 5 3500U: every comparison passed apart from single-value varint writes on the Ryzen, the Zen+ exception above (#168), and one bzip2 container write on the i7 (0.98×), where both libraries compress with the same SharpZipLib.

## What is measured

The suite is in [`bench/AvroSharp.Benchmarks`](https://github.com/AvroSharp/AvroSharp/tree/main/bench/AvroSharp.Benchmarks). Each class compares AvroSharp with Apache.Avro's equivalent API; [Chr.Avro](https://github.com/ch-robinson/dotnet-avro) appears in schema parsing for reference, and is not gated.

| Class | What it measures |
|---|---|
| `GenericRecordBenchmarks` | Writing and reading one order record: AvroSharp's generic model, the type generated from `.avsc`, and the same type written in C# with `[AvroSerializable]`, against Apache.Avro's generic datum writer and reader. |
| `WideRecordBenchmarks` | A 140-field record of mostly optional primitives, the shape of many production event schemas. |
| `ShowcaseBenchmarks` | Telemetry and counter records, and arrays of 1,000 ints, longs, doubles and booleans. |
| `ResolutionBenchmarks` | Reading a record written with version 1 of a schema as version 2: a dropped field, promotions, added defaults, reordered enum symbols; and reading with record, array, map and bytes defaults. |
| `LogicalTypeBenchmarks` | Converting and coding 1,024 logical values, as generated code does per field: `decimal(18,4)` on bytes and on fixed, `uuid` on a string and on fixed, and `timestamp-micros`. Each logical type and operation is a group with its own Apache.Avro baseline. |
| `MessageBenchmarks` | Reading one single-object message and one registry-framed message: the schema lookup and the decode. Not gated, since Apache.Avro's C# library has neither. |
| `ContainerBenchmarks` | Writing and reading a file of 1,000 orders, per codec (null, deflate, snappy, zstandard, bzip2, xz), synchronous, asynchronous and pipelined. |
| `ParallelContainerBenchmarks` | Writing and reading a file of 50,000 orders with deflate, zstandard and xz, on one thread and with 4 and 8 blocks at the same time (#303). Not gated, since Apache.Avro's C# library has no equivalent. |
| `SchemaParseBenchmarks` | Parsing a small and a large schema, and parsing plus the CRC-64-AVRO fingerprint, as a schema registry client does. |
| `BinaryEncodingBenchmarks` | Encoding and decoding 64K random longs, strings and mixed values with the low-level writer and reader ([`AvroWriter`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroWriter.html) and [`AvroReader`](https://avrosharp.github.io/AvroSharp/docs/api/AvroSharp.IO.AvroReader.html)). |
| `VarintBenchmarks` | 64K varints of each encoded length from 1 to 10 bytes, and of random lengths. |
| `BulkReadBenchmarks` | Reading 64K array items in bulk, against Apache.Avro and against AvroSharp's own one-at-a-time loop. |

Both libraries read and write the same logical data. The encoding, varint, bulk-read and showcase benchmarks draw random values with fixed seeds, so every run sees the same bytes and the branch predictor cannot learn a pattern.

## Running the benchmarks

Run from the repository root, on a quiet machine, with the .NET 10 SDK:

```shell
# Everything, on .NET 10
dotnet run -c Release --project bench/AvroSharp.Benchmarks -f net10.0 -- --filter '*' --memory

# One class, or one method
dotnet run -c Release --project bench/AvroSharp.Benchmarks -f net10.0 -- --filter '*ContainerBenchmarks*' --memory
dotnet run -c Release --project bench/AvroSharp.Benchmarks -f net10.0 -- --filter '*GenericRecordBenchmarks.AvroSharp_Read'

# Several runtimes in one run
dotnet run -c Release --project bench/AvroSharp.Benchmarks -f net10.0 -- --filter '*' --runtimes net8.0 net10.0 --memory
```

The arguments after `--` are [BenchmarkDotNet's](https://benchmarkdotnet.org/articles/guides/console-args.html): `--list flat` lists the benchmarks, `--affinity 1` pins the run to one core for steadier numbers, and `--job short` gives a quick, rough answer. Reports go to `BenchmarkDotNet.Artifacts/results`.

## The performance gate

```shell
dotnet run -c Release --project bench/AvroSharp.Benchmarks -f net10.0 -- --filter '*' --runtimes net8.0 net10.0 --memory --gate
```

With `--gate`, the process exits non-zero unless, in every group (class, category, parameters and runtime), each `AvroSharp_*` benchmark is faster than the Apache.Avro baseline **and** allocates no more. A release needs the gate to pass.

A benchmark the gate can't check fails it too, so a benchmark can't drop out of the gate unnoticed:
- an `AvroSharp_*` benchmark whose group has no `ApacheAvro_*` baseline;
- an `ApacheAvro_*` benchmark that isn't its group's baseline;
- a benchmark named neither way.

Two categories mark the exceptions. `Ungated` is for AvroSharp features that Apache.Avro has no equivalent for: single-object and registry messages, and `uuid` on `fixed`. `ReferenceOnly` is for other libraries, such as Chr.Avro, reported next to the baseline; `AvroSharpScalar_*` benchmarks, AvroSharp's own one-at-a-time loop in `BulkReadBenchmarks`, are reported the same way. The gate runs on real hardware, not in CI, where shared runners make timings meaningless.

## Rules for fast paths

A SIMD or bulk path stays only if it beats Apache.Avro on every tested CPU, and AvroSharp's plain scalar loop on current CPUs, on uniform and on mixed data ([#29](https://github.com/AvroSharp/AvroSharp/issues/29), revised in [#135](https://github.com/AvroSharp/AvroSharp/issues/135)). The one exception is Zen+ CPUs, such as the Ryzen 5 3500U: there, single-value writes may tie with Apache.Avro or lose to it in some processes ([#168](https://github.com/AvroSharp/AvroSharp/issues/168), still open); bulk writes and every other path must still be faster. A result within 3% of the scalar loop counts as noise; anything slower by more than 3% removes the path. A CPU more than 10 years old may be slower than the loop, but a change never makes a current CPU slower. The paths are measured on x64; there is no Arm64 machine to benchmark on, and CI tests the same paths on Arm64. No path is picked by CPU vendor at startup. The [design notes](design.md) record the decisions and the machines they were measured on: an i7-12800H, an EPYC 7543, an i5-3570K and a Ryzen 5 3500U.

## Confluent Schema Registry serializers

`bench/AvroSharp.Confluent.Benchmarks` measures AvroSharp.Confluent against Confluent's Avro serializer (on Apache.Avro) and Chr.Avro.Confluent 10.13.1, writing and reading one order (a record with a decimal, a timestamp, an enum, an array, a map and a nullable string). It runs on an in-memory registry, so the numbers are the serializers' own costs, not a network's. Every library runs on Confluent 2.14.0, the newest that Chr.Avro.Confluent, whose repository is archived, accepts. Its own gate isn't part of [the performance gate](#the-performance-gate).

```
dotnet run -c Release -f net10.0 --project bench/AvroSharp.Confluent.Benchmarks -- --filter *SerdeBenchmarks*
```

An i7-12800H, Windows 11, .NET 10, 2026-11-04 (BenchmarkDotNet's short job). Times are per message; *before* is the 1.0.1 code, *after* is the code of #197.

| One message at a time | Confluent | Chr.Avro | AvroSharp before | AvroSharp after |
|---|---|---|---|---|
| Serialize, async | 1,902 ns, 3,768 B | 410 ns, 832 B | 321 ns, 1,552 B | **130 ns, 224 B** |
| Serialize, sync (Confluent.Kafka's `ISerializer`) | | | 184 ns, 1,232 B | **118 ns, 152 B** |
| Deserialize, async | 4,244 ns, 4,504 B | 282 ns, 976 B | 906 ns, 1,288 B | **279 ns, 760 B** |
| Deserialize, sync | | | 260 ns, 808 B | 273 ns, 808 B |
| Serialize with `use.latest.version` | 2,387 ns, 4,200 B | 419 ns, 832 B | 318 ns, 1,592 B | **244 ns, 512 B** |
| Deserialize with `use.latest.version` | 4,796 ns, 4,920 B | 286 ns, 976 B | 971 ns, 1,632 B | **467 ns, 1,128 B** |

| Eight threads sharing one serializer | Confluent | AvroSharp before | AvroSharp after |
|---|---|---|---|
| Serialize, async | 1,944 ns | 261 ns | **57 ns** |
| Deserialize, async | 3,083 ns | 423 ns | **117 ns** |

- **Chr.Avro** always writes with the subject's latest schema, so its rows are the same with `use.latest.version` and without.
- **A message** allocates its bytes after the first one of a topic. The 152 B of the synchronous write is the message itself, and the asynchronous one adds its task. A read allocates the value, here an order with two items and a map; the synchronous read also copies the message, which Confluent's schema ID decoders take as memory.
- **With `use.latest.version`,** both serializers ask Confluent's client for the subject's latest schema on every message, as Confluent's serde does, so the latest version is picked up when it changes.

## Recorded runs

Each run that informed a decision is written up, with the machine, the code measured and what it led to. The [documentation index](README.md#reviews-and-measurements) lists them all; the most useful are:

- [Full benchmark run, 2026-09-28](reviews/2026-09-28-benchmarks.md): every benchmark on an i7-12800H with .NET 10.
- [Generated code, 2026-09-26](reviews/2026-09-26-generated-code.md): generated serializers against the generic model and Apache.Avro.
- [`[AvroSerializable]` types, 2026-10-01](reviews/2026-10-01-attribute-generator.md): the attribute-driven generator's serializers against generated code and Apache.Avro.
- [Varints and parsing on CPUs with fast PDEP](reviews/2026-09-28-varints-parse-fast-pdep.md) and [without it](reviews/2026-09-28-varints-parse-slow-pdep.md).
- [Performance review, 2026-09-25](reviews/2026-09-25-performance.md): the hot paths against Apache.Avro.
