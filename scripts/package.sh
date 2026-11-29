#!/usr/bin/env bash
# Builds a release package for this machine's platform (macOS ARM64):
#   artifacts/fbmcp-w-<version>-<rid>.tar.gz and its .sha256
#
# The package holds a NativeAOT build of fbmcp (no .NET needed to run it), the three native
# libraries, the JSON Schemas, the API contract, the examples, the license and the README.
#
#   scripts/build-native.sh && scripts/package.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
case "$(uname -s)-$(uname -m)" in
  Darwin-arm64) rid="osx-arm64" ;;
  *) echo "unsupported host; use scripts/package.ps1 on Windows" >&2; exit 1 ;;
esac
[ -f "$root/native/$rid/versions.json" ] || { echo "run scripts/build-native.sh first" >&2; exit 1; }

version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -1)"
name="fbmcp-w-$version-$rid"
stage="$root/artifacts/stage/$name"
rm -rf "$stage" "$root/artifacts/publish/$rid"
mkdir -p "$stage"

if [ "${FBMCP_SKIP_TESTS:-0}" != "1" ]; then
  echo "==> tests"
  dotnet test "$root/fbmcp-w.slnx" -c Release >/dev/null
fi

echo "==> publish (NativeAOT)"
dotnet publish "$root/src/Fbmcp.Cli" -c Release -r "$rid" -p:FbmcpAot=true \
  -p:CopyOutputSymbolsToPublishDirectory=false -p:PublishDocumentationFiles=false -p:PublishReferencesDocumentationFiles=false \
  -o "$root/artifacts/publish/$rid" >/dev/null

echo "==> stage"
cp "$root/artifacts/publish/$rid/fbmcp" "$stage/"
mkdir -p "$stage/runtimes/$rid/native"
cp "$root/artifacts/publish/$rid/runtimes/$rid/native/"*.dylib "$stage/runtimes/$rid/native/"
mkdir -p "$stage/schema" "$stage/api"
cp "$root/docs/schema/"*.json "$stage/schema/"
cp "$root/docs/api/openapi.yaml" "$stage/api/"
cp -R "$root/examples" "$stage/examples"
# The examples point at the schemas in the repo; in the package they are in schema/.
sed -i '' 's#"\.\./docs/schema/#"../schema/#; s#"\.\./\.\./docs/schema/#"../../schema/#' "$stage/examples/fbmcp.json" "$stage/examples/workflows/"*.json
cp "$root/LICENSE" "$root/README.md" "$stage/"

echo "==> smoke test"
"$stage/fbmcp" version >/dev/null

echo "==> archive"
(cd "$stage" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 shasum -a 256 > SHA256SUMS)
tar -C "$root/artifacts/stage" -czf "$root/artifacts/$name.tar.gz" "$name"
(cd "$root/artifacts" && shasum -a 256 "$name.tar.gz" > "$name.tar.gz.sha256")
echo "artifacts/$name.tar.gz ($(du -h "$root/artifacts/$name.tar.gz" | cut -f1))"
