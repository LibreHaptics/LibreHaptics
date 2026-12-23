#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
APP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.App/LibreHaptics.Creator.App.csproj"
TOOL_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Tool/LibreHaptics.Creator.Tool.csproj"
MCP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj"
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
Build and package LibreHaptics Creator for Linux (.tar.gz and .AppImage).
Bundles LibreHaptics.Creator.App, lh-tool, lh-mcp, 3D model assets, and license/MCP docs.

Usage:
  ./build-creator-linux.sh [options]

Options:
  -c, --configuration <Config>  Build configuration: Release or Debug (default: Release)
  -r, --runtime <RID>           Target runtime: linux-x64 or linux-arm64 (default: linux-x64)
  -o, --output-dir <Dir>        Output directory (default: ./dist)
      --skip-appimage           Only build the portable .tar.gz archive
      --require-appimage        Fail if appimagetool is unavailable
      --download-appimagetool   Download official AppImage/appimagetool into cache if missing
      --smoke-test              Verify bundled lh-tool (help, hash, validate, simulate)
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
    ;;
  linux-arm64)
    APPIMAGE_ARCH="aarch64"
    ;;
  *)
    echo "Unsupported Linux runtime identifier '$RUNTIME'. Supported: linux-x64, linux-arm64." >&2
    exit 1
    ;;
esac

if [[ ! -f "$ICON_SOURCE" ]]; then
  echo "Creator icon source not found: $ICON_SOURCE" >&2
  exit 1
fi

VERSION="$(python3 - "$APP_CSPROJ" "$TOOL_CSPROJ" "$MCP_CSPROJ" <<'PY'
import sys, xml.etree.ElementTree as ET
def read_ver(path):
    root = ET.parse(path).getroot()
    el = root.find(".//Version")
    return el.text.strip() if el is not None and el.text else ""
app_v, tool_v, mcp_v = (read_ver(p) for p in sys.argv[1:4])
if not (app_v and tool_v and mcp_v):
    sys.exit(f"Missing <Version> tag (App='{app_v}', Tool='{tool_v}', Mcp='{mcp_v}')")
if not (app_v == tool_v == mcp_v):
    sys.exit(f"Creator version mismatch (App='{app_v}', Tool='{tool_v}', Mcp='{mcp_v}')")
print(app_v)
PY
)"

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd -P)"

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

PUB_APP="$WORK_DIR/pub_app"
PUB_TOOL="$WORK_DIR/pub_tool"
PUB_MCP="$WORK_DIR/pub_mcp"
PACKAGE_NAME="LibreHapticsCreator-${VERSION}-${RUNTIME}"
STAGE_ROOT="$WORK_DIR/stage"
BUNDLE_DIR="$STAGE_ROOT/$PACKAGE_NAME"
APPDIR="$WORK_DIR/LibreHapticsCreator.AppDir"

TAR_NAME="${PACKAGE_NAME}.tar.gz"
OUT_TAR="$OUT_DIR/$TAR_NAME"
APPIMAGE_NAME="LibreHapticsCreator-${VERSION}-${APPIMAGE_ARCH}.AppImage"
OUT_APPIMAGE="$OUT_DIR/$APPIMAGE_NAME"

echo "=== LibreHaptics Creator Linux Builder ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Runtime       : $RUNTIME (AppImage arch: $APPIMAGE_ARCH)"
echo "Output dir    : $OUT_DIR"
echo ""

COMMON_PROPS=(
  -c "$CONFIGURATION"
  -r "$RUNTIME"
  --self-contained true
  -p:DebugType=none
  -p:DebugSymbols=false
)

dotnet publish "$APP_CSPROJ" "${COMMON_PROPS[@]}" -o "$PUB_APP"
dotnet publish "$TOOL_CSPROJ" "${COMMON_PROPS[@]}" -o "$PUB_TOOL"
dotnet publish "$MCP_CSPROJ" "${COMMON_PROPS[@]}" -o "$PUB_MCP"

mkdir -p "$BUNDLE_DIR"
cp -a "$PUB_MCP/." "$BUNDLE_DIR/"
cp -a "$PUB_TOOL/." "$BUNDLE_DIR/"
cp -a "$PUB_APP/." "$BUNDLE_DIR/"

