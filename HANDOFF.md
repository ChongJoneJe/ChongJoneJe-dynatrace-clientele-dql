# Handoff: Dynatrace DQL problem enrichment for Clientele ITSM

**Prepared:** 27 Nov 2026 · **For:** a Claude Code session connected to a *testing* Dynatrace SaaS tenant
**Goal of this session:** prove that the DQL query and the Clientele transformation script are correct in a real tenant, record the evidence in `tests/RESULTS.md`, and fix anything that fails, before anything is handed to the client.

---

## 1. Background

### The client's requirement
Clientele (Epicor Clientele ITSM) needs the Dynatrace Davis **problem events**, together with the **hostnames and IP addresses of the impacted servers**. With that, Clientele can match the servers to its own records and automatically route or raise tickets for the right support team.

The constraints:
- Clientele can only **pull** data. Dynatrace cannot push to it, so webhooks and problem notifications are out.
- The integration runs as a VB.NET "transformation script" inside a Clientele import task. It has two batches:
  - **Open Tickets** creates or updates tickets.
  - **Resolved Tickets** resolves them.
- Tickets are matched on `ExternalID`, which is the Dynatrace problem ID.
- Only P1 and P2 problems are in scope.

### What exists today
The current script is in `reference/original_clientele_problems_v2_script.vb`, with its token redacted. It:
- polls the classic **Problems API v2** (`/api/v2/problems`) every 15 minutes
- uses a classic `dt0c01` API token
- maps severity to priority as follows:
  - AVAILABILITY → P1
  - ERROR, PERFORMANCE, RESOURCE_CONTENTION and MONITORING_UNAVAILABLE → P2

It returns the affected *entities*, but not the hosts behind them. The "Resolved Tickets" variant also calls `/api/v2/entities/{id}`, but only for APPLICATION entities.

### Security incident (already actioned by the user, verify in T4.4)
- The original script and its XML export contained a hard-coded `dt0c01` production token. It was shared and has to be revoked.
- That script also sent the token in the query string (`api-token=`), where it gets logged.
- The new design reads the token from Clientele's Additional Arguments and sends it only in the `Authorization: Bearer` header.

### Decision taken: Option A, Clientele calls the Grail DQL Query API directly
These options were also considered and not chosen:
- **B.** Problems API v2 plus Entities API lookups. It needs many calls per problem, and the classic entities API is deprecated in SaaS.
- **C.** A Workflow that enriches each problem and writes the result back as a comment or event.
- **D.** A custom Dynatrace app function used as a REST endpoint.

C and D are fallbacks if A fails in testing.

How Option A works:
1. `POST https://<env>.apps.dynatrace.com/platform/storage/query/v1/query:execute`. A 200 response contains the result; a 202 response contains a `requestToken`.
2. `GET …/query:poll?request-token=<url-encoded once>`, repeated until `state` is `SUCCEEDED`. The token can contain `+`, so it must be encoded exactly once.
3. Authentication uses a **platform token** (`dt0s16…`) sent as `Bearer`, with the scopes `storage:events:read`, `storage:entities:read` and `storage:buckets:read`. A classic `dt0c01` token does not work on this API.

## 2. What's in this package

| Path | What it is |
|---|---|
| `src/Dynatrace_Problems_Host_Enrichment.dql` | The enrichment query. It returns **one row per problem**, with the impacted host IDs, names, IPs, DNS names, host groups and host tags, plus the root-cause host. |
| `src/Dynatrace_DQL_Problems_Transform.vb` | The Clientele transformation script, used for both batches. It builds the same DQL, then runs execute and poll. It keeps the old column names and adds new host columns. |
| `tests/dql/T*.dql` | One file per DQL test (Phases 1–3). |
| `tests/api/run_query.sh` | Runs any `.dql` file through execute and poll, and prints the JSON (needs bash, curl and jq). |
| `tests/api/run_phase1to3.sh` | Runs every `tests/dql/T*.dql` and saves the responses to `tests/results/`. |
| `tests/api/t1_3_compare_ids.sh` | Compares the Grail `event.id` with the v2 `problemId` for the same `display_id`. |
| `tests/api/t4_api_checks.sh` | Phase 4 API behaviour checks. |
| `tests/api/t5_5_ingest_test_event.sh` | Raises a controlled test problem. **Ask the user before running it.** |
| `tests/api/run_query.ps1` | PowerShell version of `run_query.sh`, for running on the Clientele Windows server. |
| `tests/harness/` | Offline VB.NET harness plus a mock Grail API (`mock.py`). Proves the script works without a tenant. |
| `tests/RESULTS.md` | Template for recording the evidence. Fill it in as you go. |
| `reference/` | The original Clientele v2 script (token redacted), for comparison. |

