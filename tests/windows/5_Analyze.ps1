<#
.SYNOPSIS
  Turns state\runs.jsonl and the simulated ticket stores into a PASS/FAIL report (state\report_<time>.md).
  Ground truth comes from an independent Grail query for every P1/P2-category problem active during the test.
  Checks:
    T5.2  open runs: rows, host coverage
    T5.3  resolved runs: only CLOSED rows, all RESOLVE
    T5.4  repeat open run creates 0 tickets
    T5.5  lifecycle: every problem active at an Open run got a ticket; every closed one got resolved; latencies
    T5.6  bad token: HTTP 401 or 403, no rows, store unchanged
    T5.7  no token in any kit output
    CUT   old scripts vs new script: same tickets, same status, same priority
#>
param([switch]$NoGroundTruth)
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
$cfg = Get-KitConfig
$state = Get-KitState
$runsFile = Join-Path $state 'runs.jsonl'
if (-not (Test-Path $runsFile)) { throw 'No state\runs.jsonl yet - run 3_RunCycle.ps1 first.' }
$runs = @(Get-Content $runsFile -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { ConvertTo-KitHashtable ($_ | ConvertFrom-Json) })
foreach ($r in $runs) { $r.timeUtc = ConvertTo-KitUtc $r.time }
$new = Read-KitStore 'new'; $old = Read-KitStore 'old'
$lag = [double]$cfg.IngestLagMinutes
$rw = 15.0
if ($cfg.NewResolvedArguments.Contains('ResolvedWithin')) {
    $m = [regex]::Match([string]$cfg.NewResolvedArguments.ResolvedWithin, '^(\d+)(s|m|h|d)$')
    $rw = [double]$m.Groups[1].Value * @{ s = 1 / 60; m = 1; h = 60; d = 1440 }[$m.Groups[2].Value]
}
$times = @($runs | ForEach-Object { $_.timeUtc } | Sort-Object)
$first = $times[0]
$last  = $times[-1]
$out = New-Object System.Collections.ArrayList
$verdicts = [ordered]@{}
function Add-Line([string]$s) { [void]$out.Add($s) }
function Set-Verdict([string]$Id, [string]$Status, [string]$Detail) { $verdicts[$Id] = @($Status, $Detail) }
function Fmt([object]$d) { if ($null -eq $d) { '' } else { ([datetime]$d).ToString('yyyy-MM-dd HH:mm') } }

# ---------------------------------------------------------------- run health
$steps = $runs | Group-Object { $_.step }
Add-Line '## Runs'
Add-Line "Window: $(Fmt $first) to $(Fmt $last) UTC, $(@($runs | ForEach-Object { $_.cycle } | Sort-Object -Unique).Count) cycles"
Add-Line ''
Add-Line '| Step | Runs | OK | Failed | Avg ms | Max ms | Rows (min-max) |'
Add-Line '|---|---|---|---|---|---|---|'
foreach ($g in $steps) {
    $ok = @($g.Group | Where-Object { $_.ok }).Count
    $ms = $g.Group | ForEach-Object { [double]$_.elapsedMs } | Measure-Object -Average -Maximum
    $rc = $g.Group | ForEach-Object { [double]$_.rowCount } | Measure-Object -Minimum -Maximum
    Add-Line ("| {0} | {1} | {2} | {3} | {4:N0} | {5} | {6}-{7} |" -f $g.Name, $g.Count, $ok, ($g.Count - $ok), $ms.Average, $ms.Maximum, $rc.Minimum, $rc.Maximum)
}
$unexpectedFail = @($runs | Where-Object { -not $_.ok -and $_.step -ne 'new.badtoken' })
foreach ($f in $unexpectedFail | Select-Object -First 10) { Add-Line "- FAILED $($f.step) at $(Fmt $f.timeUtc): $($f.error)" }

