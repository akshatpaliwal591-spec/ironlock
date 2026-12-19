# Builds IronLock for Windows with the C# compiler that ships with Windows (.NET Framework 4.8).
# No SDK or downloads needed. Output: windows\bin\IronLock.exe and windows\bin\IronLockService.exe
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src  = Join-Path $root 'src'
$bin  = Join-Path $root 'bin'
$fx   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc  = Join-Path $fx 'csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.8 is required)." }

New-Item -ItemType Directory -Force $bin | Out-Null
$refs = @('System.dll','System.Core.dll','System.Web.Extensions.dll','System.ServiceProcess.dll',
          'System.Windows.Forms.dll','System.Drawing.dll') | ForEach-Object { "/reference:$(Join-Path $fx $_)" }
$common = @('/nologo','/optimize+','/platform:anycpu','/warn:4') + $refs

function Invoke-Csc([string[]]$csArgs) {
    & $csc @csArgs
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed." }
}

$shared  = Join-Path $src 'Shared.cs'
$app     = Join-Path $src 'App.cs'
$service = Join-Path $src 'Service.cs'
$ico     = Join-Path $bin 'IronLock.ico'
$uiExe   = Join-Path $bin 'IronLock.exe'
$svcExe  = Join-Path $bin 'IronLockService.exe'

Write-Host 'Compiling IronLock.exe (window + tray)...'
Invoke-Csc ($common + @('/target:winexe', "/out:$uiExe", $shared, $app))

Write-Host 'Generating icon...'
& $uiExe --write-icon $ico | Out-Null
Start-Sleep -Milliseconds 300
if (Test-Path $ico) {
    Invoke-Csc ($common + @('/target:winexe', "/out:$uiExe", "/win32icon:$ico", $shared, $app))
}

Write-Host 'Compiling IronLockService.exe (background service)...'
$svcArgs = $common + @('/target:exe', "/out:$svcExe", $shared, $service)
if (Test-Path $ico) { $svcArgs += "/win32icon:$ico" }
Invoke-Csc $svcArgs

Write-Host "Built:`n  $uiExe`n  $svcExe" -ForegroundColor Green
