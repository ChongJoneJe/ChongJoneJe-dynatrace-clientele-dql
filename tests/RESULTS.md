# Test results: Dynatrace DQL → Clientele

**Tenant:** `rha75589` (testing, `https://rha75589.apps.dynatrace.com`) · **Run by:** Claude Code session · **Date:** 27 Nov 2026 (07:56–08:20 UTC; second session the same day with a classic token: T1.3, T3.3 and a full re-run of Phases 0–4 after one more src fix)

## Summary
- **Verdict:** **NOT READY for client yet, but the tenant side is complete.** Every tenant-side check passes after two fixes (see "Changes made to src/"), and **A3 / T1.3 (problem ID continuity) is now proven: 3/3 Grail `event.id` values MATCH the v2 `problemId`**, so existing Clientele tickets keep matching on `ExternalID` at cutover. A third src fix (affected entities were dropped for non-host entity types) was made and re-verified live. The remaining blocker is the Clientele end-to-end tests (T4.5, T5.x), which only the user can run.
- **Open risks:**
  1. ~~A3 unproven~~ **Resolved:** T1.3 (3 ACTIVE) plus the T3.3 cross-check (9 problems: 3 ACTIVE, 6 CLOSED) all have identical IDs in Grail and `/api/v2/problems`.
  2. **The `Impact` value changed format.** Grail `dt.davis.impact_level` is an *array* in title case (`["Infrastructure"]`, `Environment`, `Services`, `Synthetic`), not v2's `INFRASTRUCTURE`. The script now outputs `Infrastructure`. Any Clientele rule that matches on the upper-case value must be updated.
  3. **Some problems have no host.** Problems on SYNTHETIC_TEST/LOCATION, KUBERNETES_NODE/CLUSTER, APPLICATION, HTTP_CHECK and APM_SECURITY_GATEWAY entities produce tickets with no host (T2.3). All 3 open P1s in this tenant are of that kind. Since the third fix those tickets at least carry the affected entity ID and name (e.g. `KUBERNETES_CLUSTER-… dynakube`), so routing rules can fall back to them.
  4. **No DNS names.** `dnsNames` is null on all 14 hosts and `hostGroupName` is set on only 1 of 14, so DNS name and host group can't be relied on for matching. Use host name, IP or tags instead.
  5. **Untested category paths.** SLOWDOWN and MONITORING_UNAVAILABLE have not been seen live; they are only proven offline (mock). RESOURCE_CONTENTION → P2 was seen live on 30 Nov (P-26111375, host `ISAT-2025-09.isat.com`).
  6. **`ResolvedWithin=15m` has no overlap with a 15-minute schedule.** One late or failed Resolved run means that closure is never picked up and the ticket stays open. Recommend `1h` if re-resolving is a no-op in Clientele (see `tests/CLIENTELE_TEST_GUIDE.md`).
  7. **Host IPs change.** `ISAT-2025-09.isat.com` moved from 192.168.100.212 (27 Nov) to 10.222.0.117 (30 Nov). Match on host name or tags first; IP is unreliable for DHCP hosts.
- **Client actions required:**
  - Tag every host with the owning team. Today 11 of 14 hosts have tags, and one already uses `Support Owner:Infra Team 10`.
  - Adopt the new columns: ImpactedHostNames, ImpactedIPAddresses, HostTags and RootCauseHostNames.
  - Update any rules that use the `Impact` value (risk 2).
  - Confirm that an empty or failed Resolved run never mass-resolves tickets (T5.6).
- **To unblock:**
  - ~~Provide a classic token and run `t1_3_compare_ids.sh`~~ Done (T1.3 PASS). The classic token still needs events.ingest for T5.5.
  - ~~Approve T5.5~~ Not approved (no new problems may be created). Replaced by observing a real problem's lifecycle; see T5.5.
  - Run T4.5 and T5.1–T5.7 in Clientele, following `tests/CLIENTELE_TEST_GUIDE.md`.
  - The classic token was regenerated with `entities.read` on 30 Nov, but this session still holds the old value (401). Re-run `tests/api/t3_3_classic_crosscheck.sh` in a new session to complete the host name/IP part of T3.3.

