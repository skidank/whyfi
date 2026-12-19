# Builds the Windows app into a self-contained folder and zips it:
#   pwsh Windows/build.ps1 -Version 1.2.3
# Produces build/windows/WhyFi/ and build/WhyFi-Windows-x64-<version>.zip. Needs the Swift toolchain
# (6.4 or newer), the .NET 10 SDK and Visual Studio's C++ tools (for dumpbin). CI and the release
# workflow both run this, then the smoke test at the end.
param(
    [Parameter(Mandatory)] [string] $Version
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$out = Join-Path $root 'build/windows/WhyFi'
$zip = Join-Path $root "build/WhyFi-Windows-x64-$Version.zip"

function Run([string] $what, [scriptblock] $cmd) {
    Write-Host "==> $what"
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit $LASTEXITCODE)" }
}

# 1. The Swift bridge DLL.
Push-Location $root
try {
    Run 'Build WhyFiBridge.dll' { swift build -c release --product WhyFiBridge }
    $bin = (swift build -c release --show-bin-path).Trim()
} finally { Pop-Location }
$bridge = Join-Path $bin 'WhyFiBridge.dll'
if (-not (Test-Path $bridge)) { throw "WhyFiBridge.dll not found in $bin" }

# 2. The app, self-contained (.NET and the Windows App SDK inside the folder).
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
Run 'Publish the app' {
    dotnet publish (Join-Path $root 'Windows/WhyFi/WhyFi.csproj') -c Release -r win-x64 `
        "-p:Version=$Version" -o $out
}

# 3. WhyFiBridge.dll and every DLL it needs that Windows doesn't provide, found by walking imports.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$dumpbin = & $vswhere -latest -products * -find 'VC/Tools/MSVC/**/bin/Hostx64/x64/dumpbin.exe' | Select-Object -First 1
if (-not $dumpbin) { throw 'dumpbin.exe not found; install Visual Studio C++ build tools.' }
$swiftCore = (Get-Command swiftCore.dll -ErrorAction SilentlyContinue | Select-Object -First 1)
if (-not $swiftCore) { throw 'swiftCore.dll not on PATH; is the Swift runtime installed?' }
$swiftRuntime = Split-Path $swiftCore.Source
$system32 = Join-Path $env:SystemRoot 'System32'
# MSVC runtime DLLs aren't part of Windows; ship them next to the app (app-local deployment).
$msvc = '^(vcruntime140(_1)?|msvcp140(_\d)?|concrt140)\.dll$'

$queue = [System.Collections.Generic.Queue[string]]::new()
$copied = @{}
$queue.Enqueue($bridge)
while ($queue.Count -gt 0) {
    $dll = $queue.Dequeue()
    $name = Split-Path $dll -Leaf
    if ($copied.ContainsKey($name.ToLowerInvariant())) { continue }
    Copy-Item $dll $out -Force
    $copied[$name.ToLowerInvariant()] = $true
    $imports = & $dumpbin /nologo /dependents $dll | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '\.dll$' }
    foreach ($imp in $imports) {
        $fromSwift = Join-Path $swiftRuntime $imp
        $fromBin = Join-Path $bin $imp
        if (Test-Path $fromSwift) { $queue.Enqueue($fromSwift) }
        elseif (Test-Path $fromBin) { $queue.Enqueue($fromBin) }
        elseif ($imp -match $msvc) { $queue.Enqueue((Join-Path $system32 $imp)) }
        # Anything else (kernel32, the UCRT api-ms-win-* sets, ...) ships with Windows.
    }
}
Write-Host "Bundled native DLLs: $($copied.Keys -join ', ')"

# 4. The folder must hold everything a clean PC lacks. The CI runner has the MSVC runtime and the Swift
#    toolchain installed, so the smoke test alone can't catch these missing.
$required = 'WhyFi.exe', 'WhyFiBridge.dll', 'oui.tsv', 'swiftCore.dll', 'vcruntime140.dll',
            'Microsoft.WindowsAppRuntime.dll', 'Microsoft.UI.Xaml.dll'
$missing = $required | Where-Object { -not (Test-Path (Join-Path $out $_)) }
if ($missing) { throw "Missing from the package: $($missing -join ', ')" }

# 5. Smoke test: launch the packaged app with the Swift toolchain off PATH.
$log = Join-Path $env:TEMP 'whyfi.log'
Remove-Item $log -ErrorAction SilentlyContinue
$savedPath = $env:PATH
$env:PATH = ($env:PATH -split ';' | Where-Object { $_ -and $_ -notmatch 'swift' }) -join ';'
try {
    Write-Host '==> Smoke test (WhyFi.exe --self-test)'
    $p = Start-Process (Join-Path $out 'WhyFi.exe') -ArgumentList '--self-test' -PassThru
    if (-not $p.WaitForExit(120000)) { $p.Kill(); throw 'Self-test timed out' }
    $code = $p.ExitCode
} finally { $env:PATH = $savedPath }
if (Test-Path $log) { Get-Content $log | Write-Host } else { Write-Host '(no self-test log written)' }
if ($code -ne 0) { throw "Self-test failed (exit $code)" }
if (-not (Test-Path $log) -or -not (Select-String -Path $log -Pattern 'PASS' -Quiet)) { throw 'Self-test exited 0 without reporting PASS' }

# 5b. Normal launch: the CI runner has no Wi-Fi adapter, so the app must stay up and report that, not exit.
Remove-Item $log -ErrorAction SilentlyContinue
$env:PATH = ($env:PATH -split ';' | Where-Object { $_ -and $_ -notmatch 'swift' }) -join ';'
try {
    Write-Host '==> Launch test (WhyFi.exe with no Wi-Fi, 30 s)'
    $started = Get-Date
    $env:WHYFI_TRACE = '1'
    $p = Start-Process (Join-Path $out 'WhyFi.exe') -PassThru
    $env:WHYFI_TRACE = $null
    $exited = $p.WaitForExit(30000)
    if (-not $exited) { $p.Kill(); $p.WaitForExit() }
} finally { $env:PATH = $savedPath }
if (Test-Path $log) { Get-Content $log | Write-Host }
# TEMP diagnostics
Get-ChildItem $out -Recurse -Filter *.pri | ForEach-Object { Write-Host "PRI: $($_.FullName) $($_.Length)" }
$makepri = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter makepri.exe -ErrorAction SilentlyContinue | Where-Object FullName -match 'x64' | Select-Object -First 1
if ($makepri) {
    Get-ChildItem $out -Filter *.pri | ForEach-Object {
        & $makepri.FullName dump /if $_.FullName /of "$env:TEMP\$($_.BaseName).xml" /o | Out-Null
        $x = Get-Content "$env:TEMP\$($_.BaseName).xml" -Raw
        Write-Host "PRI $($_.Name): $($x.Length) chars, InfoBar mentions: $(([regex]::Matches($x, 'InfoBar')).Count), MUX resources: $(([regex]::Matches($x, 'Microsoft.UI.Xaml')).Count)"
        [regex]::Matches($x, 'name="[^"]*InfoBar[^"]*"') | Select-Object -First 5 | ForEach-Object { Write-Host "   $($_.Value)" }
    }
}
Get-ChildItem $out -Filter *.pri -Recurse | Select-Object -First 0 | Out-Null
foreach ($exp in 'noloops') {
    Remove-Item $log -ErrorAction SilentlyContinue
    $env:WHYFI_EXP = $exp; $env:WHYFI_TRACE = '1'
    $q = Start-Process (Join-Path $out 'WhyFi.exe') -PassThru
    $env:WHYFI_EXP = $null; $env:WHYFI_TRACE = $null
    $gone = $q.WaitForExit(12000)
    if (-not $gone) { $q.Kill(); $q.WaitForExit() }
    Write-Host "EXP $exp -> $(if ($gone) { "CRASHED $($q.ExitCode)" } else { 'stayed up' })"
    if (Test-Path $log) { Get-Content $log | Where-Object { $_ -match 'TRACE (ShowInfo|IsOpen|resource|binding)' } | Select-Object -First 6 | Write-Host }
}
$cdb = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\cdb.exe' -ErrorAction SilentlyContinue
Write-Host "CDB: $cdb"
if ($cdb) {
    $env:WHYFI_TRACE = '1'
    $dbg = Start-Process $cdb.FullName -ArgumentList @('-g', '-G', '-logo', "$env:TEMP\cdb.txt", '-c', '"g; .echo CRASHED; !analyze -v; .exr -1; kn 40; q"', (Join-Path $out 'WhyFi.exe')) -PassThru
    $env:WHYFI_TRACE = $null
    if (-not $dbg.WaitForExit(240000)) { $dbg.Kill(); Write-Host 'cdb timed out' }
    Get-Content "$env:TEMP\cdb.txt" | Select-Object -Last 250 | ForEach-Object { Write-Host "CDB| $_" }
}
if ($exited) {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $started } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'WhyFi' } | ForEach-Object { Write-Host "[$($_.ProviderName) $($_.Id)] $($_.Message)" }
    throw "WhyFi exited on its own after launch (exit $($p.ExitCode))"
}

# 6. Zip.
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path $out -DestinationPath $zip
Write-Host "Built $zip"
