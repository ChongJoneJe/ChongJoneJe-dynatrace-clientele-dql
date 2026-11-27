# Test results: Dynatrace DQL → Clientele

**Tenant:** `rha75589` (testing, `https://rha75589.apps.dynatrace.com`) · **Run by:** Claude Code session · **Date:** 27 Nov 2026 (07:56–08:20 UTC; T1.3 re-run in a second session the same day with a classic token)

## Summary
- **Verdict:** **NOT READY for client yet, but the tenant side is complete.** Every tenant-side check passes after two fixes (see "Changes made to src/"), and **A3 / T1.3 (problem ID continuity) is now proven: 3/3 Grail `event.id` values MATCH the v2 `problemId`**, so existing Clientele tickets keep matching on `ExternalID` at cutover. The remaining blocker is the Clientele end-to-end tests (T4.5, T5.x), which haven't been run yet.
- **Open risks:**
  1. ~~A3 unproven~~ **Resolved:** T1.3 compared 3 problems against `/api/v2/problems` and all 3 IDs are identical. The sample is 3 ACTIVE problems (2 synthetic, 1 host); no CLOSED problem was compared, but the ID format is the same.
  2. **The `Impact` value changed format.** Grail `dt.davis.impact_level` is an *array* in title case (`["Infrastructure"]`, `Environment`, `Services`, `Synthetic`), not v2's `INFRASTRUCTURE`. The script now outputs `Infrastructure`. Any Clientele rule that matches on the upper-case value must be updated.
  3. **Some problems have no host.** Problems on SYNTHETIC_TEST/LOCATION, KUBERNETES_NODE/CLUSTER, APPLICATION, HTTP_CHECK and APM_SECURITY_GATEWAY entities produce tickets with no host (T2.3). All 3 open P1s in this tenant are of that kind.
  4. **No DNS names.** `dnsNames` is null on all 14 hosts and `hostGroupName` is set on only 1 of 14, so DNS name and host group can't be relied on for matching. Use host name, IP or tags instead.
  5. **Untested category paths.** No ERROR, SLOWDOWN or MONITORING_UNAVAILABLE problem was open during the test window. Those mappings are only proven offline (mock).
- **Client actions required:**
  - Tag every host with the owning team. Today 11 of 14 hosts have tags, and one already uses `Support Owner:Infra Team 10`.
  - Adopt the new columns: ImpactedHostNames, ImpactedIPAddresses, HostTags and RootCauseHostNames.
  - Update any rules that use the `Impact` value (risk 2).
  - Confirm that an empty or failed Resolved run never mass-resolves tickets (T5.6).
- **To unblock:**
  - ~~Provide a classic token and run `t1_3_compare_ids.sh`~~ Done (T1.3 PASS). The classic token still needs events.ingest for T5.5.
  - Approve T5.5 and name a test host and service.
  - Run T4.5 and T5.1–T5.7 in Clientele.

