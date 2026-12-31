"""Lazy-loaded MySEKAI Chibi & Interactive Furniture catalog built from JP master DB and abcache."""

from __future__ import annotations

import json
import re
import threading
import warnings
from typing import Any

import UnityPy

from .abcache_index import AbcacheIndex
from .config import BUNDLES_DIR, DATA_DIR, MASTER_DIR, UNIT_COLORS, UNIT_LABELS, UNITY_FALLBACK_VERSION
from .downloader import download_bundles
from .master_db import ensure_mysekai_master_db
from .thumbnails import MYSEKAI_FIXTURE_THUMBS_DIR

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

_MOTION_PRETTY = {
    "idle": "Idle",
    "walk": "Walk",
    "run": "Run",
    "trotting": "Trot",
    "joy": "Joy",
    "fun": "Happy",
    "clap": "Clap",
    "angry": "Angry",
    "sad": "Sad",
    "cry": "Cry",
    "surprised": "Surprised",
    "surprise": "Surprised",
    "nod": "Nod",
    "tilthead": "Tilt Head",
    "wave": "Wave",
    "greet": "Greet",
    "bow": "Bow",
    "think": "Think",
    "worry": "Worry",
    "shy": "Shy",
    "sleep": "Sleep",
    "yawn": "Yawn",
    "stretch": "Stretch",
    "sing": "Sing",
    "dance": "Dance",
    "cheer": "Cheer",
    "look": "Look Around",
    "lookaround": "Look Around",
    "sigh": "Sigh",
    "laugh": "Laugh",
    "smile": "Smile",
    "shakehead": "Shake Head",
    "point": "Point",
    "salute": "Salute",
    "sit": "Sit",
    "jump": "Jump",
}


def _pretty_motion_label(raw_key: str) -> str:
    """Convert raw MySEKAI clip base (e.g. 'mov_cw_normal_joy001' or 'w_silent_tilthead_03') into a clean label."""
    k = (raw_key or "").strip()
    k = re.sub(r"_(S|L|E)$", "", k)
    k = re.sub(r"^(mov_cm_|mov_cw_|mov_c_|act_u\d+_)", "", k)
    parts = [p for p in re.split(r"[_\-]+", k) if p]
    # Drop style/gender prefixes like normal, cute, adult, cool, silent, w, m
    filtered: list[str] = []
    style_tags: list[str] = []
    for p in parts:
        pl = p.lower()
        if pl in ("w", "m", "silent"):
            continue
        if pl in ("normal", "cute", "adult", "cool", "boy", "girl", "child"):
            style_tags.append(pl.capitalize())
            continue
        m = re.match(r"^([a-zA-Z]+?)(\d+[a-zA-Z]*)$", p)
        if m:
            word, num = m.group(1).lower(), m.group(2)
            nice = _MOTION_PRETTY.get(word, word.capitalize())
            filtered.append(f"{nice} {num.lstrip('0') or '0'}")
        else:
            filtered.append(_MOTION_PRETTY.get(pl, p.capitalize()))
    label = " ".join(filtered) if filtered else raw_key
    if style_tags and style_tags[0] != "Normal":
        label = f"{label} ({style_tags[0]})"
    return label


def _infer_emote_facial(clip_base: str) -> tuple[str, str]:
    """Map an emote/solo clip name to its authentic MySEKAI (eyePreset, mouthPreset) pair."""
    b = (clip_base or "").lower()
    if "angry" in b:
        return "angry", "lip11"
    if "sad" in b:
        return "sad", "lip10"
    if "surprise" in b:
        return "surprise", "lip12"
    if "joy" in b:
        return "smile", "lip08"
    if "fun" in b or "happy" in b:
        return "sparkling", "lip07"
    if "clap" in b:
        return "smile", "lip07"
    if "notice" in b:
        return "round_eyes", "lip12"
    if "shrug" in b:
        return "trouble", "lip10"
    if "shakehead" in b:
        return "close_sad", "lip10"
    if "dozing" in b or "utouto" in b or "sleep" in b:
        return "close_normal", "smile01"
    if "yawn" in b or "akubi" in b:
        return "close_normal", "lip11"
    if "talk" in b:
        return "hohoemi", "lip07"
    if "lookaway" in b:
        return "normal_r", "normal01"
    if "tilthead" in b or "lookup" in b:
        return "normal_l", "smile01"
    if "fistbump" in b or "shakehand" in b or "nod" in b or "bow" in b:
        return "hohoemi", "smile02"
    return "normal", "normal01"


