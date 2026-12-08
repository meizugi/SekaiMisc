# SekaiMisc

Offline rendering and tooling for **Project SEKAI: Colorful Stage!** on PC (Windows x64 / OpenGLCore 4.5).

> **No game assets, APKs, or compiled `.exe` binaries are distributed in this repository.** You must supply your own Project SEKAI APK/bundles and build the executables locally using the guides below.

## Projects

| Folder | What It Is | Guide |
| --- | --- | --- |
| [`SekaiRender/`](SekaiRender/) | **Bundled Standalone Desktop App** combining both the **3DMV Renderer** and the **3D Gacha Renderer** into one Windows app (`SekaiRender.exe`) and Setup Wizard (`SekaiRender-Setup.exe`) with a startup mode picker, synced audio, pause/mute, DoF toggle, Solo VL, and Cut-In scenes. | [SekaiRender/README.md](SekaiRender/README.md) |
| [`3dmv-renderer/`](3dmv-renderer/) | **3DMV Renderer** split into [`main/`](3dmv-renderer/main/) (Standalone Windows player, no Unity Editor needed at runtime) and [`dev/`](3dmv-renderer/dev/) (Unity Editor Play Mode / `SyncBundles` developer workflow). | [3dmv-renderer/README.md](3dmv-renderer/README.md) |
| [`gacha-renderer/`](gacha-renderer/) | **3D Gacha Pull Renderer** split into [`main/`](gacha-renderer/main/) (Standalone Windows player with dynamic Win64 bundle retargeting + synced BGM/SE audio) and [`dev/`](gacha-renderer/dev/) (Unity Editor interactive/headless renderer). | [gacha-renderer/README.md](gacha-renderer/README.md) |
