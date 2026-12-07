#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
PROJECT_PATH="$SCRIPT_DIR/src/LibreHaptics.Player.Desktop/LibreHaptics.Player.Desktop.csproj"
PACKAGING_DIR="$SCRIPT_DIR/packaging/linux"
ICON_SOURCE="$SCRIPT_DIR/src/LibreHaptics.Player.Desktop/Assets/librehaptics-icon.png"

CONFIGURATION="Release"
RUNTIME="linux-x64"
OUT_DIR="$SCRIPT_DIR/dist"
SKIP_APPIMAGE=false
REQUIRE_APPIMAGE=false
DOWNLOAD_APPIMAGETOOL=false
SMOKE_TEST=false

usage() {
  cat <<'EOF'
Build and package LibreHaptics Player for Linux (.tar.gz and .AppImage).

Usage:
  ./build-linux.sh [options]

Options:
  -c, --configuration <Config>  Build configuration: Release or Debug (default: Release)
  -r, --runtime <RID>           Target runtime: linux-x64 or linux-arm64 (default: linux-x64)
  -o, --output-dir <Dir>        Output directory (default: ./dist)
      --skip-appimage           Only build the portable .tar.gz archive
      --require-appimage        Fail if appimagetool is unavailable
      --download-appimagetool   Download official AppImage/appimagetool into cache if missing
      --smoke-test              Run headless SHM/IPC/--estop/SIGTERM smoke test on published binary
  -h, --help                    Show this help message

Environment:
  APPIMAGETOOL                  Optional path to an existing appimagetool binary
  APPIMAGETOOL_SHA256           Optional SHA-256 checksum enforced when downloading appimagetool
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -c|--configuration)
      CONFIGURATION="${2:?Missing argument for $1}"
      shift 2
      ;;
    -r|--runtime)
      RUNTIME="${2:?Missing argument for $1}"
      shift 2
      ;;
    -o|--output-dir)
      OUT_DIR="${2:?Missing argument for $1}"
      shift 2
      ;;
    --skip-appimage)
      SKIP_APPIMAGE=true
      shift
      ;;
    --require-appimage)
      REQUIRE_APPIMAGE=true
      shift
      ;;
    --download-appimagetool)
      DOWNLOAD_APPIMAGETOOL=true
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

case "$RUNTIME" in
  linux-x64)
    APPIMAGE_ARCH="x86_64"
    EXPECTED_HOST_ARCH="x86_64"
    ;;
  linux-arm64)
    APPIMAGE_ARCH="aarch64"
    EXPECTED_HOST_ARCH="aarch64"
    ;;
  *)
    echo "Unsupported Linux runtime identifier '$RUNTIME'. Supported: linux-x64, linux-arm64." >&2
    exit 1
    ;;
esac

if [[ ! -f "$PROJECT_PATH" ]]; then
  echo "Desktop project not found: $PROJECT_PATH" >&2
  exit 1
fi
if [[ ! -f "$ICON_SOURCE" ]]; then
  echo "Desktop icon not found: $ICON_SOURCE" >&2
  exit 1
fi

VERSION="$(python3 - "$PROJECT_PATH" <<'PY'
import sys, xml.etree.ElementTree as ET
root = ET.parse(sys.argv[1]).getroot()
el = root.find(".//Version")
print(el.text.strip() if el is not None and el.text else "")
PY
)"
if [[ -z "$VERSION" ]]; then
  echo "Missing <Version> in $PROJECT_PATH" >&2
  exit 1
fi

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd -P)"

WORK_DIR="$(mktemp -d)"
LH_PID=""

cleanup() {
  if [[ -n "$LH_PID" ]] && kill -0 "$LH_PID" 2>/dev/null; then
    kill -TERM "$LH_PID" 2>/dev/null || true
    wait "$LH_PID" 2>/dev/null || true
  fi
  rm -rf "$WORK_DIR"
}
trap cleanup EXIT

PUBLISH_DIR="$WORK_DIR/publish"
PACKAGE_NAME="LibreHaptics-${VERSION}-${RUNTIME}"
TAR_STAGE_ROOT="$WORK_DIR/tar_stage"
TAR_BUNDLE_DIR="$TAR_STAGE_ROOT/$PACKAGE_NAME"
APPDIR="$WORK_DIR/LibreHaptics.AppDir"

