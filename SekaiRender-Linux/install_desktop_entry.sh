#!/usr/bin/env bash
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APPS_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
mkdir -p "$APPS_DIR"

sed "s|^Exec=.*|Exec=\"$HERE/SekaiRender.sh\"|" "$HERE/SekaiRender.desktop" > "$APPS_DIR/SekaiRender.desktop"
chmod +x "$APPS_DIR/SekaiRender.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$APPS_DIR" 2>/dev/null || true
echo "[SekaiRender-Linux] Installed menu launcher -> $APPS_DIR/SekaiRender.desktop"
