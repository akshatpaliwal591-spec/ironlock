param(
    [switch]$Install
)
$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$ToolchainDir = Join-Path $ProjectRoot ".toolchain"
$SdkDir = Join-Path $ToolchainDir "android-sdk"
$GradleBin = Join-Path $ToolchainDir "gradle\gradle-8.7\bin\gradle.bat"
$Gradlew = Join-Path $ProjectRoot "gradlew.bat"
$AdbBin = Join-Path $SdkDir "platform-tools\adb.exe"

if (-not (Test-Path (Join-Path $ProjectRoot "local.properties"))) {
    Write-Host "Toolchain not initialized yet. Running setup-cli.ps1 first..." -ForegroundColor Yellow
    & (Join-Path $PSScriptRoot "setup-cli.ps1")
}

$env:ANDROID_HOME = $SdkDir
$env:ANDROID_SDK_ROOT = $SdkDir

Push-Location $ProjectRoot
try {
    Write-Host "==> Compiling IronLock Debug APK via CLI..." -ForegroundColor Cyan
    if (Test-Path $Gradlew) {
        & $Gradlew assembleDebug
    } elseif (Test-Path $GradleBin) {
        & $GradleBin assembleDebug
    } else {
        gradle assembleDebug
    }
} finally {
    Pop-Location
}

$ApkPath = Join-Path $ProjectRoot "app\build\outputs\apk\debug\app-debug.apk"
if (-not (Test-Path $ApkPath)) {
    Write-Error "Build failed: APK not found at $ApkPath"
}

Write-Host ""
Write-Host "==> APK Built Successfully:" -ForegroundColor Green
Write-Host "    $ApkPath" -ForegroundColor White

if ($Install) {
    Write-Host "==> Installing APK to connected Android device via ADB..." -ForegroundColor Cyan
    if (-not (Test-Path $AdbBin)) { $AdbBin = "adb" }
    & $AdbBin wait-for-device
    & $AdbBin install -r $ApkPath
    # Enable Accessibility service automatically via ADB so user doesn't hit Android 13 restricted settings
    & $AdbBin shell settings put secure enabled_accessibility_services com.ironlock.blocker/com.ironlock.blocker.service.AppBlockerAccessibilityService
    & $AdbBin shell settings put secure accessibility_enabled 1
    & $AdbBin shell am start -n com.ironlock.blocker/.ui.MainActivity
    Write-Host "==> IronLock installed, Accessibility Guard enabled, and app launched on phone!" -ForegroundColor Green
}