## Assumptions
| # | Assumption | Result | Evidence |
|---|---|---|---|
| A1 | DQL syntax works in the tenant | **confirmed, with a correction** | All 11 test queries SUCCEEDED with 0 notifications. `dedup … sort:`, `isFalseOrNull`, `arrayFlatten(array(x))`, `arrayConcat`, `append` inside `lookup`, `collectArray` and `if()` inside `collectDistinct` all work. **Correction:** `collectDistinct` does **not** drop nulls. It returned `[null]` for problems with no resolvable entity or host. Fixed with `arrayRemoveNulls(...)`. |
| A2 | Category values match the documented list | confirmed | T1.2 categories seen: AVAILABILITY, CUSTOM_ALERT, ERROR, RESOURCE_CONTENTION. Statuses seen: ACTIVE, CLOSED. No PERFORMANCE or RESOURCE. |
| A3 | Grail `event.id` == v2 `problemId` | **confirmed** | T1.3: P-26111335, P-26102397, P-26102396 → 3/3 MATCH. T3.3 cross-check: all 9 problems of T3.4 (3 ACTIVE + 6 CLOSED, host-, service-, synthetic- and K8s-based) → 9/9 MATCH via `/api/v2/problems?problemSelector=displayId(...)`. 0 DIFFERENT, 0 NOT_FOUND. Matching on `ExternalID` can stay as is. |
| A4 | `ipAddress` / `dnsNames` are arrays and filled in | partial | `ipAddress` is an array and is set on 14 of 14 hosts (including IPv6 and link-local addresses). `dnsNames` is null on 0 of 14, so it is never filled in. |
| A5 | Relationship names (runs_on / belongs_to) | confirmed | SERVICE runs_on: 11/15 have a host. PGI belongs_to: 377/377. PG runs_on: 220/220. Service `runs_on[dt.entity.host]` comes back as an array. |
| A6 | Optional problem fields exist | confirmed | Over the 96 problems in 7 days: impact_level 96, is_under_maintenance 96, is_frequent_event 96, root_cause_entity_name 50, affected_users_count 1. `impact_level` is an array (fixed in the VB). |
| A7 | Performance acceptable | confirmed | Full query: execMs 97–472 and scannedBytes ≈ 73 MB, well under the 10 s limit. |
| A8 | Problem URL template opens the problem | USER | URL generated, e.g. `https://rha75589.apps.dynatrace.com/ui/apps/dynatrace.davis.problems/problem/-8337692701008583996_1793353805633V2`. It needs a logged-in browser to check. |
| A9 | 7-day lookback is enough | confirmed (data) | 90-day scan: all 6 ACTIVE problems, including ones opened 30 and 31 Oct, have an update record from the last 5 hours (`inLookback=true`). Open problems are refreshed regularly, so the 7-day window catches them. The user still needs to cross-check the Problems app (T3.4). |
| A10 | API execute/poll behaviour | confirmed | With the normal timeout, execute returned **200 + SUCCEEDED**. With `requestTimeoutMilliseconds=1` it returned **202 RUNNING → poll 200 SUCCEEDED**. `metadata.grail.notifications` was always `[]`. There were no deprecation warnings for the `dt.entity.*` views. |

