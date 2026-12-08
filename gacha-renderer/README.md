# Project SEKAI 3D Gacha Renderer (`gacha-renderer`)

Render the official 3D **Project SEKAI: Colorful Stage!** gacha pull animation on PC with custom 1-pull / 10-pull crystal orbs, synced 3rd-Anniversary BGM & SE audio, mute, and pause/resume.

> **No game assets or `.exe` binaries are included.** Looking for the unified desktop GUI bundling both 3DMV and Gacha? See [`../SekaiRender/`](../SekaiRender/).

## Versions

| Folder | Runtime | Best For | Guide |
| --- | --- | --- | --- |
| [`main/`](main/) | **Standalone Windows Player** (Win64 OpenGLCore + runtime bundle retargeting; no Unity Editor needed after one-time player build) | Fast rendering (~17s for 720p30) and sharing/running without Unity Editor installed. | [main/README.md](main/README.md) |
| [`dev/`](dev/) | **Unity Editor 2022.3 LTS** (Play Mode & headless batchmode via `render_gacha.py`) | Inspecting the scene hierarchy, tweaking prefabs/timelines, or debugging shaders inside Unity Editor. | [dev/README.md](dev/README.md) |
