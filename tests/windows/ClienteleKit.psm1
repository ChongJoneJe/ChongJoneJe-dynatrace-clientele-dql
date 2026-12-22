# ClienteleKit.psm1 - shared functions for the Clientele-side test kit.
# Runs on Windows PowerShell 5.1 (the .NET Framework that Clientele 8 uses). Also loads in PowerShell 7
# for development checks, but only 5.1 proves .NET Framework behaviour.
# Tokens are never written to logs, state or console: Protect-KitText redacts anything that looks like one.

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$script:KitRoot  = $PSScriptRoot
$script:StateDir = Join-Path $PSScriptRoot 'state'

function Get-KitRoot  { $script:KitRoot }
function Get-KitState {
    if (-not (Test-Path $script:StateDir)) { New-Item -ItemType Directory -Path $script:StateDir | Out-Null }
    $script:StateDir
}
function Test-KitWindowsPowerShell { $PSVersionTable.PSEdition -eq 'Desktop' }

# ------------------------------------------------------------------ text, dates, json

function Protect-KitText([string]$Text) {
    if ($null -eq $Text) { return $null }
    $t = [regex]::Replace($Text, 'dt0[a-z]\d\d\.[A-Za-z0-9]+(\.[A-Za-z0-9]+)?', 'dt0**.<REDACTED>')
    [regex]::Replace($t, '(?i)(api-token=|Api-Token |Bearer )[^\s"&]+', '$1<REDACTED>')
}

function Write-KitLog([string]$Message, [string]$Level = 'INFO') {
    $line = '{0} [{1}] {2}' -f (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss'), $Level, (Protect-KitText $Message)
    Write-Host $line
    $logDir = Join-Path (Get-KitState) 'logs'
    if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir | Out-Null }
    Add-Content -Path (Join-Path $logDir ('kit_{0}.log' -f (Get-Date).ToUniversalTime().ToString('yyyyMMdd'))) -Value $line -Encoding UTF8
}

# Accepts a DateTime (PowerShell 7 ConvertFrom-Json auto-converts) or an ISO string with up to 9 fractional digits.
function ConvertTo-KitUtc($Value) {
    if ($null -eq $Value -or "$Value" -eq '') { return $null }
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    if ($Value -is [datetimeoffset]) { return $Value.UtcDateTime }
    $s = [regex]::Replace([string]$Value, '(\.\d{7})\d+', '$1')
    ([datetimeoffset]::Parse($s, [Globalization.CultureInfo]::InvariantCulture)).UtcDateTime
}
function Format-KitUtc([datetime]$Value) { $Value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }

# Windows PowerShell 5.1 has no ConvertFrom-Json -AsHashtable.
function ConvertTo-KitHashtable($InputObject) {
    if ($null -eq $InputObject) { return $null }
    if ($InputObject -is [System.Collections.IDictionary]) { return $InputObject }
    if ($InputObject -is [System.Management.Automation.PSCustomObject]) {
        $h = [ordered]@{}
        foreach ($p in $InputObject.PSObject.Properties) { $h[$p.Name] = ConvertTo-KitHashtable $p.Value }
        return $h
    }
    if ($InputObject -is [System.Collections.IEnumerable] -and -not ($InputObject -is [string])) {
        return ,@($InputObject | ForEach-Object { ConvertTo-KitHashtable $_ })
    }
    $InputObject
}

function Read-KitJson([string]$Path) {
    if (-not (Test-Path $Path)) { return $null }
    $raw = [IO.File]::ReadAllText($Path)
    if ($raw.Trim() -eq '') { return $null }
    ConvertTo-KitHashtable ($raw | ConvertFrom-Json)
}
function Write-KitJson([string]$Path, $Object) {
    $tmp = "$Path.tmp"
    [IO.File]::WriteAllText($tmp, (Protect-KitText ($Object | ConvertTo-Json -Depth 12)), (New-Object Text.UTF8Encoding($false)))
    Move-Item -Force $tmp $Path
}

# ------------------------------------------------------------------ config and secrets

function Get-KitConfig {
    $cfg = Read-KitJson (Join-Path $script:KitRoot 'config.json')
    if (-not $cfg) { throw 'config.json is missing or empty.' }
    foreach ($u in @($cfg.PlatformUrl, $cfg.ClassicUrl)) {
        if ($u -match '(?i)cgw07476') { throw "config.json points at the PRODUCTION tenant ($u). This kit is for the test tenant only." }
    }
    $cfg
}