## Assumptions
| # | Assumption | Result | Evidence |
|---|---|---|---|
| A1 | DQL syntax works in the tenant | **confirmed, with a correction** | All 11 test queries SUCCEEDED with 0 notifications. `dedup … sort:`, `isFalseOrNull`, `arrayFlatten(array(x))`, `arrayConcat`, `append` inside `lookup`, `collectArray` and `if()` inside `collectDistinct` all work. **Correction:** `collectDistinct` does **not** drop nulls. It returned `[null]` for problems with no resolvable entity or host. Fixed with `arrayRemoveNulls(...)`. |
| A2 | Category values match the documented list | confirmed | T1.2 categories seen: AVAILABILITY, CUSTOM_ALERT, ERROR, RESOURCE_CONTENTION. Statuses seen: ACTIVE, CLOSED. No PERFORMANCE or RESOURCE. |
| A3 | Grail `event.id` == v2 `problemId` | **confirmed** | T1.3: for P-26111335, P-26102397 and P-26102396, `/api/v2/problems?problemSelector=displayId(...)` returned a `problemId` identical to the Grail `event.id` (3/3 MATCH, 0 DIFFERENT, 0 NOT_FOUND). Matching on `ExternalID` can stay as is; no move to `display_id` needed. |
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
| T0.1 | PASS | `ROWS: 2`: P-251127 AVAILABILITY/P1/ACTIVE/CREATE_OR_UPDATE, and P-251129 SLOWDOWN/P2/CLOSED/RESOLVE. CUSTOM_ALERT skipped. | .NET SDK 8.0.134 (apt). Re-run after the src changes and still PASS (Impact now `Infrastructure`). |
| T1.1 | PASS | records=96 problems=96 withDisplayId=96 withAffectedIds=96 withSmartscapeAffected=64 withRootCause=50 | records == problems: the 7-day window held one record per problem in this run. |
| T1.2 | PASS | CLOSED: AVAILABILITY 47, CUSTOM_ALERT 26, ERROR 9, RESOURCE_CONTENTION 8. ACTIVE: AVAILABILITY 3, CUSTOM_ALERT 3. dup=false on all. | |
| T1.3 | **PASS** | Grail query: execMs=44 scannedBytes=73,962,082 notifications=0, 3 rows. Compare: P-26111335 grail=v2=`-8055197498977451005_1795686180000V2` MATCH · P-26102397 grail=v2=`-3646241462601897008_1793470740000V2` MATCH · P-26102396 grail=v2=`3665552374031375592_1793470740000V2` MATCH | Run with `DT_CLASSIC_URL`=`https://rha75589.live.dynatrace.com`. Output in `tests/results/T1_3_grail_problem_ids.json` / `.log` and `T1_3_compare_ids.log` (no tokens). |
| T2.1 | PASS (with notes) | hosts=14 withIp=14 withDns=0 withHostGroup=1 **withTags=11/14** | `ipAddress` is an array. DNS names are never filled in. |
| T2.2 | PASS | SERVICE runs_on 11/15, PGI belongs_to 377/377, PG runs_on 220/220 | The 4 services with no host are expected (external, database or synthetic). |
| T2.3 | PASS (info) | Problems by affected entity type over 30 days: HOST 237, SERVICE 141, PROCESS_GROUP 17, PGI 7, SYNTHETIC_TEST 7, KUBERNETES_NODE 4, APPLICATION 3, APM_SECURITY_GATEWAY 2, HTTP_CHECK 2, SYNTHETIC_LOCATION 2, KUBERNETES_CLUSTER 1 | Gap: the last 7 types have no host lookup. No lookups added (ask the user first). |
| T3.1 | PASS (after fix) | execMs=168 scannedBytes=73,138,932 notifications=0, 3 rows | Before the fix, rows had `affectedEntityIds:[null]` etc. Now `[]`. |
| T3.2 | PASS (after fix) | problems=3 distinctIds=3 open=3 closed=0 withHosts=0 withIps=0 | open=3 matches T1.2 (3 ACTIVE AVAILABILITY, non-duplicate). Before the fix, `withHosts` was **3** (counting `[null]`), which was wrong. 0 is consistent with T2.3: all 3 are synthetic or environment problems. |
| T3.3 | PARTIAL | (a) host: P-26111341 → HOST-9B2900B6519DCBD9 `ISAT-2025-09.isat.com`, IPs 192.168.100.212 + 2 IPv6. Root-cause host set. (b) service: P-26111340 → SERVICE-0FE31AB440F969E6 (pricing-service) runs_on HOST-65CF9609A15DFED8 `ANDDTServer1…cloudapp.net`, IP 172.20.0.4. (c) no host: P-26102397 → SYNTHETIC_LOCATION-5584743319B815F6, hosts empty. | Cross-checked against raw Grail entity data (`results/extra_t33.json`). The classic API comparison was not possible (no classic token). The user can confirm in the Problems app. |
| T3.4 | PASS (data) / USER | 9 rows: 6 CLOSED, all with `endTime`, plus 3 ACTIVE | User: confirm in the Problems app that no open problem is older than 7 days. Data says the oldest active problem started 30 Oct and was updated today. |
| T4.1 | PASS | 200 SUCCEEDED, records=1 | Token scopes are sufficient. |
| T4.2 | PASS | execute 202 RUNNING → poll 200 SUCCEEDED, records=3 | Poll path confirmed in a real tenant. |
| T4.3 | PASS | records=3, equal to T3.2 problems=3 | |
| T4.4 | PASS / N/A | Bogus token → **401** | The revoked old token (`DT_OLD_CLASSIC_TOKEN`) was not provided. The user must confirm revocation. |
| T4.5 | USER | | Run `run_query.ps1` on the Clientele server. |
| T5.1 | USER | | The VB compiles under .NET 8 (harness). Clientele's compiler is untested. |
| T5.2 | PRE-CHECKED / USER | Live harness, `Mode=OPEN`: 3 rows, all P1/CREATE_OR_UPDATE, ExternalID = Grail event.id. Host columns empty, which is correct for these synthetic problems. | Before the fix, `Impact` and `TicketNotes` contained raw JSON `[ \| "Synthetic" \| ]`. Now `Synthetic`. |
| T5.3 | PRE-CHECKED / USER | Live harness, `Mode=RESOLVED ResolvedWithin=24h`: 6 rows, all CLOSED/RESOLVE, with host names and IPs filled in. `ResolvedWithin=15m`: 0 rows. | |
| T5.4 | USER | | |
| T5.5 | NOT RUN | open at: · ticket at: · closed at: · resolved at: | Needs explicit approval, a test host or service, and a classic token with events.ingest. |
| T5.6 | PRE-CHECKED / USER | Live harness with a bad token: exception `HTTP 401 Unauthorized`, no rows returned. | The user still has to confirm Clientele behaviour on a failed run. |
| T5.7 | PRE-CHECKED / USER | `grep dt0s16` across all harness output: 0 hits | The user still has to check the Clientele logs. |

