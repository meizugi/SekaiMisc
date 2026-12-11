#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SHARED_DIR="$(cd "$SCRIPT_DIR/../SekaiRender" && pwd)"

if [[ ! -f "$SHARED_DIR/app.py" ]]; then
  echo "[SekaiRender-Linux] Could not find shared source at $SHARED_DIR/app.py" >&2
  exit 1
fi

# Mitigate NVIDIA / Wayland WebKitGTK blank-window compositing issues
export WEBKIT_DISABLE_DMABUF_RENDERER="${WEBKIT_DISABLE_DMABUF_RENDERER:-1}"

# Ensure Python venv (reuse existing .venv, prefer uv)
VENV_DIR="$SHARED_DIR/.venv"
if [[ ! -x "$VENV_DIR/bin/python" ]]; then
  if command -v uv >/dev/null 2>&1; then
    echo "[SekaiRender-Linux] Creating venv via uv in $VENV_DIR..."
    uv venv "$VENV_DIR" --system-site-packages
    uv pip install --python "$VENV_DIR/bin/python" -r "$SHARED_DIR/requirements.txt"
  else
    echo "[SekaiRender-Linux] Creating venv via python3 in $VENV_DIR..."
    python3 -m venv "$VENV_DIR" --system-site-packages
    "$VENV_DIR/bin/pip" install -r "$SHARED_DIR/requirements.txt"
  fi
fi

# Make sure the Linux Unity player binary is executable if present
for cand in \
  "${SEKAI_PLAYER_EXE:-}" \
  "$SHARED_DIR/player/SekaiMvPlayer.x86_64" \
  "$SHARED_DIR/dist/player_linux/SekaiMvPlayer.x86_64" \
  "$SCRIPT_DIR/player/SekaiMvPlayer.x86_64"; do
  if [[ -n "$cand" && -f "$cand" ]]; then
    chmod +x "$cand" 2>/dev/null || true
    export SEKAI_PLAYER_EXE="$cand"
    break
  fi
done

if [[ -z "${SEKAI_PLAYER_EXE:-}" ]]; then
  echo "[SekaiRender-Linux] Warning: SekaiMvPlayer.x86_64 not found." >&2
  echo "  Place it under $SHARED_DIR/dist/player_linux/ or set SEKAI_PLAYER_EXE." >&2
fi

exec "$VENV_DIR/bin/python" "$SHARED_DIR/app.py" "$@"
