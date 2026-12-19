# Installs (or updates) IronLock for Windows. Asks for Administrator rights.
$ErrorActionPreference = 'Stop'

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile','-ExecutionPolicy','Bypass','-File',"`"$PSCommandPath`"")
    exit
}

$svcName = 'IronLockSvc'
$bin     = Join-Path $PSScriptRoot 'bin'
$dest    = Join-Path $env:ProgramFiles 'IronLock'
$uiExe   = Join-Path $dest 'IronLock.exe'
$svcExe  = Join-Path $dest 'IronLockService.exe'

try {
    if (-not (Test-Path (Join-Path $bin 'IronLockService.exe'))) {
        Write-Host 'Building first...'
        & (Join-Path $PSScriptRoot 'build.ps1')
    }

    $existing = Get-Service $svcName -ErrorAction SilentlyContinue
    if ($existing) {
        $p = Start-Process (Join-Path $bin 'IronLock.exe') -ArgumentList '--query-lock' -Wait -PassThru
        if ($p.ExitCode -eq 2) { throw 'The IronLock vault is locked, so IronLock cannot be updated or reinstalled.' }
        Write-Host 'Stopping the running IronLock service to update it...'
        Get-Process IronLock -ErrorAction SilentlyContinue | Stop-Process -Force
        Stop-Service $svcName -Force
    }

    Write-Host "Copying files to $dest"
    New-Item -ItemType Directory -Force $dest | Out-Null
    Copy-Item (Join-Path $bin '*.exe') $dest -Force
    if (Test-Path (Join-Path $bin 'IronLock.ico')) { Copy-Item (Join-Path $bin 'IronLock.ico') $dest -Force }

    if (-not $existing) {
        Write-Host 'Registering the IronLock service...'
        & sc.exe create $svcName binPath= "`"$svcExe`"" start= auto DisplayName= "IronLock Blocking Service" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not create the service (sc.exe exit $LASTEXITCODE)." }
    }
    & sc.exe description $svcName "Enforces IronLock's website and app blocklist." | Out-Null
    # If the service is killed it restarts within 2 seconds.
    & sc.exe failure $svcName reset= 86400 actions= restart/2000/restart/2000/restart/2000 | Out-Null
    & sc.exe failureflag $svcName 1 | Out-Null

    Start-Service $svcName
    Write-Host 'Service started.'

    # Open the IronLock window at every sign-in (starts in the tray).
    New-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run' -Name 'IronLock' `
        -Value "`"$uiExe`" --tray" -PropertyType String -Force | Out-Null

    # Start menu shortcut.
    $lnk = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\IronLock.lnk'
    $sh = New-Object -ComObject WScript.Shell
    $s = $sh.CreateShortcut($lnk)
    $s.TargetPath = $uiExe
    $s.WorkingDirectory = $dest
    $s.Description = 'IronLock website & app blocker'
    $s.Save()

    # Launch the window as the normal (non-admin) user.
    Start-Process explorer.exe "`"$uiExe`""

    Write-Host "`nIronLock is installed and running." -ForegroundColor Green
}
catch {
    Write-Host "`nInstall failed: $($_.Exception.Message)" -ForegroundColor Red
}
Read-Host 'Press Enter to close'
