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

The release gate for 1.4.0: an AMD EPYC 7543, Ubuntu 22.04, .NET 10 (2026-12-24). **Faster** is Apache.Avro's mean time divided by AvroSharp's: 2.00× means AvroSharp takes half the time. The [full report](reviews/2026-12-24-gate-1.4.0.md) has every case, on .NET 8 too, with times and allocations.

| Area | Faster than Apache.Avro |
|---|---|
| Records, generated code | read **4.50×**, write **7.04×** |
| Records, `[AvroSerializable]` types | read 4.78×, write 7.17× |
| Records, generic model | read 3.04×, write 4.47× |
| Wide records (140 fields) | generated 5.16–6.95×, generic 2.10–4.21× |
| Schema evolution (reading an older schema version) | generated 3.05×, generic 1.72–2.47× |
| Container reads (null, deflate, snappy) | generated 7.43–8.85×, generic 4.46–5.48× |
| Container reads, xz | generated 9.41×, generic 6.45–7.19× |
| Container reads, bzip2 | 2.07–2.43× |
| Container writes (null, deflate, snappy) | generated 6.31–9.72×, generic 4.60–6.62× |
| Container writes, xz | 1.61–1.67× |
| Container writes, bzip2 | 1.02–1.03× (both libraries compress with SharpZipLib) |
| Telemetry and counter records, generic model | read 4.97–6.57×, write 4.30–9.94× |
| Primitive arrays of 1,000 items, generic model | read 16.35–63.73×, write 16.34–274.04× |
| Logical types (decimal, uuid, timestamp) | read 2.04–6.63×, write 1.55–6.50× |
| Varint decode / encode | 1.99–4.16× / 1.27–10.44× |
| Binary encoding (longs, strings, mixed values) | 1.19–2.20× |
| Bulk long reads | 3.67–13.03× |
| Schema parsing | 2.14–2.90× |

- **AvroSharp was faster in all 220 comparisons, on .NET 8 and .NET 10.** Apache.Avro's zstandard codec doesn't run on that machine, so zstandard files weren't compared.
- **Writes allocate close to nothing:** 6 KB for a whole container file with the null, deflate and snappy codecs, against 5.9 MB or more for Apache.Avro.
- **xz writes** allocate 1.5 MB per file, against 11.7 MB. In the gate run they allocated 12.7 MB, more than Apache.Avro, because of Lzma.Net 5.8.5.4; 1.4.0 uses 5.8.5.5, which fixes that. The allocation was measured again with it, on another machine; the times were not.
- **On a laptop:** the [full run of 2026-09-28](reviews/2026-09-28-benchmarks.md), on an i7-12800H with .NET 10 and the 0.1.1 code, has zstandard too: files with the null, deflate, snappy and zstandard codecs read 5.98–7.36× faster with generated code.

Earlier gates: for 1.0.0-rc.1, 330 of 330 comparisons passed on the EPYC 7543 with .NET 8, 9 and 10. For 1.0.0 it ran on an i7-12800H, the EPYC 7543 and a Ryzen 5 3500U: every comparison passed apart from single-value varint writes on the Ryzen, the Zen+ exception below (#168), and one bzip2 container write on the i7 (0.98×), where both libraries compress with the same SharpZipLib.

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

- [Release gate for 1.4.0, 2026-12-24](reviews/2026-12-24-gate-1.4.0.md): every comparison on an EPYC 7543 with .NET 8 and .NET 10.
- [Full benchmark run, 2026-09-28](reviews/2026-09-28-benchmarks.md): every benchmark on an i7-12800H with .NET 10.
- [Generated code, 2026-09-26](reviews/2026-09-26-generated-code.md): generated serializers against the generic model and Apache.Avro.
- [`[AvroSerializable]` types, 2026-10-01](reviews/2026-10-01-attribute-generator.md): the attribute-driven generator's serializers against generated code and Apache.Avro.
- [Varints and parsing on CPUs with fast PDEP](reviews/2026-09-28-varints-parse-fast-pdep.md) and [without it](reviews/2026-09-28-varints-parse-slow-pdep.md).
- [Performance review, 2026-09-25](reviews/2026-09-25-performance.md): the hot paths against Apache.Avro.
