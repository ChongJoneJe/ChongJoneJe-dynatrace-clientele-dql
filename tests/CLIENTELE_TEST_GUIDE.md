# Clientele test guide: T4.5 and T5.1–T5.7

How to set up and run the tests that only work on the Clientele side. Record each result in `tests/RESULTS.md`, or send it to the Claude session and it will record it for you.

Tenant: `rha75589` (testing). Platform URL: `https://rha75589.apps.dynatrace.com`.

## Before you start

| Item | What to do |
|---|---|
| **Which Clientele** | Use a Clientele **test/UAT instance** if one exists. Otherwise, with the Clientele admin's approval, use production Clientele with *new* import tasks that write into a test queue or category that no team works from and that sends no notifications. Pointing those tasks at rha75589 can't touch existing tickets: the old integration polls the production tenant `cgw07476`, whose problem IDs differ. The collision risk only applies at cutover, when the new script points at `cgw07476`, and A3 shows that is the intended behaviour there. |
| **Platform token** | Create a dedicated platform token (`dt0s16…`) for Clientele with only `storage:events:read`, `storage:entities:read` and `storage:buckets:read`. Don't reuse the one from the Claude session. |
| **Network** | The Clientele server must reach `https://rha75589.apps.dynatrace.com:443`. If the server goes through a proxy, it has to allow that host. |
| **Files to copy to the server** | `src/Dynatrace_DQL_Problems_Transform.vb`, `src/Dynatrace_Problems_Host_Enrichment.dql`, `tests/api/run_query.ps1` |
| **Token hygiene** | The token goes in the import task's Additional Arguments. **An XML export of the import task contains it**, which is how the old token leaked, so treat any export as a secret. |

## T4.5: network, proxy and TLS check from the Clientele server

On the Clientele server, in PowerShell, from the folder you copied the files to:

```powershell
$env:DT_PLATFORM_URL = "https://rha75589.apps.dynatrace.com"
powershell -ExecutionPolicy Bypass -File .\run_query.ps1 -File .\Dynatrace_Problems_Host_Enrichment.dql
```

The script asks for the token as hidden input. **Don't** put it in `$env:DT_PLATFORM_TOKEN`, because it would end up in your PowerShell history.

**Pass:** `execute: HTTP 200` (or 202 followed by `poll: SUCCEEDED`), then `state=SUCCEEDED records=N`, where N is the number of open P1/P2 problems at that moment. Ask the Claude session for the current count to compare.

| If you see | Meaning |
|---|---|
| `Unable to connect` / `The remote name could not be resolved` | DNS or firewall: open the host above. |
| `407 Proxy Authentication Required` | The proxy needs credentials for this host or an allow rule. |
| `Could not create SSL/TLS secure channel` | The server is missing TLS 1.2 or a root CA. |
| `401` / `403` | Wrong token, or it's missing a scope. |

## T5.1: install the script in both transforms

1. In **both** DYNATRACE import tasks (Open Tickets and Resolved Tickets), replace the transformation script with the full contents of `Dynatrace_DQL_Problems_Transform.vb`.
2. Keep the same 6 references: `System`, `System.Data`, `System.Xml`, `System.Net.Http`, `Newtonsoft.Json`, `System.Core`.
3. Set the Additional Arguments:

| Argument | Open Tickets | Resolved Tickets |
|---|---|---|
| `DynatracePlatformUrl` | `https://rha75589.apps.dynatrace.com` | same |
| `DynatracePlatformToken` | the Clientele platform token | same |
| `Mode` | `OPEN` | `RESOLVED` |
| `ResolvedWithin` | n/a | `24h` **for T5.3 only**, then the production value (see the note at the end) |
| `AddJson` | `True` while testing | `True` while testing |

