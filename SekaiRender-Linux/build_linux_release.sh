#!/usr/bin/env bash
set -euo pipefail

# Universal Linux x86_64 packager for SekaiRender (run on Ubuntu 22.04 LTS for glibc 2.35 compatibility).
# Reads all Python/UI source directly from ../SekaiRender with zero code duplication.
#
# Usage:
#   ./build_linux_release.sh --player-dir /path/to/player_linux [--version 1.5.6] [--vgmstream /path/to/vgmstream-cli] [--ffmpeg /path/to/ffmpeg] [--appimage]

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SHARED_DIR="$(cd "$SCRIPT_DIR/../SekaiRender" && pwd)"
OUT_ROOT="$SCRIPT_DIR/dist"
BUILD_ROOT="$SCRIPT_DIR/build"

PLAYER_DIR=""
VERSION=""
VGMSTREAM_BIN=""
FFMPEG_BIN=""
DATA_DIR=""
MAKE_APPIMAGE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --player-dir) PLAYER_DIR="$2"; shift 2 ;;
    --version) VERSION="$2"; shift 2 ;;
    --vgmstream) VGMSTREAM_BIN="$2"; shift 2 ;;
    --ffmpeg) FFMPEG_BIN="$2"; shift 2 ;;
    --data-dir) DATA_DIR="$2"; shift 2 ;;
    --appimage) MAKE_APPIMAGE=1; shift ;;
    *) echo "Unknown arg: $1" >&2; exit 1 ;;
  esac
done

if [[ -z "$VERSION" ]]; then
  VERSION="$(python3 -c "import re, pathlib; m=re.search(r'APP_VERSION\s*=\s*\"([^\"]+)\"', pathlib.Path('$SHARED_DIR/backend/config.py').read_text()); print(m.group(1) if m else '0.0.0')")"
fi

echo "[build_linux] Building SekaiRender Linux x86_64 v$VERSION from $SHARED_DIR"
rm -rf "$BUILD_ROOT"
mkdir -p "$BUILD_ROOT" "$OUT_ROOT"

# Build PyInstaller onedir directly from ../SekaiRender/app.py (zero copied source)
PY_BIN="${PYTHON_BIN:-python3}"
"$PY_BIN" -m PyInstaller \
  --noconfirm \
  --clean \
  --onedir \
  --name SekaiRender \
  --distpath "$BUILD_ROOT/dist" \
  --workpath "$BUILD_ROOT/work" \
  --specpath "$BUILD_ROOT/spec" \
  --paths "$SHARED_DIR" \
  --add-data "$SHARED_DIR/ui:ui" \
  --collect-submodules webview \
  --collect-submodules UnityPy \
  --collect-submodules sssekai \
  --collect-data UnityPy \
  --collect-data sssekai \
  --hidden-import gi \
  "$SHARED_DIR/app.py"

STAGE="$BUILD_ROOT/SekaiRender-Linux"
mv "$BUILD_ROOT/dist/SekaiRender" "$STAGE"
chmod +x "$STAGE/SekaiRender"

# Copy prebuilt StandaloneLinux64 Unity player
if [[ -n "$PLAYER_DIR" && -f "$PLAYER_DIR/SekaiMvPlayer.x86_64" ]]; then
  echo "[build_linux] Copying Unity Linux player from $PLAYER_DIR"
  mkdir -p "$STAGE/player"
  cp -a "$PLAYER_DIR/." "$STAGE/player/"
  chmod +x "$STAGE/player/SekaiMvPlayer.x86_64"
else
  echo "[build_linux] WARNING: --player-dir missing SekaiMvPlayer.x86_64; packaging without player/" >&2
fi

# Bundle Linux vgmstream-cli if provided or on PATH
if [[ -z "$VGMSTREAM_BIN" ]] && command -v vgmstream-cli >/dev/null 2>&1; then
  VGMSTREAM_BIN="$(command -v vgmstream-cli)"
fi
if [[ -n "$VGMSTREAM_BIN" && -f "$VGMSTREAM_BIN" ]]; then
  echo "[build_linux] Bundling vgmstream-cli from $VGMSTREAM_BIN"
  mkdir -p "$STAGE/tools/vgmstream"
  cp -a "$VGMSTREAM_BIN" "$STAGE/tools/vgmstream/vgmstream-cli"
  chmod +x "$STAGE/tools/vgmstream/vgmstream-cli"
fi