### How the DQL works
1. Reads `fetch dt.davis.problems, from: now()-7d` and keeps only the latest update for each problem (`dedup event.id, sort:{timestamp desc}`), dropping duplicates.
2. Filters by status:
   - ACTIVE problems
   - CLOSED problems whose `event.end` falls within the last 15 minutes
   - The script builds this per batch: `Mode=OPEN`, `RESOLVED` or `ALL`.
3. Filters by category to AVAILABILITY, ERROR, SLOWDOWN, RESOURCE_CONTENTION and MONITORING_UNAVAILABLE. **SLOWDOWN is the Grail name for v2's PERFORMANCE.**
4. Expands `affected_entity_ids` together with `root_cause_entity_id`, then looks up the host or hosts for each entity:
   - HOST → itself
   - SERVICE → `runs_on[dt.entity.host]`
   - PROCESS_GROUP_INSTANCE → `belongs_to[dt.entity.host]`
   - PROCESS_GROUP → `runs_on[dt.entity.host]`

   `arrayFlatten(array(x))` turns both single-value and multi-value relationship fields into arrays.
5. Looks up host details (`entity.name`, `ipAddress`, `dnsNames`, `hostGroupName`, `tags`), then combines everything back into one row per problem.

Sentinels: `expand` drops records whose array is empty. To avoid losing problems, empty arrays are replaced with `"NO_ENTITY"` / `"NO_HOST"`. Lookups then return null for those values, `collectDistinct` ignores the nulls, and the VB script removes any leftover sentinels.

### Script details worth knowing
- Additional Arguments:
  - `DynatracePlatformUrl` and `DynatracePlatformToken` (both required)
  - `Mode`, `ProblemLookback` (7d), `ResolvedWithin` (15m), `OpenCreatedWithin` (blank)
  - `ExcludeMaintenance`, `ProblemUrlTemplate`, `RequestTimeoutMs`, `MaxWaitSeconds`, `MaxResultRecords` (5000), `AddJson`
- Duration arguments are checked against `^\d{1,5}(s|m|h|d)$`, so they can't inject DQL.
- JSON is parsed with `DateParseHandling.None`. Grail timestamps have nanosecond precision, and the script trims them to 7 fractional digits before parsing.
- If the result reaches `MaxResultRecords`, the run fails rather than silently dropping problems.
- Already verified offline (mock): execute → 202 → poll with a `+` token → SUCCEEDED; CUSTOM_ALERT is skipped; closed problems map to RESOLVE; the injection guard works; a bad token gets 401.

## 3. Unverified assumptions (the main reason for this session)

| # | Assumption | Proved by |
|---|---|---|
| A1 | The DQL syntax all works in a real tenant: `dedup … sort:`, `isFalseOrNull`, `arrayFlatten(array(x))`, `arrayConcat`, `append` inside a `lookup` subquery, `collectArray`, and `if()` inside `collectDistinct`. | T1.2, T2.2, T3.1 |
| A2 | The tenant's `event.category` values match the documented list (no PERFORMANCE or RESOURCE). | T1.2 |
| A3 | **The Grail `event.id` is identical to the v2 `problemId`.** If it isn't, existing Clientele tickets get duplicated at cutover, and matching must move to `display_id`. | T1.3 |
| A4 | `dt.entity.host.ipAddress` and `dnsNames` are arrays and are filled in. | T2.1 |
| A5 | The relationship names exist: service `runs_on`, PGI `belongs_to`, process group `runs_on`. | T2.2 |
| A6 | The problem fields exist: `root_cause_entity_id`, `root_cause_entity_name`, `dt.davis.impact_level`, `dt.davis.affected_users_count`, `maintenance.is_under_maintenance`, `dt.davis.is_frequent_event`. | T1.1, T3.1 (non-null in at least some rows) |
| A7 | The `lookup` subqueries over all services, PGIs and process groups stay fast enough (under 10 s, scanning MBs). | T3.1 metadata |
| A8 | The default problem link `{PlatformUrl}/ui/apps/dynatrace.davis.problems/problem/{ProblemId}` opens the problem. | Manual: open one URL from T3.1 |
| A9 | A 7-day lookback catches every open problem. A long-running problem with no recent update record would be missed. | T3.4 + Problems app |
| A10 | The behaviour of the API response in a real tenant: whether it uses 202 or 200, the poll states, and where `metadata.grail.notifications` appear. | T4.1–T4.3 |