TAR_NAME="${PACKAGE_NAME}.tar.gz"
OUT_TAR="$OUT_DIR/$TAR_NAME"
APPIMAGE_NAME="LibreHaptics-${VERSION}-${APPIMAGE_ARCH}.AppImage"
OUT_APPIMAGE="$OUT_DIR/$APPIMAGE_NAME"

echo "=== LibreHaptics Player Linux Builder ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Runtime       : $RUNTIME (AppImage arch: $APPIMAGE_ARCH)"
echo "Output dir    : $OUT_DIR"
echo ""

dotnet publish "$PROJECT_PATH" \
  -c "$CONFIGURATION" \
  -f net8.0 \
  -r "$RUNTIME" \
  --self-contained true \
  -p:ProduceReferenceAssembly=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -o "$PUBLISH_DIR"

if [[ ! -f "$PUBLISH_DIR/LibreHaptics" ]]; then
  echo "Published binary missing: $PUBLISH_DIR/LibreHaptics" >&2
  exit 1
fi
chmod +x "$PUBLISH_DIR/LibreHaptics"

# Verify Tmds.DBus.Protocol remains pinned to 0.21.3 (Avalonia.FreeDesktop 11.3.9 compatibility + CVE-2026-39959 fix)
python3 - "$PUBLISH_DIR/LibreHaptics.deps.json" <<'PY'
import json, pathlib, sys
deps_path = pathlib.Path(sys.argv[1])
if not deps_path.is_file():
    sys.exit(f"Missing deps.json: {deps_path}")
data = json.loads(deps_path.read_text(encoding="utf-8"))
libs = data.get("libraries", {})
dbus_libs = [k for k in libs if k.startswith("Tmds.DBus.Protocol/")]
if dbus_libs != ["Tmds.DBus.Protocol/0.21.3"]:
    sys.exit(f"Unexpected Tmds.DBus.Protocol version(s) in deps.json: {dbus_libs} (expected ['Tmds.DBus.Protocol/0.21.3'])")
print(f"Verified dependency pin: {dbus_libs[0]}")
PY

if [[ "$SMOKE_TEST" == "true" ]]; then
  HOST_ARCH="$(uname -m)"
  if [[ "$HOST_ARCH" != "$EXPECTED_HOST_ARCH" ]]; then
    echo "[INFO] Skipping --smoke-test: host arch ($HOST_ARCH) != target runtime ($RUNTIME)."
  else
    echo "Running Linux headless smoke test..."
    "$PUBLISH_DIR/LibreHaptics" --help >/dev/null

    if [[ -e /dev/shm/librehaptics_loom_v1 ]]; then
      echo "ERROR: /dev/shm/librehaptics_loom_v1 already exists. Stop any running LibreHaptics instance before --smoke-test." >&2
      exit 1
    fi

    LOCK_FILE="${XDG_RUNTIME_DIR:-/tmp/librehaptics-$(id -un)}/librehaptics/librehaptics.lock"
    if [[ -f "$LOCK_FILE" ]]; then
      if ! python3 - "$LOCK_FILE" <<'PY'
