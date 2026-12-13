# SekaiMisc

Offline 3D rendering, story playback, costume/chibi inspection, and Virtual Live tooling for **Project SEKAI: Colorful Stage! (JP)** built on Unity 2022.3 LTS (`OpenGLCore`).

> **No game assets, APKs, or compiled executables are tracked in this repository.** Prebuilt releases are published on [GitHub Releases](https://github.com/meizugi/SekaiMisc/releases); rebuilding from source requires your own Project SEKAI JP APK and a local [ReSekai](https://github.com/ReSekai/ReSekai) checkout.

## Downloads

- **Windows (Primary — Latest):** [SekaiRender `v1.6.2`](https://github.com/meizugi/SekaiMisc/releases/tag/v1.6.2) (`SekaiRender-Setup-1.6.2.exe` + in-app updater)
- **Linux x86_64 (Experimental):** [SekaiRender `v1.5.6` for Linux](https://github.com/meizugi/SekaiMisc/releases/tag/v1.5.6) (`.tar.gz` & `.AppImage`, `glibc >= 2.35`)

## Projects

| Folder | Description | Guide |
| --- | --- | --- |
| [`SekaiRender/`](SekaiRender/) | **Standalone Desktop App (`v1.6.2`)** with 6 studios — **3DMV Renderer**, **3D Gacha Renderer**, **Live2D Story Reader**, **3D Costume Viewer**, **MySEKAI Chibi Viewer**, and **Virtual Live Free-Roam Viewer** — plus an Offline Archive Manager, GPU NV12 hardware-accelerated MP4 export, and in-app updater. | [SekaiRender/README.md](SekaiRender/README.md) |
| [`SekaiRender-Linux/`](SekaiRender-Linux/) | **Experimental Linux (`x86_64`)** launcher, packager, and CI workflow sharing 100% of `SekaiRender/` source with zero duplicated code. | [SekaiRender-Linux/README.md](SekaiRender-Linux/README.md) |
| [`gacha-renderer/`](gacha-renderer/) | Legacy standalone 3D Gacha renderer prototypes (superseded by `SekaiRender/`). | — |