## Tests
| ID | Status | Key numbers / output (tokens redacted) | Notes |
|---|---|---|---|
| T0.1 | PASS | `ROWS: 2`: P-251127 AVAILABILITY/P1/ACTIVE/CREATE_OR_UPDATE, and P-251129 SLOWDOWN/P2/CLOSED/RESOLVE. CUSTOM_ALERT skipped. | .NET SDK 8.0.134 (apt). Re-run after every src change, last after the third fix: still PASS, and the query sent contains the new `takeFirst(affected_entity_*)`. |
| T1.1 | PASS | Re-run: records=95 problems=95 withDisplayId=95 withAffectedIds=95 withSmartscapeAffected=63 withRootCause=49 (first run: 96/96/96/96/64/50) | One problem aged out of the 7-day window between runs. |
| T1.2 | PASS | CLOSED: AVAILABILITY 47, CUSTOM_ALERT 26, ERROR 9, RESOURCE_CONTENTION 8. ACTIVE: AVAILABILITY 3, CUSTOM_ALERT 3. dup=false on all. | |
| T1.3 | **PASS** | Grail query: execMs=44 scannedBytes=73,962,082 notifications=0, 3 rows. Compare: P-26111335 grail=v2=`-8055197498977451005_1795686180000V2` MATCH · P-26102397 grail=v2=`-3646241462601897008_1793470740000V2` MATCH · P-26102396 grail=v2=`3665552374031375592_1793470740000V2` MATCH | Run with `DT_CLASSIC_URL`=`https://rha75589.live.dynatrace.com`. Output in `tests/results/T1_3_grail_problem_ids.json` / `.log` and `T1_3_compare_ids.log` (no tokens). |
| T2.1 | PASS (with notes) | hosts=14 withIp=14 withDns=0 withHostGroup=1 **withTags=11/14** | `ipAddress` is an array. DNS names are never filled in. |
| T2.2 | PASS | SERVICE runs_on 11/15, PGI belongs_to 372/372 (first run 377/377), PG runs_on 220/220 | The 4 services with no host are expected (external, database or synthetic). |
| T2.3 | PASS (info) | Problems by affected entity type over 30 days: HOST 237, SERVICE 141, PROCESS_GROUP 17, PGI 7, SYNTHETIC_TEST 7, KUBERNETES_NODE 4, APPLICATION 3, APM_SECURITY_GATEWAY 2, HTTP_CHECK 2, SYNTHETIC_LOCATION 2, KUBERNETES_CLUSTER 1 | Gap: the last 7 types have no host lookup. No lookups added (ask the user first). |
| T3.1 | PASS (after fixes) | Re-run after the third fix: execMs=268 scannedBytes=74,195,759 notifications=0, 3 rows. `affectedEntityIds` now filled for all 3 (SYNTHETIC_LOCATION, APM_SECURITY_GATEWAY, KUBERNETES_CLUSTER) | Before fix 1, rows had `[null]`; before fix 3, `affectedEntityIds` was `[]` for every non-host entity type. |
| T3.2 | PASS (after fix) | Re-run: problems=3 distinctIds=3 open=3 closed=0 withHosts=0 withIps=0 | open=3 matches T1.2 (3 ACTIVE AVAILABILITY, non-duplicate). Before fix 1, `withHosts` was **3** (counting `[null]`). 0 is consistent with T2.3: all 3 are synthetic, gateway or K8s problems. |
| T3.3 | PASS (hosts: Grail-only) | `tests/api/t3_3_classic_crosscheck.sh` over all 9 T3.4 rows vs Problems API v2: **id 9/9 MATCH, status 9/9 OK, affected entities 9/9 OK** (after fix 3; before it, the 3 non-host problems were DIFF). Host name/IP vs Entities API v2: SKIPPED, the classic token has only `problems.read` + `events.ingest` (403, needs `entities.read`). | Host data was cross-checked against raw Grail entity data in session 1 (`results/extra_t33.json`): (a) P-26111341 → `ISAT-2025-09.isat.com` 192.168.100.212; (b) P-26111340 SERVICE → `ANDDTServer1…` 172.20.0.4; (c) P-26102397 → no host. Output: `results/T3_3_classic_crosscheck.log`. |
| T3.4 | PASS (data) / USER | 9 rows: 6 CLOSED, all with `endTime`, plus 3 ACTIVE | User: confirm in the Problems app that no open problem is older than 7 days. Data says the oldest active problem started 30 Oct and was updated today. |
| T4.1 | PASS | Re-run: 200 SUCCEEDED, records=1 | Token scopes are sufficient. |
| T4.2 | PASS | Re-run with fixed query: execute 202 RUNNING → poll 200 SUCCEEDED, records=3 | Poll path confirmed in a real tenant. |
| T4.3 | PASS | Re-run: records=3, equal to T3.2 problems=3 | |
| T4.4 | PASS / N/A | Bogus token → **401** | The revoked old token (`DT_OLD_CLASSIC_TOKEN`) was not provided. The user must confirm revocation. |
| T4.5 | USER | | Run `run_query.ps1` on the Clientele server. |
| T5.1 | USER | | The VB compiles under .NET 8 (harness). Clientele's compiler is untested. |
| T5.2 | PRE-CHECKED / USER | Live harness, `Mode=OPEN` (after fix 3): 3 rows, all P1/CREATE_OR_UPDATE, ExternalID = Grail event.id. Host columns empty (correct for these problems), but `AffectedEntityIds`/`AffectedEntities` now filled, e.g. `KUBERNETES_CLUSTER-B52F70EA9BD4D610` / `dynakube`. | Before fix 2, `Impact` and `TicketNotes` contained raw JSON. Before fix 3 these tickets had no entity at all. |
| T5.3 | PRE-CHECKED / USER | Live harness, `Mode=RESOLVED ResolvedWithin=24h`: 6 rows, all CLOSED/RESOLVE, with host names, IPs and affected entities filled in. `ResolvedWithin=15m`: 0 rows. | |
| T5.4 | USER | | |
| T5.5 | REPLACED / USER | Creating test problems was **not approved**. Replacement: follow a problem the tenant raises on its own through Open → ticket → close → Resolved (steps in `tests/CLIENTELE_TEST_GUIDE.md`). Candidates seen live on 30 Nov 03:00 UTC: P-26111369 (AVAILABILITY/P1, host `ISAT-2022-26-ANS`) and P-26111375 (RESOURCE_CONTENTION/P2, host `ISAT-2025-09.isat.com`), both ACTIVE. The same host also had P-26111367/P-26111368 open and close within the previous 24 h. | What T5.5 adds over T5.2/T5.3: live timing (Grail ingest → Open run → ticket; close → Resolved run inside `ResolvedWithin`) and Clientele updating then resolving the *same* ticket. Not covered by the replacement: the service→host path live; it is covered statically by T3.3 (P-26111340). |
| T5.6 | PRE-CHECKED / USER | Live harness with a bad token: exception `HTTP 401 Unauthorized`, no rows returned (re-checked in session 2). | The user still has to confirm Clientele behaviour on a failed run. |
| T5.7 | PRE-CHECKED / USER | `grep dt0s16` across all harness output (both sessions): 0 hits | The user still has to check the Clientele logs. |