4. Map the output columns to ticket fields:
   - `ExternalID` → the external ID / matching key (unchanged from the old script)
   - `ExternalReference` → the Dynatrace problem number (P-…), unchanged
   - `SuggestedPriority` → priority (unchanged)
   - `CaseHeadline` → summary / subject (replaces `Summary`; one citable line such as `[P2] P-2612396 CPU Saturation: jenkins.war on Ryanxavier (172.16.0.4), 2026-12-14`)
   - `TicketNotes` → description (fixed WHAT / WHERE / WHEN / OWNER / WHY / REF sections)
   - `OwnerTeam` → assignment group (set `OwnerTagKey` to the tag key the client uses for the owning team)
   - `ImpactedHosts`, `ImpactedIPs` → configuration item / server matching
   - `ProblemUrl`, `IssueDetail`, `RootCause`, `EvidenceQuery`, `ChangeHash` and the rest → custom fields if wanted; the full 25-column list is at the top of the script
   - Old columns that no longer exist: `Summary`, `Severity` (now `Category`), `DynatraceStatus` (now `Status`), `ImpactedHostNames`, `ImpactedIPAddresses`, `HostTags`, `RootCauseHostNames`, `ImpactedHostIds`, `ImpactedDnsNames`, `HostGroups`, `Impact`, `AffectedUsers`, `AffectedEntityIds`, `RootCauseEntity`, `UnderMaintenance`, `FrequentEvent`, `StartTimeUtc`/`EndTimeUtc` (now `StartUtc`/`EndUtc`), `StartTimeUnixMs`/`EndTimeUnixMs`, `SourceSystem`

**Pass:** it compiles. If an older VB compiler rejects the multi-line `New String() { … }` in `DefineColumns()`, send the error to the Claude session and it will rewrite it as single-line `dt.Columns.Add` calls.

## T5.2: Open batch

Run Open Tickets once and look at the rows/tickets it produces.

**Pass:**
- The row count equals the number of open P1/P2 problems. As of 30 Nov 2026 03:00 UTC: 5 problems. P-26111375 (P2 CPU saturation, host `ISAT-2025-09.isat.com`), P-26111369 (P1, host `ISAT-2022-26-ANS`), and 3 long-running P1s with no host (P-26102397, P-26102396, P-26102301).
- Host problems have `ImpactedHosts` / `ImpactedIPs` filled in, and `CaseHeadline` names the host.
- The 3 non-host problems have empty host columns but `AffectedEntities` filled (for example `dynakube`).
- `TicketNotes` reads cleanly and contains no JSON brackets.

## T5.3: Resolved batch

With `ResolvedWithin=24h`, run Resolved Tickets.

**Pass:**
- Only CLOSED problems appear, each with `ClienteleAction=RESOLVE`.
- Tickets that T5.2 created and that have closed since then get resolved.
- Afterwards, set `ResolvedWithin` back to the production value.

## T5.4: idempotency

Run Open Tickets twice in a row.

**Pass:** the second run creates 0 new tickets. Existing tickets are matched on `ExternalID` and updated, not duplicated.

## T5.5 (replacement): follow a real problem through its lifecycle

Creating test problems is not allowed, so T5.5 uses problems the tenant raises on its own. The host `ISAT-2025-09.isat.com` raises host problems most days; see `RESULTS.md` T5.5 for details.

1. Run both batches on their normal 15-minute schedules for 1–2 days.
2. Pick one host problem that appeared and closed during that time, ideally one P1 and one P2.
3. Record four times: when the problem started and ended in Dynatrace (the Claude session can pull these from Grail), when the Clientele ticket was created, and when it was resolved.

**Pass:**
- The ticket is created within one schedule interval (plus a few minutes for Grail ingest) of the problem start, with the correct priority, host and IP.
- It is resolved within one interval of the problem end.
- No duplicate ticket appears while the problem stays open.

## T5.6: failure behaviour

Set `DynatracePlatformToken` to `dt0s16.INVALID.INVALID` on each batch and run it.

**Pass:** the batch fails with `HTTP 401`, and no tickets are created, changed or closed.

Also confirm in Clientele's import settings that **neither** batch is configured to close or resolve tickets that are *missing* from the import. The design relies on the Resolved batch explicitly listing what to resolve, so a failed or empty run is harmless only if Clientele never acts on missing records.

Put the real token back afterwards.

## T5.7: no token in logs

Search Clientele's import logs and history (and any log folder on the server) for `dt0s16`.

**Pass:** not found. The token may legitimately appear in the import task configuration itself and in exports of it, but nowhere else.

## Note: choosing the production `ResolvedWithin`

`ResolvedWithin=15m` with a 15-minute schedule leaves no overlap. If one Resolved run is late or fails, a problem that closed in that gap is never picked up, and its ticket stays open forever.

**Recommendation:** use `1h`, provided resolving an already-resolved ticket is a no-op in Clientele. T5.3 shows that: the 24h run re-sends closures, so check that already-resolved tickets didn't change.
