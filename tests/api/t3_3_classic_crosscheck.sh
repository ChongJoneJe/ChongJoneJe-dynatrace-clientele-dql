#!/usr/bin/env bash
# T3.3 / T1.3-extended - cross-check every row of a full-query result against the classic APIs:
#   problemId (A3), status, affected entity IDs (Problems API v2), and host name + IPs (Entities API v2).
# Usage: t3_3_classic_crosscheck.sh [results/T3_4_full_query_closed_24h.json]
# Env: DT_CLASSIC_URL https://<env-id>.live.dynatrace.com   DT_CLASSIC_TOKEN dt0c01.* (problems.read, entities.read)
set -euo pipefail
: "${DT_CLASSIC_URL:?}"; : "${DT_CLASSIC_TOKEN:?}"
RES="${1:-$(cd "$(dirname "$0")" && pwd)/../results/T3_4_full_query_closed_24h.json}"
BASE="${DT_CLASSIC_URL%/}"; AUTH="Authorization: Api-Token $DT_CLASSIC_TOKEN"
v() { [[ "$1" == "$2" ]] && echo OK || echo "DIFF($1|$2)"; }
jq -c '.result.records[]' "$RES" | while read -r r; do
  did=$(jq -r .displayId <<<"$r"); gid=$(jq -r .problemId <<<"$r")
  p=$(curl -sS -G "$BASE/api/v2/problems" -H "$AUTH" --data-urlencode "from=now-30d" \
        --data-urlencode "problemSelector=displayId(\"$did\")" | jq -c '.problems[0] // {}')
  pid=$(jq -r '.problemId // "NOT_FOUND"' <<<"$p")
  st=$(jq -r '.status // "?"' <<<"$p" | sed 's/^OPEN$/ACTIVE/')
  ge=$(jq -r '.affectedEntityIds|sort|join(",")' <<<"$r")
  ve=$(jq -r '[.affectedEntities[]?.entityId.id]|sort|join(",")' <<<"$p")
  hosts=""
  for h in $(jq -r '.impactedHostIds[]' <<<"$r"); do
    e=$(curl -sS -G "$BASE/api/v2/entities/$h" -H "$AUTH" --data-urlencode "fields=properties.ipAddress")
    vn=$(jq -r .displayName <<<"$e"); vi=$(jq -r '.properties.ipAddress // [] | sort | join(",")' <<<"$e")
    gi=$(jq -r '.impactedIpAddresses|sort|join(",")' <<<"$r")
    gn=$(jq -r '.impactedHostNames|join(",")' <<<"$r")
    if [[ "$(jq -r '.error.code // empty' <<<"$e")" == 403 ]]; then hosts+=" $h SKIPPED(token lacks entities.read)"; continue; fi
    hosts+=" $h name=$(v "$gn" "$vn") ip=$(v "$gi" "$vi")"
  done
  printf '%s\tid=%s\tstatus=%s\tentities=%s\thosts:%s\n' "$did" "$( [[ $pid == "$gid" ]] && echo MATCH || echo "$pid")" \
    "$(v "$(jq -r .status <<<"$r")" "$st")" "$(v "$ge" "$ve")" "${hosts:- none}"
done
