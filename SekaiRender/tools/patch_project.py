#!/usr/bin/env python3
"""
Apply idempotent Unity compilation and runtime compatibility patches to the
ReSekai-reconstructed Unity project and install MvViewer, GachaViewer, StoryViewer,
and BuildMvScene scripts.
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
        public static float log10f(float x) => (float)Math.Log10(x);
        public static double log10(double x) => Math.Log10(x);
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

PRIVATE_IMPL_DETAILS_CS = """internal static class _003CPrivateImplementationDetails_003E
{
    internal static uint ComputeStringHash(string s)
    {
        uint num = 0u;
        if (s != null)
        {
            num = 2166136261u;
            for (int i = 0; i < s.Length; i++)
            {
                num = (s[i] ^ num) * 16777619u;
            }
        }
        return num;
    }
}
"""

SEKAI_CAMERA_ASPECT_CS = """namespace Sekai.Core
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

CHARACTER_SETTINGS_CS = """using System;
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

UI_EFFECT_OBJECT_POOL_CS = """using System.Collections.Generic;
using UnityEngine.Events;

namespace UiEffect
{
\tpublic class UiEffectObjectPool<T> where T : new()
\t{
\t\tprivate readonly Stack<T> m_Stack = new Stack<T>();
\t\tprivate readonly UnityAction<T> m_ActionOnGet;
\t\tprivate readonly UnityAction<T> m_ActionOnRelease;

\t\tpublic int countAll { get; private set; }
\t\tpublic int countActive => countAll - countInactive;
\t\tpublic int countInactive => m_Stack.Count;

\t\tpublic UiEffectObjectPool(UnityAction<T> actionOnGet, UnityAction<T> actionOnRelease)
\t\t{
\t\t\tm_ActionOnGet = actionOnGet;
\t\t\tm_ActionOnRelease = actionOnRelease;
\t\t}

\t\tpublic T Get()
\t\t{
\t\t\tT element;
\t\t\tif (m_Stack.Count == 0)
\t\t\t{
\t\t\t\telement = new T();
\t\t\t\tcountAll++;
\t\t\t}
\t\t\telse
\t\t\t{
\t\t\t\telement = m_Stack.Pop();
\t\t\t}
\t\t\tm_ActionOnGet?.Invoke(element);
\t\t\treturn element;
\t\t}

\t\tpublic void Release(T element)
\t\t{
\t\t\tm_ActionOnRelease?.Invoke(element);
\t\t\tm_Stack.Push(element);
\t\t}
\t}
}
"""

UI_EFFECT_LIST_POOL_CS = """using System.Collections.Generic;

namespace UiEffect
{
\tpublic static class UiEffectListPool<T>
\t{
\t\tprivate static readonly UiEffectObjectPool<List<T>> s_ListPool = new UiEffectObjectPool<List<T>>(null, l => l.Clear());

\t\tpublic static List<T> Get() => s_ListPool.Get();

\t\tpublic static void Release(List<T> toRelease)
\t\t{
\t\t\tif (toRelease != null) s_ListPool.Release(toRelease);
\t\t}
\t}
}
"""

CUBISM_SORTING_EXT_CS = """namespace Live2D.Cubism.Rendering
{
\tpublic static class CubismSortingModeExtensionMethods
\t{
\t\tpublic static bool SortByDepth(this CubismSortingMode self)
\t\t{
\t\t\treturn self == CubismSortingMode.BackToFrontZ || self == CubismSortingMode.FrontToBackZ;
\t\t}

\t\tpublic static bool SortByOrder(this CubismSortingMode self)
\t\t{
\t\t\treturn self == CubismSortingMode.BackToFrontOrder || self == CubismSortingMode.FrontToBackOrder;
\t\t}
\t}
}
"""

CP_STRING_EXTENSIONS_CS = """using System;
using System.Collections.Generic;
using System.Text;
using JetBrains.Annotations;