# Verified JP 7.1.1 MySEKAI fixtures whose fixture_timeline bundle contains ONLY Player Avatar (u000)
# clips (or zero chibi clips, e.g. gate_lon1). Hidden from the character chibi Show All Furniture list
# so users never hit broken 29/32-unmatched-bone animations (like Hello Kitty Piano on character chibis).
_PLAYER_ONLY_FIXTURE_ASSETS: frozenset[str] = frozenset({
    "mdl_clb1104_fixture_hellokitty1",
    "mdl_con0001_fixture_flyingcar1",
    "mdl_con0002_fixture_stuffedwhale1",
    "mdl_con0004_fixture_bed1",
    "mdl_con0005_fixture_cushion1",
    "mdl_con0006_fixture_table1",
    "mdl_con0007_fixture_cauldron1",
    "mdl_con0008_fixture_bed1",
    "mdl_env0002_fixture_futon1",
    "mdl_env0002_fixture_zaisu1",
    "mdl_env0008_fixture_rockingsheep1",
    "mdl_env0009_fixture_bed1",
    "mdl_ext0001_fixture_bed1",
    "mdl_ext0011_fixture_bed1",
    "mdl_ext0019_fixture_deckchair1",
    "mdl_ext0019_pierce_pool1",
    "mdl_ext0021_fixture_pumpkin2",
    "mdl_ext0022_fixture_barrelbath1",
    "mdl_ext0022_fixture_onsentamago1",
    "mdl_ext0022_pierce_outbath1",
    "mdl_ext0032_fixture_bed1",
    "mdl_non0006_gate_lon1",
})

# Verified JP 7.1.1 multi-character MySEKAI fixtures (maxSlots, default official unitId group).
# Every multi-character TimelineAsset binds distinct numeric unitId track groups (e.g. '14' + '15' or
# '17'..'20') to separate loc_startXXX anchors, allowing any of the 31 chibis to occupy any slot.
_MULTI_CHAR_FIXTURES: dict[str, tuple[int, tuple[int, ...]]] = {
    "mdl_chr0003_fixture_arcade1": (4, (9, 10, 11, 12)),
    "mdl_chr0005_fixture_booth1": (4, (17, 18, 19, 20)),
    "mdl_ext0001_fixture_sofa1": (2, (19, 18)),
    "mdl_ext0002_fixture_coffeemaker1": (2, (11, 12)),
    "mdl_ext0002_fixture_kitchenknife1": (2, (12, 10)),
    "mdl_ext0004_fixture_flowerbed1": (2, (14, 16)),
    "mdl_ext0005_fixture_swing1": (2, (14, 15)),
    "mdl_ext0007_fixture_surprisebox1": (2, (18, 20)),
    "mdl_ext0010_fixture_stuffedbear1large": (2, (17, 19)),
    "mdl_ext0010_fixture_teapot1": (2, (9, 10)),
    "mdl_ext0010_system_mirror1": (2, (5, 8)),
    "mdl_ext0012_fixture_balanceball1": (2, (5, 7)),
    "mdl_ext0012_fixture_dumbbell1": (2, (5, 6)),
    "mdl_ext0012_fixture_exercisebike1": (2, (13, 14)),
    "mdl_ext0012_fixture_running2": (2, (6, 7)),
    "mdl_ext0015_fixture_whiteboard1": (2, (2, 3)),
    "mdl_ext0016_fixture_pingpongtable1": (2, (14, 15)),
    "mdl_ext0017_fixture_arcade2": (2, (13, 15)),
    "mdl_ext0020_fixture_gazebo1": (2, (19, 20)),
    "mdl_ext0025_fixture_boutique1": (2, (11, 12)),
    "mdl_ext0027_fixture_fountain1": (2, (30, 55)),
}

# Verified JP MySEKAI tabletop fixtures that ship three height-variant timelines
# (-ground at y=0.00m, -low at y=0.22m, and normal table at y=0.35m).
_TABLETOP_SURFACE_FIXTURE_ASSETS: frozenset[str] = frozenset({
    "mdl_env0001_fixture_juice1",
    "mdl_env0001_fixture_sandwichbox1",
    "mdl_env0001_fixture_waterbottle1",
    "mdl_env0004_fixture_tenkyugi1",
    "mdl_ext0002_fixture_coffeemaker1",
    "mdl_ext0002_fixture_toaster1",
    "mdl_ext0003_fixture_hairdryer1",
    "mdl_ext0006_fixture_manekineko1",
    "mdl_ext0007_fixture_surprisebox1",
    "mdl_ext0008_fixture_gameconsole1",
    "mdl_ext0008_fixture_stuffeddog1medium",
    "mdl_ext0009_fixture_makeupbox1",
    "mdl_ext0009_fixture_perfume1",
    "mdl_ext0010_fixture_teapot1",
    "mdl_ext0018_fixture_succulents1",
    "mdl_ext0022_fixture_fruitmilk1",
    "mdl_ext0026_fixture_stuffedcat1medium",
})


