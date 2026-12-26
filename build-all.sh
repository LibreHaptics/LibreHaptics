#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
DESKTOP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Player.Desktop/LibreHaptics.Player.Desktop.csproj"
QUEST_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Player.Quest/LibreHaptics.Player.Quest.csproj"
RELAY_ANDROID_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Relay.Android/LibreHaptics.Relay.Android.csproj"
# Creator builds are temporarily commented out until LibreHaptics Creator is finished.
# CREATOR_APP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.App/LibreHaptics.Creator.App.csproj"
# CREATOR_TOOL_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Tool/LibreHaptics.Creator.Tool.csproj"
# CREATOR_MCP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj"
TESTS_CSPROJ="$SCRIPT_DIR/tests/LibreHaptics.Player.Tests/LibreHaptics.Player.Tests.csproj"
# CREATOR_SLN="$SCRIPT_DIR/LibreHapticsCreator.sln"

CONFIGURATION="Release"
OUT_DIR="$SCRIPT_DIR/dist"
SKIP_TESTS=false
SKIP_LINUX=false
SKIP_WINDOWS=false
SKIP_QUEST=false
SKIP_ANDROID_RELAY=false
# SKIP_CREATOR=true
SKIP_APPIMAGE=false
DOWNLOAD_APPIMAGETOOL=false
REQUIRE_APPIMAGE=false
SMOKE_TEST=false

usage() {
  cat <<'EOF'
Build and test all LibreHaptics Player deliverables locally (Linux, Windows, Meta Quest APK, Android Relay APK).

Usage:
  ./build-all.sh [options]

Options:
  -c, --configuration <Config>  Build configuration: Release or Debug (default: Release)
  -o, --output-dir <Dir>        Output directory (default: ./dist)
      --skip-tests              Skip unit test execution
      --skip-linux              Skip Linux .tar.gz / .AppImage build
      --skip-windows            Skip Windows portable .zip cross-build
      --skip-quest              Skip Meta Quest ARM64 APK build
      --skip-android-relay      Skip Android phone Relay Bridge ARM64 APK build
      --skip-creator            No-op (Creator builds are currently commented out)
      --skip-appimage           Pass --skip-appimage to build-linux.sh
      --download-appimagetool   Pass --download-appimagetool to build-linux.sh
      --require-appimage        Pass --require-appimage to build-linux.sh
      --smoke-test              Pass --smoke-test to build-linux.sh
  -h, --help                    Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -c|--configuration)
      CONFIGURATION="${2:?Missing argument for $1}"
      shift 2
      ;;
    -o|--output-dir)
      OUT_DIR="${2:?Missing argument for $1}"
      shift 2
      ;;
    --skip-tests)
      SKIP_TESTS=true
      shift
      ;;
    --skip-linux)
      SKIP_LINUX=true
      shift
      ;;
    --skip-windows)
      SKIP_WINDOWS=true
      shift
      ;;
    --skip-quest)
      SKIP_QUEST=true
      shift
      ;;
    --skip-android-relay)
      SKIP_ANDROID_RELAY=true
      shift
      ;;
    --skip-creator)
      # No-op: Creator builds are currently commented out until Creator is finished.
      shift
      ;;
    --skip-appimage)
      SKIP_APPIMAGE=true
      shift
      ;;
    --download-appimagetool)
      DOWNLOAD_APPIMAGETOOL=true
      shift
      ;;
    --require-appimage)
      REQUIRE_APPIMAGE=true
      shift
      ;;
    --smoke-test)
      SMOKE_TEST=true
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

# Creator version checks are temporarily commented out until LibreHaptics Creator is finished.
VERSIONS_OUT="$(python3 - "$DESKTOP_CSPROJ" "$QUEST_CSPROJ" "$RELAY_ANDROID_CSPROJ" <<'PY'
import sys, xml.etree.ElementTree as ET
def read_tag(path, tag):
    root = ET.parse(path).getroot()
    el = root.find(f".//{tag}")
    return el.text.strip() if el is not None and el.text else ""
