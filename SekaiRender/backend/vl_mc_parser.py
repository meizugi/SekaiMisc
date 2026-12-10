"""Pure UnityPy parsers for Virtual Live MC scenarios, MCTimelines, facial keys, and mv_data props."""

from __future__ import annotations

import warnings
from typing import Any

import UnityPy

from .config import BUNDLES_DIR, UNITY_FALLBACK_VERSION
from .vl_catalog import VirtualLiveCatalog

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")


def _fval(d: dict[str, Any] | None, key: str, default: float = 0.0) -> float:
    if not isinstance(d, dict):
        return default
    v = d.get(key)
    return float(v) if v is not None else default


def _expand_deps(roots: list[str], deps: dict[str, list[str]], sizes: dict[str, int]) -> list[str]:
    visited: set[str] = set()
    stack = [r for r in roots if r and r in sizes]
    while stack:
        cur = stack.pop()
        if cur in visited:
            continue
        visited.add(cur)
        for d in deps.get(cur) or []:
            if d in sizes and d not in visited:
                stack.append(d)
    return sorted(visited)


def _parse_mv_data_for_vl(mv_data_rel: str) -> dict[str, Any]:
    """Parse live_pv/mv_data/{mk} for stage decorations, override textures, prefabTypes, and music items."""
    out: dict[str, Any] = {
        "decoIds": [],
        "overrideTexture": False,
        "charSlots": [],
    }
    if not mv_data_rel:
        return out
    bp = BUNDLES_DIR / mv_data_rel
    if not bp.is_file():
        return out
    try:
        env = UnityPy.load(str(bp))
        for obj in env.objects:
            if obj.type.name != "MonoBehaviour":
                continue
            tree = obj.read_typetree()
            if "stageInfo" not in tree and "characterInfos" not in tree:
                continue
            si = tree.get("stageInfo") or {}
            out["overrideTexture"] = bool(si.get("overrideTexture"))
            decos = si.get("stageDecorationInfos") or []
            for d in decos:
                did = int(d.get("id") or 0)
                if did > 0:
                    out["decoIds"].append(did)
            for ci in tree.get("characterInfos") or []:
                if ci.get("isInsertCharacter"):
                    continue
                items = []
                for mi in ci.get("musicItemInfos") or []:
                    mid = int(mi.get("id") or 0)
                    if mid > 0:
                        items.append({
                            "id": mid,
                            "useNonDefaultShader": bool(mi.get("useNonDefaultShader")),
                        })
                out["charSlots"].append({
                    "prefabType": int(ci.get("prefabType") or 0),
                    "isHeelOffset": bool(ci.get("isHeelOffset")),
                    "musicItems": items,
                })
            break
    except Exception:
        pass
    return out


def _resolve_facial_bundle(facial_key: str, char_id: int, sizes: dict[str, int]) -> str:
    """Resolve classic ('smile_01') or modern ('01_normal_01') facial keys against abcache."""
    fk = (facial_key or "").strip()
    if not fk:
        return ""
    # 1. Exact match (modern MCTimeline usually uses e.g. '01_normal_01')
    cand = f"virtual_live/performer/facial/{fk}"
    if cand in sizes:
        return cand
    # 2. Prefixed with characterId (e.g. '21_smile_01')
    cand2 = f"virtual_live/performer/facial/{char_id:02d}_{fk}"
    if cand2 in sizes:
        return cand2
    # 3. Search fallback matching char prefix + suffix (e.g. 01_c_kime_smile_01)
    prefix = f"virtual_live/performer/facial/{char_id:02d}_"
    suffix = f"_{fk}"
    for k in sizes:
        if k.startswith(prefix) and k.endswith(suffix):
            return k
    # 4. Generic facial clip matching suffix
    for k in sizes:
        if k.startswith("virtual_live/performer/facial/") and (k.endswith(f"/{fk}") or k.endswith(suffix)):
            return k
    return ""


