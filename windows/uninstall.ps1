# Removes IronLock for Windows. Refuses while the vault is locked. Asks for Administrator rights.
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',"`"$PSCommandPath`"")
    exit
}

$svcName = 'IronLockSvc'
$dest    = Join-Path $env:ProgramFiles 'IronLock'
$uiExe   = Join-Path $dest 'IronLock.exe'
$svcExe  = Join-Path $dest 'IronLockService.exe'

try {
    if (Get-Service $svcName -ErrorAction SilentlyContinue) {
        $p = Start-Process $uiExe -ArgumentList '--query-lock' -Wait -PassThru
        if ($p.ExitCode -eq 2) { throw 'The IronLock vault is locked. IronLock cannot be uninstalled.' }
        Get-Process IronLock -ErrorAction SilentlyContinue | Stop-Process -Force
        Stop-Service $svcName -Force
        & sc.exe delete $svcName | Out-Null
        Write-Host 'Service removed.'
    }

    if (Test-Path $svcExe) {
        $c = Start-Process $svcExe -ArgumentList '--cleanup' -Wait -PassThru -WindowStyle Hidden
        if ($c.ExitCode -ne 0) { throw 'Cleanup refused (vault locked?).' }
        Write-Host 'Website blocks and browser policies removed.'
    }

    Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'IronLock' -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\IronLock.lnk') -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $env:ProgramData 'IronLock') -Recurse -Force -ErrorAction SilentlyContinue

    Write-Host "`nIronLock has been removed." -ForegroundColor Green
}
catch {
    Write-Host "`nUninstall stopped: $($_.Exception.Message)" -ForegroundColor Red
}
Read-Host 'Press Enter to close'
