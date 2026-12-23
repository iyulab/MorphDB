#!/usr/bin/env bash
# Measures MorphDB beside direct SQL on a PostgreSQL started for it: a throwaway cluster and a Release build of this checkout,
# both on this machine's loopback, both gone afterwards. Needs initdb and pg_ctl on the PATH (PG_BIN names another directory) and the .NET SDK.
#   benchmarks/run.sh [rows] [seconds] [clients]
set -euo pipefail
cd "$(dirname "$0")/.."
bin=${PG_BIN:+$PG_BIN/}
pg_port=${BENCH_PG_PORT:-55439}
port=${BENCH_PORT:-58439}
work=$(mktemp -d)
service=
cleanup() {
  [ -n "$service" ] && kill "$service" 2>/dev/null && wait "$service" 2>/dev/null || true
  "${bin}pg_ctl" -D "$work/data" -m fast stop >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

dotnet build -c Release src/MorphDB.Service -v q --nologo >/dev/null
dotnet build -c Release benchmarks/MorphDB.Benchmarks -v q --nologo >/dev/null
"${bin}initdb" -D "$work/data" -U postgres --auth=trust -E UTF8 --locale=C >/dev/null
"${bin}pg_ctl" -D "$work/data" -w -l "$work/postgres.log" -o "-p $pg_port -c listen_addresses=127.0.0.1 -c unix_socket_directories=$work -c shared_buffers=512MB -c max_connections=200" start >/dev/null
"${bin}createdb" -h 127.0.0.1 -p "$pg_port" -U postgres morphdb
"${bin}psql" -h 127.0.0.1 -p "$pg_port" -U postgres -d morphdb -q -f scripts/init.sql

ASPNETCORE_URLS="http://127.0.0.1:$port" RateLimiting__Enabled=false Serilog__MinimumLevel__Default=Warning \
  ConnectionStrings__MorphDB="Host=127.0.0.1;Port=$pg_port;Database=morphdb;Username=morph;Password=morph" \
  dotnet src/MorphDB.Service/bin/Release/net11.0/MorphDB.Service.dll >"$work/service.log" 2>&1 &
service=$!
for _ in $(seq 60); do curl -sf "http://127.0.0.1:$port/health/ready" >/dev/null && break; sleep 0.5; done

echo "$(git describe --always --dirty) · $("${bin}postgres" --version) · .NET $(dotnet --version) · $(uname -sm) · $(getconf _NPROCESSORS_ONLN) cores"
dotnet benchmarks/MorphDB.Benchmarks/bin/Release/net11.0/MorphDB.Benchmarks.dll "http://127.0.0.1:$port" \
  "Host=127.0.0.1;Port=$pg_port;Database=morphdb;Username=morph;Password=morph" "$@" || { tail -40 "$work/service.log" >&2; exit 1; }
