#!/usr/bin/env bash
# Installs what fbma and fbmq are built with on Ubuntu 24.04, as root. Used by the Docker image and by CI.
#
# - libpq comes from postgresql.org's apt repository: fbmq needs libpq 17, Ubuntu 24.04 has 16. The repository's key
#   comes from Ubuntu's own postgresql-common package.
# - DuckDB is in no apt repository: its release is downloaded and its checksum checked. build-native.sh copies it
#   next to libfbmq, so only the build needs this.
#
# The machine that runs fbmcp needs, for database sources: libpq5 (17 or newer), libsqlite3-0, libmariadb3, libodbc2
# and tdsodbc.
set -euo pipefail

duckdb=2.0.1
case "$(uname -m)" in
  x86_64)  arch=amd64; sha=e25502612fed533a243b61f23a2a574daad030e7e88906222a5f0ab30d06769e ;;
  aarch64) arch=arm64; sha=811e8b4d0226f5e531f583aadc798070ffb33b350e3823be563a2ebeb2c68593 ;;
  *) echo "unsupported machine: $(uname -m)" >&2; exit 1 ;;
esac

export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y --no-install-recommends ca-certificates curl postgresql-common
. /etc/os-release
echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt $VERSION_CODENAME-pgdg main" \
  > /etc/apt/sources.list.d/pgdg.list
apt-get update
apt-get install -y --no-install-recommends \
  libcurl4-openssl-dev libpq-dev libsqlite3-dev libmariadb-dev unixodbc-dev tdsodbc

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --retry 3 -o "$tmp/duckdb.tar.gz" \
  "https://github.com/duckdb/duckdb/releases/download/v$duckdb/duckdb-shared-libs-linux-$arch.tar.gz"
echo "$sha  $tmp/duckdb.tar.gz" | sha256sum -c -
tar -xzf "$tmp/duckdb.tar.gz" -C "$tmp"
install -m 644 "$tmp/duckdb.h" /usr/local/include/
install -m 755 "$tmp/libduckdb.so" /usr/local/lib/
ldconfig