_TL_PLAYER_ONLY_CACHE_PATH = DATA_DIR / "mysekai_tl_scan_cache.json"
_TL_PLAYER_ONLY_MEM: dict[str, list[Any]] | None = None
_TL_PLAYER_ONLY_DIRTY = False


def _load_tl_scan_cache() -> dict[str, list[Any]]:
    global _TL_PLAYER_ONLY_MEM
    if _TL_PLAYER_ONLY_MEM is not None:
        return _TL_PLAYER_ONLY_MEM
    if _TL_PLAYER_ONLY_CACHE_PATH.is_file():
        try:
            raw = json.loads(_TL_PLAYER_ONLY_CACHE_PATH.read_text(encoding="utf-8"))
            if isinstance(raw, dict):
                _TL_PLAYER_ONLY_MEM = raw
                return _TL_PLAYER_ONLY_MEM
        except Exception:
            pass
    _TL_PLAYER_ONLY_MEM = {}
    return _TL_PLAYER_ONLY_MEM


def _flush_tl_scan_cache() -> None:
    global _TL_PLAYER_ONLY_DIRTY
    if not _TL_PLAYER_ONLY_DIRTY or _TL_PLAYER_ONLY_MEM is None:
        return
    try:
        _TL_PLAYER_ONLY_CACHE_PATH.parent.mkdir(parents=True, exist_ok=True)
        tmp = _TL_PLAYER_ONLY_CACHE_PATH.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(_TL_PLAYER_ONLY_MEM, separators=(",", ":")), encoding="utf-8")
        tmp.replace(_TL_PLAYER_ONLY_CACHE_PATH)
        _TL_PLAYER_ONLY_DIRTY = False
    except Exception:
        pass


def _cached_timeline_is_player_only(tl_bundle: str) -> bool:
    """If a non-official timeline bundle is already cached locally, verify it has at least one chibi clip/timeline."""
    global _TL_PLAYER_ONLY_DIRTY
    p = BUNDLES_DIR / tl_bundle
    try:
        st = p.stat()
    except OSError:
        return False

    cache = _load_tl_scan_cache()
    cached = cache.get(tl_bundle)
    if isinstance(cached, list) and len(cached) == 3 and cached[0] == st.st_size and cached[1] == st.st_mtime_ns:
        return bool(cached[2])

    result = False
    try:
        env = UnityPy.load(str(p))
        has_u0 = False
        found_chibi = False
        for obj in env.objects:
            if obj.type.name == "AnimationClip":
                nm = str(getattr(obj.read(), "m_Name", "") or "")
                if any(k in nm for k in ("_cw_", "_cm_", "_ca_", "_u1", "_all")):
                    found_chibi = True
                    break
                if "_u000_" in nm:
                    has_u0 = True
            elif obj.type.name == "MonoBehaviour":
                try:
                    d = obj.read_typetree()
                    nm = str(d.get("m_Name", "") or "")
                    if nm.startswith("tl_") and not nm.endswith("_000") and "_000_" not in nm:
                        found_chibi = True
                        break
                except Exception:
                    pass
        result = has_u0 and not found_chibi
    except Exception:
        result = False

    cache[tl_bundle] = [st.st_size, st.st_mtime_ns, result]
    _TL_PLAYER_ONLY_DIRTY = True
    return result


