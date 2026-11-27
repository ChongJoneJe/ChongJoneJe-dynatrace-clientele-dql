#!/usr/bin/env bash
# Runs every DQL test in tests/dql through the API and saves raw responses to tests/results/<test>.json
# Usage: tests/api/run_phase1to3.sh   (env as for run_query.sh)
set -uo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"; DQL="$HERE/../dql"; RES="$HERE/../results"; mkdir -p "$RES"
for f in "$DQL"/T*.dql; do
  name=$(basename "$f" .dql); echo "=== $name" >&2
  if "$HERE/run_query.sh" "$f" 30000 > "$RES/$name.json" 2> "$RES/$name.log"; then
    cat "$RES/$name.log" >&2; jq -c '.result.records[:5][]' "$RES/$name.json" | cut -c1-400
  else
    cat "$RES/$name.log" >&2; echo "FAILED: $(head -c 800 "$RES/$name.json")"
  fi
done
