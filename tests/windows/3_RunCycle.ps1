<#
.SYNOPSIS
  One simulated Clientele cycle (what the import task does every 15 minutes), against the TEST tenant.
  Steps:
    new.open        new script, Mode=OPEN                -> simulated Clientele store "new"
    new.open.repeat same again, straight away            -> must create 0 tickets (T5.4 idempotency)
    new.resolved    new script, Mode=RESOLVED            -> store "new"
    new.badtoken    new script with a bad token          -> must throw (HTTP 403 for a well-formed wrong token, 401 if malformed), return no rows, change nothing (T5.6)
    old.open        original Open-batch script (v2 API)  -> store "old"   (side-by-side comparison)
    old.resolved    original Resolved-batch script       -> store "old"
  Each step is appended to state\runs.jsonl; the stores are state\tickets_new.json / tickets_old.json.
  5_Analyze.ps1 turns these into a report.
.PARAMETER BuildDir
  Folder with new.dll, old_open.dll, old_resolved.dll (default: build\<RuntimeNewtonsoftVersion>).
#>
param([string]$BuildDir)
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
$cfg = Get-KitConfig
if (-not $BuildDir) { $BuildDir = Join-Path (Join-Path $PSScriptRoot 'build') $cfg.RuntimeNewtonsoftVersion }
foreach ($f in 'new.dll', 'old_open.dll', 'old_resolved.dll') {
    if (-not (Test-Path (Join-Path $BuildDir $f))) { throw "Missing $BuildDir\$f - run 1_Compile.ps1 first." }
}

# Never let two cycles overlap (a slow cycle plus the 15-minute schedule).
$mutex = New-Object Threading.Mutex($false, 'Global\ClienteleKitCycle')
if (-not $mutex.WaitOne(0)) { Write-KitLog 'Previous cycle still running - skipping this one' 'WARN'; exit 0 }
try {
    $cycleId  = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $runsFile = Join-Path (Get-KitState) 'runs.jsonl'
    $platformToken = Get-KitSecret Platform
    $classicToken = $null
    if ($cfg.RunOldScripts) { try { $classicToken = Get-KitSecret Classic } catch { Write-KitLog "Old-script comparison skipped: $($_.Exception.Message)" 'WARN' } }

    $stores = @{ new = (Read-KitStore 'new'); old = (Read-KitStore 'old') }

    function Invoke-Step([string]$Step, [string]$Dll, [hashtable]$KitArgs, [string]$Store, [switch]$ExpectFailure) {
        $runTime = (Get-Date).ToUniversalTime()
        $before = Get-KitStoreHash $stores[$Store]
        $r = Invoke-KitTransform -AssemblyPath (Join-Path $BuildDir $Dll) -Arguments $KitArgs
        $events = @()
        if ($r.Ok -and -not $ExpectFailure) { $events = Update-KitStore -Store $stores[$Store] -Rows $r.Rows -RunTime $runTime -Step $Step }
        $counts = [ordered]@{}
        foreach ($e in $events) { $counts[$e.Type] = 1 + $(if ($counts.Contains($e.Type)) { $counts[$e.Type] } else { 0 }) }
        $rec = [ordered]@{
            cycle = $cycleId; step = $Step; time = (Format-KitUtc $runTime); ok = $r.Ok; error = $r.Error
            elapsedMs = $r.ElapsedMs; rowCount = $r.RowCount; events = $counts
            eventList = @($events | Where-Object { $_.Type -ne 'UNCHANGED' })
            storeUnchanged = ($before -eq (Get-KitStoreHash $stores[$Store]))
            rows = @($r.Rows | ForEach-Object { Select-KitRowSummary $_ })
            args = [ordered]@{}
        }
        foreach ($k in $KitArgs.Keys) { if ($k -notmatch 'Token') { $rec.args[$k] = $KitArgs[$k] } }
        Add-Content -Path $runsFile -Value (Protect-KitText ($rec | ConvertTo-Json -Depth 8 -Compress)) -Encoding UTF8
        $evText = ($counts.Keys | ForEach-Object { "$_=$($counts[$_])" }) -join ' '
        $lvl = if ($r.Ok -ne [bool](-not $ExpectFailure)) { 'ERROR' } else { 'INFO' }
        Write-KitLog ("{0} {1,-16} ok={2} rows={3} {4}ms {5} {6}" -f $cycleId, $Step, $r.Ok, $r.RowCount, $r.ElapsedMs, $evText, $(if ($r.Error) { $r.Error } else { '' })) $lvl
        $r
    }

    $newBase = @{ DynatracePlatformUrl = $cfg.PlatformUrl; DynatracePlatformToken = $platformToken }
    $merge = { param($a, $b) $h = @{}; foreach ($k in $a.Keys) { $h[$k] = $a[$k] }; foreach ($k in $b.Keys) { $h[$k] = $b[$k] }; $h }

    [void](Invoke-Step 'new.open'        'new.dll' (& $merge $newBase $cfg.NewOpenArguments) 'new')
    [void](Invoke-Step 'new.open.repeat' 'new.dll' (& $merge $newBase $cfg.NewOpenArguments) 'new')
    [void](Invoke-Step 'new.resolved'    'new.dll' (& $merge $newBase $cfg.NewResolvedArguments) 'new')
    if ($cfg.RunBadTokenCheck) {
        $bad = & $merge $newBase $cfg.NewOpenArguments
        $bad.DynatracePlatformToken = 'dt0s16.' + ('K' * 24) + '.' + ('X' * 64)
        [void](Invoke-Step 'new.badtoken' 'new.dll' $bad 'new' -ExpectFailure)
    }
    if ($classicToken) {
        $oldBase = @{ DynatraceBaseUrl = $cfg.ClassicUrl; DynatraceApiToken = $classicToken }
        [void](Invoke-Step 'old.open'     'old_open.dll'     (& $merge $oldBase $cfg.OldOpenArguments) 'old')
        [void](Invoke-Step 'old.resolved' 'old_resolved.dll' (& $merge $oldBase $cfg.OldResolvedArguments) 'old')
    }
    Save-KitStore 'new' $stores.new
    Save-KitStore 'old' $stores.old
}
finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
