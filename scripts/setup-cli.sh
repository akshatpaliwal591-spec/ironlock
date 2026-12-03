#!/usr/bin/env bash
set -euo pipefail

PROJECT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TOOLCHAIN_DIR="$PROJECT_ROOT/.toolchain"
SDK_DIR="$TOOLCHAIN_DIR/android-sdk"
GRADLE_ROOT="$TOOLCHAIN_DIR/gradle"

echo "==> [1/4] Checking Java 17 (JDK)..."
if ! command -v java >/dev/null 2>&1; then
    echo "ERROR: Java (JDK 17) is not installed. Install openjdk-17-jdk first."
    exit 1
fi
java -version

mkdir -p "$TOOLCHAIN_DIR" "$SDK_DIR"

# 2. Download Gradle 8.7
GRADLE_BIN="$GRADLE_ROOT/gradle-8.7/bin/gradle"
if [ ! -f "$GRADLE_BIN" ]; then
    echo "==> [2/4] Downloading Gradle 8.7..."
    curl -L "https://services.gradle.org/distributions/gradle-8.7-bin.zip" -o "$TOOLCHAIN_DIR/gradle.zip"
    mkdir -p "$GRADLE_ROOT"
    unzip -q -o "$TOOLCHAIN_DIR/gradle.zip" -d "$GRADLE_ROOT"
    rm -f "$TOOLCHAIN_DIR/gradle.zip"
else
    echo "==> [2/4] Gradle 8.7 already present."
fi

# 3. Download Android Command-Line Tools
SDKMANAGER="$SDK_DIR/cmdline-tools/latest/bin/sdkmanager"
if [ ! -f "$SDKMANAGER" ]; then
    echo "==> [3/4] Downloading Android Command-Line Tools..."
    OS_TYPE="$(uname -s)"
    if [ "$OS_TYPE" = "Darwin" ]; then
        CMD_URL="https://dl.google.com/android/repository/commandlinetools-mac-11076708_latest.zip"
    else
        CMD_URL="https://dl.google.com/android/repository/commandlinetools-linux-11076708_latest.zip"
    fi
    curl -L "$CMD_URL" -o "$TOOLCHAIN_DIR/cmdline.zip"
    rm -rf "$TOOLCHAIN_DIR/cmdline-extract"
    mkdir -p "$TOOLCHAIN_DIR/cmdline-extract" "$SDK_DIR/cmdline-tools"
    unzip -q -o "$TOOLCHAIN_DIR/cmdline.zip" -d "$TOOLCHAIN_DIR/cmdline-extract"
    rm -f "$TOOLCHAIN_DIR/cmdline.zip"
    rm -rf "$SDK_DIR/cmdline-tools/latest"
    mv "$TOOLCHAIN_DIR/cmdline-extract/cmdline-tools" "$SDK_DIR/cmdline-tools/latest"
    rm -rf "$TOOLCHAIN_DIR/cmdline-extract"
else
    echo "==> [3/4] Android Command-Line Tools already present."
fi

# 4. Install Android SDK 34 & platform-tools
echo "==> [4/4] Accepting Android SDK licenses & installing SDK 34 + ADB..."
export ANDROID_HOME="$SDK_DIR"
export ANDROID_SDK_ROOT="$SDK_DIR"

yes | "$SDKMANAGER" --sdk_root="$SDK_DIR" --licenses >/dev/null || true
"$SDKMANAGER" --sdk_root="$SDK_DIR" "platform-tools" "platforms;android-34" "build-tools;34.0.0"

echo "sdk.dir=$SDK_DIR" > "$PROJECT_ROOT/local.properties"

(cd "$PROJECT_ROOT" && "$GRADLE_BIN" wrapper --gradle-version 8.7)

echo ""
echo "SUCCESS! CLI Toolchain is ready."
echo "Next step: Run ./scripts/build-apk.sh (or ./scripts/build-apk.sh --install)"