python3 - "$BUNDLE_DIR" <<'PY'
import json, pathlib, sys
bundle = pathlib.Path(sys.argv[1])
deps_files = [
    bundle / "LibreHaptics.Creator.App.deps.json",
    bundle / "lh-tool.deps.json",
    bundle / "lh-mcp.deps.json",
]
asm_vers = {}
for df in deps_files:
    if not df.is_file():
        sys.exit(f"Missing deps.json in merged bundle: {df}")
    data = json.loads(df.read_text(encoding="utf-8"))
    per_file = {}
    for tkey, pkgs in data.get("targets", {}).items():
        if "/" not in tkey:
            continue
        for pkg, info in pkgs.items():
            if ".Reference/" in pkg:
                continue
            for section in ("runtime", "native"):
                for rel, meta in (info.get(section) or {}).items():
                    fname = rel.split("/")[-1]
                    ver = meta.get("assemblyVersion") or meta.get("fileVersion") or pkg.split("/", 1)[-1]
                    per_file.setdefault(fname, set()).add((pkg, ver))
    asm_vers[df.name] = per_file

all_files = set().union(*(d.keys() for d in asm_vers.values()))
conflicts = []
for f in sorted(all_files):
    vers = set()
    for d in asm_vers.values():
        for _, v in d.get(f, set()):
            vers.add(v)
    if len(vers) > 1:
        details = ", ".join(f"{name}={sorted(d[f])}" for name, d in sorted(asm_vers.items()) if f in d)
        conflicts.append(f"{f}: {details}")

if conflicts:
    sys.exit("Merged Creator bundle has conflicting assembly versions:\n  " + "\n  ".join(conflicts))
print("[OK] Verified .deps.json assembly version parity across Creator.App, lh-tool, and lh-mcp.")
PY

for req in \
  "LibreHaptics.Creator.App" \
  "lh-tool" \
  "lh-mcp" \
  "models/human_body.glb" \
  "models/credit.txt"; do
  if [[ ! -f "$BUNDLE_DIR/$req" ]]; then
    echo "Required bundled file missing: $BUNDLE_DIR/$req" >&2
    exit 1
  fi
done

chmod +x "$BUNDLE_DIR/LibreHaptics.Creator.App" "$BUNDLE_DIR/lh-tool" "$BUNDLE_DIR/lh-mcp"

cp -f "$SCRIPT_DIR/LICENSE" "$SCRIPT_DIR/NOTICE" "$SCRIPT_DIR/README.md" "$BUNDLE_DIR/"
[[ -f "$SCRIPT_DIR/README_MCP.md" ]] && cp -f "$SCRIPT_DIR/README_MCP.md" "$BUNDLE_DIR/"
[[ -f "$SCRIPT_DIR/mcp-server.example.json" ]] && cp -f "$SCRIPT_DIR/mcp-server.example.json" "$BUNDLE_DIR/"

if [[ "$SMOKE_TEST" == "true" ]]; then
  echo ">>> Running Creator runtime & CLI smoke test..."
  "$BUNDLE_DIR/LibreHaptics.Creator.App" --check-runtime
  "$BUNDLE_DIR/lh-tool" --help >/dev/null
  HASH_OUT="$("$BUNDLE_DIR/lh-tool" hash Flashlight)"
  if ! grep -qi "0xE7060113" <<<"$HASH_OUT"; then
    echo "Smoke test failed: unexpected hash output: $HASH_OUT" >&2
    exit 1
  fi
  SMOKE_LHFX="$WORK_DIR/smoke_effect.lhfx"
  cat > "$SMOKE_LHFX" <<'JSON'
{
  "lhfx_version": "1.1",
  "metadata": { "id": "smoke_test", "name": "Smoke Test", "target_bus": "CRITICAL_IMPACT", "priority": 5 },
  "spatial": { "mode": "tcs_point", "default_position": { "x": 0.0, "y": 0.35, "z": 1.0 }, "spread_radius": 0.45 },
  "layers": [
    {
      "id": "core",
      "modality": "vibro",
      "envelope": { "attack_ms": 2, "decay_ms": 80, "sustain_level": 0, "release_ms": 10 },
      "parameters": { "intensity": 0.9, "sharpness": 0.8, "base_freq_hz": 160 }
    }
  ]
}
JSON
  "$BUNDLE_DIR/lh-tool" validate --input "$SMOKE_LHFX"
  "$BUNDLE_DIR/lh-tool" simulate --input "$SMOKE_LHFX" --overlay truegear_vest >/dev/null
  echo "[OK] Creator smoke test passed (runtime check, help, hash, validate, simulate)."