# ---------------------------------------------------------------- T5.2 / T5.3
$openRuns = @($runs | Where-Object { $_.step -eq 'new.open' -and $_.ok })
$resRuns  = @($runs | Where-Object { $_.step -eq 'new.resolved' -and $_.ok })
$newTickets = @($new.Values)
$withHosts = @($newTickets | Where-Object { $_.HostNames }).Count
$wrongOpen = @($openRuns | ForEach-Object { $_.rows } | Where-Object { $_.Status -ne 'ACTIVE' -or $_.Action -ne 'CREATE_OR_UPDATE' -or $_.Priority -notin 'P1', 'P2' })
Set-Verdict 'T5.2' $(if ($openRuns.Count -and -not $wrongOpen.Count -and -not @($unexpectedFail | Where-Object { $_.step -eq 'new.open' }).Count) { 'PASS' } else { 'FAIL' }) `
    "$($openRuns.Count) open runs OK; rows not ACTIVE/CREATE_OR_UPDATE/P1-P2: $($wrongOpen.Count); tickets with hosts: $withHosts of $($newTickets.Count)"
$wrongRes = @($resRuns | ForEach-Object { $_.rows } | Where-Object { $_.Status -ne 'CLOSED' -or $_.Action -ne 'RESOLVE' })
Set-Verdict 'T5.3' $(if ($resRuns.Count -and -not $wrongRes.Count) { 'PASS' } else { 'FAIL' }) "$($resRuns.Count) resolved runs; rows not CLOSED/RESOLVE: $($wrongRes.Count)"

# ---------------------------------------------------------------- T5.4 idempotency
$rep = @($runs | Where-Object { $_.step -eq 'new.open.repeat' -and $_.ok })
$repCreated = @($rep | ForEach-Object { @($_.eventList) } | Where-Object { $_.Type -eq 'CREATED' })
Set-Verdict 'T5.4' $(if ($rep.Count -and -not $repCreated.Count) { 'PASS' } else { 'FAIL' }) "$($rep.Count) repeat runs, tickets created by a repeat: $($repCreated.Count) $(($repCreated | ForEach-Object { $_.Ref }) -join ', ')"

# ---------------------------------------------------------------- T5.6 bad token
$bt = @($runs | Where-Object { $_.step -eq 'new.badtoken' })
$btBad = @($bt | Where-Object { $_.ok -or $_.rowCount -ne 0 -or -not $_.storeUnchanged -or $_.error -notmatch 'HTTP 40[13]' })
Set-Verdict 'T5.6' $(if ($bt.Count -and -not $btBad.Count) { 'PASS' } elseif (-not $bt.Count) { 'N/A' } else { 'FAIL' }) "$($bt.Count) bad-token runs; not (HTTP 401/403, 0 rows, store unchanged): $($btBad.Count). A malformed token gets 401, a well-formed wrong one 403."

# ---------------------------------------------------------------- T5.7 token scan
$hits = @(Get-ChildItem $state -Recurse -File | Where-Object { $_.Name -ne 'secrets.xml' } |
          Select-String -Pattern 'dt0[cs]\d\d\.[A-Z0-9]{12,}' -AllMatches)
Set-Verdict 'T5.7' $(if (-not $hits.Count) { 'PASS' } else { 'FAIL' }) "token-shaped strings in state\ (excluding secrets.xml): $($hits.Count) $(($hits | ForEach-Object { $_.Filename } | Select-Object -Unique) -join ', ')"

# ---------------------------------------------------------------- T5.5 lifecycle vs Grail ground truth
Add-Line ''; Add-Line '## Lifecycle vs Grail ground truth'
if ($NoGroundTruth) { Set-Verdict 'T5.5' 'N/A' 'skipped (-NoGroundTruth)' }
else {
    $hoursBack = [math]::Ceiling(((Get-Date).ToUniversalTime() - $first).TotalHours) + 168
    $maint = if ([string]$cfg.NewOpenArguments['ExcludeMaintenance'] -eq 'True') { '| filter isFalseOrNull(maintenance.is_under_maintenance)' } else { '' }
    $q = @"
fetch dt.davis.problems, from: now() - ${hoursBack}h
| dedup event.id, sort: { timestamp desc }
| filter isFalseOrNull(dt.davis.is_duplicate)
| filter in(event.category, array("AVAILABILITY", "ERROR", "SLOWDOWN", "RESOURCE_CONTENTION", "MONITORING_UNAVAILABLE"))
$maint
| filter event.status == "ACTIVE" or event.end >= toTimestamp("$(Format-KitUtc $first)")
| fields problemId = event.id, displayId = display_id, status = event.status, category = event.category, start = event.start, end = event.end
"@
    $gt = @((Invoke-KitDql -Query $q -PlatformUrl $cfg.PlatformUrl -Token (Get-KitSecret Platform)).records)
    $issues = New-Object System.Collections.ArrayList
    $detect = @(); $resolve = @(); $full = 0; $short = 0
    $lastRes = if ($resRuns.Count) { @($resRuns | ForEach-Object { $_.timeUtc } | Sort-Object)[-1] } else { $null }
    foreach ($p in $gt) {
        $s = ConvertTo-KitUtc $p.start; $e = ConvertTo-KitUtc $p.end
        $t = if ($new.Contains($p.problemId)) { $new[$p.problemId] } else { $null }
        $expect = @($openRuns | Where-Object { $s -le $_.timeUtc.AddMinutes(-$lag) -and ($null -eq $e -or $e -gt $_.timeUtc) }).Count -gt 0
        if ($expect -and -not $t) { [void]$issues.Add("MISSING_TICKET $($p.displayId) ($($p.category), $($p.status), start $(Fmt $s))") }
        if ($t -and $s -ge $first) { $detect += ((ConvertTo-KitUtc $t.CreatedAt) - $s).TotalMinutes }
        if ($p.status -eq 'ACTIVE' -and $t -and $t.Status -eq 'Resolved') { [void]$issues.Add("WRONGLY_RESOLVED $($p.displayId): still ACTIVE in Dynatrace") }
        if ($e -and $lastRes -and $e -le $lastRes.AddMinutes(-$lag)) {
            if ($t -and $t.Status -eq 'Open') {
                $covered = @($resRuns | Where-Object { $e -ge $_.timeUtc.AddMinutes(-$rw) -and $e -le $_.timeUtc.AddMinutes(-$lag) }).Count
                $why = if ($covered) { 'UNEXPLAINED (a Resolved run covered the close)' } else { "no successful Resolved run within ResolvedWithin=$rw min of the close (schedule gap or failed run)" }
                [void]$issues.Add("STALE_OPEN $($p.displayId): closed $(Fmt $e) but ticket still open - $why")
            }
            elseif ($t -and $t.Status -eq 'Resolved') { $resolve += ((ConvertTo-KitUtc $t.ResolvedAt) - $e).TotalMinutes; if ($s -ge $first) { $full++ } }
            elseif (-not $t -and -not $expect) { $short++ }
        }
    }
    $gtIds = @{}; foreach ($p in $gt) { $gtIds[$p.problemId] = $p }
    foreach ($t in $newTickets) {
        if (-not $gtIds.ContainsKey($t.ExternalID) -and (ConvertTo-KitUtc $t.CreatedAt) -ge $first) { [void]$issues.Add("UNEXPECTED_TICKET $($t.ExternalReference) $($t.Priority): not a P1/P2 problem in Grail") }
    }
    foreach ($g in ($newTickets | Group-Object { $_.ExternalReference } | Where-Object { $_.Count -gt 1 })) { [void]$issues.Add("ID_CHANGED $($g.Name): $($g.Count) different ExternalIDs (would duplicate tickets)") }
    foreach ($ev in @($runs | Where-Object { $_.step -like 'new.*' } | ForEach-Object { @($_.eventList) } | Where-Object { $_.Type -eq 'REOPENED' })) { [void]$issues.Add("REOPENED $($ev.Ref): ACTIVE again after the ticket was resolved") }

    $stat = { param($a) if ($a.Count) { $m = $a | Measure-Object -Average -Maximum; '{0:N1} avg / {1:N1} max min' -f $m.Average, $m.Maximum } else { 'n/a' } }
    Add-Line "Grail P1/P2-category problems in the window: $($gt.Count). Full lifecycles seen (opened and closed during the test, ticket created and resolved): $full."
    Add-Line "Opened and closed between two Open runs (no ticket expected in either pipeline): $short."
    Add-Line "Problem start to ticket created: $(& $stat $detect). Problem close to ticket resolved: $(& $stat $resolve)."
    Add-Line ''
    foreach ($i in $issues) { Add-Line "- $i" }
    if (-not $issues.Count) { Add-Line '- No lifecycle issues.' }
    $hard = @($issues | Where-Object { $_ -notlike 'STALE_OPEN*no successful Resolved run*' })
    $st = if ($hard.Count) { 'FAIL' } elseif ($issues.Count) { 'WARN' } elseif ($full -eq 0) { 'PASS (no full lifecycle seen yet)' } else { 'PASS' }
    Set-Verdict 'T5.5' $st "$($gt.Count) problems, $full full lifecycles, $($issues.Count) issue(s)"
}

# ---------------------------------------------------------------- CUT: old vs new
Add-Line ''; Add-Line '## Old scripts vs new script'
if (-not @($runs | Where-Object { $_.step -like 'old.*' }).Count) { Set-Verdict 'CUT' 'N/A' 'old scripts not run (no classic token)' }
else {
    $ids = @(@($new.Keys) + @($old.Keys) | Select-Object -Unique)
    $diff = New-Object System.Collections.ArrayList; $same = 0
    foreach ($id in $ids) {
        $n = if ($new.Contains($id)) { $new[$id] } else { $null }; $o = if ($old.Contains($id)) { $old[$id] } else { $null }
        if (-not $o) { [void]$diff.Add("ONLY_NEW $($n.ExternalReference) $($n.Priority) $($n.Status)"); continue }
        if (-not $n) { [void]$diff.Add("ONLY_OLD $($o.ExternalReference) $($o.Priority) $($o.Status)"); continue }
        $d = @()
        if ($n.Status -ne $o.Status) { $d += "status new=$($n.Status) old=$($o.Status)" }
        if ($n.Priority -ne $o.Priority) { $d += "priority new=$($n.Priority) old=$($o.Priority)" }
        if ($d.Count) { [void]$diff.Add("DIFF $($n.ExternalReference): $($d -join '; ')") } else { $same++ }
    }
    Add-Line "Tickets: new=$($new.Count) old=$($old.Count), identical ID/status/priority: $same, differences: $($diff.Count)."
    Add-Line 'Expected differences: the old Resolved batch also creates tickets (it returns OPEN rows too); old problems reopened by v2 timeframe rules. Anything else needs a look.'
    foreach ($d in $diff) { Add-Line "- $d" }
    Set-Verdict 'CUT' $(if ($diff.Count) { 'REVIEW' } else { 'PASS' }) "$same identical, $($diff.Count) different"
}

# ---------------------------------------------------------------- report
$head = New-Object System.Collections.ArrayList
[void]$head.Add("# Clientele kit report - $($cfg.PlatformUrl) - generated $(Format-KitUtc (Get-Date)) by $env:COMPUTERNAME")
[void]$head.Add("PowerShell $($PSVersionTable.PSVersion) $($PSVersionTable.PSEdition). Only Desktop (5.1) results prove .NET Framework behaviour.")
[void]$head.Add('')
[void]$head.Add('| Test | Result | Detail |'); [void]$head.Add('|---|---|---|')
foreach ($k in $verdicts.Keys) { [void]$head.Add("| $k | $($verdicts[$k][0]) | $($verdicts[$k][1]) |") }
[void]$head.Add('')
$report = Protect-KitText ((@($head) + @($out)) -join [Environment]::NewLine)
$file = Join-Path $state ('report_{0}.md' -f (Get-Date).ToUniversalTime().ToString('yyyyMMdd_HHmm'))
[IO.File]::WriteAllText($file, $report, (New-Object Text.UTF8Encoding($false)))
Write-Host $report
Write-KitLog "Report written to $file"