d_ver = read_tag(sys.argv[1], "Version")
q_ver = read_tag(sys.argv[2], "ApplicationDisplayVersion")
r_ver = read_tag(sys.argv[3], "ApplicationDisplayVersion")
# ca_ver = read_tag(creator_app_csproj, "Version")
# ct_ver = read_tag(creator_tool_csproj, "Version")
# cm_ver = read_tag(creator_mcp_csproj, "Version")
if not all((d_ver, q_ver, r_ver)):
    sys.exit(f"Missing version tag (Desktop='{d_ver}', Quest='{q_ver}', AndroidRelay='{r_ver}')")
if not (d_ver == q_ver == r_ver):
    sys.exit(f"Version mismatch (Desktop='{d_ver}', Quest='{q_ver}', AndroidRelay='{r_ver}')")
print(d_ver)
PY
)"
VERSION="$VERSIONS_OUT"

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd -P)"

echo "=== LibreHaptics Unified Local Build ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Output dir    : $OUT_DIR"
echo ""

if [[ "$SKIP_TESTS" == "false" ]]; then
  echo ">>> Running Player unit tests..."
  dotnet test "$TESTS_CSPROJ" -c "$CONFIGURATION" -p:ProduceReferenceAssembly=false --nologo
  # Creator unit tests are temporarily commented out until LibreHaptics Creator is finished.
  # if [[ "$SKIP_CREATOR" == "false" ]]; then
  #   echo ">>> Running Creator unit tests..."
  #   dotnet test "$CREATOR_SLN" -c "$CONFIGURATION" --nologo
  # fi
  echo ""
fi

if [[ "$SKIP_LINUX" == "false" ]]; then
  echo ">>> Building Linux packages..."
  LINUX_ARGS=(-c "$CONFIGURATION" -r linux-x64 -o "$OUT_DIR")
  [[ "$SKIP_APPIMAGE" == "true" ]] && LINUX_ARGS+=(--skip-appimage)
  [[ "$DOWNLOAD_APPIMAGETOOL" == "true" ]] && LINUX_ARGS+=(--download-appimagetool)
  [[ "$REQUIRE_APPIMAGE" == "true" ]] && LINUX_ARGS+=(--require-appimage)
  [[ "$SMOKE_TEST" == "true" ]] && LINUX_ARGS+=(--smoke-test)
  bash "$SCRIPT_DIR/build-linux.sh" "${LINUX_ARGS[@]}"
  echo ""
fi

if [[ "$SKIP_WINDOWS" == "false" ]]; then
  echo ">>> Building Windows portable zip..."
  bash "$SCRIPT_DIR/build-windows.sh" -c "$CONFIGURATION" -r win-x64 -o "$OUT_DIR"
  echo ""
fi

# Creator builds are temporarily commented out until LibreHaptics Creator is finished.
# if [[ "$SKIP_CREATOR" == "false" ]]; then
#   if [[ "$SKIP_LINUX" == "false" ]]; then
#     echo ">>> Building LibreHaptics Creator Linux package..."
#     CREATOR_LINUX_ARGS=(-c "$CONFIGURATION" -r linux-x64 -o "$OUT_DIR")
#     [[ "$SKIP_APPIMAGE" == "true" ]] && CREATOR_LINUX_ARGS+=(--skip-appimage)
#     [[ "$DOWNLOAD_APPIMAGETOOL" == "true" ]] && CREATOR_LINUX_ARGS+=(--download-appimagetool)
#     [[ "$REQUIRE_APPIMAGE" == "true" ]] && CREATOR_LINUX_ARGS+=(--require-appimage)
#     [[ "$SMOKE_TEST" == "true" ]] && CREATOR_LINUX_ARGS+=(--smoke-test)
#     bash "$SCRIPT_DIR/build-creator-linux.sh" "${CREATOR_LINUX_ARGS[@]}"
#     echo ""
#   fi
#   if [[ "$SKIP_WINDOWS" == "false" ]]; then
#     echo ">>> Building LibreHaptics Creator Windows portable zip..."
#     bash "$SCRIPT_DIR/build-creator-windows.sh" -c "$CONFIGURATION" -r win-x64 -o "$OUT_DIR"
#     echo ""
#   fi
# fi

