#!/usr/bin/env bash
set -euo pipefail

APP_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
INSTALL_SYSTEMD=false
UNINSTALL=false

usage() {
  cat <<'EOF'
Install or remove user desktop integration for LibreHaptics Player (.tar.gz bundle).

Usage:
  ./install-desktop-entry.sh [options]

Options:
  --systemd     Also install the systemd --user headless service template
  --uninstall   Remove the desktop entry, icon, and systemd user service
  -h, --help    Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --systemd)
      INSTALL_SYSTEMD=true
      shift
      ;;
    --uninstall)
      UNINSTALL=true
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

XDG_DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
XDG_CONFIG_HOME="${XDG_CONFIG_HOME:-$HOME/.config}"

ICON_DIR="$XDG_DATA_HOME/icons/hicolor/256x256/apps"
ICON_TARGET="$ICON_DIR/org.librehaptics.player.png"
DESKTOP_DIR="$XDG_DATA_HOME/applications"
DESKTOP_TARGET="$DESKTOP_DIR/org.librehaptics.player.desktop"
SYSTEMD_DIR="$XDG_CONFIG_HOME/systemd/user"
SYSTEMD_TARGET="$SYSTEMD_DIR/librehaptics-player.service"

if [[ "$UNINSTALL" == "true" ]]; then
  rm -f "$DESKTOP_TARGET" "$ICON_TARGET" "$SYSTEMD_TARGET"
  if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$DESKTOP_DIR" >/dev/null 2>&1 || true
  fi
  if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -f -t "$XDG_DATA_HOME/icons/hicolor" >/dev/null 2>&1 || true
  fi
  echo "Removed LibreHaptics Player desktop integration from $HOME."
  exit 0
fi

BIN_PATH="$APP_DIR/LibreHaptics"
SRC_DESKTOP="$APP_DIR/share/org.librehaptics.player.desktop"
SRC_ICON="$APP_DIR/share/org.librehaptics.player.png"
SRC_SYSTEMD="$APP_DIR/share/librehaptics-player.service"

if [[ ! -x "$BIN_PATH" ]]; then
  echo "Expected executable not found: $BIN_PATH" >&2
  exit 1
fi
if [[ ! -f "$SRC_DESKTOP" || ! -f "$SRC_ICON" ]]; then
  echo "Missing share/ desktop assets next to install-desktop-entry.sh" >&2
  exit 1
fi

mkdir -p "$ICON_DIR" "$DESKTOP_DIR"
cp -f "$SRC_ICON" "$ICON_TARGET"
chmod 644 "$ICON_TARGET"

python3 - "$SRC_DESKTOP" "$DESKTOP_TARGET" "$BIN_PATH" <<'PY'
import pathlib, sys

src_path = pathlib.Path(sys.argv[1])
dst_path = pathlib.Path(sys.argv[2])
bin_path = sys.argv[3]

escaped = (
    bin_path
    .replace("\\", "\\\\")
    .replace('"', '\\"')
    .replace("`", "\\`")
    .replace("$", "\\$")
    .replace("%", "%%")
)
exec_line = f'Exec="{escaped}" %U'

lines = src_path.read_text(encoding="utf-8").splitlines()
out = []
replaced = False
for line in lines:
    if line.startswith("Exec="):
        out.append(exec_line)
        replaced = True
    else:
        out.append(line)
if not replaced:
    out.append(exec_line)

dst_path.write_text("\n".join(out) + "\n", encoding="utf-8")
PY
chmod 644 "$DESKTOP_TARGET"

echo "Installed desktop entry: $DESKTOP_TARGET"
echo "Installed icon         : $ICON_TARGET"

if [[ "$INSTALL_SYSTEMD" == "true" ]]; then
  if [[ ! -f "$SRC_SYSTEMD" ]]; then
    echo "Missing systemd template: $SRC_SYSTEMD" >&2
    exit 1
  fi
  mkdir -p "$SYSTEMD_DIR"
  python3 - "$SRC_SYSTEMD" "$SYSTEMD_TARGET" "$BIN_PATH" <<'PY'
import pathlib, sys

src_path = pathlib.Path(sys.argv[1])
dst_path = pathlib.Path(sys.argv[2])
bin_path = sys.argv[3]

escaped = (
    bin_path
    .replace("\\", "\\\\")
    .replace('"', '\\"')
    .replace("%", "%%")
)
exec_line = f'ExecStart="{escaped}" --headless'

lines = src_path.read_text(encoding="utf-8").splitlines()
out = [exec_line if line.startswith("ExecStart=") else line for line in lines]
dst_path.write_text("\n".join(out) + "\n", encoding="utf-8")
PY
  chmod 644 "$SYSTEMD_TARGET"
  echo "Installed systemd unit : $SYSTEMD_TARGET"
  echo "Enable headless daemon with:"
  echo "  systemctl --user daemon-reload && systemctl --user enable --now librehaptics-player.service"
fi

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$DESKTOP_DIR" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -f -t "$XDG_DATA_HOME/icons/hicolor" >/dev/null 2>&1 || true
fi
