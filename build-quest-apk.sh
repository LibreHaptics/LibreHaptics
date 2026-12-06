#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
PROJECT_PATH="$SCRIPT_DIR/src/LibreHaptics.Player.Quest/LibreHaptics.Player.Quest.csproj"

CONFIGURATION="${1:-Release}"
ANDROID_SDK_DIR="${ANDROID_SDK_DIR:-${ANDROID_HOME:-$HOME/Android/Sdk}}"
JAVA_SDK_DIR="${JAVA_SDK_DIR:-${JAVA_HOME:-$HOME/Android/Jdk17}}"

echo "=== LibreHaptics Player Lite (Meta Quest ARM64 APK Builder) ==="
echo "Configuration : $CONFIGURATION"
echo "Android SDK   : $ANDROID_SDK_DIR"
echo "JDK 17        : $JAVA_SDK_DIR"
echo ""

EXTRA_ARGS=(
  -c "$CONFIGURATION"
  -f net8.0-android
  -p:AndroidPackageFormat=apk
  -p:ProduceReferenceAssembly=false
  -p:CheckEolWorkloads=false
  -p:CheckEolTargetFramework=false
)

if [[ -d "$ANDROID_SDK_DIR" ]]; then
  EXTRA_ARGS+=(-p:AndroidSdkDirectory="$ANDROID_SDK_DIR")
fi
if [[ -d "$JAVA_SDK_DIR" ]]; then
  EXTRA_ARGS+=(-p:JavaSdkDirectory="$JAVA_SDK_DIR")
fi

# Usuń poprzedni *-Signed.apk przy podpisywaniu kluczem Release, aby MSBuild nie pominął kroku _Sign (cache inkrementalny)
if [[ -n "${LH_KEYSTORE_PATH:-}" ]]; then
  rm -f "$SCRIPT_DIR/src/LibreHaptics.Player.Quest/bin/$CONFIGURATION/net8.0-android/"*-Signed.apk \
        "$SCRIPT_DIR/src/LibreHaptics.Player.Quest/bin/$CONFIGURATION/net8.0-android/android-arm64/"*-Signed.apk
fi

dotnet build "$PROJECT_PATH" "${EXTRA_ARGS[@]}"

APK_DIR="$SCRIPT_DIR/src/LibreHaptics.Player.Quest/bin/$CONFIGURATION/net8.0-android"
SIGNED_APK="$(find "$APK_DIR" -maxdepth 2 -name '*-Signed.apk' | head -n 1)"

echo ""
if [[ -n "${SIGNED_APK:-}" && -f "$SIGNED_APK" ]]; then
  echo "APK ready: $SIGNED_APK"
  echo "Install on Meta Quest via ADB:"
  echo "  adb install -r \"$SIGNED_APK\""
else
  echo "Build finished. Check output directory: $APK_DIR"
fi
