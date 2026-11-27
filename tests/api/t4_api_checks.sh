#!/usr/bin/env bash
# Phase 4 - API behaviour checks (connectivity, forced polling, full query, bad credentials).
set -uo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"; SRC="$HERE/../../src/Dynatrace_Problems_Host_Enrichment.dql"
TMP=$(mktemp); echo 'fetch dt.davis.problems, from: now() - 1h | limit 1' > "$TMP"
echo "== T4.1 connectivity + scopes"; "$HERE/run_query.sh" "$TMP" 10000 | jq -c '{state, records:(.result.records|length)}'
echo "== T4.2 forced polling (requestTimeoutMilliseconds=1)"; "$HERE/run_query.sh" "$SRC" 1 | jq -c '{state, records:(.result.records|length)}'
echo "== T4.3 full query record count"; "$HERE/run_query.sh" "$SRC" 30000 | jq '.result.records|length'
echo "== T4.4 bogus platform token (expect 401)"
curl -sS -o /dev/null -w '%{http_code}\n' -X POST "${DT_PLATFORM_URL%/}/platform/storage/query/v1/query:execute" \
  -H 'Authorization: Bearer dt0s16.INVALID.INVALID' -H 'Content-Type: application/json' -d '{"query":"fetch dt.davis.problems | limit 1"}'
if [[ -n "${DT_OLD_CLASSIC_TOKEN:-}" && -n "${DT_CLASSIC_URL:-}" ]]; then
  echo "== T4.4 revoked classic token (expect 401)"
  curl -sS -o /dev/null -w '%{http_code}\n' "${DT_CLASSIC_URL%/}/api/v2/problems?pageSize=1" -H "Authorization: Api-Token $DT_OLD_CLASSIC_TOKEN"
fi
rm -f "$TMP"
