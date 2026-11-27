# Windows/Clientele-server equivalent of run_query.sh (proves network/proxy/TLS path from the Clientele host).
# Usage: .\run_query.ps1 -File ..\..\src\Dynatrace_Problems_Host_Enrichment.dql [-TimeoutMs 30000]
param([Parameter(Mandatory)][string]$File, [int]$TimeoutMs = 30000,
      [string]$PlatformUrl = $env:DT_PLATFORM_URL)
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
$tok = if ($env:DT_PLATFORM_TOKEN) { $env:DT_PLATFORM_TOKEN } else { [System.Net.NetworkCredential]::new("", (Read-Host "Platform token" -AsSecureString)).Password }
$base = $PlatformUrl.TrimEnd('/'); $h = @{ Authorization = "Bearer $tok" }
$body = @{ query = (Get-Content $File -Raw); requestTimeoutMilliseconds = $TimeoutMs; maxResultRecords = 5000; includeTypes = $false } | ConvertTo-Json
$r = Invoke-WebRequest -Method Post -Uri "$base/platform/storage/query/v1/query:execute" -Headers $h -ContentType 'application/json' -Body $body -UseBasicParsing
Write-Host "execute: HTTP $($r.StatusCode)"; $j = $r.Content | ConvertFrom-Json
while ($j.state -in 'RUNNING','NOT_STARTED') {
  Start-Sleep 1
  $j = Invoke-RestMethod "$base/platform/storage/query/v1/query:poll?request-token=$([uri]::EscapeDataString($j.requestToken))&request-timeout-milliseconds=5000" -Headers $h
  Write-Host "poll: $($j.state)" }
Write-Host "state=$($j.state) records=$($j.result.records.Count)"; $j | ConvertTo-Json -Depth 20
