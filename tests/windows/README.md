# Clientele-side test kit (no client involvement)

This kit runs the Clientele transformation scripts on **our own Windows server** (for example the EAG host), against the **test tenant rha75589**. It covers the Clientele-side tests (T5.x) without the client.

- It simulates what the Clientele import task does every 15 minutes and keeps a simulated ticket store.
- It runs the **original** Clientele scripts next to the new one, so you can compare the tickets they would produce.

`config.json` refuses any URL that contains `cgw07476` (production).

## What it proves, and what it doesn't

| Kit test | Replaces | Proves | Doesn't prove |
|---|---|---|---|
| `1_Compile.ps1` | T5.1 | The scripts compile with the .NET Framework VB compiler through CodeDom, with the 6 references from the Clientele export. This is the same mechanism a .NET app such as Clientele uses. Tested against an old (6.0.8) and a current (13.0.3) Newtonsoft.Json. | Clientele's exact Newtonsoft version (pass `-NewtonsoftDll` to `0_Setup.ps1` if you can get a copy). |
| `2_Network.ps1` | T4.5 | DNS, proxy, TLS 1.2 and token checks from *this* server, using the same `HttpClient` as the script. | The client's network. |
| `3_RunCycle.ps1` with the scheduled task | T5.2, T5.3, T5.4, T5.6 | Open, repeat-Open, Resolved and bad-token runs every 15 minutes, applied to a simulated ticket store keyed on `ExternalID`. | How Clientele itself applies the rows (see the assumptions below). |
| `5_Analyze.ps1` | T5.5, T5.7, cutover | Checks the tickets against independent Grail ground truth: no missed tickets, no stale or wrongly resolved tickets, no ID changes. Reports latencies. Diffs the old scripts against the new one. Scans for tokens. | |

**Assumed Clientele behaviour (needs confirming once, by whoever configures Clientele):**
- Tickets are matched on `ExternalID`.
- `ClienteleAction=CREATE_OR_UPDATE` creates or updates a ticket, and `RESOLVE` resolves it. `RESOLVE` for an unknown ID creates nothing.
- A run that throws applies nothing.

**Note:** the original Resolved batch returns OPEN and CLOSED problems together. It therefore only works if Clientele acts on `ClienteleAction`, not on the batch name. The new `Mode=RESOLVED` returns CLOSED problems only.

## Requirements
- Windows Server with **Windows PowerShell 5.1** (`powershell.exe`, not `pwsh`) and .NET Framework 4.6 or later (4.8 recommended).
- HTTPS access to `rha75589.apps.dynatrace.com` and `rha75589.live.dynatrace.com` (and to `api.nuget.org` once, or copy Newtonsoft.Json in by hand).
- Tokens for the **test tenant**:
  - Platform token `dt0s16…` with `storage:events:read`, `storage:entities:read` and `storage:buckets:read`.
  - Classic token `dt0c01…` with `problems.read` and `entities.read`. This one is optional and only used for the old-vs-new comparison.
- Copy the **whole repository** to the server. The kit reads `src\` and `reference\`.

## Steps
Run everything from `tests\windows`, in `powershell.exe`, **as the account the scheduled task will use**:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\0_Setup.ps1             # Newtonsoft.Json + tokens (DPAPI-encrypted to this account, in state\secrets.xml)
.\1_Compile.ps1           # T5.1 - every script x every Newtonsoft version must PASS
.\2_Network.ps1           # T4.5 - all PASS
.\3_RunCycle.ps1          # one cycle by hand; check state\logs\
.\4_Register-Task.ps1 -Hours 48    # every 15 min for 48 h
# ... after 24-48 h (or whenever you like, while it runs):
.\5_Analyze.ps1           # writes state\report_<time>.md
.\4_Register-Task.ps1 -Unregister
```

48 hours is the recommended run. The test tenant raises and closes host problems (CPU saturation, host unavailable) on its own, often several times a day. A long run therefore usually captures several full lifecycles (opened, ticket created, closed, ticket resolved) without creating test problems.

## Reading the report
- **T5.5 `STALE_OPEN … no successful Resolved run within ResolvedWithin`**: a closure fell into a gap between runs, for example a late or failed run. This is the `ResolvedWithin=15m` risk from RESULTS.md. If you see it, raise `ResolvedWithin` (for example to `1h`) in `config.json` and in Clientele.
- **T5.5 `STALE_OPEN … UNEXPLAINED`, `MISSING_TICKET`, `WRONGLY_RESOLVED`, `ID_CHANGED`**: a real defect. Report it.
- **CUT `ONLY_OLD` / `ONLY_NEW` / `DIFF`**: the old and new pipelines would produce different tickets. The expected causes are listed in the report. Anything else needs review before cutover.
- **T5.6**: a well-formed but wrong token gets **HTTP 403** from the platform API; a malformed one gets 401. Either way the script throws, returns no rows and changes nothing.

## Files
| Path | Contents | In git? |
|---|---|---|
| `config.json` | Test-tenant URLs and the Additional Arguments for each batch. No secrets. | yes |
| `state\` | `secrets.xml` (DPAPI), `runs.jsonl`, `tickets_new.json`, `tickets_old.json`, `logs\`, `report_*.md` (tenant data, no tokens) | no |
| `build\`, `lib\` | Compiled DLLs, patched sources, Newtonsoft.Json | no |

The old scripts are compiled from `reference\` with one change only: the hard-coded token line now reads the `DynatraceApiToken` argument. They also run with `UseTokenInQueryString=False`, so the token goes in the header.
