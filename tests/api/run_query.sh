#!/usr/bin/env bash
# Run a DQL file against the Grail Query API (execute + poll) and print the final JSON response.
# Usage: run_query.sh <file.dql> [requestTimeoutMs]
# Env:   DT_PLATFORM_URL   https://<env-id>.apps.dynatrace.com
#        DT_PLATFORM_TOKEN dt0s16.* (storage:events:read, storage:entities:read, storage:buckets:read)
# Progress goes to stderr; the token is never printed.
set -euo pipefail
: "${DT_PLATFORM_URL:?set DT_PLATFORM_URL}"; : "${DT_PLATFORM_TOKEN:?set DT_PLATFORM_TOKEN}"
FILE="${1:?usage: run_query.sh <file.dql> [timeoutMs]}"; TIMEOUT_MS="${2:-30000}"
BASE="${DT_PLATFORM_URL%/}"; AUTH="Authorization: Bearer ${DT_PLATFORM_TOKEN}"
BODY=$(jq -n --rawfile q "$FILE" --argjson t "$TIMEOUT_MS" '{query:$q, requestTimeoutMilliseconds:$t, maxResultRecords:5000, includeTypes:false}')
OUT=$(mktemp); trap 'rm -f "$OUT"' EXIT
CODE=$(curl -sS -o "$OUT" -w '%{http_code}' -X POST "$BASE/platform/storage/query/v1/query:execute" \
  -H "$AUTH" -H 'Content-Type: application/json' -H 'Accept: application/json' --data-binary "$BODY")
echo "execute: HTTP $CODE state=$(jq -r '.state // .error.message // "?"' "$OUT" 2>/dev/null)" >&2
if [[ "$CODE" != 200 && "$CODE" != 202 ]]; then cat "$OUT"; exit 1; fi
START=$(date +%s)
while [[ "$(jq -r .state "$OUT")" == RUNNING || "$(jq -r .state "$OUT")" == NOT_STARTED ]]; do
  (( $(date +%s) - START > 180 )) && { echo "timeout waiting for query" >&2; exit 1; }
  TOKEN=$(jq -r .requestToken "$OUT")
  CODE=$(curl -sS -G -o "$OUT" -w '%{http_code}' "$BASE/platform/storage/query/v1/query:poll" -H "$AUTH" -H 'Accept: application/json' \
    --data-urlencode "request-token=$TOKEN" --data-urlencode "request-timeout-milliseconds=5000")
  echo "poll: HTTP $CODE state=$(jq -r '.state // "?"' "$OUT")" >&2
  [[ "$CODE" == 200 ]] || { cat "$OUT"; exit 1; }
done
[[ "$(jq -r .state "$OUT")" == SUCCEEDED ]] || { cat "$OUT"; exit 1; }
jq -r '"records=\(.result.records|length) execMs=\(.result.metadata.grail.executionTimeMilliseconds // "?") scannedBytes=\(.result.metadata.grail.scannedBytes // "?") notifications=\(.result.metadata.grail.notifications // [] | length)"' "$OUT" >&2
cat "$OUT"