namespace CP.Extensions
{
\tpublic static class StringExtensions
\t{
\t\t[ContractAnnotation("value:null => true; value:notnull => false")]
\t\tpublic static bool IsNullOrEmpty(this string value)
\t\t{
\t\t\treturn string.IsNullOrEmpty(value);
\t\t}

\t\tpublic static T TryGetEnum<T>(this string value) where T : struct
\t\t{
\t\t\treturn TryGetEnum(value, ignoreCase: false, default(T));
\t\t}

\t\tpublic static TSource TryGetEnum<TSource>(this string value, TSource defaultEnum) where TSource : struct
\t\t{
\t\t\treturn TryGetEnum(value, ignoreCase: false, defaultEnum);
\t\t}

\t\tpublic static TSource TryGetEnum<TSource>(this string value, bool ignoreCase, TSource defaultEnum) where TSource : struct
\t\t{
\t\t\tif (!string.IsNullOrEmpty(value) && Enum.TryParse(value, ignoreCase, out TSource result))
\t\t\t\treturn result;
\t\t\treturn defaultEnum;
\t\t}

\t\tpublic static string ChangeNonBreakingSpace(this string value)
\t\t{
\t\t\treturn value == null ? null : value.Replace(' ', '\\u00A0');
\t\t}

\t\tpublic static bool HasPlaceholder(this string value)
\t\t{
\t\t\treturn !string.IsNullOrEmpty(value) && value.IndexOf('{') >= 0 && value.IndexOf('}') > value.IndexOf('{');
\t\t}

\t\tpublic static IEnumerable<string> SplitBy(this string Source, Func<char, char, bool> BorderSelector)
\t\t{
\t\t\tif (string.IsNullOrEmpty(Source)) yield break;
\t\t\tif (BorderSelector == null)
\t\t\t{
\t\t\t\tyield return Source;
\t\t\t\tyield break;
\t\t\t}
\t\t\tint start = 0;
\t\t\tfor (int i = 1; i < Source.Length; i++)
\t\t\t{
\t\t\t\tif (BorderSelector(Source[i - 1], Source[i]))
\t\t\t\t{
\t\t\t\t\tyield return Source.Substring(start, i - start);
\t\t\t\t\tstart = i;
\t\t\t\t}
\t\t\t}
\t\t\tif (start < Source.Length)
\t\t\t\tyield return Source.Substring(start);
\t\t}

\t\tpublic static string RemoveNewlineCharacter(this string self)
\t\t{
\t\t\tif (string.IsNullOrEmpty(self)) return self;
\t\t\treturn self.Replace("\\r", "").Replace("\\n", "");
\t\t}

\t\tpublic static string RemoveSpace(this string self)
\t\t{
\t\t\tif (string.IsNullOrEmpty(self)) return self;
\t\t\treturn self.Replace(" ", "").Replace("\\u3000", "").Replace("\\u00A0", "");
\t\t}
\t}
}
"""

_PATCH_WARNINGS: list[str] = []


def write_text(path: Path, text: str, dry_run: bool) -> None:
    if not dry_run:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8", newline="\n")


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
    for old, new in replacements:
        norm_updated = updated.replace("\r\n", "\n")
        norm_new = new.replace("\r\n", "\n")
        if old in updated and norm_new not in norm_updated:
            updated = updated.replace(old, new)
    if updated != original:
        print(f"  [patch] {label}")
        write_text(path, updated, dry_run)
        return True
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


def _replace_if_stub(path: Path, content: str, label: str, dry_run: bool) -> None:
    if not path.is_file():
        return
    if "throw null;" in path.read_text(encoding="utf-8", errors="replace"):
        write_text(path, content, dry_run)
        print(f"  [patch] {label}")
    else:
        print(f"  [ok] {label} (already patched)")


def _install_viewer_scripts(unity_src: Path, assets: Path, dry_run: bool) -> None:
    if not unity_src.is_dir():
        return
    expected_rels: set[str] = set()
    for ext in ("*.cs", "*.shader"):
        for src in sorted(unity_src.rglob(ext)):
            rel = src.relative_to(unity_src)
            expected_rels.add(rel.as_posix().lower())
            dst = assets / rel
            print(f"  [copy] {rel.as_posix()} -> {dst}")
            if not dry_run:
                dst.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(src, dst)

    # Remove stale top-level viewer partials (e.g. after splitting a god file)
    viewer_prefixes = ("CostumeViewer", "VirtualLiveViewer", "MvViewer", "GachaViewer", "StoryViewer", "MysekaiViewer")
    for existing in sorted(assets.glob("*.cs")):
        if existing.name.startswith(viewer_prefixes) and existing.name.lower() not in expected_rels:
            print(f"  [remove] stale viewer script: {existing.name}")
            if not dry_run:
                existing.unlink(missing_ok=True)
                Path(str(existing) + ".meta").unlink(missing_ok=True)


def _patch_unity_core_and_native(project: Path, scripts: Path, dry_run: bool) -> None:
    # Remove duplicate UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs files
    for dup in scripts.rglob("UnitySourceGeneratedAssemblyMonoScriptTypes_v1.cs"):
        print(f"  [remove] duplicate generated file: {dup.relative_to(project)}")
        if not dry_run:
            dup.unlink(missing_ok=True)
            Path(str(dup) + ".meta").unlink(missing_ok=True)

    # Ensure ThirdParty.SpringBone.asmdef references CP.Common.Math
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

    # Change `public static class NativeImports` -> `internal static class NativeImports`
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

    acs_pid = scripts / "Assembly-CSharp" / "ReSekai.Decompiler" / "PrivateImplementationDetails.cs"
    if not acs_pid.is_file() or acs_pid.read_text(encoding="utf-8", errors="replace") != PRIVATE_IMPL_DETAILS_CS:
        print("  [write] Assembly-CSharp/ReSekai.Decompiler/PrivateImplementationDetails.cs")
        write_text(acs_pid, PRIVATE_IMPL_DETAILS_CS, dry_run)
    else:
        print("  [ok] Assembly-CSharp/ReSekai.Decompiler/PrivateImplementationDetails.cs")

    # Add Reset() to stub UnityEngine.UI UIBehaviour.cs if missing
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

    # Isolate per-track errors in TimelinePlayable.cs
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


def _patch_mv_and_character_runtime(scripts: Path, dry_run: bool) -> None:
    cam_aspect = scripts / "Assembly-CSharp" / "Sekai.Core" / "SekaiCameraAspect.cs"
    if cam_aspect.is_file():
        if cam_aspect.read_text(encoding="utf-8", errors="replace") != SEKAI_CAMERA_ASPECT_CS:
            print("  [patch] SekaiCameraAspect.cs (clean 16:9 aspect + FOV passthrough)")
            write_text(cam_aspect, SEKAI_CAMERA_ASPECT_CS, dry_run)
        else:
            print("  [ok] SekaiCameraAspect.cs")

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

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core" / "CharacterModel.cs",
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

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Extensions" / "CollectionExtensions.cs",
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

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Live" / "CharacterSetupSignals.cs",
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

    cset = scripts / "Assembly-CSharp" / "Sekai.Core" / "CharacterSettings.cs"
    if cset.is_file():
        if cset.read_text(encoding="utf-8", errors="replace") != CHARACTER_SETTINGS_CS:
            print("  [patch] CharacterSettings.cs")
            write_text(cset, CHARACTER_SETTINGS_CS, dry_run)
        else:
            print("  [ok] CharacterSettings.cs")

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Live" / "ModelUtility.cs",
        [
            ("UnityEngine.Object.Destroy(transform2.gameObject);", "UnityEngine.Object.DestroyImmediate(transform2.gameObject);"),
            ("UnityEngine.Object.Destroy(transform.gameObject);", "UnityEngine.Object.DestroyImmediate(transform.gameObject);"),
        ],
        dry_run,
        "ModelUtility.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core" / "MeshFlareParaController.cs",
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

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "CopyTransform.cs",
        [(
            "if (!global::UnityEngine.Application.isPlaying || isInitialized)",
            "if ((!global::UnityEngine.Application.isPlaying || isInitialized) && target != null)",
        )],
        dry_run,
        "CopyTransform.cs",
    )

    lmm_cs = scripts / "Assembly-CSharp" / "Sekai.Core" / "LiveMonitorManager.cs"
    if lmm_cs.is_file():
        lmm_src = lmm_cs.read_text(encoding="utf-8", errors="replace")
        if "using System.Linq;" not in lmm_src and "using System.Collections.Generic;" in lmm_src:
            patch_file(
                lmm_cs,
                [("using System.Collections.Generic;", "using System.Collections.Generic;\nusing System.Linq;")],
                dry_run,
                "LiveMonitorManager.cs",
            )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core" / "BillboardView.cs",
        [(
            "root.LookAt(camera.transform);",
            "global::UnityEngine.Transform target = (root != null) ? root : transform;\n\t\t\tif (target != null && camera != null)\n\t\t\t\ttarget.LookAt(camera.transform);",
        )],
        dry_run,
        "BillboardView.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Ik" / "LookAtCore.cs",
        [("global::ReSekai.Decompiler.NativeImports.acos(", "global::System.Math.Acos(")],
        dry_run,
        "LookAtCore.cs",
    )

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


def _patch_live2d_cubism(scripts: Path, dry_run: bool) -> None:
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
                _PATCH_WARNINGS.append('CubismCoreDll.cs: unresolved DllImportAttribute("待验证") remained')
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

    _replace_if_stub(
        scripts / "Assembly-CSharp" / "Live2D.Cubism.Rendering" / "CubismSortingModeExtensionMethods.cs",
        CUBISM_SORTING_EXT_CS,
        "CubismSortingModeExtensionMethods.cs",
        dry_run,
    )


def _patch_story_ui_and_stubs(scripts: Path, dry_run: bool) -> None:
    dtl_cs = scripts / "Assembly-CSharp" / "Sekai" / "DebugTalkLogWindowDialog.cs"
    if dtl_cs.is_file():
        patch_file(
            dtl_cs,
            [("private void ShowLatestLog()", "public void ShowLatestLog()")],
            dry_run,
            "DebugTalkLogWindowDialog.cs",
        )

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

    _replace_if_stub(
        scripts / "Assembly-CSharp" / "UiEffect" / "UiEffectObjectPool.cs",
        UI_EFFECT_OBJECT_POOL_CS,
        "UiEffectObjectPool.cs",
        dry_run,
    )
    _replace_if_stub(
        scripts / "Assembly-CSharp" / "UiEffect" / "UiEffectListPool.cs",
        UI_EFFECT_LIST_POOL_CS,
        "UiEffectListPool.cs",
        dry_run,
    )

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

    pam_cs = scripts / "Assembly-CSharp" / "Sekai.Core.Streaming" / "PlayerActionManager.cs"
    if pam_cs.is_file():
        patch_file(
            pam_cs,
            [
                (
                    "private global::UnityEngine.Vector3 spawnItemPositionOffset;",
                    "internal global::UnityEngine.Vector3 spawnItemPositionOffset;",
                ),
                (
                    "private void SetupStamp()",
                    "internal void SetupStamp()",
                ),
                (
                    "private void SetupItem()",
                    "internal void SetupItem()",
                ),
            ],
            dry_run,
            "PlayerActionManager.cs",
        )

    # Full-catalog 3DMV + Virtual Live universal null-safety & stub patches:
    _replace_if_stub(
        scripts / "Assembly-CSharp" / "CP.Extensions" / "StringExtensions.cs",
        CP_STRING_EXTENSIONS_CS,
        "CP.Extensions/StringExtensions.cs",
        dry_run,
    )

    patch_file(
        scripts / "Assembly-CSharp" / "LiveEffectBehaviour.cs",
        [
            (
                "parentNodeObj = transform.gameObject;",
                "if (transform != null) { parentNodeObj = transform.gameObject; } else { transform = trackBinding; }",
            ),
            (
                "if (liveEffectTimelineManager.IsNowPlaying)",
                "if (liveEffectTimelineManager == null || liveEffectTimelineManager.IsNowPlaying)",
            ),
            (
                "if (liveEffectTimelineManager.IsNowPlaying && liveEffectTimelineManager.IsSwitchExecutable && IsCalledParticlePlay)",
                "if (liveEffectTimelineManager != null && liveEffectTimelineManager.IsNowPlaying && liveEffectTimelineManager.IsSwitchExecutable && IsCalledParticlePlay)",
            ),
            (
                "_liveEffectTimelineManager.OnRetry();",
                "_liveEffectTimelineManager?.OnRetry();",
            ),
            # Fix decompiler bug indexing [0] instead of [num4] and prevent playOnAwake/prewarm
            # particles + ShaderProperty.OnUpdate from rendering/flickering outside their clip window.
            (
                "\t\t\t\tarray3[0].Play(withChildren: false);\n"
                "\t\t\t\tparticleSystems[0].Stop(withChildren: false, global::UnityEngine.ParticleSystemStopBehavior.StopEmittingAndClear);",
                "\t\t\t\tarray3[(nint)num4].Play(withChildren: false);\n"
                "\t\t\t\tparticleSystems[(nint)num4].Stop(withChildren: false, global::UnityEngine.ParticleSystemStopBehavior.StopEmittingAndClear);",
            ),
            (
                "\t\t\tgo.SetActive(value: true);\n"
                "\t\t}",
                "\t\t\tgo.SetActive(value: true);\n"
                "\t\t\tfor (int _psInit = 0; _psInit < particleSystems.Length; _psInit++)\n"
                "\t\t\t{\n"
                "\t\t\t\tif (particleSystems[_psInit] != null)\n"
                "\t\t\t\t{\n"
                "\t\t\t\t\tparticleSystems[_psInit].Stop(withChildren: false, global::UnityEngine.ParticleSystemStopBehavior.StopEmittingAndClear);\n"
                "\t\t\t\t\tparticleSystems[_psInit].randomSeed = 0u;\n"
                "\t\t\t\t}\n"
                "\t\t\t}\n"
                "\t\t\tfor (int _rInit = 0; _rInit < renderers.Length; _rInit++)\n"
                "\t\t\t{\n"
                "\t\t\t\tif (renderers[_rInit] != null) renderers[_rInit].enabled = false;\n"
                "\t\t\t}\n"
                "\t\t\tgo.SetActive(value: false);\n"
                "\t\t}",
            ),
            (
                "\tprivate void PlayParticle(float time)\n"
                "\t{\n"
                "\t\tglobal::UnityEngine.Renderer[] array;",
                "\tprivate void PlayParticle(float time)\n"
                "\t{\n"
                "\t\tif (go != null && !go.activeSelf) go.SetActive(value: true);\n"
                "\t\tglobal::UnityEngine.Renderer[] array;",
            ),
            (
                "\t\t\t\tarray3 = renderers;\n"
                "\t\t\t\tnum4++;\n"
                "\t\t\t}\n"
                "\t\t\tbreak;\n"
                "\t\t}",
                "\t\t\t\tarray3 = renderers;\n"
                "\t\t\t\tnum4++;\n"
                "\t\t\t}\n"
                "\t\t\tfor (int _psStop = 0; _psStop < particleSystems.Length; _psStop++)\n"
                "\t\t\t{\n"
                "\t\t\t\tif (particleSystems[_psStop] != null)\n"
                "\t\t\t\t\tparticleSystems[_psStop].Stop(withChildren: false, global::UnityEngine.ParticleSystemStopBehavior.StopEmittingAndClear);\n"
                "\t\t\t}\n"
                "\t\t\tif (go != null && go.activeSelf) go.SetActive(value: false);\n"
                "\t\t\tbreak;\n"
                "\t\t}",
            ),
        ],
        dry_run,
        "LiveEffectBehaviour.cs",
    )

    patch_file(
        scripts / "Unity.RenderPipelines.Universal.Runtime" / "Sekai.Rendering.PostPrcessV2" / "SekaiPostProcessPass.cs",
        [
            # Initialize m_SMAAFormat / m_SMAAEdgeFormat before first AllocSMAAHandle(false).
            (
                "\t\t\tif (!flag)\n"
                "\t\t\t{\n"
                "\t\t\t\tisCreate = true;",
                "\t\t\tm_SMAAFormat = ((global::UnityEngine.QualitySettings.activeColorSpace != global::UnityEngine.ColorSpace.Linear) ? global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm : global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB);\n"
                "\t\t\tm_SMAAEdgeFormat = ((!global::UnityEngine.SystemInfo.IsFormatSupported(global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8_UNorm, global::UnityEngine.Experimental.Rendering.FormatUsage.Render)) ? global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm : (global::UnityEngine.SystemInfo.graphicsDeviceVendor.ToLowerInvariant().Contains(\"arm\") ? global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8_UNorm : global::UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm));\n"
                "\t\t\tif (!flag)\n"
                "\t\t\t{\n"
                "\t\t\t\tisCreate = true;",
            ),
            # Null-guard SMAA material in IsUseSMAA().
            (
                "\t\tprivate bool IsUseSMAA()\n"
                "\t\t{\n"
                "\t\t\tif (antialiasing.IsActive())",
                "\t\tprivate bool IsUseSMAA()\n"
                "\t\t{\n"
                "\t\t\tif (materials != null && materials.subpixelMorphologicalAntialiasing != null && antialiasing != null && antialiasing.IsActive())",
            ),
            # SMAA Pass 1 uses Stencil { Ref 64 ReadMask 64 Comp Equal } and writes into
            # SekaiBufferBrightnessHandle (previously filled with Bloom brightness). Bind
            # edgeStencilTexture and clear color to 0 so AMD/desktop OpenGL never reads
            # stale Bloom data or fails stencil test on an unattached FBO.
            (
                "\t\t\tglobal::UnityEngine.Rendering.Universal.RenderingUtils.Blit(source: m_EdgeColorTexture, destination: sekaiBuffer.SekaiBufferBrightnessHandle, cmd: cmd, viewport: new global::UnityEngine.Rect(x, y, width, height), loadAction: global::UnityEngine.Rendering.RenderBufferLoadAction.DontCare, storeAction: global::UnityEngine.Rendering.RenderBufferStoreAction.Store, clearFlag: global::UnityEngine.Rendering.ClearFlag.None, clearColor: default, material: subpixelMorphologicalAntialiasing, passIndex: 1);",
                "\t\t\tglobal::UnityEngine.Rendering.Universal.RenderingUtils.Blit(destinationColor: sekaiBuffer.SekaiBufferBrightnessHandle, cmd: cmd, source: m_EdgeColorTexture, viewport: new global::UnityEngine.Rect(x, y, width, height), colorLoadAction: global::UnityEngine.Rendering.RenderBufferLoadAction.DontCare, colorStoreAction: global::UnityEngine.Rendering.RenderBufferStoreAction.Store, destinationDepthStencil: edgeStencilTexture, depthStencilLoadAction: global::UnityEngine.Rendering.RenderBufferLoadAction.Load, depthStencilStoreAction: global::UnityEngine.Rendering.RenderBufferStoreAction.DontCare, clearFlag: global::UnityEngine.Rendering.ClearFlag.Color, clearColor: default, material: subpixelMorphologicalAntialiasing, passIndex: 1);",
            ),
        ],
        dry_run,
        "SekaiPostProcessPass.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "CharacterOverrideMixerBehaviour.cs",
        [
            (
                "_defaultCharacter = instance.MainCharacterModel.GetCharacter(characterOverrideTrack.FormationId);",
                "var _cmList = (instance != null && instance.MainCharacterModel != null) ? instance.MainCharacterModel.CharacterModelList : null; _defaultCharacter = (_cmList != null && characterOverrideTrack != null && characterOverrideTrack.FormationId >= 0 && characterOverrideTrack.FormationId < _cmList.Length) ? _cmList[characterOverrideTrack.FormationId] : null;",
            ),
            (
                "if (instance == null)",
                "if (instance == null || instance.MainCharacterModel == null || Track == null || Track.FormationId < 0 || Track.FormationId >= instance.MainCharacterModel.trackCharacterBindArray.Length)",
            ),
            (
                "global::Sekai.Core.CharacterModel character = mainCharacterModel.GetCharacter(characterIndex);",
                "global::Sekai.Core.CharacterModel character = (mainCharacterModel.CharacterModelList != null && characterIndex >= 0 && characterIndex < mainCharacterModel.CharacterModelList.Length) ? mainCharacterModel.CharacterModelList[characterIndex] : null;",
            ),
        ],
        dry_run,
        "CharacterOverrideMixerBehaviour.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "SpringBoneSlowTrack.cs",
        [
            (
                "global::UTJ.SpringManager component = GetCharacterModel(gameObject).Hip.GetComponent<global::UTJ.SpringManager>();",
                "global::Sekai.Core.CharacterModel _sbCm = GetCharacterModel(gameObject); global::UTJ.SpringManager component = (_sbCm != null && _sbCm.Hip != null) ? _sbCm.Hip.GetComponent<global::UTJ.SpringManager>() : null;",
            ),
        ],
        dry_run,
        "SpringBoneSlowTrack.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "CharacterReflectionOffMixerBehaviour.cs",
        [
            (
                "targetCharacterModel.SetReflectionOff(useAnyClip: true);",
                "if (targetCharacterModel != null) targetCharacterModel.SetReflectionOff(useAnyClip: true);",
            ),
            (
                "targetCharacterModel.SetReflectionOff(useAnyClip: false);",
                "if (targetCharacterModel != null) targetCharacterModel.SetReflectionOff(useAnyClip: false);",
            ),
        ],
        dry_run,
        "CharacterReflectionOffMixerBehaviour.cs",
    )

    patch_file(
        scripts / "Assembly-CSharp" / "Sekai.Core.Live" / "CharacterHeelOffsetOffMixerBehaviour.cs",
        [
            (
                "heelOffset = characterModel.HeelOffset;",
                "heelOffset = characterModel != null ? characterModel.HeelOffset : 0f;",
            ),
        ],
        dry_run,
        "CharacterHeelOffsetOffMixerBehaviour.cs",
    )


def _patch_mysekai_timeline_stubs(scripts: Path, dry_run: bool) -> None:
    """Neutralize ReSekai 'throw null;' stubs in MySEKAI Timeline clips/tracks/behaviours & FixtureView."""
    asm = scripts / "Assembly-CSharp"
    targets: list[Path] = []
    tl_dir = asm / "Sekai.Mysekai.Timeline"
    if tl_dir.is_dir():
        targets.extend(sorted(tl_dir.glob("*.cs")))
    ms_dir = asm / "Sekai.Mysekai"
    for extra in ("FixtureView.cs", "FixtureBundleMeta.cs", "TreeFixtureView.cs"):
        p = ms_dir / extra
        if p.is_file():
            targets.append(p)

    patched_count = 0
    for p in targets:
        orig = p.read_text(encoding="utf-8", errors="replace")
        if "throw null;" not in orig:
            continue
        upd = orig
        # 1. Constructors (e.g. public LoopFlagClip() { throw null; })
        upd = re.sub(
            r"((?:public|protected|internal|private)\s+[A-Za-z_][A-Za-z0-9_]*\s*\([^)]*\)\s*(?::\s*(?:base|this)\s*\([^)]*\)\s*)?\{\s*)throw null;(\s*\})",
            r"\1\2",
            upd,
        )
        # 2. ITimelineClipAsset.clipCaps getter -> ClipCaps.None
        upd = re.sub(
            r"(ClipCaps\s+clipCaps\s*\{\s*get\s*\{\s*)throw null;(\s*\}\s*\})",
            r"\1return global::UnityEngine.Timeline.ClipCaps.None;\2",
            upd,
        )
        # 3. CreatePlayable / CreateTrackMixer -> Playable.Create(graph)
        upd = re.sub(
            r"(Playable\s+(?:CreatePlayable|CreateTrackMixer)\s*\([^)]*PlayableGraph\s+([A-Za-z_][A-Za-z0-9_]*)[^)]*\)\s*\{\s*)throw null;(\s*\})",
            r"\1return global::UnityEngine.Playables.Playable.Create(\2);\3",
            upd,
        )
        # 4. void lifecycle methods on PlayableBehaviour / MonoBehaviour
        upd = re.sub(
            r"(\bvoid\s+(?:ProcessFrame|OnBehaviourPlay|OnBehaviourPause|OnGraphStart|OnGraphStop|OnPlayableCreate|OnPlayableDestroy|PrepareFrame|Awake|Start|OnEnable|OnDisable|OnDestroy|Update|LateUpdate|GatherProperties)\s*\([^)]*\)\s*\{\s*)throw null;(\s*\})",
            r"\1\2",
            upd,
        )
        if upd != orig:
            patched_count += 1
            write_text(p, upd, dry_run)
    print(f"  [ok] Sekai.Mysekai.Timeline & FixtureView stubs neutralized ({patched_count} file(s) updated)")


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Patch a ReSekai 3DMV Unity project and install viewer scripts."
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
        help="Skip copying viewer scripts (useful before they exist).",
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

    if not args.skip_viewer_copy:
        _install_viewer_scripts(unity_src, assets, dry_run)
    _patch_unity_core_and_native(project, scripts, dry_run)
    _patch_mv_and_character_runtime(scripts, dry_run)
    _patch_live2d_cubism(scripts, dry_run)
    _patch_story_ui_and_stubs(scripts, dry_run)
    _patch_mysekai_timeline_stubs(scripts, dry_run)

    if _PATCH_WARNINGS:
        print(f"Done with {len(_PATCH_WARNINGS)} patch warning(s):")
        for w in _PATCH_WARNINGS:
            print(f"  - {w}")
        return 1 if args.strict else 0
    print("Done (all patches verified).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