# Environment variables win (handy for interactive runs); otherwise the DPAPI-protected state\secrets.xml
# written by 0_Setup.ps1, which only the same Windows account on the same machine can decrypt.
function Get-KitSecret([ValidateSet('Platform', 'Classic')][string]$Name) {
    $envName = if ($Name -eq 'Platform') { 'DT_PLATFORM_TOKEN' } else { 'DT_CLASSIC_TOKEN' }
    $v = [Environment]::GetEnvironmentVariable($envName)
    if ($v) { return $v }
    $file = Join-Path (Get-KitState) 'secrets.xml'
    if (-not (Test-Path $file)) { throw "No $Name token: set $envName or run 0_Setup.ps1 as this account." }
    $secrets = Import-Clixml $file
    if (-not $secrets.ContainsKey($Name)) { throw "secrets.xml has no $Name token; re-run 0_Setup.ps1." }
    [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secrets[$Name]))
}

# ------------------------------------------------------------------ running a transformation script

# Calls TransformationScript.Transform(DataTable, SortedList) exactly as Clientele does: a fresh DataTable,
# string-valued Additional Arguments in a SortedList. Exceptions are caught and returned, never re-thrown.
function Invoke-KitTransform {
    param([Parameter(Mandatory)][string]$AssemblyPath, [Parameter(Mandatory)][hashtable]$Arguments)
    $asm  = [Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
    $type = $asm.GetType('TransformationScript', $true)
    $obj  = [Activator]::CreateInstance($type)
    $dt   = New-Object System.Data.DataTable
    $sl   = New-Object System.Collections.SortedList
    foreach ($k in $Arguments.Keys) { $sl[$k] = [string]$Arguments[$k] }
    $err = $null
    $sw  = [Diagnostics.Stopwatch]::StartNew()
    $argv = New-Object 'object[]' 2          # pass the base objects, not PowerShell's PSObject wrappers
    $argv[0] = $dt.PSObject.BaseObject
    $argv[1] = $sl.PSObject.BaseObject
    try { [void]$type.GetMethod('Transform').Invoke($obj, $argv) }
    catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        $err = $e.GetType().FullName + ': ' + $e.Message
    }
    $sw.Stop()
    $rows = New-Object System.Collections.ArrayList
    foreach ($r in $dt.Rows) {
        $h = [ordered]@{}
        foreach ($c in $dt.Columns) { if ($c.ColumnName -ne 'Json') { $h[$c.ColumnName] = [string]$r[$c] } }
        [void]$rows.Add($h)
    }
    [pscustomobject]@{
        Ok        = ($null -eq $err)
        Error     = (Protect-KitText $err)
        RowCount  = $dt.Rows.Count
        Rows      = $rows
        Columns   = @($dt.Columns | ForEach-Object { $_.ColumnName })
        ElapsedMs = [int]$sw.ElapsedMilliseconds
    }
}

# ------------------------------------------------------------------ Grail DQL (execute + poll), for ground truth

function Invoke-KitDql {
    param([Parameter(Mandatory)][string]$Query, [string]$PlatformUrl, [string]$Token, [int]$MaxWaitSeconds = 180)
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $base = $PlatformUrl.TrimEnd('/')
    $h = @{ Authorization = "Bearer $Token"; Accept = 'application/json' }
    $body = @{ query = $Query; requestTimeoutMilliseconds = 30000; maxResultRecords = 5000; includeTypes = $false } | ConvertTo-Json
    $j = Invoke-RestMethod -Method Post -Uri "$base/platform/storage/query/v1/query:execute" -Headers $h -ContentType 'application/json' -Body $body
    $start = Get-Date
    while ($j.state -eq 'RUNNING' -or $j.state -eq 'NOT_STARTED') {
        if (((Get-Date) - $start).TotalSeconds -gt $MaxWaitSeconds) { throw 'DQL query did not finish in time.' }
        $tok = [uri]::EscapeDataString($j.requestToken)
        $j = Invoke-RestMethod -Uri "$base/platform/storage/query/v1/query:poll?request-token=$tok&request-timeout-milliseconds=5000" -Headers $h
    }
    if ($j.state -ne 'SUCCEEDED') { throw "DQL query ended in state $($j.state)" }
    $j.result
}

# ------------------------------------------------------------------ simulated Clientele ticket store

# ASSUMED Clientele semantics (the part only Clientele can confirm):
#   key = ExternalID; ClienteleAction CREATE_OR_UPDATE -> create if unknown, else update;
#   ClienteleAction RESOLVE -> resolve the matching ticket; RESOLVE for an unknown ID creates nothing;
#   a run that throws applies nothing.
function Read-KitStore([string]$Name) {
    $s = Read-KitJson (Join-Path (Get-KitState) "tickets_$Name.json")
    if (-not $s) { $s = [ordered]@{} }
    $s
}
function Save-KitStore([string]$Name, $Store) { Write-KitJson (Join-Path (Get-KitState) "tickets_$Name.json") $Store }
function Get-KitStoreHash($Store) {
    $sha = [Security.Cryptography.SHA256]::Create()
    [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($Store | ConvertTo-Json -Depth 12 -Compress)))).Replace('-', '')
}