# Bundle static ffmpeg if provided
if [[ -n "$FFMPEG_BIN" && -f "$FFMPEG_BIN" ]]; then
  echo "[build_linux] Bundling ffmpeg from $FFMPEG_BIN"
  mkdir -p "$STAGE/tools/ffmpeg"
  cp -a "$FFMPEG_BIN" "$STAGE/tools/ffmpeg/ffmpeg"
  chmod +x "$STAGE/tools/ffmpeg/ffmpeg"
fi

# Optional seed data (abcache.db / master/)
mkdir -p "$STAGE/data" "$STAGE/output"
if [[ -n "$DATA_DIR" && -d "$DATA_DIR" ]]; then
  for item in abcache.db abcache_slim.msgpack master; do
    if [[ -e "$DATA_DIR/$item" ]]; then
      cp -a "$DATA_DIR/$item" "$STAGE/data/"
    fi
  done
fi

# Wrapper launcher & desktop installer
cat > "$STAGE/SekaiRender.sh" << 'EOF'
#!/usr/bin/env bash
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export WEBKIT_DISABLE_DMABUF_RENDERER="${WEBKIT_DISABLE_DMABUF_RENDERER:-1}"
export SEKAI_PLAYER_EXE="${SEKAI_PLAYER_EXE:-$HERE/player/SekaiMvPlayer.x86_64}"
chmod +x "$HERE/SekaiRender" 2>/dev/null || true
[[ -f "$HERE/player/SekaiMvPlayer.x86_64" ]] && chmod +x "$HERE/player/SekaiMvPlayer.x86_64" 2>/dev/null || true
[[ -f "$HERE/tools/vgmstream/vgmstream-cli" ]] && chmod +x "$HERE/tools/vgmstream/vgmstream-cli" 2>/dev/null || true
[[ -f "$HERE/tools/ffmpeg/ffmpeg" ]] && chmod +x "$HERE/tools/ffmpeg/ffmpeg" 2>/dev/null || true
exec "$HERE/SekaiRender" "$@"
EOF
chmod +x "$STAGE/SekaiRender.sh"

cp "$SCRIPT_DIR/SekaiRender.desktop" "$STAGE/SekaiRender.desktop"
cp "$SCRIPT_DIR/install_desktop_entry.sh" "$STAGE/install_desktop_entry.sh"
chmod +x "$STAGE/install_desktop_entry.sh"

# Portable tarball (works on all distros with glibc >= 2.35)
TAR_OUT="$OUT_ROOT/SekaiRender-Linux-x86_64-${VERSION}.tar.gz"
tar -C "$BUILD_ROOT" -czf "$TAR_OUT" SekaiRender-Linux
echo "[build_linux] Built tarball: $TAR_OUT ($(du -h "$TAR_OUT" | cut -f1))"

# Optional universal AppImage
if [[ "$MAKE_APPIMAGE" -eq 1 ]]; then
  if ! command -v appimagetool >/dev/null 2>&1; then
    echo "[build_linux] appimagetool not found on PATH; skipping AppImage." >&2
  else
    APPDIR="$BUILD_ROOT/SekaiRender.AppDir"
    rm -rf "$APPDIR"
    mkdir -p "$APPDIR/usr/bin"
    cp -a "$STAGE/." "$APPDIR/usr/bin/"
    cp "$SCRIPT_DIR/AppRun" "$APPDIR/AppRun"
    chmod +x "$APPDIR/AppRun"
    cp "$SCRIPT_DIR/SekaiRender.desktop" "$APPDIR/SekaiRender.desktop"
    if [[ -f "$SHARED_DIR/ui/favicon.png" ]]; then
      cp "$SHARED_DIR/ui/favicon.png" "$APPDIR/sekairender.png"
    else
      # Fallback clean teal icon via venv Python so appimagetool succeeds cleanly
      "$PY_BIN" -c "from PIL import Image; Image.new('RGBA', (256, 256), (0, 171, 161, 255)).save('$APPDIR/sekairender.png')"
    fi
    APPIMAGE_OUT="$OUT_ROOT/SekaiRender-x86_64-${VERSION}.AppImage"
    APPIMAGE_EXTRACT_AND_RUN=1 ARCH=x86_64 appimagetool --no-appstream "$APPDIR" "$APPIMAGE_OUT"
    chmod +x "$APPIMAGE_OUT"
    echo "[build_linux] Built AppImage: $APPIMAGE_OUT ($(du -h "$APPIMAGE_OUT" | cut -f1))"
  fi
fi
