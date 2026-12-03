#!/usr/bin/env bash
set -euo pipefail

PROJECT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TOOLCHAIN_DIR="$PROJECT_ROOT/.toolchain"
SDK_DIR="$TOOLCHAIN_DIR/android-sdk"
GRADLE_BIN="$TOOLCHAIN_DIR/gradle/gradle-8.7/bin/gradle"
GRADLEW="$PROJECT_ROOT/gradlew"
ADB_BIN="$SDK_DIR/platform-tools/adb"

if [ ! -f "$PROJECT_ROOT/local.properties" ]; then
    echo "Toolchain not initialized yet. Running setup-cli.sh first..."
    "$PROJECT_ROOT/scripts/setup-cli.sh"
fi

export ANDROID_HOME="$SDK_DIR"
export ANDROID_SDK_ROOT="$SDK_DIR"

echo "==> Compiling IronLock Debug APK via CLI..."
cd "$PROJECT_ROOT"
if [ -x "$GRADLEW" ]; then
    "$GRADLEW" assembleDebug
elif [ -x "$GRADLE_BIN" ]; then
    "$GRADLE_BIN" assembleDebug
else
    gradle assembleDebug
fi

APK_PATH="$PROJECT_ROOT/app/build/outputs/apk/debug/app-debug.apk"
echo ""
echo "==> APK Built Successfully:"
echo "    $APK_PATH"

if [[ "${1:-}" == "--install" ]]; then
    echo "==> Installing APK to connected Android phone via ADB..."
    if [ ! -x "$ADB_BIN" ]; then ADB_BIN="adb"; fi
    "$ADB_BIN" wait-for-device
    "$ADB_BIN" install -r "$APK_PATH"
    "$ADB_BIN" shell settings put secure enabled_accessibility_services com.ironlock.blocker/com.ironlock.blocker.service.AppBlockerAccessibilityService
    "$ADB_BIN" shell settings put secure accessibility_enabled 1
    "$ADB_BIN" shell am start -n com.ironlock.blocker/.ui.MainActivity
    echo "==> IronLock installed, Accessibility Guard enabled, and launched on your phone!"
fi
