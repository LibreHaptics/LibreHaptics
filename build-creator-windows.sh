#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
APP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.App/LibreHaptics.Creator.App.csproj"
TOOL_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Tool/LibreHaptics.Creator.Tool.csproj"
MCP_CSPROJ="$SCRIPT_DIR/src/LibreHaptics.Creator.Mcp/LibreHaptics.Creator.Mcp.csproj"

CONFIGURATION="Release"
RUNTIME="win-x64"
OUT_DIR="$SCRIPT_DIR/dist"

usage() {
  cat <<'EOF'
Cross-publish LibreHaptics Creator for Windows (.zip) from Linux.
Bundles LibreHaptics.Creator.App.exe, lh-tool.exe, lh-mcp.exe, 3D models, and docs.

Usage:
  ./build-creator-windows.sh [options]

Options:
  -c, --configuration <Config>  Build configuration: Release or Debug (default: Release)
  -r, --runtime <RID>           Target runtime: win-x64 or win-arm64 (default: win-x64)
  -o, --output-dir <Dir>        Output directory (default: ./dist)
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
  win-x64|win-arm64) ;;
  *)
    echo "Unsupported Windows runtime identifier '$RUNTIME'. Supported: win-x64, win-arm64." >&2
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
ZIP_NAME="${PACKAGE_NAME}.zip"
OUT_ZIP="$OUT_DIR/$ZIP_NAME"

echo "=== LibreHaptics Creator Windows Cross-Builder ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Runtime       : $RUNTIME"
echo "Output dir    : $OUT_DIR"
echo ""

COMMON_PROPS=(
  -c "$CONFIGURATION"
  -r "$RUNTIME"
  --self-contained true
  -p:EnableWindowsTargeting=true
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
  "LibreHaptics.Creator.App.exe" \
  "lh-tool.exe" \
  "lh-mcp.exe" \
  "models/human_body.glb" \
  "models/credit.txt"; do
  if [[ ! -f "$BUNDLE_DIR/$req" ]]; then
    echo "Required bundled file missing: $BUNDLE_DIR/$req" >&2
    exit 1
  fi
done

cp -f "$SCRIPT_DIR/LICENSE" "$SCRIPT_DIR/NOTICE" "$SCRIPT_DIR/README.md" "$BUNDLE_DIR/"
[[ -f "$SCRIPT_DIR/README_MCP.md" ]] && cp -f "$SCRIPT_DIR/README_MCP.md" "$BUNDLE_DIR/"
[[ -f "$SCRIPT_DIR/mcp-server.example.json" ]] && cp -f "$SCRIPT_DIR/mcp-server.example.json" "$BUNDLE_DIR/"

rm -f "$OUT_ZIP" "$OUT_ZIP.sha256"
if command -v zip >/dev/null 2>&1; then
  (cd "$STAGE_ROOT" && zip -qr "$OUT_ZIP" "$PACKAGE_NAME")
else
  python3 - "$STAGE_ROOT" "$PACKAGE_NAME" "$OUT_ZIP" <<'PY'
import pathlib, sys, zipfile
stage_root = pathlib.Path(sys.argv[1])
bundle_dir = stage_root / sys.argv[2]
out_zip = pathlib.Path(sys.argv[3])
with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for p in sorted(bundle_dir.rglob("*")):
        if p.is_file():
            zf.write(p, p.relative_to(stage_root).as_posix())
PY
fi

(cd "$OUT_DIR" && sha256sum "$ZIP_NAME" > "$ZIP_NAME.sha256")
echo "Created Creator Windows zip: $OUT_ZIP"
