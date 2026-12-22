#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
APP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.App/LibreHaptics.Creator.App.csproj"
TOOL_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Tool/LibreHaptics.Creator.Tool.csproj"
MCP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj"

CONFIGURATION="Release"
RUNTIME="linux-x64"
OUT_DIR="$SCRIPT_DIR/dist"
SMOKE_TEST=false

usage() {
  cat <<'EOF'
Build and package LibreHaptics Creator for Linux (.tar.gz).
Bundles LibreHaptics.Creator.App, lh-tool, lh-mcp, 3D model assets, and license/MCP docs.

Usage:
  ./build-creator-linux.sh [options]

Options:
  -c, --configuration <Config>  Build configuration: Release or Debug (default: Release)
  -r, --runtime <RID>           Target runtime: linux-x64 or linux-arm64 (default: linux-x64)
  -o, --output-dir <Dir>        Output directory (default: ./dist)
      --smoke-test              Verify bundled lh-tool (help, hash, validate, simulate)
  -h, --help                    Show this help message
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
  linux-x64|linux-arm64) ;;
  *)
    echo "Unsupported Linux runtime identifier '$RUNTIME'. Supported: linux-x64, linux-arm64." >&2
    exit 1
    ;;
esac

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
TAR_NAME="${PACKAGE_NAME}.tar.gz"
OUT_TAR="$OUT_DIR/$TAR_NAME"

echo "=== LibreHaptics Creator Linux Builder ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Runtime       : $RUNTIME"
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
cp -a "$PUB_APP/." "$BUNDLE_DIR/"
cp -a "$PUB_TOOL/." "$BUNDLE_DIR/"
cp -a "$PUB_MCP/." "$BUNDLE_DIR/"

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
  echo ">>> Running Creator CLI smoke test..."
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
  echo "[OK] Creator smoke test passed (help, hash, validate, simulate)."
fi

rm -f "$OUT_TAR" "$OUT_TAR.sha256"
tar -C "$STAGE_ROOT" -czf "$OUT_TAR" "$PACKAGE_NAME"
(cd "$OUT_DIR" && sha256sum "$TAR_NAME" > "$TAR_NAME.sha256")
echo "Created Creator Linux archive: $OUT_TAR"
