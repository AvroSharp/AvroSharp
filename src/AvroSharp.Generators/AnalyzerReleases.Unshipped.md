; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
AVROGEN119 | AvroSharp | Error | A converter of a member does not fit it, or does not convert from an Avro value
AVROGEN120 | AvroSharp | Error | [AvroFlatten] does not fit a member: not an [AvroSerializable] class, nullable, or flattened into itself
AVROGEN007 | AvroSharp | Warning | A warning in an Avro IDL file, such as an out-of-place documentation comment
AVROGEN008 | AvroSharp | Error | AvroSharpUnionTypes is union, but the project has no C# union types: C# 15 and UnionAttribute

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
AVROGEN115 | AvroSharp | Error | A member is init-only, which [AvroSerializable] types may have now
