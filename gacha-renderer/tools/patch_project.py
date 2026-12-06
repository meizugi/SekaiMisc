#!/usr/bin/env python3
"""
Apply idempotent Unity compilation and runtime compatibility patches to a user's
ReSekai-reconstructed Unity project and install GachaViewer + BuildGachaViewerScene.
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
        public static float tanf(float x) => (float)Math.Tan(x);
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


def patch_file(path: Path, replacements: list[tuple[str, str]], dry_run: bool, label: str) -> bool:
    if not path.is_file():
        print(f"  [skip] missing {label}: {path}")
        return False
    original = path.read_text(encoding="utf-8", errors="replace")
    updated = original
    for old, new in replacements:
        if old in updated:
            updated = updated.replace(old, new)
    if updated != original:
        print(f"  [patch] {label}")
        write_text(path, updated, dry_run)
        return True
    print(f"  [ok] {label} (already patched)")
    return False


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Patch a ReSekai Unity project and install the standalone GachaViewer scripts."
    )
    parser.add_argument(
        "--project",
        type=Path,
        required=True,
        help="Path to the user's ReSekai-generated Unity project root (contains Assets/).",
    )
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Report planned changes without modifying any files.",
    )
    args = parser.parse_args()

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

    # 1. Install GachaViewer.cs and BuildGachaViewerScene.cs
    for rel in (Path("GachaViewer.cs"), Path("Editor/BuildGachaViewerScene.cs")):
        src = unity_src / rel
        dst = assets / rel
        if not src.is_file():
            print(f"ERROR: Missing template script: {src}", file=sys.stderr)
            return 2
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
            print("  [ok] ThirdParty.SpringBone.asmdef (already references CP.Common.Math)")

    # 4. Change `public static class NativeImports` -> `internal static class NativeImports` to avoid CS0433
    ni_count = 0
    for ni in scripts.rglob("NativeImports.cs"):
        txt = ni.read_text(encoding="utf-8", errors="replace")
        if "public static class NativeImports" in txt:
            ni_count += 1
            write_text(ni, txt.replace("public static class NativeImports", "internal static class NativeImports"), dry_run)
    print(f"  [{'patch' if ni_count else 'ok'}] NativeImports visibility fixed in {ni_count} file(s)")

    acs_ni = scripts / "Assembly-CSharp" / "ReSekai.Decompiler" / "NativeImports.cs"
    if not acs_ni.is_file():
        print("  [create] Assembly-CSharp/ReSekai.Decompiler/NativeImports.cs")
        write_text(acs_ni, NATIVE_IMPORTS_CS, dry_run)
    else:
        print("  [ok] Assembly-CSharp/ReSekai.Decompiler/NativeImports.cs (exists)")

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

    # 7. Patch SekaiCameraAspect.cs CalculateVerticalFov to avoid stubbed Screen/Aspect exceptions in batchmode
    cam_aspect = scripts / "Assembly-CSharp" / "Sekai.Core" / "SekaiCameraAspect.cs"
    if cam_aspect.is_file():
        txt = cam_aspect.read_text(encoding="utf-8", errors="replace")
        new_txt = re.sub(
            r"public static float CalculateVerticalFov\(float currentFov\)\s*\{[^}]*\}",
            "public static float CalculateVerticalFov(float currentFov)\n\t\t{\n\t\t\treturn currentFov;\n\t\t}",
            txt,
            flags=re.S,
        )
        new_txt = re.sub(
            r"public static float CalculateInvertVerticalFov\(float currentFov\)\s*\{[^}]*\}",
            "public static float CalculateInvertVerticalFov(float currentFov)\n\t\t{\n\t\t\treturn currentFov;\n\t\t}",
            new_txt,
            flags=re.S,
        )
        if new_txt != txt:
            print("  [patch] SekaiCameraAspect.cs (direct vertical FOV passthrough)")
            write_text(cam_aspect, new_txt, dry_run)
        else:
            print("  [ok] SekaiCameraAspect.cs")

    # 8. Patch CharacterModel.cs stubs/null guards so CharacterModel.Setup() completes cleanly offline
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
                "\t\t\tSetupEyeMaterialController();",
                "\t\t\ttry { SetupEyeMaterialController(); } catch { }",
            ),
        ],
        dry_run,
        "CharacterModel.cs",
    )

    # 9. Implement Sekai.Extensions.TransformExtensions.FindDeep
    tr_ext = scripts / "Assembly-CSharp" / "Sekai.Extensions" / "TransformExtensions.cs"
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
        "TransformExtensions.cs",
    )

    # 10. Implement Sekai.Extensions.CollectionExtensions.IsNullOrEmpty and ForEach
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

    print("Done.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
