#!/usr/bin/env python3
"""
Apply idempotent Unity compilation and runtime compatibility patches to the
ReSekai-reconstructed 3DMV Unity project and install MvViewer + BuildMvScene.
"""

from __future__ import annotations

import argparse
import json
import re
import shutil
import sys
from pathlib import Path


NATIVE_IMPORTS_CS = """using System;

namespace ReSekai.Decompiler
{
    internal static class NativeImports
    {
        public static float powf(float x, float y) => (float)Math.Pow(x, y);
        public static double pow(double x, double y) => Math.Pow(x, y);
        public static float tanf(float x) => (float)Math.Tan(x);
        public static double tan(double x) => Math.Tan(x);
        public static float sinf(float x) => (float)Math.Sin(x);
        public static double sin(double x) => Math.Sin(x);
        public static float cosf(float x) => (float)Math.Cos(x);
        public static double cos(double x) => Math.Cos(x);
        public static float expf(float x) => (float)Math.Exp(x);
        public static double exp(double x) => Math.Exp(x);
        public static float exp2f(float x) => (float)Math.Pow(2.0, x);
        public static double exp2(double x) => Math.Pow(2.0, x);
        public static float logf(float x) => (float)Math.Log(x);
        public static double log(double x) => Math.Log(x);
        public static float sqrtf(float x) => (float)Math.Sqrt(x);
        public static double sqrt(double x) => Math.Sqrt(x);
        public static float acosf(float x) => (float)Math.Acos(x);
        public static double acos(double x) => Math.Acos(x);
        public static float asinf(float x) => (float)Math.Asin(x);
        public static double asin(double x) => Math.Asin(x);
        public static float atanf(float x) => (float)Math.Atan(x);
        public static double atan(double x) => Math.Atan(x);
        public static float atan2f(float y, float x) => (float)Math.Atan2(y, x);
        public static double atan2(double y, double x) => Math.Atan2(y, x);
        public static float fmodf(float x, float y) => x % y;
        public static double fmod(double x, double y) => x % y;
        public static float ldexpf(float x, int exp) => (float)(x * Math.Pow(2.0, exp));
        public static void sincosf(float x, ref float sin, ref float cos)
        {
            sin = (float)Math.Sin(x);
            cos = (float)Math.Cos(x);
        }
    }
}
"""


def write_text(path: Path, text: str, dry_run: bool) -> None:
    if not dry_run:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8", newline="\n")


_PATCH_WARNINGS: list[str] = []


def patch_file(
    path: Path,
    replacements: list[tuple[str, str]],
    dry_run: bool,
    label: str,
    require_all: bool = True,
) -> bool:
    if not path.is_file():
        print(f"  [skip] missing {label}: {path}")
        _PATCH_WARNINGS.append(f"missing {label}: {path}")
        return False
    original = path.read_text(encoding="utf-8", errors="replace")
    updated = original
    # Normalize CRLF/LF views when checking whether `new` is already present so
    # substring replacements (where `old` appears inside `new`) remain strictly idempotent.
    for old, new in replacements:
        norm_updated = updated.replace("\r\n", "\n")
        norm_new = new.replace("\r\n", "\n")
        if old in updated and norm_new not in norm_updated:
            updated = updated.replace(old, new)
    if updated != original:
        print(f"  [patch] {label}")
        write_text(path, updated, dry_run)
        return True
    # Verify expected normalized `new` targets are actually present in the file
    norm_final = updated.replace("\r\n", "\n")
    distinct_targets = list(dict.fromkeys(new.replace("\r\n", "\n") for _, new in replacements))
    present = [t for t in distinct_targets if t in norm_final]
    ok = (len(present) == len(distinct_targets)) if require_all else (len(present) >= 1)
    if not ok:
        print(f"  [WARN: unmatched] {label} ({len(distinct_targets) - len(present)}/{len(distinct_targets)} targets missing)")
        _PATCH_WARNINGS.append(f"unmatched {label} ({len(distinct_targets) - len(present)}/{len(distinct_targets)})")
        return False
    print(f"  [ok] {label} (already patched)")
    return False