def _extract_lua_solo_actions(lua_text: str) -> list[dict[str, str]]:
    """Parse Motions + active (expressive) EyePresets / LipSyncPresets pairs from character_alone_action_*.lua."""
    lines = lua_text.splitlines()
    actions: list[dict[str, str]] = []
    seen: set[str] = set()
    n = len(lines)
    for idx, line in enumerate(lines):
        am = re.search(r"Motions\.([A-Za-z0-9_]+)", line)
        if not am:
            continue
        mkey = am.group(1)
        if mkey in seen:
            continue
        seen.add(mkey)

        # Look ahead within the same action block (before exit ',E)' or next elseif/end/Motions)
        # to capture the actual expressive eye/mouth presets rather than the pre-action normal reset.
        eye_cands: list[str] = []
        mouth_cands: list[str] = []
        for j in range(max(0, idx - 3), min(n, idx + 14)):
            lj = lines[j]
            if j > idx:
                stripped = lj.strip()
                if stripped.startswith(("elseif ", "else", "end")):
                    break
                if re.search(r",\s*E\s*\)", lj):
                    break
                om = re.search(r"Motions\.([A-Za-z0-9_]+)", lj)
                if om and om.group(1) != mkey:
                    break
            em = re.search(r"EyePresets\.([A-Za-z0-9_]+)", lj)
            if em:
                eye_cands.append(em.group(1))
            mm = re.search(r"LipSyncPresets\.([A-Za-z0-9_]+)", lj)
            if mm:
                mouth_cands.append(mm.group(1))

        # Prefer the first non-default expressive eye/mouth used during the action
        cur_eye = next((e for e in eye_cands if e != "normal"), eye_cands[-1] if eye_cands else "normal")
        cur_mouth = next((m for m in mouth_cands if m not in ("normal01", "smile01")), mouth_cands[-1] if mouth_cands else "normal01")
        actions.append({
            "clipBase": mkey,
            "label": _pretty_motion_label(mkey),
            "eyePreset": cur_eye,
            "mouthPreset": cur_mouth,
        })
    return actions