Extra checks run with the live harness, using the real `src` VB against the tenant: the duration injection guard rejected `ResolvedWithin='15m) | fieldsRemove x //'` before any request was sent.

## Changes made to src/
| Change | Why (test ID) | Files | Harness re-run |
|---|---|---|---|
| Wrapped every `collectDistinct(...)` in the final `summarize` with `arrayRemoveNulls(...)`. Affected fields: affectedEntityIds, affectedEntityNames, impactedHostIds, impactedHostNames, hostGroups and rootCauseHostNames. | T3.1/T3.2: the real tenant returns `[null]` (collectDistinct keeps nulls), so `withHosts` over-counted and the raw output was misleading. | `src/Dynatrace_Problems_Host_Enrichment.dql`, `BuildQuery()` in `src/Dynatrace_DQL_Problems_Transform.vb`, regenerated `tests/dql/T3_1/T3_2/T3_4` | PASS |
| `Impact` is now built with `JoinArray(record("impactLevel"), ", ")` instead of `TokenText(...)`. | T5.2 pre-check: `dt.davis.impact_level` is an array, so the Impact column and TicketNotes contained raw JSON. | `src/Dynatrace_DQL_Problems_Transform.vb` | PASS |
| `affectedEntityIds` / `affectedEntityNames` now come from the problem record (`arrayRemoveNulls(takeFirst(affected_entity_ids / affected_entity_names))`) instead of `collectDistinct(e.id / e.entityName)` from the host lookup. Side effect: these columns no longer add the root-cause entity, which matches v2 `affectedEntities`; root cause stays in `RootCauseEntity`. | T3.3 classic cross-check: `e.id` is only set when the lookup knows the entity (HOST/SERVICE/PGI/PG), so synthetic, gateway and K8s problems (all 3 open P1s) lost their affected entity, while v2 reports it. | `src/Dynatrace_Problems_Host_Enrichment.dql`, `BuildQuery()` in `src/Dynatrace_DQL_Problems_Transform.vb`, regenerated `tests/dql/T3_1/T3_2/T3_4` | PASS (mock + live) |
| Test-only: added `tests/api/t3_3_classic_crosscheck.sh` (ID, status, affected entities vs Problems API v2; host name/IP vs Entities API v2 when the token has `entities.read`). | T3.3 | `tests/api/t3_3_classic_crosscheck.sh` | n/a |
| Test-only: the mock now returns `impactLevel` as an array, matching the tenant. The harness gained an opt-in live mode (`HARNESS_LIVE_URL` / `HARNESS_LIVE_TOKEN`, optional 3rd arg = ResolvedWithin). Its default is still the mock. | So that the harness reflects real data shapes and can run the real script against a tenant. | `tests/harness/mock.py`, `tests/harness/Harness.vb` | PASS |

Raw responses are in `tests/results/`. They contain tenant data (host names, IPs) but no tokens.