def _parse_mc_scenario(bundle_rel: str, catalog: VirtualLiveCatalog) -> dict[str, Any]:
    """Parse classic MasterOfCeremonyData into normalized deterministic MC events."""
    bp = BUNDLES_DIR / bundle_rel
    if not bp.is_file():
        return {"events": [], "duration": 10.0, "char3dIds": [], "motionKeys": [], "facialPairs": [], "bgmKeys": [], "seKeys": [], "stageObjectKeys": []}

    env = UnityPy.load(str(bp))
    tree: dict[str, Any] | None = None
    for obj in env.objects:
        if obj.type.name != "MonoBehaviour":
            continue
        try:
            t = obj.read_typetree()
            if "characterSpawnEvents" in t:
                tree = t
                break
        except Exception:
            pass
    if not tree:
        return {"events": [], "duration": 10.0, "char3dIds": [], "motionKeys": [], "facialPairs": [], "bgmKeys": [], "seKeys": [], "stageObjectKeys": []}

    events: list[dict[str, Any]] = []
    char3d_ids: set[int] = set()
    motion_keys: set[str] = set()
    facial_pairs: set[tuple[int, str]] = set()
    bgm_keys: set[str] = set()
    se_keys: set[str] = set()
    stage_object_keys: set[str] = set()
    max_t = 0.0

    def _rec_char(c3d_id: int) -> int:
        if c3d_id > 0:
            char3d_ids.add(c3d_id)
        return c3d_id

    for ev in tree.get("characterSpawnEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = float(ev.get("Duration") or 0.0)
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        mk = str(ev.get("MotionKey") or "")
        fk = str(ev.get("FaicialKey") or "")
        if mk:
            motion_keys.add(mk)
        if fk and c3d > 0:
            facial_pairs.add((c3d, fk))
        pos = ev.get("Position") or {}
        events.append({
            "kind": "spawn",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "x": _fval(pos, "x", 0.0),
            "y": _fval(pos, "y", 0.0),
            "z": _fval(pos, "z", -2.0),
            "rotY": _fval(ev, "RotationY", -180.0),
            "motionKey": mk,
            "facialKey": fk,
            "useFade": bool(ev.get("UseCharacterFade")),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("characterUnspawnEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = float(ev.get("Duration") or 0.0)
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        events.append({
            "kind": "unspawn",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "useFade": bool(ev.get("UseCharacterFade")),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("characterMoveEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = max(0.05, float(ev.get("Duration") or 0.5))
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        mk = str(ev.get("MotionKey") or "")
        mvk = str(ev.get("MoveKey") or "")
        fk = str(ev.get("FaicialKey") or "")
        if mk:
            motion_keys.add(mk)
        if mvk:
            motion_keys.add(mvk)
        if fk and c3d > 0:
            facial_pairs.add((c3d, fk))
        pos = ev.get("Position") or {}
        events.append({
            "kind": "move",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "x": _fval(pos, "x", 0.0),
            "y": _fval(pos, "y", 0.0),
            "z": _fval(pos, "z", -2.0),
            "rotY": _fval(ev, "RotationY", -180.0),
            "moveKey": mvk,
            "motionKey": mk,
            "facialKey": fk,
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("characterRotateEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = float(ev.get("Duration") or 0.3)
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        mk = str(ev.get("MotionKey") or "")
        fk = str(ev.get("FaicialKey") or "")
        if mk:
            motion_keys.add(mk)
        if fk and c3d > 0:
            facial_pairs.add((c3d, fk))
        events.append({
            "kind": "rotate",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "rotY": _fval(ev, "RotationY", -180.0),
            "motionKey": mk,
            "facialKey": fk,
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("characterMotionEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = float(ev.get("Duration") or 0.0)
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        mk = str(ev.get("MotionKey") or "")
        fk = str(ev.get("FaicialKey") or "")
        if mk:
            motion_keys.add(mk)
        if fk and c3d > 0:
            facial_pairs.add((c3d, fk))
        events.append({
            "kind": "motion",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "motionKey": mk,
            "facialKey": fk,
            "rotY": _fval(ev, "RotationY", 9999.0),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("characterTalkEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        dur = max(0.5, float(ev.get("Duration") or 2.5))
        c3d = _rec_char(int(ev.get("Character3dId") or 0))
        mk = str(ev.get("MotionKey") or "")
        fk = str(ev.get("FaicialKey") or "")
        if mk:
            motion_keys.add(mk)
        if fk and c3d > 0:
            facial_pairs.add((c3d, fk))
        vk = str(ev.get("VoiceKey") or "")
        serif = str(ev.get("Serif") or "").strip()
        events.append({
            "kind": "talk",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "voiceKey": vk,
            "serif": serif,
            "motionKey": mk,
            "facialKey": fk,
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("bgmEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        bk = str(ev.get("BgmKey") or ev.get("CueName") or ev.get("SoundKey") or "")
        if bk:
            bgm_keys.add(bk)
        events.append({
            "kind": "bgm",
            "time": t0,
            "duration": float(ev.get("Duration") or 0.0),
            "bgmKey": bk,
            "stop": bool(ev.get("IsStop")),
        })
        max_t = max(max_t, t0)

    for ev in tree.get("soundEvents") or []:
        t0 = float(ev.get("Time") or 0.0)
        sk = str(ev.get("SoundKey") or "")
        if sk:
            se_keys.add(sk)
        events.append({
            "kind": "se",
            "time": t0,
            "duration": float(ev.get("Duration") or 0.0),
            "seKey": sk,
        })
        max_t = max(max_t, t0)

    for ev in tree.get("screenFadeEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        dur = max(0.05, _fval(ev, "Duration", 0.5))
        col = ev.get("Color") or {}
        events.append({
            "kind": "fade",
            "time": t0,
            "duration": dur,
            "fadeStyle": "event",
            "fadeTransition": dur,
            "colorR": _fval(col, "r", 0.0),
            "colorG": _fval(col, "g", 0.0),
            "colorB": _fval(col, "b", 0.0),
            "colorA": _fval(col, "a", 0.0),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("stageObjectSpawnEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        dur = _fval(ev, "Duration", 0.0)
        okey = str(ev.get("ObjectKey") or "").strip()
        if not okey:
            continue
        stage_object_keys.add(okey)
        pos = ev.get("Position") or {}
        c3d = int(ev.get("Character3dId") or 0)
        events.append({
            "kind": "stage_object",
            "time": t0,
            "duration": dur,
            "char3dId": c3d,
            "charId": 0,
            "objectKey": okey,
            "x": _fval(pos, "x", 0.0),
            "y": _fval(pos, "y", 0.0),
            "z": _fval(pos, "z", 0.0),
            "rotY": _fval(ev, "Rotation", 0.0),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("lightEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        dur = max(0.0, _fval(ev, "Duration", 0.0))
        lcol = ev.get("LightColor") or {}
        rcol = ev.get("RimColor") or {}
        events.append({
            "kind": "light",
            "time": t0,
            "duration": dur,
            "lightTarget": int(ev.get("Target") or 0),
            "char3dId": int(ev.get("Character3dId") or 0),
            "intensity": _fval(ev, "Intensity", 1.0),
            "colorR": _fval(lcol, "r", 0.5),
            "colorG": _fval(lcol, "g", 0.5),
            "colorB": _fval(lcol, "b", 0.5),
            "colorA": _fval(lcol, "a", 1.0),
            "rimR": _fval(rcol, "r", 0.5),
            "rimG": _fval(rcol, "g", 0.5),
            "rimB": _fval(rcol, "b", 0.5),
        })
        max_t = max(max_t, t0 + dur)

    for ev in tree.get("startLookAtByPosEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        p = ev.get("pos") or {}
        events.append({
            "kind": "lookat",
            "time": t0,
            "duration": max(0.05, _fval(ev, "Duration", 0.0)),
            "char3dId": _rec_char(int(ev.get("Character3dId") or 0)),
            "lookAtType": 0,
            "x": _fval(p, "x", 0.0),
            "y": _fval(p, "y", 1.3),
            "z": _fval(p, "z", 0.0),
            "speedRate": max(0.2, _fval(ev, "speedRate", 1.0)),
            "continuous": True,
        })

    for ev in tree.get("startLookAtByAngleEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        ang = ev.get("angle") or {}
        events.append({
            "kind": "lookat",
            "time": t0,
            "duration": max(0.05, _fval(ev, "Duration", 0.0)),
            "char3dId": _rec_char(int(ev.get("Character3dId") or 0)),
            "lookAtType": 1,
            "angleX": _fval(ang, "x", 0.0),
            "angleY": _fval(ang, "y", 0.0),
            "speedRate": max(0.2, _fval(ev, "speedRate", 1.0)),
            "continuous": True,
        })

    for ev in tree.get("startLookAtByCharaEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        events.append({
            "kind": "lookat",
            "time": t0,
            "duration": max(0.05, _fval(ev, "Duration", 0.0)),
            "char3dId": _rec_char(int(ev.get("Character3dId") or 0)),
            "lookAtType": 2,
            "targetChar3dId": int(ev.get("targetCharacter3dId") or 0),
            "speedRate": max(0.2, _fval(ev, "speedRate", 1.0)),
            "continuous": True,
        })

    for ev in tree.get("startLookAtByPlayerEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        events.append({
            "kind": "lookat",
            "time": t0,
            "duration": max(0.05, _fval(ev, "Duration", 0.0)),
            "char3dId": _rec_char(int(ev.get("Character3dId") or 0)),
            "lookAtType": 3,
            "speedRate": max(0.2, _fval(ev, "speedRate", 1.0)),
            "continuous": True,
        })

    for ev in tree.get("stopLookAtEvents") or []:
        t0 = _fval(ev, "Time", 0.0)
        events.append({
            "kind": "lookat",
            "time": t0,
            "duration": 0.05,
            "char3dId": _rec_char(int(ev.get("Character3dId") or 0)),
            "lookAtType": -1,
            "speedRate": max(0.2, _fval(ev, "speedRate", 1.0)),
            "continuous": True,
        })

    events.sort(key=lambda e: (e["time"], 0 if e["kind"] in ("spawn", "stage_object") else 1))
    return {
        "events": events,
        "duration": max(4.0, max_t + 1.5),
        "char3dIds": sorted(char3d_ids),
        "motionKeys": sorted(motion_keys),
        "facialPairs": sorted(facial_pairs),
        "bgmKeys": sorted(bgm_keys),
        "seKeys": sorted(se_keys),
        "stageObjectKeys": sorted(stage_object_keys),
    }


def _parse_mc_timeline(bundle_rel: str, catalog: VirtualLiveCatalog) -> dict[str, Any]:
    """Parse modern MCTimeline TimelineAsset into the same normalized deterministic MC event schema."""
    bp = BUNDLES_DIR / bundle_rel
    if not bp.is_file():
        return {"events": [], "duration": 10.0, "char3dIds": [], "motionKeys": [], "facialPairs": [], "bgmKeys": [], "seKeys": [], "stageObjectKeys": []}

    env = UnityPy.load(str(bp))
    objs_by_pid: dict[int, tuple[str, dict[str, Any]]] = {}
    standing_pos: dict[str, tuple[float, float, float]] = {}

    for obj in env.objects:
        if obj.type.name != "MonoBehaviour":
            continue
        try:
            d = obj.read()
            sname = d.m_Script.read().m_Name if getattr(d, "m_Script", None) else ""
            tree = obj.read_typetree()
            objs_by_pid[obj.path_id] = (sname, tree)
            if sname == "VirtualLivePerformerBundleBuildData":
                for p in tree.get("performerStandingPositionDatas") or []:
                    pk = str(p.get("positionKey") or "")
                    pv = p.get("position") or {}
                    if pk:
                        standing_pos[pk] = (float(pv.get("x") or 0.0), float(pv.get("y") or 0.0), float(pv.get("z") or -2.0))
        except Exception:
            pass

    events: list[dict[str, Any]] = []
    char3d_ids: set[int] = set()
    motion_keys: set[str] = set()
    facial_pairs: set[tuple[int, str]] = set()
    bgm_keys: set[str] = set()
    se_keys: set[str] = set()
    stage_object_keys: set[str] = set()
    max_t = 0.0

    def _resolve_pos(clip_tree: dict[str, Any]) -> tuple[float, float, float, str]:
        tpos = str(clip_tree.get("targetPosition") or "").strip()
        if tpos and tpos in standing_pos:
            px, py, pz = standing_pos[tpos]
            return px, py, pz, ""
        pv = clip_tree.get("position") or {}
        return (_fval(pv, "x", 0.0), _fval(pv, "y", 0.0), _fval(pv, "z", -2.0), tpos)

    def _resolve_rot_y(clip_tree: dict[str, Any], px: float, pz: float, allow_zero_dist_dp: bool = False) -> tuple[float, str, bool, float, float]:
        import math
        dstr = str(clip_tree.get("direction") or "").strip()
        if dstr.lower() == "front":
            return -180.0, "", False, 0.0, 0.0
        if dstr.lower() == "back":
            return 0.0, "", False, 0.0, 0.0
        dp = clip_tree.get("directionPos")
        # Matches Sekai MCTimelineUtil.GetRotation: empty direction looks at directionPos (even when it is (0,0,0) stage center!)
        has_dp = isinstance(dp, dict) and not dstr
        tx, tz = _fval(dp, "x", 0.0), _fval(dp, "z", 0.0)
        if dstr and dstr in standing_pos:
            tx, _, tz = standing_pos[dstr]
            dstr = ""
            has_dp = True
        if has_dp and (abs(tx - px) > 1e-3 or abs(tz - pz) > 1e-3):
            return math.degrees(math.atan2(tx - px, tz - pz)), dstr, True, tx, tz
        if has_dp and allow_zero_dist_dp:
            return -180.0, dstr, True, tx, tz
        if "rotationY" in clip_tree and clip_tree.get("rotationY") is not None:
            return _fval(clip_tree, "rotationY", -180.0), dstr, False, tx, tz
        return -180.0, dstr, False, tx, tz

    for _pid, (sname, tree) in objs_by_pid.items():
        if not sname.startswith("MCTimeline") or not sname.endswith("Track"):
            continue
        c3d = int(tree.get("CharacterId") or 0)
        if c3d > 0:
            char3d_ids.add(c3d)

        for clip in tree.get("m_Clips") or []:
            t0 = _fval(clip, "m_Start", 0.0)
            dur = _fval(clip, "m_Duration", 0.0)
            asset_ref = clip.get("m_Asset") or {}
            apid = int(asset_ref.get("m_PathID") or 0)
            if apid not in objs_by_pid:
                continue
            cname, ctree = objs_by_pid[apid]
            max_t = max(max_t, t0 + dur)

            if cname == "CharacterSpawnClip":
                mk = str(ctree.get("motionKey") or "")
                fk = str(ctree.get("facialKey") or "")
                if mk:
                    motion_keys.add(mk)
                if fk and c3d > 0:
                    facial_pairs.add((c3d, fk))
                px, py, pz, tpos = _resolve_pos(ctree)
                ry, dkey, hdp, dx, dz = _resolve_rot_y(ctree, px, pz)
                events.append({
                    "kind": "spawn",
                    "time": t0,
                    "duration": dur,
                    "char3dId": c3d,
                    "x": px,
                    "y": py,
                    "z": pz,
                    "targetPosition": tpos,
                    "direction": dkey,
                    "hasDirectionPos": hdp,
                    "dirX": dx,
                    "dirZ": dz,
                    "rotY": ry,
                    "motionKey": mk,
                    "facialKey": fk,
                    "useFade": True,
                })
            elif cname == "CharacterUnSpawnClip":
                events.append({
                    "kind": "unspawn",
                    "time": t0,
                    "duration": dur,
                    "char3dId": c3d,
                    "useFade": True,
                })
            elif cname == "CharacterMoveClip":
                mk = str(ctree.get("motionKey") or "")
                fk = str(ctree.get("facialKey") or "")
                c_cfg_tmp = catalog.resolve_character3d(c3d) if c3d > 0 else {}
                spd = int(ctree.get("speed") or 0)
                walk_pref = "m_normal_walk_" if c_cfg_tmp.get("isMale") else "w_normal_walk_"
                mvk = f"{walk_pref}{min(3, max(1, spd + 1)):02d}"
                if mk:
                    motion_keys.add(mk)
                motion_keys.add(mvk)
                if fk and c3d > 0:
                    facial_pairs.add((c3d, fk))
                px, py, pz, tpos = _resolve_pos(ctree)
                ry, dkey, hdp, dx, dz = _resolve_rot_y(ctree, px, pz)
                events.append({
                    "kind": "move",
                    "time": t0,
                    "duration": max(0.05, dur),
                    "char3dId": c3d,
                    "x": px,
                    "y": py,
                    "z": pz,
                    "targetPosition": tpos,
                    "direction": dkey,
                    "hasDirectionPos": hdp,
                    "dirX": dx,
                    "dirZ": dz,
                    "rotY": ry,
                    "moveKey": mvk,
                    "motionKey": mk,
                    "facialKey": fk,
                })
            elif cname == "CharacterRotateClip":
                px, py, pz, _ = _resolve_pos(ctree)
                ry, dkey, hdp, dx, dz = _resolve_rot_y(ctree, px, pz, allow_zero_dist_dp=True)
                events.append({
                    "kind": "rotate",
                    "time": t0,
                    "duration": max(0.05, dur),
                    "char3dId": c3d,
                    "direction": dkey,
                    "hasDirectionPos": hdp,
                    "dirX": dx,
                    "dirZ": dz,
                    "rotY": ry,
                    "motionKey": "",
                    "facialKey": "",
                })
            elif cname == "CharacterMotionClip":
                mk = str(ctree.get("motionKey") or "")
                fk = str(ctree.get("facialKey") or "")
                if mk:
                    motion_keys.add(mk)
                if fk and c3d > 0:
                    facial_pairs.add((c3d, fk))
                events.append({
                    "kind": "motion",
                    "time": t0,
                    "duration": dur,
                    "char3dId": c3d,
                    "motionKey": mk,
                    "facialKey": fk,
                    "rotY": 9999.0,
                })
            elif cname == "CharacterTalkClip":
                vk = str(ctree.get("CueName") or ctree.get("cueName") or "")
                serif = str(ctree.get("Serif") or ctree.get("serif") or "").strip()
                events.append({
                    "kind": "talk",
                    "time": t0,
                    "duration": max(0.5, dur),
                    "char3dId": c3d,
                    "voiceKey": vk,
                    "serif": serif,
                    "motionKey": "",
                    "facialKey": "",
                })
            elif cname == "BGMClip":
                bk = str(ctree.get("bgmKey") or ctree.get("cueName") or ctree.get("BgmKey") or "")
                if bk:
                    bgm_keys.add(bk)
                events.append({
                    "kind": "bgm",
                    "time": t0,
                    "duration": dur,
                    "bgmKey": bk,
                    "stop": False,
                })
            elif cname == "SEClip":
                sk = str(ctree.get("soundKey") or ctree.get("SoundKey") or "")
                if sk:
                    se_keys.add(sk)
                events.append({
                    "kind": "se",
                    "time": t0,
                    "duration": dur,
                    "seKey": sk,
                })
            elif cname == "FadeClip":
                col = ctree.get("color") or {}
                ftrans = max(0.05, _fval(ctree, "duration", 0.5))
                events.append({
                    "kind": "fade",
                    "time": t0,
                    "duration": max(0.1, dur),
                    "fadeStyle": "clip",
                    "fadeTransition": ftrans,
                    "colorR": _fval(col, "r", 0.0),
                    "colorG": _fval(col, "g", 0.0),
                    "colorB": _fval(col, "b", 0.0),
                    "colorA": _fval(col, "a", 1.0),
                })
            elif cname == "StageObjectClip":
                for item in ctree.get("StageObjectDataList") or []:
                    okey = str(item.get("ObjectKey") or "").strip()
                    if not okey:
                        continue
                    stage_object_keys.add(okey)
                    pos = item.get("Position") or {}
                    events.append({
                        "kind": "stage_object",
                        "time": t0,
                        "duration": dur,
                        "char3dId": 0,
                        "charId": int(item.get("CharacterId") or 0),
                        "objectKey": okey,
                        "x": _fval(pos, "x", 0.0),
                        "y": _fval(pos, "y", 0.0),
                        "z": _fval(pos, "z", 0.0),
                        "rotY": _fval(item, "Rotation", 0.0),
                    })
            elif cname == "CharacterLookAtClip":
                ttype = int(ctree.get("targetType") or 0)
                dstr = str(ctree.get("direction") or "").strip()
                pv = ctree.get("position") or {}
                lx, ly, lz = _fval(pv, "x", 0.0), _fval(pv, "y", 1.3), _fval(pv, "z", 0.0)
                if ttype == 0 and dstr and dstr in standing_pos:
                    lx, ly, lz = standing_pos[dstr]
                    dstr = ""
                ang = ctree.get("angle") or {}
                spd_map = {0: 0.7, 1: 1.0, 2: 1.5, 3: 2.5}
                spd_enum = int(ctree.get("speedType") if ctree.get("speedType") is not None else 1)
                events.append({
                    "kind": "lookat",
                    "time": t0,
                    "duration": max(0.05, dur),
                    "char3dId": c3d,
                    "lookAtType": ttype,
                    "targetChar3dId": int(ctree.get("targerCharacterId") or 0),
                    "direction": dstr,
                    "x": lx,
                    "y": ly,
                    "z": lz,
                    "angleX": _fval(ang, "x", 0.0),
                    "angleY": _fval(ang, "y", 0.0),
                    "speedRate": spd_map.get(spd_enum, 1.0),
                    "continuous": bool(ctree.get("isContinuousLookAt")),
                })
            elif cname == "LightClip":
                events.append({
                    "kind": "light",
                    "time": t0,
                    "duration": max(0.05, dur),
                    "lightTarget": int(ctree.get("targetType") or 0),
                    "char3dId": int(ctree.get("characterId") or 0),
                    "intensity": _fval(ctree, "intensity", 1.0),
                    "colorR": 0.5,
                    "colorG": 0.5,
                    "colorB": 0.5,
                    "colorA": 1.0,
                    "rimR": 0.5,
                    "rimG": 0.5,
                    "rimB": 0.5,
                })

    events.sort(key=lambda e: (e["time"], 0 if e["kind"] in ("spawn", "stage_object") else 1))
    return {
        "events": events,
        "duration": max(4.0, max_t + 1.5),
        "char3dIds": sorted(char3d_ids),
        "motionKeys": sorted(motion_keys),
        "facialPairs": sorted(facial_pairs),
        "bgmKeys": sorted(bgm_keys),
        "seKeys": sorted(se_keys),
        "stageObjectKeys": sorted(stage_object_keys),
    }