fi

# 1) Build portable .tar.gz archive
rm -f "$OUT_TAR" "$OUT_TAR.sha256"
tar -C "$STAGE_ROOT" -czf "$OUT_TAR" "$PACKAGE_NAME"
(cd "$OUT_DIR" && sha256sum "$TAR_NAME" > "$TAR_NAME.sha256")
echo "Created Creator tar.gz  : $OUT_TAR"

# 2) Build AppImage if enabled and appimagetool is available
if [[ "$SKIP_APPIMAGE" == "true" ]]; then
  echo "[INFO] Skipping Creator AppImage build (--skip-appimage)."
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
  echo "[WARN] appimagetool not found; skipped Creator .AppImage (pass --download-appimagetool, set APPIMAGETOOL=/path/to/appimagetool, or install appimagetool)."
  exit 0
fi

mkdir -p \
  "$APPDIR/usr/bin" \
  "$APPDIR/usr/share/applications" \
  "$APPDIR/usr/share/icons/hicolor/256x256/apps" \
  "$APPDIR/usr/share/doc/librehaptics-creator"

cp -a "$BUNDLE_DIR/." "$APPDIR/usr/bin/"
chmod +x "$APPDIR/usr/bin/LibreHaptics.Creator.App" "$APPDIR/usr/bin/lh-tool" "$APPDIR/usr/bin/lh-mcp"

cp -f "$PACKAGING_DIR/AppRun-creator" "$APPDIR/AppRun"
chmod +x "$APPDIR/AppRun"

cp -f "$PACKAGING_DIR/org.librehaptics.creator.desktop" "$APPDIR/org.librehaptics.creator.desktop"
cp -f "$PACKAGING_DIR/org.librehaptics.creator.desktop" "$APPDIR/usr/share/applications/org.librehaptics.creator.desktop"
cp -f "$ICON_SOURCE" "$APPDIR/org.librehaptics.creator.png"
ln -sf "org.librehaptics.creator.png" "$APPDIR/.DirIcon"
cp -f "$ICON_SOURCE" "$APPDIR/usr/share/icons/hicolor/256x256/apps/org.librehaptics.creator.png"

cp -f "$SCRIPT_DIR/README.md" "$SCRIPT_DIR/LICENSE" "$SCRIPT_DIR/NOTICE" "$APPDIR/usr/share/doc/librehaptics-creator/"
[[ -f "$SCRIPT_DIR/README_MCP.md" ]] && cp -f "$SCRIPT_DIR/README_MCP.md" "$APPDIR/usr/share/doc/librehaptics-creator/"
[[ -f "$SCRIPT_DIR/mcp-server.example.json" ]] && cp -f "$SCRIPT_DIR/mcp-server.example.json" "$APPDIR/usr/share/doc/librehaptics-creator/"

chmod -R a+rX "$APPDIR"
rm -f "$OUT_APPIMAGE" "$OUT_APPIMAGE.sha256"
ARCH="$APPIMAGE_ARCH" APPIMAGE_EXTRACT_AND_RUN=1 "$APPIMAGETOOL_BIN" --no-appstream "$APPDIR" "$OUT_APPIMAGE"
chmod +x "$OUT_APPIMAGE"
(cd "$OUT_DIR" && sha256sum "$APPIMAGE_NAME" > "$APPIMAGE_NAME.sha256")
echo "Created Creator AppImage: $OUT_APPIMAGE"

if [[ "$SMOKE_TEST" == "true" ]]; then
  echo ">>> Running Creator AppImage smoke test..."
  APPIMAGE_EXTRACT_AND_RUN=1 "$OUT_APPIMAGE" --check-runtime
  APP_HASH_OUT="$(APPIMAGE_EXTRACT_AND_RUN=1 "$OUT_APPIMAGE" --lh-tool hash Flashlight)"
  if ! grep -qi "0xE7060113" <<<"$APP_HASH_OUT"; then
    echo "AppImage smoke test failed: unexpected hash output: $APP_HASH_OUT" >&2
    exit 1
  fi
  echo "[OK] Creator AppImage smoke test passed (--check-runtime, --lh-tool hash)."
fi
