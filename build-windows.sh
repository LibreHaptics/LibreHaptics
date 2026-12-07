#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
PROJECT_PATH="$SCRIPT_DIR/src/LibreHaptics.Player.Desktop/LibreHaptics.Player.Desktop.csproj"

CONFIGURATION="Release"
RUNTIME="win-x64"
OUT_DIR="$SCRIPT_DIR/dist"

usage() {
  cat <<'EOF'
Cross-publish LibreHaptics Player for Windows (.zip) from Linux.

Usage:
  ./build-windows.sh [options]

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

if [[ ! -f "$PROJECT_PATH" ]]; then
  echo "Desktop project not found: $PROJECT_PATH" >&2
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
trap 'rm -rf "$WORK_DIR"' EXIT

PUBLISH_DIR="$WORK_DIR/publish"
PACKAGE_NAME="LibreHaptics-${VERSION}-${RUNTIME}"
STAGE_ROOT="$WORK_DIR/stage"
BUNDLE_DIR="$STAGE_ROOT/$PACKAGE_NAME"
ZIP_NAME="${PACKAGE_NAME}.zip"
OUT_ZIP="$OUT_DIR/$ZIP_NAME"

echo "=== LibreHaptics Player Windows Cross-Builder ==="
echo "Version       : $VERSION"
echo "Configuration : $CONFIGURATION"
echo "Runtime       : $RUNTIME"
echo "Output dir    : $OUT_DIR"
echo ""

dotnet publish "$PROJECT_PATH" \
  -c "$CONFIGURATION" \
  -f net8.0-windows10.0.19041.0 \
  -r "$RUNTIME" \
  --self-contained true \
  -p:EnableWindowsTargeting=true \
  -p:ProduceReferenceAssembly=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -o "$PUBLISH_DIR"

if [[ ! -f "$PUBLISH_DIR/LibreHaptics.exe" ]]; then
  echo "Published Windows executable missing: $PUBLISH_DIR/LibreHaptics.exe" >&2
  exit 1
fi

mkdir -p "$BUNDLE_DIR"
cp -a "$PUBLISH_DIR/." "$BUNDLE_DIR/"
cp -f "$SCRIPT_DIR/README.md" "$SCRIPT_DIR/LICENSE-MIT" "$SCRIPT_DIR/LICENSE-APACHE" "$BUNDLE_DIR/"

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
echo "Created Windows zip: $OUT_ZIP"