import fcntl, sys
with open(sys.argv[1], "r+", encoding="utf-8") as f:
    try:
        fcntl.flock(f.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        sys.exit(1)
    finally:
        try:
            fcntl.flock(f.fileno(), fcntl.LOCK_UN)
        except OSError:
            pass
PY
      then
        echo "ERROR: Another LibreHaptics Player instance is already running (lock held: $LOCK_FILE). Stop it before running --smoke-test." >&2
        exit 1
      fi
    fi

    SMOKE_LOG="$WORK_DIR/smoke_headless.log"
    "$PUBLISH_DIR/LibreHaptics" --headless >"$SMOKE_LOG" 2>&1 &
    LH_PID="$!"

    if ! python3 - "$LH_PID" "$SMOKE_LOG" <<'PY'
import os, pathlib, struct, sys, time
pid = int(sys.argv[1])
log_path = pathlib.Path(sys.argv[2])
shm_path = pathlib.Path("/dev/shm/librehaptics_loom_v1")
for _ in range(25):
    try:
        os.kill(pid, 0)
    except OSError as exc:
        log_text = log_path.read_text(encoding="utf-8", errors="replace").strip() if log_path.is_file() else ""
        detail = f"\n--- headless log ---\n{log_text}" if log_text else ""
        sys.exit(f"Headless process exited prematurely: {exc}{detail}")
    if shm_path.exists() and shm_path.stat().st_size == 131072:
        data = shm_path.read_bytes()
        proto_ver, magic = struct.unpack_from("<II", data, 0)
        if proto_ver == 0x00010000 and magic == 0x4D4F4F4C:
            print(f"Verified SHM ring buffer: {shm_path} (131072 B, proto=0x{proto_ver:08x}, magic=0x{magic:08x})")
            sys.exit(0)
    time.sleep(0.2)
log_text = log_path.read_text(encoding="utf-8", errors="replace").strip() if log_path.is_file() else ""
detail = f"\n--- headless log ---\n{log_text}" if log_text else ""
sys.exit(f"Timed out waiting for valid /dev/shm/librehaptics_loom_v1 header{detail}")
PY
    then
      exit 1
    fi

    "$PUBLISH_DIR/LibreHaptics" --estop
    kill -TERM "$LH_PID"
    WAIT_EXIT=0
    wait "$LH_PID" || WAIT_EXIT=$?
    LH_PID=""
    if [[ "$WAIT_EXIT" -ne 0 ]]; then
      echo "Headless process exited with non-zero code after SIGTERM: $WAIT_EXIT" >&2
      exit 1
    fi
    if [[ -e /dev/shm/librehaptics_loom_v1 ]]; then
      echo "SHM file was not cleaned up after SIGTERM: /dev/shm/librehaptics_loom_v1" >&2
      exit 1
    fi
    echo "Smoke test passed (--help, --headless SHM, --estop, SIGTERM cleanup)."
  fi
fi

# 1) Build portable .tar.gz archive
mkdir -p "$TAR_BUNDLE_DIR/share"
cp -a "$PUBLISH_DIR/." "$TAR_BUNDLE_DIR/"
cp -f "$SCRIPT_DIR/README.md" "$SCRIPT_DIR/LICENSE-MIT" "$SCRIPT_DIR/LICENSE-APACHE" "$TAR_BUNDLE_DIR/"
cp -f "$PACKAGING_DIR/org.librehaptics.player.desktop" "$TAR_BUNDLE_DIR/share/org.librehaptics.player.desktop"
cp -f "$PACKAGING_DIR/librehaptics-player.service" "$TAR_BUNDLE_DIR/share/librehaptics-player.service"
cp -f "$ICON_SOURCE" "$TAR_BUNDLE_DIR/share/org.librehaptics.player.png"
cp -f "$PACKAGING_DIR/install-desktop-entry.sh" "$TAR_BUNDLE_DIR/install-desktop-entry.sh"
chmod +x "$TAR_BUNDLE_DIR/LibreHaptics" "$TAR_BUNDLE_DIR/install-desktop-entry.sh"

rm -f "$OUT_TAR" "$OUT_TAR.sha256"
tar -C "$TAR_STAGE_ROOT" -czf "$OUT_TAR" "$PACKAGE_NAME"
(cd "$OUT_DIR" && sha256sum "$TAR_NAME" > "$TAR_NAME.sha256")
echo "Created tar.gz  : $OUT_TAR"

# 2) Build AppImage if enabled and appimagetool is available
if [[ "$SKIP_APPIMAGE" == "true" ]]; then
  echo "[INFO] Skipping AppImage build (--skip-appimage)."
  exit 0
fi

resolve_appimagetool() {
  if [[ -n "${APPIMAGETOOL:-}" ]]; then
    if [[ -x "$APPIMAGETOOL" ]]; then
      printf '%s\n' "$APPIMAGETOOL"
      return 0
    fi
    echo "APPIMAGETOOL is set to '$APPIMAGETOOL', which is not executable." >&2
    return 1
  fi

  if command -v appimagetool >/dev/null 2>&1; then
    command -v appimagetool
    return 0
  fi

  local host_arch cache_dir cached_bin
  host_arch="$(uname -m)"
  cache_dir="${XDG_CACHE_HOME:-$HOME/.cache}/librehaptics-build"
  cached_bin="$cache_dir/appimagetool-${host_arch}.AppImage"
  if [[ -x "$cached_bin" ]]; then
    printf '%s\n' "$cached_bin"
    return 0
  fi

  if [[ "$DOWNLOAD_APPIMAGETOOL" == "true" ]]; then
    local url tmp_dl
    url="https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-${host_arch}.AppImage"
    mkdir -p "$cache_dir"
    tmp_dl="$cached_bin.tmp.$$"
    echo "Downloading appimagetool from $url ..." >&2
    if command -v curl >/dev/null 2>&1; then
      if ! curl -fsSL "$url" -o "$tmp_dl"; then
        rm -f "$tmp_dl"
        echo "Failed to download appimagetool via curl." >&2
        return 1
      fi
    elif command -v wget >/dev/null 2>&1; then
      if ! wget -qO "$tmp_dl" "$url"; then
        rm -f "$tmp_dl"
        echo "Failed to download appimagetool via wget." >&2
        return 1
      fi
    else
      echo "Neither curl nor wget is available to download appimagetool." >&2
      return 1
    fi

    if [[ -n "${APPIMAGETOOL_SHA256:-}" ]]; then
      local actual_sha expected_sha
      actual_sha="$(sha256sum "$tmp_dl" | awk '{print tolower($1)}')"
      expected_sha="$(printf '%s' "$APPIMAGETOOL_SHA256" | tr '[:upper:]' '[:lower:]')"
      if [[ "$actual_sha" != "$expected_sha" ]]; then
        rm -f "$tmp_dl"
        echo "appimagetool SHA-256 mismatch: expected $expected_sha, got $actual_sha" >&2
        return 1
      fi
    fi

    chmod +x "$tmp_dl"
    mv -f "$tmp_dl" "$cached_bin"
    printf '%s\n' "$cached_bin"
    return 0
  fi

  return 1
}

APPIMAGETOOL_BIN=""
if ! APPIMAGETOOL_BIN="$(resolve_appimagetool)"; then
  if [[ "$REQUIRE_APPIMAGE" == "true" ]]; then
    echo "ERROR: appimagetool not found and --require-appimage was specified." >&2
    exit 1
  fi
  echo "[WARN] appimagetool not found; skipped .AppImage (pass --download-appimagetool, set APPIMAGETOOL=/path/to/appimagetool, or install appimagetool)."
  exit 0
fi

mkdir -p \
  "$APPDIR/usr/bin" \
  "$APPDIR/usr/share/applications" \
  "$APPDIR/usr/share/icons/hicolor/256x256/apps" \
  "$APPDIR/usr/share/systemd/user" \
  "$APPDIR/usr/share/doc/librehaptics"

cp -a "$PUBLISH_DIR/." "$APPDIR/usr/bin/"
chmod +x "$APPDIR/usr/bin/LibreHaptics"

cp -f "$PACKAGING_DIR/AppRun" "$APPDIR/AppRun"
chmod +x "$APPDIR/AppRun"

cp -f "$PACKAGING_DIR/org.librehaptics.player.desktop" "$APPDIR/org.librehaptics.player.desktop"
cp -f "$PACKAGING_DIR/org.librehaptics.player.desktop" "$APPDIR/usr/share/applications/org.librehaptics.player.desktop"
cp -f "$ICON_SOURCE" "$APPDIR/org.librehaptics.player.png"
ln -sf "org.librehaptics.player.png" "$APPDIR/.DirIcon"
cp -f "$ICON_SOURCE" "$APPDIR/usr/share/icons/hicolor/256x256/apps/org.librehaptics.player.png"
cp -f "$PACKAGING_DIR/librehaptics-player.service" "$APPDIR/usr/share/systemd/user/librehaptics-player.service"
cp -f "$SCRIPT_DIR/README.md" "$SCRIPT_DIR/LICENSE-MIT" "$SCRIPT_DIR/LICENSE-APACHE" "$APPDIR/usr/share/doc/librehaptics/"

rm -f "$OUT_APPIMAGE" "$OUT_APPIMAGE.sha256"
ARCH="$APPIMAGE_ARCH" APPIMAGE_EXTRACT_AND_RUN=1 "$APPIMAGETOOL_BIN" --no-appstream "$APPDIR" "$OUT_APPIMAGE"
chmod +x "$OUT_APPIMAGE"
(cd "$OUT_DIR" && sha256sum "$APPIMAGE_NAME" > "$APPIMAGE_NAME.sha256")
echo "Created AppImage: $OUT_APPIMAGE"
