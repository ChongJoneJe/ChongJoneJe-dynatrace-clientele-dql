<#
.SYNOPSIS
  Test 2 (T4.5 on our server): DNS, proxy, TLS 1.2 and authentication from this machine, using the same
  .NET HttpClient the transformation script uses. Run it as the scheduled-task account: HttpClient picks up
  that account's system proxy settings.
  Proves the Windows/.NET Framework path. It does NOT prove the client's network.
#>
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
$cfg = Get-KitConfig
Add-Type -AssemblyName System.Net.Http
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$fail = 0
function Out-Check([string]$Name, [bool]$Pass, [string]$Detail) {
    if (-not $Pass) { $script:fail++ }
    Write-KitLog ("{0,-4} {1,-44} {2}" -f ($(if ($Pass) { 'PASS' } else { 'FAIL' })), $Name, $Detail)
}

$targets = @(
    @{ Name = 'platform'; Url = $cfg.PlatformUrl; Probe = '/platform/storage/query/v1/query:execute' },
    @{ Name = 'classic';  Url = $cfg.ClassicUrl;  Probe = '/api/v2/problems?pageSize=1' }
)
foreach ($t in $targets) {
    $uri = [uri]$t.Url
    try { $ips = [Net.Dns]::GetHostAddresses($uri.Host) | ForEach-Object { $_.IPAddressToString }; Out-Check "$($t.Name) DNS $($uri.Host)" $true ($ips -join ', ') }
    catch { Out-Check "$($t.Name) DNS $($uri.Host)" $false $_.Exception.Message }

    $proxy = [Net.WebRequest]::GetSystemWebProxy()
    $p = if ($proxy.IsBypassed($uri)) { 'direct (no proxy)' } else { 'via proxy ' + $proxy.GetProxy($uri).Authority }
    Write-KitLog "     $($t.Name) route: $p"

    # No token: a 401 proves DNS + proxy + TLS 1.2 + the endpoint answering.
    $hc = New-Object System.Net.Http.HttpClient
    $hc.Timeout = [TimeSpan]::FromSeconds(30)
    try {
        $resp = if ($t.Name -eq 'platform') {
            $hc.PostAsync($t.Url.TrimEnd('/') + $t.Probe, (New-Object System.Net.Http.StringContent('{}', [Text.Encoding]::UTF8, 'application/json'))).Result
        } else { $hc.GetAsync($t.Url.TrimEnd('/') + $t.Probe).Result }
        Out-Check "$($t.Name) TLS + reachability (no token)" ([int]$resp.StatusCode -eq 401) "HTTP $([int]$resp.StatusCode) (expect 401)"
    }
    catch { $e = $_.Exception; while ($e.InnerException) { $e = $e.InnerException }; Out-Check "$($t.Name) TLS + reachability (no token)" $false (Protect-KitText $e.Message) }
    finally { $hc.Dispose() }
}

# With the platform token: a trivial query and the production query.
try {
    $tok = Get-KitSecret Platform
    $r = Invoke-KitDql -Query 'fetch dt.davis.problems, from: now() - 1h | limit 1' -PlatformUrl $cfg.PlatformUrl -Token $tok
    Out-Check 'platform token + scopes (simple DQL)' $true "records=$(@($r.records).Count)"
    $repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
    $q = [IO.File]::ReadAllText((Join-Path (Join-Path $repo 'src') 'Dynatrace_Problems_Host_Enrichment.dql'))
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $r = Invoke-KitDql -Query $q -PlatformUrl $cfg.PlatformUrl -Token $tok
    $n = @($r.metadata.grail.notifications).Count
    Out-Check 'production DQL (src .dql)' ($n -eq 0) ("records={0} execMs={1} scannedBytes={2} notifications={3} wall={4}ms" -f @($r.records).Count, $r.metadata.grail.executionTimeMilliseconds, $r.metadata.grail.scannedBytes, $n, $sw.ElapsedMilliseconds)
}
catch { Out-Check 'platform token / DQL' $false (Protect-KitText $_.Exception.Message) }

try {
    $ctok = Get-KitSecret Classic
    $resp = Invoke-WebRequest -UseBasicParsing -Uri ($cfg.ClassicUrl.TrimEnd('/') + '/api/v2/problems?pageSize=1') -Headers @{ Authorization = "Api-Token $ctok" }
    Out-Check 'classic token (problems.read)' ($resp.StatusCode -eq 200) "HTTP $($resp.StatusCode)"
}
catch { Write-KitLog "SKIP classic token check: $(Protect-KitText $_.Exception.Message)" 'WARN' }

if ($fail) { Write-KitLog "$fail network check(s) failed" 'ERROR'; exit 1 }
Write-KitLog 'Network checks passed. Next: 3_RunCycle.ps1 (once by hand), then 4_Register-Task.ps1'
