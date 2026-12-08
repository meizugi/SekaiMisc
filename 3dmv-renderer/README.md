# Project SEKAI 3DMV Renderer (`3dmv-renderer`)

Desktop application for offline **Project SEKAI: Colorful Stage! 3DMV** live playback and deterministic 60fps MP4 export with full cast/costume swapping, props, stage effects, Cut-In scenes, Solo Virtual Lives, optional Depth of Field, clean `vgmstream` HCA v3.0 audio, and on-demand JP CDN downloads.

> **No game assets or `.exe` binaries are included.** Looking for the unified app that bundles both 3DMV and Gacha together? See [`../SekaiRender/`](../SekaiRender/).

## Versions

| Folder | Runtime | Best For | Guide |
| --- | --- | --- | --- |
| [`main/`](main/) | **Standalone Windows Player** (Win64 OpenGLCore + runtime bundle retargeting + PyInstaller / NSIS installer scripts; no Unity Editor required at runtime) | Fast startup, zero Unity Editor dependency at runtime, and packaging a redistributable Windows installer. | [main/README.md](main/README.md) |
| [`dev/`](dev/) | **Unity Editor 2022.3 LTS** (`SEKAI_FORCE_UNITY_EDITOR=1` + `SyncBundles` incremental sync) | Developing/debugging 3DMV scripts, shaders, timelines, or inspecting live scenes inside Unity Editor. | [dev/README.md](dev/README.md) |
