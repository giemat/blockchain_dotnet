#!/usr/bin/env bash
# Start, stop and reset the three independent nodes (A, B, C). Each node is a separate process with its own data directory.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DLL="$ROOT/src/AssetChain.Node/bin/Release/net8.0/AssetChain.Node.dll"
declare -A PORT=([A]=5001 [B]=5002 [C]=5003)

peers() {
  local out=() n
  for n in A B C; do [[ $n != "$1" ]] && out+=("$n=http://127.0.0.1:${PORT[$n]}"); done
  (IFS=,; echo "${out[*]}")
}

start_node() {
  mkdir -p "$ROOT/run" "$ROOT/data/$1"
  if [[ -f "$ROOT/run/$1.pid" ]] && kill -0 "$(cat "$ROOT/run/$1.pid")" 2>/dev/null; then echo "node $1 is already running"; return; fi
  nohup dotnet "$DLL" --id "$1" --urls "http://127.0.0.1:${PORT[$1]}" --peers "$(peers "$1")" --data "$ROOT/data/$1" \
    >> "$ROOT/run/$1.log" 2>&1 &
  echo $! > "$ROOT/run/$1.pid"
  echo "node $1 started on http://127.0.0.1:${PORT[$1]} (pid $!, data $ROOT/data/$1)"
}

stop_node() {
  if [[ -f "$ROOT/run/$1.pid" ]]; then
    kill "$(cat "$ROOT/run/$1.pid")" 2>/dev/null || true
    rm "$ROOT/run/$1.pid"
    echo "node $1 stopped"
  fi
}

case "${1:-}" in
  build) dotnet build "$ROOT" -c Release -v q --nologo ;;
  start) [[ -f "$DLL" ]] || dotnet build "$ROOT" -c Release -v q --nologo; for n in A B C; do start_node $n; done ;;
  stop) for n in A B C; do stop_node $n; done ;;
  start-node) start_node "${2^^}" ;;
  stop-node) stop_node "${2^^}" ;;
  reset)
    for n in A B C; do stop_node $n; done
    for d in data wallet run; do [[ -d "$ROOT/$d" ]] && rm -r "$ROOT/$d"; done
    rm -f "$ROOT"/*.op.json
    echo "clean state" ;;
  logs) tail -n "${3:-30}" "$ROOT/run/${2^^}.log" ;;
  *) echo "usage: scripts/cluster.sh build|start|stop|reset|start-node X|stop-node X|logs X"; exit 1 ;;
esac
