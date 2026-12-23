#!/usr/bin/env bash
# Builds the fbme, fbmp, fbma, fbmq and fbmdr shared libraries from the sibling repos
# into native/<rid>/ in this repo. The sibling repos' own build folders are
# not touched, so fbmcp-w always binds against the current sources.
#
#   scripts/build-native.sh            # sources in ../fbme, ../fbmp, ../fbma, ../fbmq, ../fbmdr
#   FBMCP_SRC=/path scripts/build-native.sh
#
# Output in native/<rid>/:
#   libfbme, libfbmp, libfbma, libfbmq, libfbmdr (.dylib or .so)   the libraries
#   libduckdb.so    Linux: DuckDB, copied next to libfbmq because no distribution packages it
#   (fbma links libcurl; fbmq links libpq, SQLite, DuckDB, MariaDB Connector/C and unixODBC:
#   without them these two do not load, and only source workflows fail. On Ubuntu,
#   install-source-deps.sh installs what the build needs.)
#   abi.json        C struct layouts, checked by the tests against the C# mirrors
#   versions.json   the versions the libraries report, embedded into Fbmcp.Native
#   test-plugins/   fbmp's example parser plugin, for the tests (not shipped)
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
src="${FBMCP_SRC:-$(dirname "$root")}"

os="$(uname -s)"
case "$os-$(uname -m)" in
  Darwin-arm64)  rid="osx-arm64";   ext="dylib" ;;
  Linux-x86_64)  rid="linux-x64";   ext="so" ;;
  Linux-aarch64) rid="linux-arm64"; ext="so" ;;
  *) echo "unsupported host $os-$(uname -m); use scripts/build-native.ps1 on Windows" >&2; exit 1 ;;
esac

if [ "$os" = "Darwin" ]; then
  # Portable binaries: no -march=native, and a fixed macOS minimum (15, the minimum of
  # Homebrew's static PCRE2; set MACOSX_DEPLOYMENT_TARGET to change it).
  export MACOSX_DEPLOYMENT_TARGET="${MACOSX_DEPLOYMENT_TARGET:-15.0}"
fi

out="$root/native/$rid"
work="$root/native/build"
mkdir -p "$out/test-plugins"

build() {
  local name="$1"; shift
  echo "==> $name"
  cmake -S "$src/$name" -B "$work/$name" -DCMAKE_BUILD_TYPE=Release "$@" >/dev/null
  cmake --build "$work/$name" -j --config Release >/dev/null
}

# PCRE2 (regex filters) is linked into libfbmp statically when available,
# so the package needs no PCRE2 installed.
pcre=(-DFBMP_WITH_PCRE2=AUTO)
if [ "$os" = "Darwin" ]; then
  for p in /opt/homebrew/opt/pcre2 /usr/local/opt/pcre2; do
    if [ -f "$p/lib/libpcre2-8.a" ]; then
      pcre=(-DFBMP_WITH_PCRE2=ON -DFBMP_PCRE2_STATIC=ON "-DFBMP_PCRE2_LIBRARY=$p/lib/libpcre2-8.a" "-DFBMP_PCRE2_INCLUDE=$p/include")
      break
    fi
  done
else
  multiarch="$(dpkg-architecture -qDEB_HOST_MULTIARCH 2>/dev/null || true)"
  for lib_dir in ${multiarch:+"/usr/lib/$multiarch"} /usr/lib64 /usr/lib; do
    if [ -f "$lib_dir/libpcre2-8.a" ] && [ -f /usr/include/pcre2.h ]; then
      pcre=(-DFBMP_WITH_PCRE2=ON -DFBMP_PCRE2_STATIC=ON "-DFBMP_PCRE2_LIBRARY=$lib_dir/libpcre2-8.a" "-DFBMP_PCRE2_INCLUDE=/usr/include")
      break
    fi
  done
fi