def replace_method_body(src: str, signature_regex: str, new_method: str) -> str:
    """Safely replace a C# method with nested braces by counting brace depth."""
    m = re.search(signature_regex, src)
    if not m:
        return src
    open_idx = src.find("{", m.end() - 1)
    if open_idx == -1:
        return src
    depth = 0
    end_idx = -1
    for i in range(open_idx, len(src)):
        ch = src[i]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                end_idx = i + 1
                break
    if end_idx == -1:
        return src
    return src[: m.start()] + new_method + src[end_idx:]


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Patch a ReSekai 3DMV Unity project and install MvViewer scripts."
    )
    parser.add_argument(
        "--project",
        type=Path,
        required=True,
        help="Path to the ReSekai-generated Unity project root (contains Assets/).",
    )
    parser.add_argument(
        "--skip-viewer-copy",
        action="store_true",
        help="Skip copying MvViewer.cs / BuildMvScene.cs (useful before they exist).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Report planned changes without modifying any files.",
    )
    parser.add_argument(
        "--strict",
        action="store_true",
        help="Exit non-zero if any expected patch target is missing or unmatched.",
    )
    args = parser.parse_args()
    _PATCH_WARNINGS.clear()

    project: Path = args.project.resolve()
    assets = project / "Assets"
    scripts = assets / "Scripts"
    if not assets.is_dir() or not scripts.is_dir():
        print(f"ERROR: Expected Unity project with Assets/Scripts/ at: {project}", file=sys.stderr)
        return 2

    repo_root = Path(__file__).resolve().parents[1]
    unity_src = repo_root / "unity" / "Assets"
    dry_run = args.dry_run
    print(f"Patching Unity project: {project} (dry_run={dry_run})")

    # 1. Install MvViewer.cs and BuildMvScene.cs if present
    if not args.skip_viewer_copy and unity_src.is_dir():
        for src in sorted(unity_src.rglob("*.cs")):
            rel = src.relative_to(unity_src)
            dst = assets / rel
            print(f"  [copy] {rel.as_posix()} -> {dst}")
            if not dry_run:
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, dst)

    # 2. Remove duplicate UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs files
    for dup in scripts.rglob("UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs"):
        print(f"  [remove] duplicate generated file: {dup.relative_to(project)}")
        if not dry_run:
            dup.unlink(missing_ok=True)
            Path(str(dup) + ".meta").unlink(missing_ok=True)

    # 3. Ensure ThirdParty.SpringBone.asmdef references CP.Common.Math
    sb_asmdef = scripts / "ThirdParty.SpringBone" / "ThirdParty.SpringBone.asmdef"
    if sb_asmdef.is_file():
        data = json.loads(sb_asmdef.read_text(encoding="utf-8"))
        refs = list(data.get("references", []))
        if "CP.Common.Math" not in refs:
            refs.append("CP.Common.Math")
            data["references"] = refs
            print("  [patch] ThirdParty.SpringBone.asmdef (+CP.Common.Math)")
            write_text(sb_asmdef, json.dumps(data, indent=2) + "\n", dry_run)
        else:
            print("  [ok] ThirdParty.SpringBone.asmdef")

    # 4. Change `public static class NativeImports` -> `internal static class NativeImports`
    ni_count = 0
    for ni in scripts.rglob("NativeImports.cs"):
        txt = ni.read_text(encoding="utf-8", errors="replace")
        if "public static class NativeImports" in txt:
            ni_count += 1
            write_text(ni, txt.replace("public static class NativeImports", "internal static class NativeImports"), dry_run)
    print(f"  [{'patch' if ni_count else 'ok'}] NativeImports visibility fixed in {ni_count} file(s)")

    acs_ni = scripts / "Assembly-CSharp" / "ReSekai.Decompiler" / "NativeImports.cs"
    if not acs_ni.is_file() or acs_ni.read_text(encoding="utf-8", errors="replace") != NATIVE_IMPORTS_CS:
        print("  [write] Assembly-CSharp/ReSekai.Decompiler/NativeImports.cs")
        write_text(acs_ni, NATIVE_IMPORTS_CS, dry_run)
    else:
        print("  [ok] Assembly-CSharp/ReSekai.Decompiler/NativeImports.cs")

    # 5. Add Reset() to stub UnityEngine.UI UIBehaviour.cs if missing
    ui_beh = scripts / "UnityEngine.UI" / "UnityEngine.EventSystems" / "UIBehaviour.cs"
    if ui_beh.is_file():
        txt = ui_beh.read_text(encoding="utf-8", errors="replace")
        if "void Reset()" not in txt and "protected virtual void OnDestroy()" in txt:
            patched = txt.replace(
                "protected virtual void OnDestroy()\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "protected virtual void OnDestroy()\n\t\t{\n\t\t\tthrow null;\n\t\t}\n\n\t\tprotected virtual void Reset()\n\t\t{\n\t\t}",
            ).replace(
                "protected virtual void OnDestroy()\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "protected virtual void OnDestroy()\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}\r\n\r\n\t\tprotected virtual void Reset()\r\n\t\t{\r\n\t\t}",
            )
            if patched != txt:
                print("  [patch] UIBehaviour.cs (+Reset())")
                write_text(ui_beh, patched, dry_run)
        else:
            print("  [ok] UIBehaviour.cs")

    # 6. Isolate per-track errors in Unity.Timeline/UnityEngine.Timeline/TimelinePlayable.cs
    tl_playable = scripts / "Unity.Timeline" / "UnityEngine.Timeline" / "TimelinePlayable.cs"
    if tl_playable.is_file():
        txt = tl_playable.read_text(encoding="utf-8", errors="replace")
        needle = "playable = track.CreatePlayableGraph(graph, go, m_IntervalTree, timelinePlayable);"
        if needle in txt and "[TimelinePlayable] Track '" not in txt:
            replacement = (
                "try\n\t\t\t\t{\n\t\t\t\t\t"
                + needle
                + "\n\t\t\t\t}\n\t\t\t\tcatch (global::System.Exception ex)\n\t\t\t\t{\n"
                + '\t\t\t\t\tglobal::UnityEngine.Debug.LogError($"[TimelinePlayable] Track \'{track.name}\' ({track.GetType().FullName}) failed: {ex}");\n'
                + "\t\t\t\t\tplayable = global::UnityEngine.Playables.Playable.Create(graph);\n\t\t\t\t}"
            )
            print("  [patch] TimelinePlayable.cs (per-track try/catch isolation)")
            write_text(tl_playable, txt.replace(needle, replacement, 1), dry_run)
        else:
            print("  [ok] TimelinePlayable.cs")

    # 7. Write clean 16:9 SekaiCameraAspect.cs (no stubbed static ctor so PostEffectV2 & CameraDecoration run cleanly)
    cam_aspect = scripts / "Assembly-CSharp" / "Sekai.Core" / "SekaiCameraAspect.cs"
    if cam_aspect.is_file():
        cam_code = """namespace Sekai.Core
{
\tpublic static class SekaiCameraAspect
\t{
\t\tpublic static readonly float TargetAspect = 16f / 9f;

\t\tpublic static float CurrentAspect => (float)global::UnityEngine.Screen.width / global::UnityEngine.Mathf.Max(1, global::UnityEngine.Screen.height);

\t\tpublic static bool IsVertical => CurrentAspect < TargetAspect;

\t\tpublic static bool IsHorizontal => CurrentAspect >= TargetAspect;

\t\tpublic static float CalculateVerticalFov(float currentFov)
\t\t{
\t\t\treturn currentFov;
\t\t}

\t\tpublic static float CalculateInvertVerticalFov(float currentFov)
\t\t{
\t\t\treturn currentFov;
\t\t}
\t}
}
"""
        if cam_aspect.read_text(encoding="utf-8", errors="replace") != cam_code:
            print("  [patch] SekaiCameraAspect.cs (clean 16:9 aspect + FOV passthrough)")
            write_text(cam_aspect, cam_code, dry_run)
        else:
            print("  [ok] SekaiCameraAspect.cs")

    # 8. Fix field visibility in decompiled classes accessed by Live/LivePerformance mixer behaviours
    for cwvp in scripts.rglob("CharacterWindVolumeProvider.cs"):
        patch_file(
            cwvp,
            [
                ("private CharacterWindVolumeParams windParams;", "public CharacterWindVolumeParams windParams;"),
                ("private global::Sekai.Core.Live.CharacterWindVolumeParams windParams;", "public global::Sekai.Core.Live.CharacterWindVolumeParams windParams;"),
            ],
            dry_run,
            cwvp.name,
            require_all=False,
        )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Rendering" / "RenderCharacterRimLight.cs",
        [("private global::UnityEngine.Color color =", "public global::UnityEngine.Color color =")],
        dry_run,
        "RenderCharacterRimLight.cs",
    )
    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Rendering" / "RenderGlobalSettings.cs",
        [("private global::UnityEngine.Color heightFogColor;", "public global::UnityEngine.Color heightFogColor;")],
        dry_run,
        "RenderGlobalSettings.cs",
    )
    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Rendering" / "RenderStagePointLight.cs",
        [("private global::UnityEngine.Color lightColor;", "public global::UnityEngine.Color lightColor;")],
        dry_run,
        "RenderStagePointLight.cs",
    )

    # 9. Patch CharacterModel.cs stubs/null guards so CharacterModel.Setup() completes cleanly offline
    chara_model = scripts / "Assembly-CSharp" / "Sekai.Core" / "CharacterModel.cs"
    patch_file(
        chara_model,
        [
            (
                "(!global::Sekai.Live.Model.MusicVideoModel.IsExistInstance) ? global::Sekai.Rendering.Setup3DUtility.SetupType.Setup3DType.None : global::Sekai.Live.Model.MusicVideoModel.Instance.current3DType",
                "global::Sekai.Rendering.Setup3DUtility.SetupType.Setup3DType.None",
            ),
            (
                "if (lightData != null)\r\n\t\t\t{\r\n\t\t\t\t_directionalLightTransform = lightData.DirectionalLight.transform;",
                "if (lightData != null && lightData.DirectionalLight != null)\r\n\t\t\t{\r\n\t\t\t\t_directionalLightTransform = lightData.DirectionalLight.transform;",
            ),
            (
                "if (lightData != null)\n\t\t\t{\n\t\t\t\t_directionalLightTransform = lightData.DirectionalLight.transform;",
                "if (lightData != null && lightData.DirectionalLight != null)\n\t\t\t{\n\t\t\t\t_directionalLightTransform = lightData.DirectionalLight.transform;",
            ),
            (
                'forceUpdateSpringBoneFrame = global::CP.SingletonMonoBehaviour<global::Sekai.MasterDataManager>.Instance.GetMasterConfigToInt("force_update_spring_bone_frame_count", forceUpdateSpringBoneFrame);',
                "// Skip MasterDataManager.Instance (stubbed in offline viewer); keep default forceUpdateSpringBoneFrame",
            ),
            (
                "foreach (global::UnityEngine.Material item in rendererBufferCaches[(nint)num].MaterialDatas.Select((MaterialData data) => data.SharedMaterial))",
                "if (rendererBufferCaches[(nint)num] != null && rendererBufferCaches[(nint)num].MaterialDatas != null)\n\t\t\t\tforeach (global::UnityEngine.Material item in rendererBufferCaches[(nint)num].MaterialDatas.Select((MaterialData data) => data.SharedMaterial))",
            ),
            (
                "rendererBufferCaches[(nint)num].renderer.enabled = isVisible;",
                "if (rendererBufferCaches[(nint)num] != null && rendererBufferCaches[(nint)num].renderer != null) rendererBufferCaches[(nint)num].renderer.enabled = isVisible;",
            ),
            (
                "\t\t\tSetupEyeMaterialController();",
                "\t\t\ttry { SetupEyeMaterialController(); } catch { }",
            ),
            (
                "RendererBufferCache[] rendererBufferCaches = rendererBufferTable.RendererBufferCaches;\r\n\t\t\tif (rendererBufferCaches.Length < 1)",
                "RendererBufferCache[] rendererBufferCaches = rendererBufferTable.RendererBufferCaches;\r\n\t\t\tif (rendererBufferCaches == null || rendererBufferCaches.Length < 1)",
            ),
            (
                "RendererBufferCache[] rendererBufferCaches = rendererBufferTable.RendererBufferCaches;\n\t\t\tif (rendererBufferCaches.Length < 1)",
                "RendererBufferCache[] rendererBufferCaches = rendererBufferTable.RendererBufferCaches;\n\t\t\tif (rendererBufferCaches == null || rendererBufferCaches.Length < 1)",
            ),
        ],
        dry_run,
        "CharacterModel.cs",
    )

    # 10. Implement FindDeep only if still a stub (Sekai.Extensions.TransformExtensions is fully recovered in v1.1.1+)
    for tr_ext in (
        scripts / "Assembly-CSharp" / "Sekai.Extensions" / "TransformExtensions.cs",
        scripts / "Assembly-CSharp" / "Sekai.Live" / "Extensions.cs",
    ):
        if tr_ext.is_file() and "throw null;" not in tr_ext.read_text(encoding="utf-8", errors="replace"):
            print(f"  [ok] {tr_ext.parent.name}/{tr_ext.name} (fully recovered)")
            continue
        patch_file(
            tr_ext,
            [
                (
                    "public static global::UnityEngine.Transform FindDeep(this global::UnityEngine.Transform self, string name, bool includeInactive = false)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                    "public static global::UnityEngine.Transform FindDeep(this global::UnityEngine.Transform self, string name, bool includeInactive = false)\n\t\t{\n\t\t\tif (self == null) return null;\n\t\t\tforeach (global::UnityEngine.Transform t in self.GetComponentsInChildren<global::UnityEngine.Transform>(includeInactive))\n\t\t\t{\n\t\t\t\tif (t.name == name) return t;\n\t\t\t}\n\t\t\treturn null;\n\t\t}",
                ),
                (
                    "public static global::UnityEngine.Transform FindDeep(this global::UnityEngine.Transform self, string name, bool includeInactive = false)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                    "public static global::UnityEngine.Transform FindDeep(this global::UnityEngine.Transform self, string name, bool includeInactive = false)\n\t\t{\n\t\t\tif (self == null) return null;\n\t\t\tforeach (global::UnityEngine.Transform t in self.GetComponentsInChildren<global::UnityEngine.Transform>(includeInactive))\n\t\t\t{\n\t\t\t\tif (t.name == name) return t;\n\t\t\t}\n\t\t\treturn null;\n\t\t}",
                ),
            ],
            dry_run,
            f"{tr_ext.parent.name}/{tr_ext.name}",
        )

    # 11. Implement Sekai.Extensions.CollectionExtensions.IsNullOrEmpty and ForEach
    col_ext = scripts / "Assembly-CSharp" / "Sekai.Extensions" / "CollectionExtensions.cs"
    patch_file(
        col_ext,
        [
            (
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.ICollection<T> ie)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.ICollection<T> ie)\n\t\t{\n\t\t\treturn ie == null || ie.Count == 0;\n\t\t}",
            ),
            (
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.ICollection<T> ie)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.ICollection<T> ie)\n\t\t{\n\t\t\treturn ie == null || ie.Count == 0;\n\t\t}",
            ),
            (
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.IEnumerable<T> ie)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.IEnumerable<T> ie)\n\t\t{\n\t\t\tif (ie == null) return true;\n\t\t\tusing (var e = ie.GetEnumerator()) return !e.MoveNext();\n\t\t}",
            ),
            (
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.IEnumerable<T> ie)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public static bool IsNullOrEmpty<T>(this global::System.Collections.Generic.IEnumerable<T> ie)\n\t\t{\n\t\t\tif (ie == null) return true;\n\t\t\tusing (var e = ie.GetEnumerator()) return !e.MoveNext();\n\t\t}",
            ),
            (
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T, int> action)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T, int> action)\n\t\t{\n\t\t\tif (ie == null || action == null) return;\n\t\t\tint i = 0;\n\t\t\tforeach (var item in ie) action(item, i++);\n\t\t}",
            ),
            (
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T, int> action)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T, int> action)\n\t\t{\n\t\t\tif (ie == null || action == null) return;\n\t\t\tint i = 0;\n\t\t\tforeach (var item in ie) action(item, i++);\n\t\t}",
            ),
            (
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T> action)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T> action)\n\t\t{\n\t\t\tif (ie == null || action == null) return;\n\t\t\tforeach (var item in ie) action(item);\n\t\t}",
            ),
            (
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T> action)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public static void ForEach<T>(this global::System.Collections.Generic.IEnumerable<T> ie, global::System.Action<T> action)\n\t\t{\n\t\t\tif (ie == null || action == null) return;\n\t\t\tforeach (var item in ie) action(item);\n\t\t}",
            ),
        ],
        dry_run,
        "CollectionExtensions.cs",
    )

    # 12. Implement Sekai.Live.CharacterSetupSignals constructors
    css = scripts / "Assembly-CSharp" / "Sekai.Live" / "CharacterSetupSignals.cs"
    patch_file(
        css,
        [
            (
                "public CharacterSetupSignals(global::Sekai.Core.CharacterInfo info)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public CharacterSetupSignals(global::Sekai.Core.CharacterInfo info)\n\t\t{\n\t\t\tthis.isHeelOffset = info.IsHeelOffset;\n\t\t}",
            ),
            (
                "public CharacterSetupSignals(global::Sekai.Core.CharacterInfo info)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public CharacterSetupSignals(global::Sekai.Core.CharacterInfo info)\n\t\t{\n\t\t\tthis.isHeelOffset = info.IsHeelOffset;\n\t\t}",
            ),
            (
                "public CharacterSetupSignals(bool isHeelOffset)\r\n\t\t{\r\n\t\t\tthrow null;\r\n\t\t}",
                "public CharacterSetupSignals(bool isHeelOffset)\n\t\t{\n\t\t\tthis.isHeelOffset = isHeelOffset;\n\t\t}",
            ),
            (
                "public CharacterSetupSignals(bool isHeelOffset)\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public CharacterSetupSignals(bool isHeelOffset)\n\t\t{\n\t\t\tthis.isHeelOffset = isHeelOffset;\n\t\t}",
            ),
        ],
        dry_run,
        "CharacterSetupSignals.cs",
    )

    # 13. Implement Sekai.Core.CharacterSettings getters & constructors
    cset = scripts / "Assembly-CSharp" / "Sekai.Core" / "CharacterSettings.cs"
    if cset.is_file():
        cset_code = """using System;
using UnityEngine;

namespace Sekai.Core
{
\t[global::UnityEngine.CreateAssetMenuAttribute]
\tpublic class CharacterSettings : global::UnityEngine.ScriptableObject
\t{
\t\t[global::System.SerializableAttribute]
\t\tpublic class BlendShapeData
\t\t{
\t\t\t[global::UnityEngine.SerializeField]
\t\t\tprivate string deformerName;

\t\t\t[global::UnityEngine.SerializeField]
\t\t\tprivate string targetShapeName;

\t\t\tpublic string DeformerName => deformerName;

\t\t\tpublic string TargetShapeName => targetShapeName;

\t\t\tpublic BlendShapeData(string deformerName, string targetShapeName)
\t\t\t{
\t\t\t\tthis.deformerName = deformerName;
\t\t\t\tthis.targetShapeName = targetShapeName;
\t\t\t}
\t\t}

\t\t[global::UnityEngine.SerializeField]
\t\tprivate BlendShapeData[] leftCloseEyeBlendShapes;

\t\t[global::UnityEngine.SerializeField]
\t\tprivate BlendShapeData[] rightCloseEyeBlendShapes;

\t\tpublic BlendShapeData[] LeftCloseEyeBlendShapeNames => leftCloseEyeBlendShapes ?? Array.Empty<BlendShapeData>();

\t\tpublic BlendShapeData[] RightCloseEyeBlendShapeNames => rightCloseEyeBlendShapes ?? Array.Empty<BlendShapeData>();

\t\tpublic CharacterSettings()
\t\t{
\t\t}
\t}
}
"""
        if cset.read_text(encoding="utf-8", errors="replace") != cset_code:
            print("  [patch] CharacterSettings.cs")
            write_text(cset, cset_code, dry_run)
        else:
            print("  [ok] CharacterSettings.cs")

    # 14. Use DestroyImmediate in ModelUtility.ModelCombineSetup so Animator.Rebind() never binds to doomed Neck/Head
    model_util = scripts / "Assembly-CSharp" / "Sekai.Live" / "ModelUtility.cs"
    patch_file(
        model_util,
        [
            ("UnityEngine.Object.Destroy(transform2.gameObject);", "UnityEngine.Object.DestroyImmediate(transform2.gameObject);"),
            ("UnityEngine.Object.Destroy(transform.gameObject);", "UnityEngine.Object.DestroyImmediate(transform.gameObject);"),
        ],
        dry_run,
        "ModelUtility.cs",
    )

    # 15. Use _targetCamera.pixelWidth/pixelHeight in MeshFlareParaController for headless batchmode renders
    mfpc = scripts / "Assembly-CSharp" / "Sekai.Core" / "MeshFlareParaController.cs"
    patch_file(
        mfpc,
        [
            (
                "int width = global::UnityEngine.Screen.width;",
                "int width = (_targetCamera != null && _targetCamera.pixelWidth > 0) ? _targetCamera.pixelWidth : global::UnityEngine.Screen.width;",
            ),
            (
                "int height = global::UnityEngine.Screen.height;",
                "int height = (_targetCamera != null && _targetCamera.pixelHeight > 0) ? _targetCamera.pixelHeight : global::UnityEngine.Screen.height;",
            ),
        ],
        dry_run,
        "MeshFlareParaController.cs",
    )

    # 16. Guard CopyTransform.LateUpdate against null target
    ct_cs = scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "CopyTransform.cs"
    patch_file(
        ct_cs,
        [
            (
                "if (!global::UnityEngine.Application.isPlaying || isInitialized)",
                "if ((!global::UnityEngine.Application.isPlaying || isInitialized) && target != null)",
            ),
        ],
        dry_run,
        "CopyTransform.cs",
    )

    # 17. Ensure LiveMonitorManager.cs imports System.Linq for .Any()
    lmm_cs = scripts / "Assembly-CSharp" / "Sekai.Core" / "LiveMonitorManager.cs"
    if lmm_cs.is_file():
        lmm_src = lmm_cs.read_text(encoding="utf-8", errors="replace")
        if "using System.Linq;" not in lmm_src and "using System.Collections.Generic;" in lmm_src:
            patch_file(
                lmm_cs,
                [
                    (
                        "using System.Collections.Generic;",
                        "using System.Collections.Generic;\nusing System.Linq;",
                    ),
                ],
                dry_run,
                "LiveMonitorManager.cs",
            )

    # 18. Guard BillboardView.UpdateCamera if OnEnable fires before Start
    bb_cs = scripts / "Assembly-CSharp" / "Sekai.Core" / "BillboardView.cs"
    patch_file(
        bb_cs,
        [
            (
                "root.LookAt(camera.transform);",
                "global::UnityEngine.Transform target = (root != null) ? root : transform;\n\t\t\tif (target != null && camera != null)\n\t\t\t\ttarget.LookAt(camera.transform);",
            ),
        ],
        dry_run,
        "BillboardView.cs",
    )

    # 19. Replace ReSekai NativeImports.acos with System.Math.Acos in LookAtCore.cs
    lac_cs = scripts / "Assembly-CSharp" / "Sekai.Ik" / "LookAtCore.cs"
    patch_file(
        lac_cs,
        [
            ("global::ReSekai.Decompiler.NativeImports.acos(", "global::System.Math.Acos("),
        ],
        dry_run,
        "LookAtCore.cs",
    )

    # 20. Replace Roslyn <PrivateImplementationDetails> helper calls in Sekai/ColorUtility.cs
    cu_cs = scripts / "Assembly-CSharp" / "Sekai" / "ColorUtility.cs"
    if cu_cs.is_file():
        cu_src = cu_cs.read_text(encoding="utf-8", errors="replace")
        cu_edits = [
            ("_003CPrivateImplementationDetails_003E.ComputeStringHash(text);", "ComputeStringHash(text);"),
            (
                "_003CPrivateImplementationDetails_003E.ThrowSwitchExpressionException(current);\r\n\t\t\t\t\tthrow null;",
                "throw new global::System.InvalidOperationException();",
            ),
            (
                "_003CPrivateImplementationDetails_003E.ThrowSwitchExpressionException(current);\n\t\t\t\t\tthrow null;",
                "throw new global::System.InvalidOperationException();",
            ),
        ]
        if "private static uint ComputeStringHash(" not in cu_src:
            cu_edits.append((
                "\t\tpublic static global::UnityEngine.Color GetDifficultyColor(string difficulty)",
                "\t\tprivate static uint ComputeStringHash(string s)\n\t\t{\n\t\t\tuint num = 0u;\n\t\t\tif (s != null)\n\t\t\t{\n\t\t\t\tnum = 2166136261u;\n\t\t\t\tfor (int i = 0; i < s.Length; i++)\n\t\t\t\t{\n\t\t\t\t\tnum = (s[i] ^ num) * 16777619u;\n\t\t\t\t}\n\t\t\t}\n\t\t\treturn num;\n\t\t}\n\n\t\tpublic static global::UnityEngine.Color GetDifficultyColor(string difficulty)",
            ))
        patch_file(cu_cs, cu_edits, dry_run, "ColorUtility.cs")

    # 21. Expose DebugTalkLogWindowDialog.ShowLatestLog() called by recovered ScenarioDemoTalkLogController
    dtl_cs = scripts / "Assembly-CSharp" / "Sekai" / "DebugTalkLogWindowDialog.cs"
    if dtl_cs.is_file():
        patch_file(
            dtl_cs,
            [("private void ShowLatestLog()", "public void ShowLatestLog()")],
            dry_run,
            "DebugTalkLogWindowDialog.cs",
        )

    # 22. Fix ReSekai placeholder [DllImportAttribute("待验证")] in CubismCoreDll.cs & guard CubismLogging
    ccd_cs = scripts / "Assembly-CSharp" / "Live2D.Cubism.Core.Unmanaged" / "CubismCoreDll.cs"
    if ccd_cs.is_file():
        ccd_src = ccd_cs.read_text(encoding="utf-8", errors="replace")
        if 'DllImportAttribute("待验证")' in ccd_src:
            ccd_new = re.sub(
                r'\[global::System\.Runtime\.InteropServices\.DllImportAttribute\("待验证"\)\](\r?\n\s*public\s+(?:unsafe\s+)?static\s+extern\s+[^\r\n]+\s+([A-Za-z0-9_]+)\()',
                lambda m: (
                    f'[global::System.Runtime.InteropServices.DllImportAttribute(DllName, EntryPoint = "csm{m.group(2)}", '
                    f'CallingConvention = global::System.Runtime.InteropServices.CallingConvention.Cdecl)]{m.group(1)}'
                ),
                ccd_src,
            )
            if 'DllImportAttribute("待验证")' in ccd_new:
                _PATCH_WARNINGS.append("CubismCoreDll.cs: unresolved DllImportAttribute(\"待验证\") remained")
            elif not dry_run:
                ccd_cs.write_text(ccd_new, encoding="utf-8")
                print("  [PATCH] CubismCoreDll.cs (fixed 35 Live2DCubismCore P/Invoke EntryPoints)")
        elif 'EntryPoint = "csmGetVersion"' in ccd_src:
            print("  [OK]    CubismCoreDll.cs (already patched)")
        else:
            _PATCH_WARNINGS.append("CubismCoreDll.cs: unexpected DllImport state")

    cl_cs = scripts / "Assembly-CSharp" / "Live2D.Cubism.Core" / "CubismLogging.cs"
    if cl_cs.is_file():
        patch_file(
            cl_cs,
            [(
                "csmSetLogFunction(global::System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(LogDelegate));",
                "try { csmSetLogFunction(global::System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(LogDelegate)); } catch (global::System.DllNotFoundException) {}",
            )],
            dry_run,
            "CubismLogging.cs",
        )

    # 23. Bypass unrecovered MasterDataManager singleton check inside Live2D Masking scripts
    for mask_fn in ("CubismMaskController.cs", "CubismMaskTexture.cs"):
        mf = scripts / "Assembly-CSharp" / "Live2D.Cubism.Rendering.Masking" / mask_fn
        if mf.is_file():
            patch_file(
                mf,
                [(
                    "if (global::CP.SingletonMonoBehaviour<global::Sekai.MasterDataManager>.ExistsInstance)",
                    "if (false && global::CP.SingletonMonoBehaviour<global::Sekai.MasterDataManager>.ExistsInstance)",
                )],
                dry_run,
                mask_fn,
            )

    # 24. Guard WordingManager lookup inside CustomTextMesh so official UI prefabs instantiate offline
    ctm_cs = scripts / "Assembly-CSharp" / "Sekai.UI" / "CustomTextMesh.cs"
    if ctm_cs.is_file():
        patch_file(
            ctm_cs,
            [(
                "string format = global::Sekai.WordingManager.Get(wordingKey);",
                "string format = wordingKey; try { format = global::Sekai.WordingManager.Get(wordingKey); } catch { return; }",
            )],
            dry_run,
            "CustomTextMesh.cs",
        )

    # 25. Fix Live2D Cubism mask RT viewport & OpenGLCore/URP clip-pos inside CubismMaskTexture + shaders
    cmt_cs = scripts / "Assembly-CSharp" / "Live2D.Cubism.Rendering.Masking" / "CubismMaskTexture.cs"
    if cmt_cs.is_file():
        patch_file(
            cmt_cs,
            [(
                "buffer.SetRenderTarget(_renderTexture);\n\t\t\tbuffer.ClearRenderTarget(clearDepth: false, clearColor: true, default);",
                "buffer.SetRenderTarget(_renderTexture);\n\t\t\tbuffer.SetViewport(new global::UnityEngine.Rect(0f, 0f, _renderTexture.width, _renderTexture.height));\n\t\t\tbuffer.ClearRenderTarget(clearDepth: false, clearColor: true, default);",
            )],
            dry_run,
            "CubismMaskTexture.cs (SetViewport)",
        )

    cubism_shaders = scripts.parent / "Resources" / "live2d" / "cubism" / "shaders"
    cginc = cubism_shaders / "CubismCG.cginc"
    if cginc.is_file():
        patch_file(
            cginc,
            [(
                "    result *= 2;\n    result.xy = float2(result.x, (result.y * _ProjectionParams.x));\n    result.xy -= float2(1, _ProjectionParams.x);\n\n\n    return float4(result.xy, 1, 1);",
                "    result *= 2.0;\n#if UNITY_UV_STARTS_AT_TOP\n    float flipY = -1.0;\n#else\n    float flipY = 1.0;\n#endif\n    result.xy = float2(result.x, result.y * flipY);\n    result.xy -= float2(1.0, flipY);\n\n    return float4(result.xy, 0.0, 1.0);",
            )],
            dry_run,
            "CubismCG.cginc (URP/GLCore mask clip-pos)",
        )
    mask_sh = cubism_shaders / "mask.shader"
    if mask_sh.is_file():
        patch_file(
            mask_sh,
            [(
                "        LOD      100\n        ZWrite   Off\n        Lighting Off\n        Cull     [_Cull]\n        Blend    One One",
                "        LOD      100\n        ZWrite   Off\n        ZTest    Always\n        Lighting Off\n        Cull     Off\n        Blend    One One",
            )],
            dry_run,
            "mask.shader (ZTest Always + Cull Off)",
        )

    # 26. Implement UiEffectObjectPool & UiEffectListPool stubs so GradientAlpha renders NameBackground & ScenarioTelop
    ui_obj_pool = scripts / "Assembly-CSharp" / "UiEffect" / "UiEffectObjectPool.cs"
    if ui_obj_pool.is_file():
        obj_src = ui_obj_pool.read_text(encoding="utf-8", errors="replace")
        if "throw null;" in obj_src:
            if not dry_run:
                ui_obj_pool.write_text(
                    "using System.Collections.Generic;\n"
                    "using UnityEngine.Events;\n\n"
                    "namespace UiEffect\n"
                    "{\n"
                    "\tpublic class UiEffectObjectPool<T> where T : new()\n"
                    "\t{\n"
                    "\t\tprivate readonly Stack<T> m_Stack = new Stack<T>();\n"
                    "\t\tprivate readonly UnityAction<T> m_ActionOnGet;\n"
                    "\t\tprivate readonly UnityAction<T> m_ActionOnRelease;\n\n"
                    "\t\tpublic int countAll { get; private set; }\n"
                    "\t\tpublic int countActive => countAll - countInactive;\n"
                    "\t\tpublic int countInactive => m_Stack.Count;\n\n"
                    "\t\tpublic UiEffectObjectPool(UnityAction<T> actionOnGet, UnityAction<T> actionOnRelease)\n"
                    "\t\t{\n"
                    "\t\t\tm_ActionOnGet = actionOnGet;\n"
                    "\t\t\tm_ActionOnRelease = actionOnRelease;\n"
                    "\t\t}\n\n"
                    "\t\tpublic T Get()\n"
                    "\t\t{\n"
                    "\t\t\tT element;\n"
                    "\t\t\tif (m_Stack.Count == 0)\n"
                    "\t\t\t{\n"
                    "\t\t\t\telement = new T();\n"
                    "\t\t\t\tcountAll++;\n"
                    "\t\t\t}\n"
                    "\t\t\telse\n"
                    "\t\t\t{\n"
                    "\t\t\t\telement = m_Stack.Pop();\n"
                    "\t\t\t}\n"
                    "\t\t\tm_ActionOnGet?.Invoke(element);\n"
                    "\t\t\treturn element;\n"
                    "\t\t}\n\n"
                    "\t\tpublic void Release(T element)\n"
                    "\t\t{\n"
                    "\t\t\tm_ActionOnRelease?.Invoke(element);\n"
                    "\t\t\tm_Stack.Push(element);\n"
                    "\t\t}\n"
                    "\t}\n"
                    "}\n",
                    encoding="utf-8",
                )
            print("  [patch] UiEffectObjectPool.cs (implemented pool)")
        else:
            print("  [ok] UiEffectObjectPool.cs (already patched)")

    ui_list_pool = scripts / "Assembly-CSharp" / "UiEffect" / "UiEffectListPool.cs"
    if ui_list_pool.is_file():
        list_src = ui_list_pool.read_text(encoding="utf-8", errors="replace")
        if "throw null;" in list_src:
            if not dry_run:
                ui_list_pool.write_text(
                    "using System.Collections.Generic;\n\n"
                    "namespace UiEffect\n"
                    "{\n"
                    "\tpublic static class UiEffectListPool<T>\n"
                    "\t{\n"
                    "\t\tprivate static readonly UiEffectObjectPool<List<T>> s_ListPool = new UiEffectObjectPool<List<T>>(null, l => l.Clear());\n\n"
                    "\t\tpublic static List<T> Get() => s_ListPool.Get();\n\n"
                    "\t\tpublic static void Release(List<T> toRelease)\n"
                    "\t\t{\n"
                    "\t\t\tif (toRelease != null) s_ListPool.Release(toRelease);\n"
                    "\t\t}\n"
                    "\t}\n"
                    "}\n",
                    encoding="utf-8",
                )
            print("  [patch] UiEffectListPool.cs (implemented list pool)")
        else:
            print("  [ok] UiEffectListPool.cs (already patched)")

    # 27. Implement remaining Live2D CubismSortingModeExtensionMethods & CharacterScenarioData constructor stubs
    csm_ext = scripts / "Assembly-CSharp" / "Live2D.Cubism.Rendering" / "CubismSortingModeExtensionMethods.cs"
    if csm_ext.is_file():
        csm_src = csm_ext.read_text(encoding="utf-8", errors="replace")
        if "throw null;" in csm_src:
            if not dry_run:
                csm_ext.write_text(
                    "namespace Live2D.Cubism.Rendering\n"
                    "{\n"
                    "\tpublic static class CubismSortingModeExtensionMethods\n"
                    "\t{\n"
                    "\t\tpublic static bool SortByDepth(this CubismSortingMode self)\n"
                    "\t\t{\n"
                    "\t\t\treturn self == CubismSortingMode.BackToFrontZ || self == CubismSortingMode.FrontToBackZ;\n"
                    "\t\t}\n\n"
                    "\t\tpublic static bool SortByOrder(this CubismSortingMode self)\n"
                    "\t\t{\n"
                    "\t\t\treturn self == CubismSortingMode.BackToFrontOrder || self == CubismSortingMode.FrontToBackOrder;\n"
                    "\t\t}\n"
                    "\t}\n"
                    "}\n",
                    encoding="utf-8",
                )
            print("  [patch] CubismSortingModeExtensionMethods.cs")
        else:
            print("  [ok] CubismSortingModeExtensionMethods.cs (already patched)")

    csd_cs = scripts / "Assembly-CSharp" / "Sekai" / "CharacterScenarioData.cs"
    if csd_cs.is_file():
        patch_file(
            csd_cs,
            [(
                "public CharacterScenarioData()\n\t\t{\n\t\t\tthrow null;\n\t\t}",
                "public CharacterScenarioData() { }",
            )],
            dry_run,
            "CharacterScenarioData.cs",
        )

    if _PATCH_WARNINGS:
        print(f"Done with {len(_PATCH_WARNINGS)} patch warning(s):")
        for w in _PATCH_WARNINGS:
            print(f"  - {w}")
        return 1 if args.strict else 0
    print("Done (all patches verified).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
