<#
.SYNOPSIS
  Test 1 (T5.1): compile the scripts the way Clientele does, with the .NET Framework VB compiler through CodeDom
  (VBCodeProvider, CompilerVersion v4.0) and exactly the 6 references in the Clientele export:
  System.dll, System.Data.dll, System.Xml.dll, System.Net.Http.dll, Newtonsoft.Json.dll, System.Core.dll.
  Compiles each script against every Newtonsoft.Json version in lib\newtonsoft\ and writes DLLs to build\<version>\.

  Scripts:
    new           src\Dynatrace_DQL_Problems_Transform.vb              (unchanged)
    old_open      reference\original_clientele_problems_v2_script.vb   (test copy: token read from argument DynatraceApiToken)
    old_resolved  reference\original_clientele_resolved_script.vb      (test copy: token read from argument DynatraceApiToken)
  The old scripts are only patched so that their token is not hard-coded. Their logic is unchanged.
.PARAMETER PrepareOnly
  Write the (patched) sources to build\src\ without compiling (used for development checks off Windows).
#>
param([switch]$PrepareOnly)
Import-Module (Join-Path $PSScriptRoot 'ClienteleKit.psm1') -Force
$cfg  = Get-KitConfig
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$build = Join-Path $PSScriptRoot 'build'
$srcOut = Join-Path $build 'src'
New-Item -ItemType Directory -Force -Path $srcOut | Out-Null

$sources = [ordered]@{
    new          = @{ Path = Join-Path $repo 'src\Dynatrace_DQL_Problems_Transform.vb';            Patch = $false }
    old_open     = @{ Path = Join-Path $repo 'reference\original_clientele_problems_v2_script.vb'; Patch = $true }
    old_resolved = @{ Path = Join-Path $repo 'reference\original_clientele_resolved_script.vb';    Patch = $true }
}
foreach ($name in $sources.Keys) {
    $path = $sources[$name].Path -replace '\\', [IO.Path]::DirectorySeparatorChar
    $text = [IO.File]::ReadAllText($path)
    if ($sources[$name].Patch) {
        $rx = '(?m)^(\s*Dim apiToken As String = )"[^"]*"'
        if ([regex]::Matches($text, $rx).Count -ne 1) { throw "$name : expected exactly one hard-coded apiToken line to patch." }
        $text = [regex]::Replace($text, $rx, '$1Me.GetArgument(additionalArguments, "DynatraceApiToken", String.Empty)')
    }
    [IO.File]::WriteAllText((Join-Path $srcOut "$name.vb"), $text)
}
Write-KitLog "Sources prepared in build\src ($($sources.Count) scripts)"
if ($PrepareOnly) { return }
if (-not (Test-KitWindowsPowerShell)) { throw 'Compiling needs Windows PowerShell 5.1 (CodeDom VB is not supported on PowerShell 7). Use -PrepareOnly here.' }

$failed = 0
foreach ($v in $cfg.NewtonsoftVersions) {
    $nj = Join-Path $PSScriptRoot "lib\newtonsoft\$v\Newtonsoft.Json.dll"
    if (-not (Test-Path $nj)) { Write-KitLog "Newtonsoft.Json $v missing ($nj); run 0_Setup.ps1" 'WARN'; $failed++; continue }
    $out = Join-Path $build $v
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    Copy-Item $nj (Join-Path $out 'Newtonsoft.Json.dll') -Force    # so LoadFrom resolves it at run time
    foreach ($name in $sources.Keys) {
        $opts = New-Object 'System.Collections.Generic.Dictionary[string,string]'
        $opts.Add('CompilerVersion', 'v4.0')
        $provider = New-Object Microsoft.VisualBasic.VBCodeProvider($opts)
        $cp = New-Object System.CodeDom.Compiler.CompilerParameters
        [void]$cp.ReferencedAssemblies.AddRange([string[]]@('System.dll', 'System.Data.dll', 'System.Xml.dll', 'System.Net.Http.dll', $nj, 'System.Core.dll'))
        $cp.GenerateInMemory = $false
        $cp.OutputAssembly = Join-Path $out "$name.dll"
        $res = $provider.CompileAssemblyFromSource($cp, [IO.File]::ReadAllText((Join-Path $srcOut "$name.vb")))
        $errs  = @($res.Errors | Where-Object { -not $_.IsWarning })
        $warns = @($res.Errors | Where-Object { $_.IsWarning })
        $status = if ($errs.Count -eq 0) { 'PASS' } else { 'FAIL' }
        if ($errs.Count) { $failed++ }
        Write-KitLog ("T5.1 compile {0,-12} Newtonsoft {1,-8} {2}  errors={3} warnings={4}" -f $name, $v, $status, $errs.Count, $warns.Count)
        foreach ($e in @($errs + $warns) | Select-Object -First 15) { Write-KitLog ("   {0} line {1}: {2} {3}" -f ($(if ($e.IsWarning) { 'warning' } else { 'error' })), $e.Line, $e.ErrorNumber, $e.ErrorText) }
    }
}
if ($failed) { Write-KitLog "$failed compile problem(s) - see above" 'ERROR'; exit 1 }
Write-KitLog "All scripts compiled. Runtime DLLs: build\$($cfg.RuntimeNewtonsoftVersion)\. Next: 2_Network.ps1"