build fbme  -DFBME_BUILD_TESTS=OFF -DFBME_BUILD_BENCH=OFF -DFBME_BUILD_SHARED=ON
build fbmp  -DFBMP_BUILD_TESTS=OFF -DFBMP_BUILD_BENCH=OFF -DFBMP_BUILD_SHARED=ON "${pcre[@]}"
build fbma  -DFBMA_BUILD_TESTS=OFF -DFBMA_BUILD_BENCH=OFF -DFBMA_BUILD_SHARED=ON
build fbmq  -DFBMQ_BUILD_TESTS=OFF -DFBMQ_BUILD_BENCH=OFF -DFBMQ_BUILD_SHARED=ON
build fbmdr -DFBMDR_BUILD_TESTS=OFF -DFBMDR_BUILD_BENCH=OFF -DFBMDR_BUILD_TOOLS=OFF -DFBMDR_NATIVE=OFF

# Copy the real files (not the symlinks) under their plain names. On macOS,
# set a matching install name and re-sign (changing the name breaks the
# ad-hoc signature, and arm64 macOS refuses unsigned code).
for lib in fbme fbmp fbma fbmq fbmdr; do
  f="$(find "$work/$lib" -maxdepth 2 -name "lib$lib.$ext" | head -1)"
  [ -n "$f" ] || { echo "lib$lib.$ext not found" >&2; exit 1; }
  cp -L "$f" "$out/lib$lib.$ext"
  chmod u+w "$out/lib$lib.$ext"
  if [ "$os" = "Darwin" ]; then
    install_name_tool -id "@rpath/lib$lib.$ext" "$out/lib$lib.$ext"
    codesign --force --sign - "$out/lib$lib.$ext" 2>/dev/null
  else
    patchelf --set-soname "lib$lib.$ext" "$out/lib$lib.$ext"
  fi
done

if [ "$os" = "Linux" ]; then
  duckdb="$(ldd "$out/libfbmq.so" | awk '/libduckdb/ { print $3 }')"
  [ -f "$duckdb" ] || { echo "libduckdb.so, which libfbmq.so links, was not found" >&2; exit 1; }
  cp -L "$duckdb" "$out/libduckdb.so"
  patchelf --set-rpath '$ORIGIN' "$out/libfbmq.so"
fi

if [ "$os" = "Darwin" ]; then
  if otool -L "$out/libfbmp.dylib" | grep -q pcre2; then
    echo "warning: libfbmp links PCRE2 dynamically; the package will need PCRE2 installed" >&2
  fi
elif ldd "$out/libfbmp.so" | grep -q pcre2; then
  echo "warning: libfbmp links PCRE2 dynamically; the package will need PCRE2 installed" >&2
fi

# The ABI probe: the C struct layouts the C# mirrors are tested against.
cc -std=c11 -I"$src/fbme/include" -I"$src/fbmp/include" -I"$src/fbma/include" -I"$src/fbmq/include" \
  -I"$work/fbme" -I"$work/fbmp" -I"$work/fbma" -I"$work/fbmq" \
  "$root/scripts/abi_probe.c" -o "$work/abi_probe"
"$work/abi_probe" > "$out/abi.json"

# The versions the libraries report.
cc -std=c11 -I"$src/fbme/include" -I"$src/fbmp/include" -I"$src/fbma/include" -I"$src/fbmq/include" \
  -I"$src/fbmdr/include" -I"$work/fbme" -I"$work/fbmp" -I"$work/fbma" -I"$work/fbmq" \
  "$root/scripts/version_probe.c" -L"$out" -lfbme -lfbmp -lfbma -lfbmq -lfbmdr -Wl,-rpath,"$out" -o "$work/version_probe"
"$work/version_probe" > "$out/versions.json"

# fbmp's example parser plugin, to test plugin loading.
c++ -std=c++20 -O2 -shared -fPIC -fvisibility=hidden -I"$src/fbmp/include" \
  "$src/fbmp/examples/plugin_colon/colon_plugin.cc" -o "$out/test-plugins/fbmp_colon.$ext"

echo "native libraries in $out: $(cat "$out/versions.json")"
