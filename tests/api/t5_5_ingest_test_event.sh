#!/usr/bin/env bash
# T5.5 - raise a controlled Davis problem. CREATES A REAL PROBLEM AND MAY FIRE ALERTS. Get explicit user approval first.
# Usage: t5_5_ingest_test_event.sh host "<host name>"      -> AVAILABILITY_EVENT on a host (P1 path)
#        t5_5_ingest_test_event.sh service "<service name>" -> ERROR_EVENT on a service (service->host lookup path)
# Env: DT_CLASSIC_URL, DT_CLASSIC_TOKEN (events.ingest)
set -euo pipefail
: "${DT_CLASSIC_URL:?}"; : "${DT_CLASSIC_TOKEN:?}"
KIND="${1:?host|service}"; NAME="${2:?entity name}"
case "$KIND" in
  host)    TYPE=AVAILABILITY_EVENT; SEL="type(HOST),entityName.equals(\"$NAME\")" ;;
  service) TYPE=ERROR_EVENT;        SEL="type(SERVICE),entityName.equals(\"$NAME\")" ;;
  *) echo "kind must be host or service" >&2; exit 1 ;;
esac
BODY=$(jq -n --arg t "$TYPE" --arg s "$SEL" '{eventType:$t, title:"CLIENTELE INTEGRATION TEST - ignore", entitySelector:$s, timeout:20, properties:{"test.owner":"clientele-dql-integration"}}')
curl -sS -X POST "${DT_CLASSIC_URL%/}/api/v2/events/ingest" -H "Authorization: Api-Token $DT_CLASSIC_TOKEN" -H 'Content-Type: application/json' -d "$BODY" | jq .
echo "Event sent at $(date -u +%FT%TZ). Expect a Davis problem within a few minutes; it should close ~20 min after the last event." >&2
