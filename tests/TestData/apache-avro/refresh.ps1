#!/usr/bin/env pwsh
# Re-downloads the vendored Apache Avro test data from a pinned commit.
param(
    [string] $Commit = '8fa2067f70e3012cb3fd9a8839cd97e8c7cc1772' # release-1.12.2
)

$ErrorActionPreference = 'Stop'
$files = [ordered]@{
    'schema-tests.txt'               = 'share/test/data/schema-tests.txt'
    'weather.avro'                   = 'share/test/data/weather.avro'
    'weather-sorted.avro'            = 'share/test/data/weather-sorted.avro'
    'weather-snappy.avro'            = 'share/test/data/weather-snappy.avro'
    'weather.json'                   = 'share/test/data/weather.json'
    'syncInMeta.avro'                = 'share/test/data/syncInMeta.avro'
    'messageV1/README.md'            = 'share/test/data/messageV1/README.md'
    'messageV1/test_message.bin'     = 'share/test/data/messageV1/test_message.bin'
    'messageV1/test_schema.avsc'     = 'share/test/data/messageV1/test_schema.avsc'
    'idl/AnnotationOnTypeReference.avdl' = 'lang/java/idl/src/test/idl/AnnotationOnTypeReference.avdl'
    'idl/cycle.avdl' = 'lang/java/idl/src/test/idl/cycle.avdl'
    'idl/extra/duplicateNameErrorParsing.avdl' = 'lang/java/idl/src/test/idl/extra/duplicateNameErrorParsing.avdl'
    'idl/extra/protocolSyntax.avdl' = 'lang/java/idl/src/test/idl/extra/protocolSyntax.avdl'
    'idl/extra/schemaSyntax.avdl' = 'lang/java/idl/src/test/idl/extra/schemaSyntax.avdl'
    'idl/input/bar.avpr' = 'lang/java/idl/src/test/idl/input/bar.avpr'
    'idl/input/baseball.avdl' = 'lang/java/idl/src/test/idl/input/baseball.avdl'
    'idl/input/baz.avsc' = 'lang/java/idl/src/test/idl/input/baz.avsc'
    'idl/input/comments.avdl' = 'lang/java/idl/src/test/idl/input/comments.avdl'
    'idl/input/cycle.avdl' = 'lang/java/idl/src/test/idl/input/cycle.avdl'
    'idl/input/echo.avdl' = 'lang/java/idl/src/test/idl/input/echo.avdl'
    'idl/input/foo.avsc' = 'lang/java/idl/src/test/idl/input/foo.avsc'
    'idl/input/forward_ref.avdl' = 'lang/java/idl/src/test/idl/input/forward_ref.avdl'
    'idl/input/import.avdl' = 'lang/java/idl/src/test/idl/input/import.avdl'
    'idl/input/interop.avdl' = 'lang/java/idl/src/test/idl/input/interop.avdl'
    'idl/input/leading_underscore.avdl' = 'lang/java/idl/src/test/idl/input/leading_underscore.avdl'
    'idl/input/mr_events.avdl' = 'lang/java/idl/src/test/idl/input/mr_events.avdl'
    'idl/input/namespaces.avdl' = 'lang/java/idl/src/test/idl/input/namespaces.avdl'
    'idl/input/nestedimport.avdl' = 'lang/java/idl/src/test/idl/input/nestedimport.avdl'
    'idl/input/player.avsc' = 'lang/java/idl/src/test/idl/input/player.avsc'
    'idl/input/position.avsc' = 'lang/java/idl/src/test/idl/input/position.avsc'
    'idl/input/reservedwords.avdl' = 'lang/java/idl/src/test/idl/input/reservedwords.avdl'
    'idl/input/schema_syntax_schema.avdl' = 'lang/java/idl/src/test/idl/input/schema_syntax_schema.avdl'
    'idl/input/simple.avdl' = 'lang/java/idl/src/test/idl/input/simple.avdl'
    'idl/input/status_schema.avdl' = 'lang/java/idl/src/test/idl/input/status_schema.avdl'
    'idl/input/unicode.avdl' = 'lang/java/idl/src/test/idl/input/unicode.avdl'
    'idl/input/union.avdl' = 'lang/java/idl/src/test/idl/input/union.avdl'
    'idl/input/uuid.avdl' = 'lang/java/idl/src/test/idl/input/uuid.avdl'
    'idl/logicalTypes.avdl' = 'lang/java/idl/src/test/idl/logicalTypes.avdl'
    'idl/output/baseball.avpr' = 'lang/java/idl/src/test/idl/output/baseball.avpr'
    'idl/output/comments.avpr' = 'lang/java/idl/src/test/idl/output/comments.avpr'
    'idl/output/cycle.avpr' = 'lang/java/idl/src/test/idl/output/cycle.avpr'
    'idl/output/echo.avpr' = 'lang/java/idl/src/test/idl/output/echo.avpr'
    'idl/output/forward_ref.avpr' = 'lang/java/idl/src/test/idl/output/forward_ref.avpr'
    'idl/output/import.avpr' = 'lang/java/idl/src/test/idl/output/import.avpr'
    'idl/output/interop.avpr' = 'lang/java/idl/src/test/idl/output/interop.avpr'
    'idl/output/leading_underscore.avpr' = 'lang/java/idl/src/test/idl/output/leading_underscore.avpr'
    'idl/output/mr_events.avpr' = 'lang/java/idl/src/test/idl/output/mr_events.avpr'
    'idl/output/namespaces.avpr' = 'lang/java/idl/src/test/idl/output/namespaces.avpr'
    'idl/output/nestedimport.avpr' = 'lang/java/idl/src/test/idl/output/nestedimport.avpr'
    'idl/output/reservedwords.avpr' = 'lang/java/idl/src/test/idl/output/reservedwords.avpr'
    'idl/output/schema_syntax.avsc' = 'lang/java/idl/src/test/idl/output/schema_syntax.avsc'
    'idl/output/simple.avpr' = 'lang/java/idl/src/test/idl/output/simple.avpr'
    'idl/output/status.avsc' = 'lang/java/idl/src/test/idl/output/status.avsc'
    'idl/output/unicode.avpr' = 'lang/java/idl/src/test/idl/output/unicode.avpr'
    'idl/output/union.avpr' = 'lang/java/idl/src/test/idl/output/union.avpr'
    'idl/output/uuid.avpr' = 'lang/java/idl/src/test/idl/output/uuid.avpr'
    'idl/putOnClassPath/OnTheClasspath.avdl' = 'lang/java/idl/src/test/idl/putOnClassPath/OnTheClasspath.avdl'
    'idl/putOnClassPath/OnTheClasspath.avpr' = 'lang/java/idl/src/test/idl/putOnClassPath/OnTheClasspath.avpr'
    'idl/putOnClassPath/OnTheClasspath.avsc' = 'lang/java/idl/src/test/idl/putOnClassPath/OnTheClasspath.avsc'
    'idl/putOnClassPath/folder/relativePath.avdl' = 'lang/java/idl/src/test/idl/putOnClassPath/folder/relativePath.avdl'
    'idl/putOnClassPath/nestedtypes.avdl' = 'lang/java/idl/src/test/idl/putOnClassPath/nestedtypes.avdl'
    'LICENSE.txt'                    = 'LICENSE.txt'
    'NOTICE.txt'                     = 'NOTICE.txt'
}

foreach ($entry in $files.GetEnumerator()) {
    $url = "https://raw.githubusercontent.com/apache/avro/$Commit/$($entry.Value)"
    $target = Join-Path $PSScriptRoot $entry.Key
    New-Item -ItemType Directory -Force (Split-Path $target) | Out-Null
    Invoke-WebRequest $url -OutFile $target
    Write-Host "Downloaded $($entry.Value)"
}