if [[ "$SKIP_QUEST" == "false" ]]; then
  echo ">>> Building Meta Quest APK..."
  bash "$SCRIPT_DIR/build-quest-apk.sh" "$CONFIGURATION"
  APK_DIR="$SCRIPT_DIR/src/LibreHaptics.Player.Quest/bin/$CONFIGURATION/net8.0-android"
  SIGNED_APK="$(find "$APK_DIR" -maxdepth 2 -name '*-Signed.apk' | head -n 1)"
  if [[ -z "${SIGNED_APK:-}" || ! -f "$SIGNED_APK" ]]; then
    echo "Signed APK not found in $APK_DIR" >&2
    exit 1
  fi
  OUT_APK_NAME="LibreHapticsPlayerLite-${VERSION}-arm64.apk"
  OUT_APK="$OUT_DIR/$OUT_APK_NAME"
  cp -f "$SIGNED_APK" "$OUT_APK"
  (cd "$OUT_DIR" && sha256sum "$OUT_APK_NAME" > "$OUT_APK_NAME.sha256")
  echo "Staged Quest APK: $OUT_APK"
  echo ""
fi

if [[ "$SKIP_ANDROID_RELAY" == "false" ]]; then
  echo ">>> Building Android Relay Bridge APK..."
  bash "$SCRIPT_DIR/build-android-relay-apk.sh" "$CONFIGURATION"
  RELAY_APK_DIR="$SCRIPT_DIR/src/LibreHaptics.Relay.Android/bin/$CONFIGURATION/net8.0-android"
  SIGNED_RELAY_APK="$(find "$RELAY_APK_DIR" -maxdepth 2 -name '*-Signed.apk' | head -n 1)"
  if [[ -z "${SIGNED_RELAY_APK:-}" || ! -f "$SIGNED_RELAY_APK" ]]; then
    echo "Signed Android Relay APK not found in $RELAY_APK_DIR" >&2
    exit 1
  fi
  OUT_RELAY_APK_NAME="LibreHapticsRelay-${VERSION}-arm64.apk"
  OUT_RELAY_APK="$OUT_DIR/$OUT_RELAY_APK_NAME"
  cp -f "$SIGNED_RELAY_APK" "$OUT_RELAY_APK"
  (cd "$OUT_DIR" && sha256sum "$OUT_RELAY_APK_NAME" > "$OUT_RELAY_APK_NAME.sha256")
  echo "Staged Android Relay APK: $OUT_RELAY_APK"
  echo ""
fi

(
  cd "$OUT_DIR"
  ARTIFACTS=()
  for f in \
    "LibreHapticsPlayerLite-${VERSION}-arm64.apk" \
    "LibreHapticsRelay-${VERSION}-arm64.apk" \
    "LibreHaptics-${VERSION}-x86_64.AppImage" \
    "LibreHaptics-${VERSION}-linux-x64.tar.gz" \
    "LibreHaptics-${VERSION}-win-x64.zip"; do
    # Creator artifacts temporarily commented out until LibreHaptics Creator is finished.
    # "LibreHapticsCreator-${VERSION}-x86_64.AppImage"
    # "LibreHapticsCreator-${VERSION}-linux-x64.tar.gz"
    # "LibreHapticsCreator-${VERSION}-win-x64.zip"
    [[ -f "$f" ]] && ARTIFACTS+=("$f")
  done
  if [[ ${#ARTIFACTS[@]} -gt 0 ]]; then
    LC_ALL=C sha256sum "${ARTIFACTS[@]}" | LC_ALL=C sort -k2 > SHA256SUMS.txt
    echo "=== Release Deliverables ($OUT_DIR) ==="
    ls -lh "${ARTIFACTS[@]}" SHA256SUMS.txt
  fi
)
