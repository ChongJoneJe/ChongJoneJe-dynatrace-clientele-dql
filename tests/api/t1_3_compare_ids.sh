#!/usr/bin/env bash
# T1.3 - compare Grail event.id with Problems API v2 problemId for the same display_id.
# Needs results/T1_3_grail_problem_ids.json (from run_phase1to3.sh) plus a classic token with problems.read.
# Env: DT_CLASSIC_URL https://<env-id>.live.dynatrace.com   DT_CLASSIC_TOKEN dt0c01.*
set -euo pipefail
: "${DT_CLASSIC_URL:?}"; : "${DT_CLASSIC_TOKEN:?}"
RES="$(cd "$(dirname "$0")" && pwd)/../results/T1_3_grail_problem_ids.json"
jq -r '.result.records[] | [.["display_id"], .["event.id"]] | @tsv' "$RES" | while IFS=$'\t' read -r did gid; do
  v2=$(curl -sS -G "${DT_CLASSIC_URL%/}/api/v2/problems" -H "Authorization: Api-Token $DT_CLASSIC_TOKEN" \
       --data-urlencode "from=now-7d" --data-urlencode "problemSelector=displayId(\"$did\")" | jq -r '.problems[0].problemId // "NOT_FOUND"')
  [[ "$v2" == "$gid" ]] && m=MATCH || m=DIFFERENT
  printf '%s\tgrail=%s\tv2=%s\t%s\n' "$did" "$gid" "$v2" "$m"
done