class MysekaiCatalog:
    """Indexes all 31 MySEKAI SD chibi models, signature/solo/emote animations, and interactive furniture."""

    def __init__(self, abcache: AbcacheIndex, mv_catalog: Any) -> None:
        self._lock = threading.RLock()
        self._ab = abcache
        self._mv = mv_catalog
        self._loaded = False
        self._chibis: list[dict[str, Any]] = []
        self._chibis_by_unit: dict[int, dict[str, Any]] = {}
        self._fixtures_by_id: dict[int, dict[str, Any]] = {}
        self._all_furniture_actions: list[dict[str, Any]] = []
        self._official_furniture_by_unit: dict[int, list[dict[str, Any]]] = {}
        self._solo_lua_by_unit: dict[int, list[dict[str, str]]] = {}
        self._common_emotes: list[dict[str, Any]] = []
        self._motion_bundles_scanned = False

    def reset(self) -> None:
        with self._lock:
            self._loaded = False
            self._chibis.clear()
            self._chibis_by_unit.clear()
            self._fixtures_by_id.clear()
            self._all_furniture_actions.clear()
            self._official_furniture_by_unit.clear()
            self._solo_lua_by_unit.clear()
            self._common_emotes.clear()
            self._motion_bundles_scanned = False

    def ensure_loaded(self, force: bool = False) -> None:
        with self._lock:
            self._ensure_loaded_unlocked(force=force)

    def _ensure_loaded_unlocked(self, force: bool = False) -> None:
        if self._loaded and not force:
            return
        ensure_mysekai_master_db(force=force)
        self._mv.load()

        def _load_json(fn: str) -> Any:
            p = MASTER_DIR / fn
            return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else []

        gcus = {int(r["id"]): r for r in _load_json("gameCharacterUnits.json")}
        talk_motions = _load_json("mysekaiCharacterTalkMotions.json")
        fixtures = _load_json("mysekaiFixtures.json")
        notalk_actions = _load_json("mysekaiCharacterTalkNoTalkMysekaiFixtureActions.json")
        tl_rows = _load_json("mysekaiCharacterTalkFixtureTimelines.json")

        sizes = self._ab.sizes
        self._fixtures_by_id = {int(f["id"]): f for f in fixtures}

        # 1. Build the 31 MySEKAI chibi entries (every unit that has a mdl_sd_{100+uid}_001 bundle)
        self._chibis = []
        self._chibis_by_unit = {}
        for tm in sorted(talk_motions, key=lambda r: int(r.get("gameCharacterUnitId") or 0)):
            uid = int(tm.get("gameCharacterUnitId") or 0)
            if uid <= 0:
                continue
            model_bundle = f"mysekai/character/mdl_sd_{100 + uid}_001"
            if model_bundle not in sizes:
                continue
            gcu = gcus.get(uid, {})
            cid = int(gcu.get("gameCharacterId") or (uid if uid <= 26 else 21))
            unit = str(gcu.get("unit") or "piapro")
            ch_info = self._mv.characters.get(cid, {})
            base_name = str(ch_info.get("name") or f"Char {cid}")
            # Distinguish SEKAI Virtual Singer variants (e.g. Miku (Leo/need), Miku (MMJ)...)
            if cid >= 21 and unit != "piapro":
                display_name = f"{base_name} ({UNIT_LABELS.get(unit, unit)})"
            else:
                display_name = base_name
            entry = {
                "unitId": uid,
                "characterId": cid,
                "name": display_name,
                "shortName": base_name,
                "unit": unit,
                "unitLabel": UNIT_LABELS.get(unit, unit),
                "color": str(gcu.get("colorCode") or UNIT_COLORS.get(unit, "#00aba1")),
                "modelBundle": model_bundle,
                "idleMotion": str(tm.get("idleMotion") or "mov_cw_normal_idle001"),
                "walkMotion": str(tm.get("walkMotion") or "mov_cw_normal_walk001"),
                "runMotion": str(tm.get("runMotion") or "mov_cw_normal_run001"),
                "charThumbUrl": f"/thumbs/char/chr_ts_{cid}.webp",
            }
            self._chibis.append(entry)
            self._chibis_by_unit[uid] = entry

        # 2. Index ALL furniture interactions strictly filtered to fixtures that exist with BOTH model & timeline bundles
        tl_by_gid: dict[int, list[dict[str, Any]]] = {}
        for r in tl_rows:
            tl_by_gid.setdefault(int(r.get("groupId") or 0), []).append(r)

        def _resolve_fixture_icon(ab: str) -> tuple[str, str]:
            for cand_key in (f"{ab}_1", ab):
                cand_b = f"mysekai/thumbnail/fixture/{cand_key}"
                if cand_b in sizes:
                    return ab, cand_b
            return "", ""

        self._official_furniture_by_unit = {}
        seen_all: dict[tuple[int, str], dict[str, Any]] = {}
        seen_per_unit: dict[int, set[tuple[int, str]]] = {}

        for row in notalk_actions:
            uid = int(row.get("gameCharacterUnitId") or 0)
            fid = int(row.get("mysekaiFixtureId") or 0)
            gid = int(row.get("mysekaiCharacterTalkFixtureTimelineGroupId") or 0)
            f = self._fixtures_by_id.get(fid)
            if not f:
                continue
            ab = str(f.get("assetbundleName") or "")
            fix_bundle = f"mysekai/fixture/{ab}"
            tl_bundle = f"mysekai/fixture_timeline/{ab}"
            if not ab or fix_bundle not in sizes or tl_bundle not in sizes:
                continue
            tlist = tl_by_gid.get(gid) or []
            if not tlist:
                continue

            # Pick first timeline asset for this (unit, fixture, group)
            tl_name = str(tlist[0].get("assetbundleName") or "")
            if not tl_name:
                continue

            # If the master DB points to a shared timeline owned by another base fixture
            # (e.g. mdl_ext0033_fixture_chair1 -> tl_ext0001_fixture_chair1_w_f in mdl_ext0001_fixture_chair1,
            # or mdl_env0007_fixture_mic1 -> tl_ext0014_fixture_mic1_w in mdl_ext0014_fixture_mic1),
            # resolve the exact timeline bundle that actually contains that .playable asset!
            m_tl_owner = re.match(r"^tl_([a-z0-9]+_fixture_[a-z0-9]+)_", tl_name, re.IGNORECASE)
            if m_tl_owner:
                owner_ab = f"mdl_{m_tl_owner.group(1)}"
                owner_tl_bundle = f"mysekai/fixture_timeline/{owner_ab}"
                if owner_ab.lower() != ab.lower() and owner_tl_bundle in sizes:
                    tl_bundle = owner_tl_bundle

            icon_key, icon_bundle = _resolve_fixture_icon(ab)
            item_key = (fid, tl_name)
            if item_key not in seen_all:
                seen_all[item_key] = {
                    "id": f"fix_{fid}_{tl_name}",
                    "kind": "furniture",
                    "fixtureId": fid,
                    "fixtureName": str(f.get("name") or ab),
                    "fixtureAsset": ab,
                    "fixtureBundle": fix_bundle,
                    "timelineBundle": tl_bundle,
                    "timelineName": tl_name,
                    "iconKey": icon_key,
                    "iconBundle": icon_bundle,
                    "iconUrl": f"/thumbs/mysekai_fixture/{icon_key}.webp" if icon_key else "",
                    "iconCached": bool(icon_key and (MYSEKAI_FIXTURE_THUMBS_DIR / f"{icon_key}.webp").is_file()),
                    "siteType": str(f.get("mysekaiSettableSiteType") or "any"),
                    "officialUnits": [uid],
                }
            else:
                if uid not in seen_all[item_key]["officialUnits"]:
                    seen_all[item_key]["officialUnits"].append(uid)

            u_seen = seen_per_unit.setdefault(uid, set())
            if item_key not in u_seen:
                u_seen.add(item_key)
                self._official_furniture_by_unit.setdefault(uid, []).append(seen_all[item_key])

        # Also include every other fixture that has both a 3D fixture bundle AND a chibi-compatible
        # fixture_timeline bundle (e.g., playground slide, synthesizer, treadmill, ping pong, birthday cakes).
        # Skip strictly u000 Player-Avatar-only fixtures whose clips do not match the 31 character chibi rigs.
        covered_fids = {fid for (fid, _) in seen_all}
        for fid, f in self._fixtures_by_id.items():
            if fid in covered_fids:
                continue
            ab = str(f.get("assetbundleName") or "")
            if not ab or ab in _PLAYER_ONLY_FIXTURE_ASSETS:
                continue
            fix_bundle = f"mysekai/fixture/{ab}"
            tl_bundle = f"mysekai/fixture_timeline/{ab}"
            if fix_bundle not in sizes or tl_bundle not in sizes:
                continue
            if _cached_timeline_is_player_only(tl_bundle):
                continue
            icon_key, icon_bundle = _resolve_fixture_icon(ab)
            item_key = (fid, "")
            seen_all[item_key] = {
                "id": f"fix_{fid}_auto",
                "kind": "furniture",
                "fixtureId": fid,
                "fixtureName": str(f.get("name") or ab),
                "fixtureAsset": ab,
                "fixtureBundle": fix_bundle,
                "timelineBundle": tl_bundle,
                "timelineName": "",
                "iconKey": icon_key,
                "iconBundle": icon_bundle,
                "iconUrl": f"/thumbs/mysekai_fixture/{icon_key}.webp" if icon_key else "",
                "iconCached": bool(icon_key and (MYSEKAI_FIXTURE_THUMBS_DIR / f"{icon_key}.webp").is_file()),
                "siteType": str(f.get("mysekaiSettableSiteType") or "any"),
                "officialUnits": [],
            }

        # Also deduplicate "All" list by fixtureId when multiple character-specific timelines exist on the same fixture:
        # keep distinct timelines (so e.g. mirror_005 vs mirror_006 are both inspectable, labeled cleanly!)
        all_items = sorted(seen_all.values(), key=lambda x: (x["fixtureId"], x["timelineName"]))
        # Add short variant badge when a fixture has >1 distinct interaction timeline
        fix_counts: dict[int, int] = {}
        for it in all_items:
            fix_counts[it["fixtureId"]] = fix_counts.get(it["fixtureId"], 0) + 1
        fix_idx: dict[int, int] = {}
        for it in all_items:
            fid = it["fixtureId"]
            if fix_counts[fid] > 1:
                fix_idx[fid] = fix_idx.get(fid, 0) + 1
                it["label"] = f"{it['fixtureName']} #{fix_idx[fid]}"
            else:
                it["label"] = it["fixtureName"]

        self._all_furniture_actions = all_items
        for ch in self._chibis:
            ch["officialFurnitureCount"] = len(self._official_furniture_by_unit.get(ch["unitId"], []))
        _flush_tl_scan_cache()
        self._loaded = True

    def _ensure_motion_metadata_scanned(self) -> None:
        """Lazily scan character_alone_action (32 KB) and character_motion clip names once locally available."""
        if self._motion_bundles_scanned:
            return
        self._motion_bundles_scanned = True

        # Ensure tiny 32 KB character_alone_action bundle is downloaded so every chibi gets real Lua solo actions
        alone_rel = "mysekai/character_alone_action"
        alone_p = BUNDLES_DIR / alone_rel
        if not alone_p.is_file() and alone_rel in self._ab.sizes:
            try:
                download_bundles([alone_rel], workers=2)
            except Exception:
                pass
        if alone_p.is_file():
            try:
                env = UnityPy.load(str(alone_p))
                # First pass: parse defines.lua Motions table (e.g. w_other_utouto_01 -> mov_cw_normal_dozing001)
                lua_motion_map: dict[str, str] = {}
                raw_scripts: list[tuple[int, str]] = []
                for obj in env.objects:
                    if obj.type.name != "TextAsset":
                        continue
                    ta = obj.read()
                    name = str(ta.m_Name or "")
                    txt = ta.m_Script if isinstance(ta.m_Script, str) else ta.m_Script.decode("utf-8", errors="ignore")
                    if name == "defines.lua":
                        m_blk = re.search(r"Motions\s*=\s*\{(.*?)\}", txt, re.S)
                        if m_blk:
                            for k, v in re.findall(r'([A-Za-z0-9_]+)\s*=\s*"([^"]+)"', m_blk.group(1)):
                                lua_motion_map[k] = v
                    else:
                        m = re.match(r"^character_alone_action_(\d+)", name)
                        if m:
                            raw_scripts.append((int(m.group(1)), txt))

                for uid, txt in raw_scripts:
                    actions = _extract_lua_solo_actions(txt)
                    for act in actions:
                        raw_key = act["clipBase"]
                        resolved = lua_motion_map.get(raw_key, raw_key)
                        act["clipBase"] = resolved
                        act["label"] = _pretty_motion_label(resolved)
                        if act["eyePreset"] == "normal" and act["mouthPreset"] in ("normal01", "smile01"):
                            inf_e, inf_m = _infer_emote_facial(resolved)
                            if inf_e != "normal":
                                act["eyePreset"] = inf_e
                                act["mouthPreset"] = inf_m
                    self._solo_lua_by_unit[uid] = actions
            except Exception:
                pass

        # If character_motion (21 MB) is already downloaded, scan ALL clip bases cleanly into grouped emotes
        mot_p = BUNDLES_DIR / "mysekai/character_motion"
        if mot_p.is_file():
            self._scan_character_motion_clips(mot_p)

    def _scan_character_motion_clips(self, mot_p: Any) -> None:
        if self._common_emotes:
            return
        try:
            env = UnityPy.load(str(mot_p))
            bases: dict[str, set[str]] = {}
            for obj in env.objects:
                if obj.type.name != "AnimationClip":
                    continue
                nm = str(obj.read().m_Name or "")
                if not nm:
                    continue
                # Collapse _S / _L / _E triples into one entry
                m = re.match(r"^(.+)_(S|L|E)$", nm)
                if m:
                    base, part = m.group(1), m.group(2)
                    bases.setdefault(base, set()).add(part)
                else:
                    bases.setdefault(nm, set())

            emotes: list[dict[str, Any]] = []
            for base in sorted(bases):
                bl = base.lower()
                # Skip walk/run/idle (already in Idle & Move tab)
                if any(w in bl for w in ("_idle", "_walk", "_run", "_trotting")):
                    continue
                parts = bases[base]
                eye_p, mouth_p = _infer_emote_facial(base)
                emotes.append({
                    "id": f"mot_{base}",
                    "kind": "motion",
                    "clipBase": base,
                    "label": _pretty_motion_label(base),
                    "hasChain": ("S" in parts or "L" in parts),
                    "eyePreset": eye_p,
                    "mouthPreset": mouth_p,
                })
            self._common_emotes = emotes
        except Exception:
            pass

    def get_catalog_summary(self) -> dict[str, Any]:
        with self._lock:
            self._ensure_loaded_unlocked()
            return {
                "ok": True,
                "chibis": list(self._chibis),
                "totalFurnitureInteractions": len(self._all_furniture_actions),
            }

    def get_chibi_interactions(self, unit_id: int, show_all_furniture: bool = False) -> dict[str, Any]:
        with self._lock:
            return self._get_chibi_interactions_unlocked(unit_id, show_all_furniture=show_all_furniture)

    def _get_chibi_interactions_unlocked(self, unit_id: int, show_all_furniture: bool = False) -> dict[str, Any]:
        self._ensure_loaded_unlocked()
        self._ensure_motion_metadata_scanned()
        # Re-scan character_motion if it was downloaded after initial open
        if not self._common_emotes and (BUNDLES_DIR / "mysekai/character_motion").is_file():
            self._scan_character_motion_clips(BUNDLES_DIR / "mysekai/character_motion")

        ch = self._chibis_by_unit.get(int(unit_id))
        if not ch:
            return {"ok": False, "error": f"Unknown MySEKAI character unit: {unit_id}"}

        # 1. Idle & Move (exact signature animations from mysekaiCharacterTalkMotions.json)
        basic_motions = [
            {
                "id": f"basic_idle_{ch['idleMotion']}",
                "kind": "motion",
                "category": "basic",
                "clipBase": ch["idleMotion"],
                "label": f"Idle ({_pretty_motion_label(ch['idleMotion'])})",
                "eyePreset": "normal",
                "mouthPreset": "normal01",
                "loop": True,
            },
            {
                "id": f"basic_walk_{ch['walkMotion']}",
                "kind": "motion",
                "category": "basic",
                "clipBase": ch["walkMotion"],
                "label": f"Walk ({_pretty_motion_label(ch['walkMotion'])})",
                "eyePreset": "normal",
                "mouthPreset": "normal01",
                "loop": True,
            },
            {
                "id": f"basic_run_{ch['runMotion']}",
                "kind": "motion",
                "category": "basic",
                "clipBase": ch["runMotion"],
                "label": f"Run ({_pretty_motion_label(ch['runMotion'])})",
                "eyePreset": "normal",
                "mouthPreset": "normal01",
                "loop": True,
            },
        ]

        # 2. Per-character Solo Actions (from Lua, resolved via defines.lua) + gender-matched Common Emotes
        cid = int(ch.get("characterId") or 0)
        is_male = cid in {11, 12, 13, 16, 23, 26}
        gender_prefix = "mov_cm_" if is_male else "mov_cw_"
        char_exclusive_prefix = f"mov_u{100 + cid}_"
        known_bases = {em["clipBase"] for em in self._common_emotes} if self._common_emotes else set()

        solo_items: list[dict[str, Any]] = []
        seen_solo: set[str] = set()
        for act in self._solo_lua_by_unit.get(ch["unitId"], []):
            cb = act["clipBase"]
            if cb in seen_solo:
                continue
            # Skip idle clips already in Idle & Move tab, and skip unresolvable Lua keys if motion bundle is scanned
            if "_idle" in cb.lower():
                continue
            if known_bases and cb not in known_bases:
                continue
            seen_solo.add(cb)
            solo_items.append({
                "id": f"solo_{cb}",
                "kind": "motion",
                "category": "solo",
                "clipBase": cb,
                "label": act["label"],
                "eyePreset": act["eyePreset"],
                "mouthPreset": act["mouthPreset"],
                "isOfficial": True,
            })

        filtered_emotes = [
            em for em in self._common_emotes
            if em["clipBase"].startswith(gender_prefix)
            or em["clipBase"].startswith(char_exclusive_prefix)
        ]
        if not filtered_emotes:
            filtered_emotes = self._common_emotes

        # 3. Furniture Interactions (Option A: official for this character by default, or all when show_all_furniture=True)
        official_list = self._official_furniture_by_unit.get(ch["unitId"], [])
        official_ids = {it["id"] for it in official_list}
        source_furniture = self._all_furniture_actions if show_all_furniture else official_list

        furniture_items: list[dict[str, Any]] = []
        for it in source_furniture:
            copy = dict(it)
            copy["isOfficial"] = it["id"] in official_ids
            copy["iconCached"] = bool(it["iconKey"] and (MYSEKAI_FIXTURE_THUMBS_DIR / f"{it['iconKey']}.webp").is_file())
            mc_info = _MULTI_CHAR_FIXTURES.get(it["fixtureAsset"])
            if mc_info:
                max_slots, def_units = mc_info
                copy["maxSlots"] = max_slots
                # Build partner defaults excluding the currently selected primary chibi when possible
                partners = [u for u in def_units if u != ch["unitId"]]
                for u in def_units:
                    if len(partners) >= max_slots - 1:
                        break
                    if u not in partners:
                        partners.append(u)
                copy["defaultPartners"] = partners[: max_slots - 1]
                copy["defaultCast"] = list(def_units)
            else:
                copy["maxSlots"] = 1
                copy["defaultPartners"] = []
                copy["defaultCast"] = []
            copy["hasSurfaceVariants"] = it["fixtureAsset"] in _TABLETOP_SURFACE_FIXTURE_ASSETS
            furniture_items.append(copy)
        # Put this character's official furniture first even when Show All is enabled
        if show_all_furniture:
            furniture_items.sort(key=lambda x: (0 if x["isOfficial"] else 1, x["fixtureId"], x["timelineName"]))

        return {
            "ok": True,
            "chibi": ch,
            "basicMotions": basic_motions,
            "soloMotions": solo_items,
            "emoteMotions": filtered_emotes,
            "furnitureInteractions": furniture_items,
            "officialFurnitureCount": len(official_list),
            "totalFurnitureCount": len(self._all_furniture_actions),
        }