Extra checks run with the live harness, using the real `src` VB against the tenant: the duration injection guard rejected `ResolvedWithin='15m) | fieldsRemove x //'` before any request was sent.

## Changes made to src/
| Change | Why (test ID) | Files | Harness re-run |
|---|---|---|---|
| Wrapped every `collectDistinct(...)` in the final `summarize` with `arrayRemoveNulls(...)`. Affected fields: affectedEntityIds, affectedEntityNames, impactedHostIds, impactedHostNames, hostGroups and rootCauseHostNames. | T3.1/T3.2: the real tenant returns `[null]` (collectDistinct keeps nulls), so `withHosts` over-counted and the raw output was misleading. | `src/Dynatrace_Problems_Host_Enrichment.dql`, `BuildQuery()` in `src/Dynatrace_DQL_Problems_Transform.vb`, regenerated `tests/dql/T3_1/T3_2/T3_4` | PASS |
| `Impact` is now built with `JoinArray(record("impactLevel"), ", ")` instead of `TokenText(...)`. | T5.2 pre-check: `dt.davis.impact_level` is an array, so the Impact column and TicketNotes contained raw JSON. | `src/Dynatrace_DQL_Problems_Transform.vb` | PASS |
| Test-only: the mock now returns `impactLevel` as an array, matching the tenant. The harness gained an opt-in live mode (`HARNESS_LIVE_URL` / `HARNESS_LIVE_TOKEN`, optional 3rd arg = ResolvedWithin). Its default is still the mock. | So that the harness reflects real data shapes and can run the real script against a tenant. | `tests/harness/mock.py`, `tests/harness/Harness.vb` | PASS |

Raw responses are in `tests/results/`. They contain tenant data (host names, IPs) but no tokens.
