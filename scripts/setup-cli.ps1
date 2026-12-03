$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$ToolchainDir = Join-Path $ProjectRoot ".toolchain"
$SdkDir = Join-Path $ToolchainDir "android-sdk"
$GradleRoot = Join-Path $ToolchainDir "gradle"

Write-Host "==> [1/4] Checking Java 17 (JDK)..." -ForegroundColor Cyan
if (-not (Get-Command "java" -ErrorAction SilentlyContinue)) {
    Write-Error "Java (JDK 17) is not installed or not in PATH. Run: winget install Microsoft.OpenJDK.17"
}
java -version

New-Item -ItemType Directory -Force -Path $ToolchainDir | Out-Null
New-Item -ItemType Directory -Force -Path $SdkDir | Out-Null

# 2. Download Gradle 8.7 binary distribution
$GradleBin = Join-Path $GradleRoot "gradle-8.7\bin\gradle.bat"
if (-not (Test-Path $GradleBin)) {
    Write-Host "==> [2/4] Downloading Gradle 8.7..." -ForegroundColor Cyan
    $GradleZip = Join-Path $ToolchainDir "gradle-8.7-bin.zip"
    Invoke-WebRequest -Uri "https://services.gradle.org/distributions/gradle-8.7-bin.zip" -OutFile $GradleZip
    Expand-Archive -Path $GradleZip -DestinationPath $GradleRoot -Force
    Remove-Item $GradleZip -Force
} else {
    Write-Host "==> [2/4] Gradle 8.7 already present." -ForegroundColor Green
}

# 3. Download Android Command-Line Tools (Windows)
$SdkManager = Join-Path $SdkDir "cmdline-tools\latest\bin\sdkmanager.bat"
if (-not (Test-Path $SdkManager)) {
    Write-Host "==> [3/4] Downloading Android Command-Line Tools (No Android Studio)..." -ForegroundColor Cyan
    $CmdZip = Join-Path $ToolchainDir "commandlinetools-win.zip"
    $CmdUrl = "https://dl.google.com/android/repository/commandlinetools-win-11076708_latest.zip"
    Invoke-WebRequest -Uri $CmdUrl -OutFile $CmdZip

    $TempExtract = Join-Path $ToolchainDir "cmdline-extract"
    if (Test-Path $TempExtract) { Remove-Item $TempExtract -Recurse -Force }
    Expand-Archive -Path $CmdZip -DestinationPath $TempExtract -Force
    Remove-Item $CmdZip -Force

    $LatestDir = Join-Path $SdkDir "cmdline-tools\latest"
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LatestDir) | Out-Null
    if (Test-Path $LatestDir) { Remove-Item $LatestDir -Recurse -Force }
    Move-Item -Path (Join-Path $TempExtract "cmdline-tools") -Destination $LatestDir
    Remove-Item $TempExtract -Recurse -Force
} else {
    Write-Host "==> [3/4] Android Command-Line Tools already present." -ForegroundColor Green
}

# 4. Install Android SDK packages (platform-tools, platforms;android-34, build-tools;34.0.0)
Write-Host "==> [4/4] Accepting Android SDK licenses & installing SDK 34 + ADB..." -ForegroundColor Cyan
$env:ANDROID_HOME = $SdkDir
$env:ANDROID_SDK_ROOT = $SdkDir

$yesInput = ("y`n" * 30)
$yesInput | & $SdkManager --sdk_root="$SdkDir" --licenses | Out-Null
& $SdkManager --sdk_root="$SdkDir" "platform-tools" "platforms;android-34" "build-tools;34.0.0"

# Write local.properties for Gradle
$EscapedSdk = $SdkDir.Replace("\", "\\")
Set-Content -Path (Join-Path $ProjectRoot "local.properties") -Value "sdk.dir=$EscapedSdk" -Encoding UTF8

# Generate Gradle Wrapper inside the project so .\gradlew.bat works too
Push-Location $ProjectRoot
& $GradleBin wrapper --gradle-version 8.7
Pop-Location

Write-Host ""
Write-Host "SUCCESS! CLI Toolchain is ready." -ForegroundColor Green
Write-Host "Next step: Run .\scripts\build-apk.ps1 (or .\scripts\build-apk.ps1 -Install)" -ForegroundColor Yellow
