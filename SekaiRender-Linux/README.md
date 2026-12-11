# SekaiRender for Linux (x86_64)

> **Experimental Build:** Linux support is currently experimental and needs testers. It will not be maintained frequently, and the GitHub Releases page will primarily only publish Windows updates.
> **Latest Experimental Linux Release:** [SekaiRender `v1.5.6` for Linux (x86_64 `.tar.gz` & `.AppImage`)](https://github.com/meizugi/SekaiMisc/releases/tag/v1.5.6)

Thin Linux launcher, packager, and CI workflow for **SekaiRender**. All application source code (`app.py`, `backend/`, `ui/`, `unity/`) lives in [`../SekaiRender`](../SekaiRender) with zero duplicated code.

Tested target baseline: **`glibc >= 2.35`** (compatible with **Linux Mint 21/22**, Ubuntu 22.04/24.04+, Debian 12+, Fedora, Arch, and SteamOS; supports both **X11** and **Wayland**).

> Note: On Linux, 3D Costume Viewer and MySEKAI Chibi Viewer open the 3D viewport in a resizable floating window (for clean X11 + Wayland compatibility).

## Quick Start (Prebuilt Release Archive)

1. Download **`SekaiRender-Linux-x86_64-1.5.6.tar.gz`** (or **`SekaiRender-x86_64-1.5.6.AppImage`**) from the [latest Linux release (`v1.5.6`)](https://github.com/meizugi/SekaiMisc/releases/tag/v1.5.6) (or check [all GitHub Releases](https://github.com/meizugi/SekaiMisc/releases)).
2. Install system WebView & OpenGL libraries (once):
   - **Linux Mint / Ubuntu / Debian:**
     ```bash
     sudo apt update && sudo apt install -y python3-gi gir1.2-webkit2-4.1 libgl1 libgtk-3-0 ffmpeg
     # On Mint 21 / Ubuntu 22.04 if gir1.2-webkit2-4.1 is unavailable, use gir1.2-webkit2-4.0
     ```
   - **Fedora:**
     ```bash
     sudo dnf install -y python3-gobject webkit2gtk4.1 gtk3 mesa-libGL ffmpeg
     ```
   - **Arch / SteamOS:**
     ```bash
     sudo pacman -S --needed python-gobject webkit2gtk-4.1 gtk3 mesa ffmpeg
     ```
3. Extract and launch:
   ```bash
   tar -xzf SekaiRender-Linux-x86_64-*.tar.gz
   cd SekaiRender-Linux
   ./SekaiRender.sh
   # Optional: register desktop/menu launcher icon
   ./install_desktop_entry.sh
   ```
   If your distro lacks WebKitGTK, launch in any web browser instead:
   ```bash
   ./SekaiRender.sh --preview-port 8765
   ```

## Run Directly from This Repository

Requires Python 3.11+ (`uv`), `ffmpeg`, `vgmstream-cli`, and the compiled Linux Unity player (`SekaiMvPlayer.x86_64` placed in `../SekaiRender/dist/player_linux/` or pointed to via `SEKAI_PLAYER_EXE`):

```bash
cd SekaiRender-Linux
chmod +x run_linux.sh
./run_linux.sh
```

## Rebuild Portable Tarball & AppImage (Ubuntu 22.04 / Linux)

```bash
cd SekaiRender-Linux
chmod +x build_linux_release.sh
./build_linux_release.sh --player-dir ../SekaiRender/dist/player_linux
```

Or run the **Build Linux Release** GitHub Actions workflow (`.github/workflows/linux-release.yml`) on `ubuntu-22.04` to produce universal `glibc 2.35` `.tar.gz` and `.AppImage` artifacts automatically.