The classic `dt.entity.*` views are marked deprecated in favour of Smartscape on Grail (`smartscapeNodes`, `smartscape.affected_entities`, HOST node field `ip`). They still work today. Note in RESULTS.md whether the tenant shows deprecation warnings, but **don't migrate the query in this session** unless a classic view fails outright.

## 4. Rules for this session

- This is a **testing tenant**. Don't point anything at production.
- Never print, log or commit tokens. Read them from environment variables (see below). Redact tokens from anything you write to `tests/RESULTS.md`.
- **Don't run `t5_5_ingest_test_event.sh` without explicit approval from the user.** It creates a real Davis problem and may send alerts. Ask which host or service to use.
- Don't change the meaning of `src/` silently. If a test forces a change:
  - fix the `.dql` and `BuildQuery()` in the `.vb` **together** (they must stay in sync)
  - regenerate `tests/dql/T3_*.dql`
  - re-run the offline harness
  - record the change in RESULTS.md under "Changes made"
- If several tests fail in a row for the same reason (for example, a syntax error), stop and report rather than trying workarounds one after another.
- If a Dynatrace MCP server or `dtctl` is available in this session, you may run the DQL through it instead of `run_query.sh`. The pass criteria stay the same, and you still record execution time and scanned bytes.

### Environment variables
```bash
export DT_PLATFORM_URL="https://<test-env-id>.apps.dynatrace.com"
export DT_PLATFORM_TOKEN="dt0s16...."         # storage:events:read storage:entities:read storage:buckets:read
export DT_CLASSIC_URL="https://<test-env-id>.live.dynatrace.com"
export DT_CLASSIC_TOKEN="dt0c01...."          # temporary: problems.read, events.ingest (T1.3, T5.5)
export DT_OLD_CLASSIC_TOKEN="dt0c01...."      # optional: the revoked token, to prove T4.4
```

### Prerequisites
- `bash`, `curl` and `jq`.
- For the offline harness, the .NET 8 SDK. The harness references `Newtonsoft.Json.dll` from the SDK folder; adjust `HintPath` in `Harness.vbproj` if your SDK version differs from `8.0.134`. To run it:
  ```bash
  cd tests/harness
  python3 mock.py &
  dotnet build
  dotnet bin/Debug/net8.0/Harness.dll ALL
  ```

### A test tenant may have no problems
If T1.1 shows `problems = 0`, or no P1/P2 problems, ask the user for approval to run T5.5 first. Use it once with `host` and once with `service`, wait about 5 minutes, then start Phase 1.

## 5. Test plan

Run the tests in order and record each one in `tests/RESULTS.md`. To run all the DQL tests at once:
```bash
tests/api/run_phase1to3.sh
```
Raw responses are saved to `tests/results/`.

### Phase 0 — Offline sanity check
| ID | Run | Pass |
|---|---|---|
| T0.1 | The harness against `mock.py` (see above). | Builds; 2 rows (one AVAILABILITY/P1/ACTIVE, one SLOWDOWN/P2/CLOSED/RESOLVE); the CUSTOM_ALERT record is skipped. |

### Phase 1 — Problem data in Grail
| ID | Run | Pass | If it fails |
|---|---|---|---|
| T1.1 | `tests/dql/T1_1_problem_fields.dql` | `problems > 0`. `records ≥ problems`. `withDisplayId ≈ withAffectedIds ≈ records`. `withRootCause` can be lower. | 0 problems: see "A test tenant may have no problems". Missing fields: report which ones. |
| T1.2 | `T1_2_categories_dedup.dql` | Runs (proves `dedup … sort:`). Categories ⊆ {AVAILABILITY, ERROR, SLOWDOWN, RESOURCE_CONTENTION, CUSTOM_ALERT, MONITORING_UNAVAILABLE, INFO}. Status ⊆ {ACTIVE, CLOSED}. | Any other category value: update the DQL filter and `MapPriority`. |
| T1.3 | `T1_3_grail_problem_ids.dql`, then `tests/api/t1_3_compare_ids.sh` | Every row is `MATCH`. | `DIFFERENT` or `NOT_FOUND`: **stop and report**. This is a cutover decision for the user. |

### Phase 2 — Host lookup building blocks
| ID | Run | Pass | If it fails |
|---|---|---|---|
| T2.1 | `T2_1a_host_sample.dql`, `T2_1b_host_coverage.dql` | `ipAddress` is an array. `withIp ≈ hosts`. Report `withTags / hosts`, because tags are the routing key. | `ipAddress` is a string: the `arrayFlatten` in the summarize still works, but note it. If the field has a different name, find it with `describe dt.entity.host`. |
| T2.2 | `T2_2_relationships.dql` | Runs. PGI `belongs_to` is close to 100%. Service and process-group `runs_on` are high (services that call external systems or databases may legitimately have no host). | A row with `withHost = 0`: that relationship name is wrong. Find the right one with `describe dt.entity.<type>`, then fix the src query. |
| T2.3 | `T2_3_entity_type_coverage.dql` | Informational. List each entity type and its count. Types other than HOST, SERVICE, PROCESS_GROUP_INSTANCE and PROCESS_GROUP will produce tickets with no host. | Report the gap. Don't add new lookups without asking the user. |

