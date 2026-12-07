#!/usr/bin/env bash
# Builds a release package for this machine's platform (macOS ARM64 or Linux x64/ARM64):
#   artifacts/fbmcp-w-<version>-<platform>.tar.gz and its .sha256
#   (<platform>: macos-arm64, linux-x64 or linux-arm64, the names every fbmcp release uses)
#
# The package holds a NativeAOT build of fbmcp (no .NET needed to run it), the three native
# libraries, the JSON Schemas, the API contract, the examples, the license and the README.
#
#   scripts/build-native.sh && scripts/package.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
os="$(uname -s)"
case "$os-$(uname -m)" in
  Darwin-arm64)  rid="osx-arm64";   platform="macos-arm64"; ext="dylib" ;;
  Linux-x86_64)  rid="linux-x64";   platform="linux-x64";   ext="so" ;;
  Linux-aarch64) rid="linux-arm64"; platform="linux-arm64"; ext="so" ;;
  *) echo "unsupported host $os-$(uname -m); use scripts/package.ps1 on Windows" >&2; exit 1 ;;
esac
[ -f "$root/native/$rid/versions.json" ] || { echo "run scripts/build-native.sh first" >&2; exit 1; }

version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -1)"
name="fbmcp-w-$version-$platform"
stage="$root/artifacts/stage/$name"
rm -rf "$stage" "$root/artifacts/publish/$rid"
mkdir -p "$stage"

if [ "${FBMCP_SKIP_TESTS:-0}" != "1" ]; then
  echo "==> tests"
  dotnet test "$root/fbmcp-w.slnx" -c Release >/dev/null
fi

echo "==> publish (NativeAOT)"
key_json="$(node "$root/scripts/harden.mjs" --print-pubkey)"
int_kid="$(node -e 'console.log(JSON.parse(process.argv[1]).kid)' "$key_json")"
int_pub="$(node -e 'console.log(JSON.parse(process.argv[1]).publicKeyHex)' "$key_json")"
dotnet publish "$root/src/Fbmcp.Cli" -c Release -r "$rid" -p:FbmcpAot=true \
  -p:FbmcpIntegrityEnforce=true -p:FbmcpIntegrityKeyId="$int_kid" -p:FbmcpIntegrityPublicKeyHex="$int_pub" \
  -p:CopyOutputSymbolsToPublishDirectory=false -p:PublishDocumentationFiles=false -p:PublishReferencesDocumentationFiles=false \
  -o "$root/artifacts/publish/$rid" >/dev/null

echo "==> stage"
cp "$root/artifacts/publish/$rid/fbmcp" "$stage/"
mkdir -p "$stage/runtimes/$rid/native"
cp "$root/artifacts/publish/$rid/runtimes/$rid/native/"*."$ext" "$stage/runtimes/$rid/native/"
mkdir -p "$stage/schema" "$stage/api"
cp "$root/docs/schema/"*.json "$stage/schema/"
cp "$root/docs/api/openapi.yaml" "$stage/api/"
cp -R "$root/examples" "$stage/examples"
# The examples point at the schemas in the repo; in the package they are in schema/.
if [ "$os" = "Darwin" ]; then
  sed -i '' 's#"\.\./docs/schema/#"../schema/#; s#"\.\./\.\./docs/schema/#"../../schema/#' "$stage/examples/fbmcp.json" "$stage/examples/workflows/"*.json
else
  sed -i 's#"\.\./docs/schema/#"../schema/#; s#"\.\./\.\./docs/schema/#"../../schema/#' "$stage/examples/fbmcp.json" "$stage/examples/workflows/"*.json
fi
cp "$root/LICENSE" "$root/README.md" "$stage/"

echo "==> harden & sign"
node "$root/scripts/harden.mjs" --dir "$stage" --version "$version"
node "$root/scripts/verify-dist.mjs" --dir "$stage"

echo "==> smoke test"
"$stage/fbmcp" version >/dev/null

echo "==> archive"
if command -v sha256sum >/dev/null 2>&1; then
  hash_cmd=(sha256sum)
else
  hash_cmd=(shasum -a 256)
fi
(cd "$stage" && find . -type f ! -name SHA256SUMS -print0 | sort -z | xargs -0 "${hash_cmd[@]}" > SHA256SUMS)
tar -C "$root/artifacts/stage" -czf "$root/artifacts/$name.tar.gz" "$name"
(cd "$root/artifacts" && "${hash_cmd[@]}" "$name.tar.gz" > "$name.tar.gz.sha256")
echo "artifacts/$name.tar.gz ($(du -h "$root/artifacts/$name.tar.gz" | cut -f1))"
