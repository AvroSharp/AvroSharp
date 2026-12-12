#!/usr/bin/env bash
# The migration from avrogen to AvroSharp end to end, with the real avrogen (#292): generates tests/AvrogenMigration's
# classes with Apache.Avro.Tools, builds and runs the app, migrates it with the packed avrosharp tool (`migrate`, then
# the AvroSharp.Migration code fixes one rule at a time, as the guide says), and runs it again. Its output must not
# change, the avrogen files must be gone, and every rule's rewrite must be there. CI runs it after packing; locally,
# run `dotnet pack AvroSharp.slnx -c Release` first. Needs the .NET 8 and 10 runtimes and the network (nuget.org).
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
packages="$root/artifacts/package/release"
avrogen_version=1.12.2
version=$(ls -t "$packages"/AvroSharp.*.nupkg | sed -n 's#.*/AvroSharp\.\([0-9][^/]*\)\.nupkg#\1#p' | head -1)
if [ -z "$version" ]; then
  echo "No AvroSharp package in $packages: pack first." >&2
  exit 1
fi

# Outside the repository, so none of its Directory.*.props apply, and with an empty package cache, so a cached
# package of the same version cannot stand in for the one just packed.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
export NUGET_PACKAGES="$work/packages"
app="$work/app"
cp -r "$root/tests/AvrogenMigration" "$app"
cat > "$app/nuget.config" <<CONFIG
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="packed" value="$packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="packed">
      <package pattern="AvroSharp*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
CONFIG

echo "::group::avrogen $avrogen_version"
dotnet tool install Apache.Avro.Tools --version "$avrogen_version" --tool-path "$work/avrogen" --configfile "$app/nuget.config"
# avrogen's newest build is for an older .NET than this machine may have.
for schema in "$app"/Schemas/*.avsc; do
  DOTNET_ROLL_FORWARD=Major "$work/avrogen/avrogen" -s "$schema" "$app/Generated"
done
find "$app/Generated" -name '*.cs' | sort
echo "::endgroup::"

cd "$app"
echo "::group::The app on avrogen's classes"
dotnet run -c Release | tee "$work/before.txt"
echo "::endgroup::"

echo "::group::avrosharp migrate, AvroSharp $version"
dotnet tool install AvroSharp.Tool --version "$version" --tool-path "$work/avrosharp" --configfile "$app/nuget.config"
"$work/avrosharp/avrosharp" migrate "$app/Sample.csproj" --schemas "$app/Schemas"
dotnet add Sample.csproj package AvroSharp.Migration --version "$version"
cat Sample.csproj
echo "::endgroup::"

if [ -n "$(find "$app/Generated" -name '*.cs' 2>/dev/null)" ]; then
  echo "avrosharp migrate kept avrogen's files:" >&2
  find "$app/Generated" -name '*.cs' >&2
  exit 1
fi

echo "::group::The code fixes"
rm -rf bin obj
for rule in AVROMIG001 AVROMIG002 AVROMIG003 AVROMIG004 AVROMIG005; do
  dotnet format analyzers Sample.csproj --diagnostics "$rule" --severity info --verbosity normal
done
cat Program.cs
echo "::endgroup::"

missing=0
for rewrite in 'AvroSchema.Parse(' 'schema.Fingerprint64' 'order.ToAvroBytes()' 'ping.ToAvroBytes()' 'Order.FromAvroBytes(orderBytes)' \
  'Ping.FromAvroBytes(pingBytes)' 'AvroFileWriter.Create<Order>(file, Order.AvroSharpSchema, Order.Write'; do
  if ! grep -qF "$rewrite" Program.cs; then
    echo "Program.cs has no $rewrite: a code fix didn't apply." >&2
    missing=1
  fi
done
if [ "$missing" -ne 0 ]; then
  exit 1
fi

echo "::group::The app on AvroSharp's generated types"
dotnet run -c Release -p:TreatWarningsAsErrors=true | tee "$work/after.txt"
echo "::endgroup::"

if ! diff -u "$work/before.txt" "$work/after.txt"; then
  echo "The migrated app's output differs." >&2
  exit 1
fi

echo "The app gives the same output on AvroSharp's generated types."
