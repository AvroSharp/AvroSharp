; Shipped analyzer releases
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 1.3.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
AVROMIG001 | AvroSharp.Migration | Info | Apache.Avro's Schema.Parse: use AvroSchema.Parse
AVROMIG002 | AvroSharp.Migration | Info | Apache.Avro's SchemaNormalization.ParsingFingerprint64: use AvroSchema.Fingerprint64
AVROMIG003 | AvroSharp.Migration | Info | SpecificDatumWriter of an AvroSharp generated type: use ToAvroBytes
AVROMIG004 | AvroSharp.Migration | Info | SpecificDatumReader of an AvroSharp generated type: use FromAvroBytes
AVROMIG005 | AvroSharp.Migration | Info | DataFileWriter of an AvroSharp generated type: use AvroFileWriter
AVROMIG006 | AvroSharp.Migration | Info | DataFileReader of an AvroSharp generated type: use AvroFileReader