# First column present in the row: the new script's 25-field names first, then the old scripts' names.
function Get-KitRowValue($Row, [string[]]$Name) { foreach ($n in $Name) { if ($Row.Contains($n)) { return [string]$Row[$n] } }; '' }

function Update-KitStore {
    param([Parameter(Mandatory)]$Store, [Parameter(Mandatory)]$Rows, [Parameter(Mandatory)][datetime]$RunTime, [string]$Step)
    $now = Format-KitUtc $RunTime
    $events = New-Object System.Collections.ArrayList
    foreach ($r in $Rows) {
        $id = Get-KitRowValue $r 'ExternalID'
        if (-not $id) { [void]$events.Add([ordered]@{ Type = 'ROW_WITHOUT_ID'; Ref = (Get-KitRowValue $r 'ExternalReference') }); continue }
        $action = (Get-KitRowValue $r 'ClienteleAction').ToUpperInvariant()
        $fields = [ordered]@{
            ExternalReference = Get-KitRowValue $r 'ExternalReference'
            Priority          = Get-KitRowValue $r 'SuggestedPriority'
            Summary           = Get-KitRowValue $r 'Title', 'Summary'
            DynatraceStatus   = Get-KitRowValue $r 'Status', 'DynatraceStatus'
            HostNames         = Get-KitRowValue $r 'ImpactedHosts', 'ImpactedHostNames'
            IPAddresses       = Get-KitRowValue $r 'ImpactedIPs', 'ImpactedIPAddresses'
            HostTags          = Get-KitRowValue $r 'HostTags'
            OwnerTeam         = Get-KitRowValue $r 'OwnerTeam'
            ChangeHash        = Get-KitRowValue $r 'ChangeHash'
            AffectedEntities  = Get-KitRowValue $r 'AffectedEntities'
        }
        $t = if ($Store.Contains($id)) { $Store[$id] } else { $null }
        $type = $null
        if ($action -eq 'RESOLVE') {
            if ($null -eq $t) { $type = 'RESOLVE_UNKNOWN' }
            elseif ($t.Status -eq 'Resolved') { $type = 'RESOLVE_NOOP' }
            else { $t.Status = 'Resolved'; $t.ResolvedAt = $now; $t.ResolvedBy = $Step; $t.DynatraceStatus = $fields.DynatraceStatus; $type = 'RESOLVED' }
        }
        else {
            if ($null -eq $t) {
                $t = [ordered]@{ ExternalID = $id; Status = 'Open'; CreatedAt = $now; CreatedBy = $Step; LastUpdatedAt = $now
                                 ResolvedAt = $null; ResolvedBy = $null; UpdateCount = 0; ReopenCount = 0 }
                foreach ($k in $fields.Keys) { $t[$k] = $fields[$k] }
                $Store[$id] = $t; $type = 'CREATED'
            }
            else {
                if ($t.Status -eq 'Resolved') { $t.Status = 'Open'; $t.ReopenCount = [int]$t.ReopenCount + 1; $type = 'REOPENED' }
                $changed = @($fields.Keys | Where-Object { [string]$t[$_] -ne [string]$fields[$_] -and $fields[$_] -ne '' })
                foreach ($k in $changed) { $t[$k] = $fields[$k] }
                if ($changed.Count -gt 0) { $t.LastUpdatedAt = $now; $t.UpdateCount = [int]$t.UpdateCount + 1 }
                if (-not $type) { $type = if ($changed.Count -gt 0) { 'UPDATED' } else { 'UNCHANGED' } }
            }
        }
        [void]$events.Add([ordered]@{ Type = $type; Id = $id; Ref = $fields.ExternalReference })
    }
    ,$events
}

# Compact row for runs.jsonl (keeps the history small and free of TicketNotes/JSON).
function Select-KitRowSummary($Row) {
    [ordered]@{
        ExternalID = Get-KitRowValue $Row 'ExternalID'; Ref = Get-KitRowValue $Row 'ExternalReference'
        Priority = Get-KitRowValue $Row 'SuggestedPriority'; Severity = Get-KitRowValue $Row 'Category', 'Severity'
        Status = Get-KitRowValue $Row 'Status', 'DynatraceStatus'; Action = Get-KitRowValue $Row 'ClienteleAction'
        Hosts = Get-KitRowValue $Row 'ImpactedHosts', 'ImpactedHostNames'; IPs = Get-KitRowValue $Row 'ImpactedIPs', 'ImpactedIPAddresses'
        Owner = Get-KitRowValue $Row 'OwnerTeam'; ChangeHash = Get-KitRowValue $Row 'ChangeHash'
    }
}

Export-ModuleMember -Function *-Kit*
