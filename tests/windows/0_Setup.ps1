<#
.SYNOPSIS
  One-time setup on the test server. Run it in Windows PowerShell 5.1, as the account the scheduled task will use.
  - checks PowerShell edition and .NET Framework version
  - gets Newtonsoft.Json (old and current versions) from nuget.org, or from -NewtonsoftDll
  - stores the TEST-tenant tokens DPAPI-encrypted in state\secrets.xml (only this account on this machine can read them)
.EXAMPLE
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\0_Setup.ps1
.EXAMPLE
  .\0_Setup.ps1 -NewtonsoftDll 'D:\Clientele\Newtonsoft.Json.dll'   # use the exact DLL Clientele ships, if you have a copy
#>
param([string]$NewtonsoftDll, [switch]$SkipTokens)
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
$cfg = Get-KitConfig

if (Test-KitWindowsPowerShell) { Write-KitLog "Windows PowerShell $($PSVersionTable.PSVersion) (Desktop / .NET Framework) - OK" }
else { Write-KitLog "This is PowerShell $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition)). Use powershell.exe 5.1: only it runs on .NET Framework like Clientele, and only it can compile VB with CodeDom." 'WARN' }

if ((Test-KitWindowsPowerShell) -or $IsWindows) {
    $rel = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
    $ver = if ($rel -ge 528040) { '4.8+' } elseif ($rel -ge 461808) { '4.7.2' } elseif ($rel -ge 393295) { '4.6' } elseif ($rel) { '<4.6' } else { 'not found' }
    Write-KitLog ".NET Framework release=$rel ($ver). The scripts need 4.6+ (DateTimeOffset.FromUnixTimeMilliseconds)."
}

# Newtonsoft.Json: Clientele references it by file name; its version is unknown, so test an old (6.0.8) and a current (13.0.3) one.
$lib = Join-Path $PSScriptRoot 'lib'
if ($NewtonsoftDll) {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path $NewtonsoftDll).Path)
    $v = 'custom-' + $info.FileVersion
    $dst = Join-Path (Join-Path $lib 'newtonsoft') $v
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item $NewtonsoftDll (Join-Path $dst 'Newtonsoft.Json.dll') -Force
    Write-KitLog "Copied Newtonsoft.Json $v. Add '$v' to NewtonsoftVersions (and RuntimeNewtonsoftVersion) in config.json."
}
foreach ($v in $cfg.NewtonsoftVersions) {
    if ($v -like 'custom-*') { continue }
    $dst = Join-Path (Join-Path $lib 'newtonsoft') $v
    if (Test-Path (Join-Path $dst 'Newtonsoft.Json.dll')) { Write-KitLog "Newtonsoft.Json $v present"; continue }
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    $zip = Join-Path $dst 'pkg.zip'
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/newtonsoft.json/$v/newtonsoft.json.$v.nupkg" -OutFile $zip
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $z = [IO.Compression.ZipFile]::OpenRead($zip)
        try { $e = $z.Entries | Where-Object { $_.FullName -eq 'lib/net45/Newtonsoft.Json.dll' }
              [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $dst 'Newtonsoft.Json.dll'), $true) }
        finally { $z.Dispose() }
        Remove-Item $zip
        Write-KitLog "Downloaded Newtonsoft.Json $v"
    }
    catch { Write-KitLog "Could not download Newtonsoft.Json $v ($($_.Exception.Message)). Copy lib\net45\Newtonsoft.Json.dll of that version to $dst manually." 'WARN' }
}

if (-not $SkipTokens) {
    Write-Host ''
    Write-Host "Tokens for the TEST tenant only ($($cfg.PlatformUrl)). They are stored DPAPI-encrypted for $env:USERNAME on $env:COMPUTERNAME."
    $p = Read-Host 'Platform token (dt0s16..., storage:events:read storage:entities:read storage:buckets:read)' -AsSecureString
    $c = Read-Host 'Classic token  (dt0c01..., problems.read entities.read) - Enter to skip the old-script comparison' -AsSecureString
    $plain = { param($s) [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s)) }
    if (-not ((& $plain $p) -like 'dt0s16.*')) { throw 'The platform token must start with dt0s16.' }
    $secrets = @{ Platform = $p }
    if ($c.Length -gt 0) {
        if (-not ((& $plain $c) -like 'dt0c01.*')) { throw 'The classic token must start with dt0c01.' }
        $secrets.Classic = $c
    }
    $secrets | Export-Clixml (Join-Path (Get-KitState) 'secrets.xml')
    Write-KitLog "Saved $($secrets.Count) token(s) to state\secrets.xml"
}
Write-KitLog 'Setup done. Next: 1_Compile.ps1'