### Phase 3 — The full query
| ID | Run | Pass |
|---|---|---|
| T3.1 | `T3_1_full_query.dql` | No error and no notifications or warnings. Execution under 10 s; record `execMs` and `scannedBytes`. Spot-check that the A6 fields are non-null in some rows. Open one `ProblemUrl`-style link to check A8 (ask the user if you can't open a browser). |
| T3.2 | `T3_2_full_query_summary.dql` | `problems == distinctIds`. `open` equals the T1.2 count of ACTIVE non-duplicate problems in the 5 P1/P2 categories (allow for drift between runs). `withHosts` is consistent with T2.3. |
| T3.3 | Spot-check 3 problems: (a) host-based, (b) service-based, (c) one with no host if any exist. Compare with the classic APIs: `GET $DT_CLASSIC_URL/api/v2/problems?problemSelector=displayId("P-…")` (`affectedEntities`), and for hosts `GET /api/v2/entities/<HOST-id>?fields=properties` (`ipAddress`). Or ask the user to compare in the Problems app. | Host names and IPs match. |
| T3.4 | `T3_4_full_query_closed_24h.dql`, then ask the user whether the Problems app shows any open problem older than 7 days. | CLOSED rows have `endTime` filled in. No open problem is older than the lookback. |

### Phase 4 — API behaviour (`tests/api/t4_api_checks.sh`)
| ID | Check | Pass |
|---|---|---|
| T4.1 | Simple query | `SUCCEEDED`. A 401 or 403 means a token or scope problem. |
| T4.2 | Full query with `requestTimeoutMilliseconds=1` | A 202 → poll → `SUCCEEDED` path. An immediate 200 is acceptable; note it. |
| T4.3 | Full query record count | Equals T3.2 `problems` (allowing for drift). |
| T4.4 | Bogus token, and the revoked old token if one is provided | Both return 401. |
| T4.5 *(user, on the Clientele server)* | `tests/api/run_query.ps1 -File src\Dynatrace_Problems_Host_Enrichment.dql` | Same as T4.3. Proves the Windows network, proxy and TLS path. |

### Phase 5 — Clientele end to end (mostly the user, in Clientele; you prepare and interpret)
| ID | Check | Pass |
|---|---|---|
| T5.1 | Paste the `.vb` script into both DYNATRACE transforms, keeping the same 6 references: System, System.Data, System.Xml, System.Net.Http, Newtonsoft.Json and System.Core. | Compiles. If an older VB compiler rejects the multi-line array in `DefineColumns()`, rewrite it as single-line `dt.Columns.Add` calls. |
| T5.2 | Open batch: `Mode=OPEN`, `AddJson=True` | Row count = T3.2 `open`. Host columns filled in for host-related problems. `TicketNotes` reads well. |
| T5.3 | Resolved batch: `Mode=RESOLVED`, `ResolvedWithin=24h` temporarily | Only CLOSED rows, each with `ClienteleAction=RESOLVE`. Set it back to `15m` afterwards. |
| T5.4 | Run the Open batch twice | 0 new tickets on the second run. |
| T5.5 | **With approval:** `t5_5_ingest_test_event.sh host "<test host>"`, then `… service "<test service>"` | A problem opens within a few minutes. The next Open run creates a P1 (host) or P2 (service) ticket with the correct hosts and IPs. About 20 minutes later the problem closes and the Resolved run resolves the ticket. Record timestamps for each step. |
| T5.6 | Wrong token in Clientele | The batch fails with `HTTP 401`. No tickets are created or closed. The user confirms with Clientele that an empty or failed run never mass-resolves tickets. |
| T5.7 | Search the Clientele logs for `dt0s16` | Not found. |

## 6. Done means
- Every row in `tests/RESULTS.md` is marked PASS, FAIL, N/A or USER, with evidence.
- A3 (ID continuity) has an explicit answer.
- Any changes to `src/` are listed, the `.dql` and `.vb` are back in sync, and the harness passes again.
- There is a short summary at the top of RESULTS.md: ready / not ready for the client, open risks, and what the client must do (tag hosts with the owning team, adopt the new columns, confirm how resolution works).
