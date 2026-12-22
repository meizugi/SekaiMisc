"""Lazy-loaded Virtual Live & Connect Live catalog built from JP master DB and abcache."""

from __future__ import annotations

import json
import re
import warnings
from typing import Any

import UnityPy

from .abcache_index import AbcacheIndex
from .config import BUNDLES_DIR, MASTER_DIR, UNITY_FALLBACK_VERSION
from .downloader import download_bundles
from .master_db import ensure_vl_master_db
from .thumbnails import VL_BANNER_THUMBS_DIR

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")


def _safe_key(text: str) -> str:
    return re.sub(r"[^a-zA-Z0-9._-]+", "_", (text or "").strip())[:96] or "vl"


def _classify_live(vl: dict[str, Any]) -> str:
    vtype = str(vl.get("virtualLiveType") or "normal")
    name = str(vl.get("name") or "")
    if vtype == "streaming":
        return "connect_live"
    if vtype == "solo_virtual_live":
        return "solo_live"
    if vtype == "virtual_message":
        return "special_message"
    if vtype == "cheerful_carnival" or "アフターライブ" in name:
        return "after_live"
    if any(k in name for k in ("BIRTHDAY", "ANNIVERSARY", "HAPPY BIRTHDAY", "HAPPY ANNIVERSARY", "誕生日", "記念日")):
        return "birthday"
    return "other"


class VirtualLiveCatalog:
    """Indexes all JP Virtual Lives, Paid Solo/After Lives, Special Messages, and Connect Lives."""

    def __init__(self, abcache: AbcacheIndex, mv_catalog: Any) -> None:
        self._ab = abcache
        self._mv = mv_catalog
        self._loaded = False
        self._lives: list[dict[str, Any]] = []
        self._lives_by_id: dict[int, dict[str, Any]] = {}
        self._raw_by_id: dict[int, dict[str, Any]] = {}
        self._char3ds: dict[int, dict[str, Any]] = {}
        self._costume3d_models: dict[int, dict[str, Any]] = {}
        self._costume3ds: dict[int, dict[str, Any]] = {}
        self._musics: dict[int, dict[str, Any]] = {}
        self._vocals: dict[int, dict[str, Any]] = {}
        self._paid_by_vl: dict[int, list[dict[str, Any]]] = {}
        self._archives_by_vl: dict[int, list[dict[str, Any]]] = {}
        self._connect_data_cache: dict[str, dict[str, Any]] = {}

    def reset(self) -> None:
        self._loaded = False
        self._lives.clear()
        self._lives_by_id.clear()
        self._raw_by_id.clear()
        self._connect_data_cache.clear()

    def ensure_loaded(self, force: bool = False) -> None:
        if self._loaded and not force:
            return
        ensure_vl_master_db(force=force)

        def _load_json(fn: str) -> Any:
            p = MASTER_DIR / fn
            return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else []

        vls = _load_json("virtualLives.json")
        paid_rows = _load_json("paidVirtualLives.json")
        archive_rows = _load_json("streamingLiveArchives.json")
        char3d_rows = _load_json("character3ds.json")
        c3d_rows = _load_json("costume3ds.json")
        c3dm_rows = _load_json("costume3dModels.json")
        music_rows = _load_json("musics.json")
        vocal_rows = _load_json("musicVocals.json")

        self._char3ds = {int(r["id"]): r for r in char3d_rows}
        self._costume3ds = {int(r["id"]): r for r in c3d_rows}
        # Map costume3dId -> preferred costume3dModel row
        self._costume3d_models = {}
        for r in c3dm_rows:
            cid3d = int(r.get("costume3dId") or 0)
            if cid3d and cid3d not in self._costume3d_models:
                self._costume3d_models[cid3d] = r
        self._musics = {int(r["id"]): r for r in music_rows}
        self._vocals = {int(r["id"]): r for r in vocal_rows}

        self._paid_by_vl = {}
        for p in paid_rows:
            self._paid_by_vl.setdefault(int(p.get("virtualLiveId") or 0), []).append(p)

        self._archives_by_vl = {}
        for a in archive_rows:
            self._archives_by_vl.setdefault(int(a.get("virtualLiveId") or 0), []).append(a)

        sizes = self._ab.sizes
        self._lives = []
        self._lives_by_id = {}
        self._raw_by_id = {}

        for vl in vls:
            vid = int(vl["id"])
            vtype = str(vl.get("virtualLiveType") or "normal")
            # Hide Connect Live (streaming): real-time mocap & voice-actor MCs were SSE-streamed and are absent from CDN timelines
            if vtype == "streaming":
                continue
            self._raw_by_id[vid] = vl
            ab = str(vl.get("assetbundleName") or "")
            cat = _classify_live(vl)
            paid_entries = self._paid_by_vl.get(vid, [])
            archives = self._archives_by_vl.get(vid, [])
            is_paid = bool(paid_entries) or vtype in ("streaming", "solo_virtual_live")

            # Resolve best available banner bundle
            banner_bundle = ""
            if ab and f"virtual_live/select/banner/{ab}" in sizes:
                banner_bundle = f"virtual_live/select/banner/{ab}"
            elif paid_entries:
                for pe in paid_entries:
                    icon_ab = str(pe.get("iconAssetbundleName") or "")
                    if icon_ab and f"paid_virtual_live/thumbnail/{icon_ab}" in sizes:
                        banner_bundle = f"paid_virtual_live/thumbnail/{icon_ab}"
                        break
                    bg_ab = str(pe.get("backgroundAssetbundleName") or "")
                    if bg_ab and f"paid_virtual_live/bg/{bg_ab}" in sizes:
                        banner_bundle = f"paid_virtual_live/bg/{bg_ab}"
                        break
            if not banner_bundle and f"streaming_live/live_ticket/{vid}" in sizes:
                banner_bundle = f"streaming_live/live_ticket/{vid}"

            banner_key = _safe_key(banner_bundle) if banner_bundle else ""
            banner_cached = bool(banner_key and (VL_BANNER_THUMBS_DIR / f"{banner_key}.webp").is_file())

            # Collect unique character IDs
            char_ids: list[int] = []
            seen_c: set[int] = set()
            for vc in vl.get("virtualLiveCharacters") or []:
                c3d = self._char3ds.get(int(vc.get("character3dId") or 0))
                cid = int(c3d.get("characterId") or 0) if c3d else 0
                if 1 <= cid <= 26 and cid not in seen_c:
                    seen_c.add(cid)
                    char_ids.append(cid)

            setlists = sorted(vl.get("virtualLiveSetlists") or [], key=lambda s: int(s.get("seq") or 0))
            mc_count = sum(1 for s in setlists if s.get("virtualLiveSetlistType") in ("mc", "mc_timeline", "virtual_message"))
            music_count = sum(1 for s in setlists if s.get("virtualLiveSetlistType") == "music")

            # Check asset availability
            has_connect_data = bool(vtype == "streaming" and ab and f"streaming_live/data/{ab}" in sizes)
            has_full_archive = any(
                f"streaming_live/archive/{a.get('assetbundleName')}" in sizes
                for a in archives
            )

            # Determine units from paid_entries or character IDs
            units = list(paid_entries[0].get("units") or []) if paid_entries else []
            if not units and char_ids:
                u_set: list[str] = []
                for cid in char_ids:
                    ch = self._mv.characters.get(cid)
                    u = str(ch.get("unit") or "") if ch else ""
                    if u and u not in u_set:
                        u_set.append(u)
                units = u_set

            start_at = int(vl.get("startAt") or 0)
            entry = {
                "id": vid,
                "name": str(vl.get("name") or f"Virtual Live #{vid}"),
                "type": vtype,
                "category": cat,
                "assetbundleName": ab,
                "isPaid": is_paid,
                "hasFullArchive": has_full_archive,
                "hasConnectData": has_connect_data,
                "archiveParts": len(archives),
                "startAt": start_at,
                "mcCount": mc_count,
                "musicCount": music_count,
                "chapterCount": len(setlists),
                "characterIds": char_ids,
                "units": units,
                "bannerBundle": banner_bundle,
                "bannerKey": banner_key,
                "bannerCached": banner_cached,
            }
            self._lives.append(entry)
            self._lives_by_id[vid] = entry

        # Sort newest first (by startAt descending, then id descending)
        self._lives.sort(key=lambda x: (x["startAt"], x["id"]), reverse=True)
        self._loaded = True

    def list_lives(self) -> dict[str, Any]:
        self.ensure_loaded()
        counts: dict[str, int] = {"all": len(self._lives)}
        for lv in self._lives:
            c = lv["category"]
            counts[c] = counts.get(c, 0) + 1
        return {
            "ok": True,
            "counts": counts,
            "lives": self._lives,
        }

    def resolve_character3d(self, char3d_id: int) -> dict[str, Any]:
        """Resolve a character3dId into exact V2 body/face/head model names & colors."""
        self.ensure_loaded()
        c3d = self._char3ds.get(int(char3d_id))
        if not c3d:
            # Fallback to default Miku
            ch = self._mv.characters.get(21, {})
            return {
                "character3dId": int(char3d_id),
                "characterId": 21,
                "name": ch.get("name", "Miku"),
                "heightCm": float(ch.get("height", 158.0)),
                "isMale": False,
                "bodyType": ch.get("bodyType", "ladies_s"),
                "skinColor": ch.get("skinColor", "#fff5e8"),
                "skinShadow1": ch.get("skinShadow1", "#f4b6cd"),
                "skinShadow2": ch.get("skinShadow2", "#e982a5"),
                "bodyName": ch.get("defaultBody", "21/0001"),
                "bodyColorBundle": "",
                "faceName": ch.get("defaultFace", "21/0001"),
                "headName": "",
                "headColorBundle": "",
            }

        cid = int(c3d.get("characterId") or 21)
        ch = self._mv.characters.get(cid, {})
        body_type = str(ch.get("bodyType") or "ladies_m")
        is_male = ch.get("figure") in ("mens", "boys")

        def _extract_part(costume3d_id: int, part_kind: str) -> tuple[str, str]:
            if not costume3d_id:
                return "", ""
            m = self._costume3d_models.get(int(costume3d_id))
            if not m:
                return "", ""
            ab = str(m.get("assetbundleName") or "")
            col = str(m.get("colorAssetbundleName") or "")
            # Convert assetbundleName (e.g. body_0001_21 or head_0001_21) into V2 relative key (e.g. 21/0001)
            # Check abcache directly via costume catalog patterns
            sizes = self._ab.sizes
            # Common pattern: <part>_<num>_<cid> or <cid>/<num>
            # Let's check exact costume3d in CostumeCatalog first
            if hasattr(self._mv, "costumes"):
                self._mv.costumes.ensure_loaded()
                char_c = self._mv.costumes._by_char.get(cid, {})
                bucket = "body" if part_kind == "body" else ("hair" if part_kind == "hair" else "head")
                for item in char_c.get(bucket, []):
                    if int(item.get("id") or 0) == int(costume3d_id):
                        return str(item.get("assetName") or ""), str(item.get("colorBundle") or "")
            # Fallback: parse costume3dModel assetbundleName directly (omit raw numeric color code)
            if "/" in ab:
                return ab, ""
            return "", ""

        body_id = int(c3d.get("bodyCostume3dId") or 0)
        hair_id = int(c3d.get("hairCostume3dId") or 0)
        head_id = int(c3d.get("headCostume3dId") or 0)

        body_name, body_col = _extract_part(body_id, "body")
        face_name, _ = _extract_part(hair_id, "hair")
        head_name, head_col = _extract_part(head_id, "head")

        # Properly resolve head_and_hair (hah:...) costumes into effective face + head
        if hasattr(self._mv, "costumes") and head_name:
            try:
                eff_face, eff_head, eff_hcol = self._mv.costumes.resolve_effective_head_face(
                    cid, face_name or str(ch.get("defaultFace") or f"{cid:02d}/0001"), head_name, head_col
                )
                face_name, head_name, head_col = eff_face, eff_head, eff_hcol
            except Exception:
                pass

        # Validate against abcache; fall back to character default if missing
        sizes = self._ab.sizes
        if not body_name or f"live_pv/model/characterv2/body/{body_name}/{body_type}" not in sizes:
            body_name = str(ch.get("defaultBody") or f"{cid:02d}/0001")
            body_col = ""
        if not face_name or f"live_pv/model/characterv2/face/{face_name}" not in sizes:
            face_name = str(ch.get("defaultFace") or f"{cid:02d}/0001")
        if head_name and (
            f"live_pv/model/characterv2/head_optional/{head_name}" not in sizes
            and f"live_pv/model/character/head_optional/{head_name}" not in sizes
        ):
            head_name = ""
            head_col = ""

        # Prefer authentic Japanese character name for Japanese MC subtitles
        jp_name = str(c3d.get("name") or "")
        if "（" in jp_name:
            jp_name = jp_name.split("（", 1)[0].strip()
        if not jp_name:
            jp_name = str(ch.get("name") or ch.get("shortName") or f"Char {cid}")

        return {
            "character3dId": int(char3d_id),
            "characterId": cid,
            "name": jp_name,
            "heightCm": float(ch.get("height", 158.0)),
            "isMale": is_male,
            "bodyType": body_type,
            "skinColor": str(ch.get("skinColor") or "#fff5e8"),
            "skinShadow1": str(ch.get("skinShadow1") or "#f4b6cd"),
            "skinShadow2": str(ch.get("skinShadow2") or "#e982a5"),
            "bodyName": body_name,
            "bodyColorBundle": body_col,
            "faceName": face_name,
            "headName": head_name,
            "headColorBundle": head_col,
        }

    def _parse_connect_live_data(self, ab: str) -> dict[str, Any]:
        """Download (7-15 KB) and parse streaming_live/data/<ab> StreamingLiveData ScriptableObject."""
        if ab in self._connect_data_cache:
            return self._connect_data_cache[ab]
        rel = f"streaming_live/data/{ab}"
        if rel not in self._ab.sizes:
            return {}
        bp = BUNDLES_DIR / rel
        if not bp.is_file():
            try:
                download_bundles([rel], workers=2)
            except Exception:
                return {}
        if not bp.is_file():
            return {}
        try:
            env = UnityPy.load(str(bp))
            for obj in env.objects:
                if obj.type.name != "MonoBehaviour":
                    continue
                tree = obj.read_typetree()
                if "stageName" in tree and "musics" in tree:
                    self._connect_data_cache[ab] = tree
                    return tree
        except Exception:
            pass
        return {}

    def get_live_detail(self, vl_id: int) -> dict[str, Any]:
        """Return full setlist chapters, performer cast, and Connect Live tracks for a Virtual Live."""
        self.ensure_loaded()
        vid = int(vl_id)
        summary = self._lives_by_id.get(vid)
        raw = self._raw_by_id.get(vid)
        if not summary or not raw:
            return {"ok": False, "error": f"Virtual Live #{vid} not found."}

        sizes = self._ab.sizes
        vtype = summary["type"]
        ab = summary["assetbundleName"]
        chapters: list[dict[str, Any]] = []

        if vtype == "streaming":
            # Parse Connect Live StreamingLiveData (song/overture timelines + stage + cast)
            data = self._parse_connect_live_data(ab)
            stage_name = str(data.get("stageName") or "base")
            sl_chars = data.get("characters") or []
            musics = data.get("musics") or []
            for idx, m in enumerate(musics, start=1):
                tl_name = str(m.get("TimelineAssetName") or "")
                cue_name = str(m.get("CueAssetName") or "")
                music_id = int(m.get("MusicId") or 0)
                tl_bundle = f"streaming_live/timeline/{tl_name}" if tl_name and f"streaming_live/timeline/{tl_name}" in sizes else ""
                cue_bundle = f"streaming_live/music/{cue_name}" if cue_name and f"streaming_live/music/{cue_name}" in sizes else ""
                if not tl_bundle and not cue_bundle:
                    continue
                if tl_name.lower().startswith("dummy") or str(m.get("Name") or "").lower().startswith("dummy"):
                    continue
                m_title = str(m.get("Name") or "")
                if music_id and music_id in self._musics:
                    m_title = f"{self._musics[music_id].get('title', m_title)}"
                # Map participating Connect Live character IDs
                cids: list[int] = []
                for cd in m.get("CharacterDatas") or []:
                    ci = int(cd.get("CharacterIndex") or 0)
                    cost_i = int(cd.get("CostumeIndex") or 0)
                    if 0 <= ci < len(sl_chars):
                        costumes = sl_chars[ci].get("CostumeData") or []
                        if 0 <= cost_i < len(costumes):
                            cid = int(costumes[cost_i].get("CharacterDataId") or 0)
                            if 1 <= cid <= 26 and cid not in cids:
                                cids.append(cid)
                chapters.append({
                    "seq": idx,
                    "kind": "connect_music",
                    "title": m_title or f"Track {idx}",
                    "subtitle": f"Connect Live Stage Show ({tl_name})",
                    "stageName": stage_name,
                    "timelineAssetName": tl_name,
                    "timelineBundle": tl_bundle,
                    "cueAssetName": cue_name,
                    "cueBundle": cue_bundle,
                    "musicId": music_id,
                    "characterIds": cids,
                    "decorations": [
                        str(d.get("DecorationAssetName") or "")
                        for d in (m.get("DecorationDatas") or [])
                        if d.get("DecorationAssetName")
                    ],
                    "characterDatas": m.get("CharacterDatas") or [],
                })

            archives = []
            for arch in self._archives_by_vl.get(vid, []):
                a_ab = str(arch.get("assetbundleName") or "")
                a_bundle = f"streaming_live/archive/{a_ab}"
                if a_bundle in sizes:
                    archives.append({
                        "part": int(arch.get("virtualLivePart") or 1),
                        "playTime": str(arch.get("playTime") or ""),
                        "bundle": a_bundle,
                        "sizeMB": round(sizes[a_bundle] / (1024 * 1024), 1),
                        "setlists": arch.get("streamingLiveSetlists") or [],
                    })

            return {
                "ok": True,
                "live": summary,
                "stageName": stage_name,
                "chapters": chapters,
                "archives": archives,
                "connectNote": (
                    "Connect Live real-time character mocap & voice-actor MCs were streamed live over SSE and are not archived as timeline animations on JP CDN; full 3D concert arenas, stage lighting shows, decorations, and live concert audio play in free-roam 3D."
                ),
            }

        # Standard / After Live / Birthday / Solo VL / Special Message / Beginner
        raw_setlists = sorted(raw.get("virtualLiveSetlists") or [], key=lambda s: int(s.get("seq") or 0))
        mc_num = 0
        song_num = 0
        for s in raw_setlists:
            stype = str(s.get("virtualLiveSetlistType") or "")
            s_ab = str(s.get("assetbundleName") or "")
            stage_id = int(s.get("virtualLiveStageId") or 1)
            seq = int(s.get("seq") or (len(chapters) + 1))

            if stype in ("mc", "mc_timeline", "virtual_message"):
                mc_num += 1
                is_tl = (stype in ("mc_timeline", "virtual_message") and f"virtual_live/mc/timeline/{s_ab}" in sizes) or (
                    f"virtual_live/mc/timeline/{s_ab}" in sizes and f"virtual_live/mc/scenario/{s_ab}" not in sizes
                )
                mc_bundle = f"virtual_live/mc/timeline/{s_ab}" if is_tl else f"virtual_live/mc/scenario/{s_ab}"
                voice_bundle = f"virtual_live/mc/voice/{s_ab}" if f"virtual_live/mc/voice/{s_ab}" in sizes else ""
                if mc_bundle not in sizes:
                    continue
                chapters.append({
                    "seq": seq,
                    "kind": "mc_timeline" if is_tl else "mc_scenario",
                    "title": "Special Message" if stype == "virtual_message" else f"MC #{mc_num}",
                    "subtitle": f"{'Timeline MC' if is_tl else 'Stage MC'} ({s_ab})",
                    "assetbundleName": s_ab,
                    "mcBundle": mc_bundle,
                    "voiceBundle": voice_bundle,
                    "stageId": stage_id,
                    "musicId": int(s.get("musicId") or 0),
                    "characterIds": summary["characterIds"],
                })
            elif stype == "music":
                song_num += 1
                music_id = int(s.get("musicId") or 0)
                vocal_id = int(s.get("musicVocalId") or 0)
                mv_data_id = int(s.get("musicVideoDataId") or 0)
                m_info = self._musics.get(music_id, {})
                v_info = self._vocals.get(vocal_id, {})

                # Resolve VL timeline override first: when a dedicated live_pv/virtual_live/timeline/*
                # exists, it ALREADY owns Stage, StageDecoration0, AmbientLight, Character0..4AmbientLight,
                # Fog, FlareLight, MeshTrack spotlights, and EffectTracks! Loading 3DMV stage/light/effect/penlight
                # on top causes severe lighting & stage animation conflicts (blackout strobes / red fog).
                tl_bundles: list[str] = []
                mv_data_bundle = ""
                music_ext_bundle = ""
                matched_mk = ""
                mv_keys: list[str] = []
                if mv_data_id:
                    mv_keys.append(str(mv_data_id))
                    mv_keys.append(f"{mv_data_id:04d}")
                # Always prefer authoritative musicId BEFORE legacy s_ab prefix (early 2020-2021 VLs used
                # sequential performance_data prefixes like '0026_umiyuri' for musicId=75, which otherwise
                # collided with unrelated 3DMVs like 0026 Bring It On and left the 5th member T-posing!).
                if music_id:
                    k4 = f"{music_id:04d}"
                    if k4 not in mv_keys:
                        mv_keys.append(k4)
                if s_ab:
                    p0 = s_ab.split("_")[0]
                    if p0 and p0 not in mv_keys:
                        mv_keys.append(p0)

                vl_tl_override = ""
                if s_ab:
                    for folder in ([f"{music_id:04d}"] if music_id else []) + [s_ab.split("_")[0]]:
                        if not folder:
                            continue
                        cand = f"live_pv/virtual_live/timeline/{folder}/{s_ab}"
                        if cand in sizes:
                            vl_tl_override = cand
                            break
                if not vl_tl_override and mv_data_id:
                    for mk_c in (str(mv_data_id), f"{mv_data_id:04d}"):
                        cand = f"live_pv/virtual_live/timeline/{mk_c}/{mk_c}_001"
                        if cand in sizes:
                            vl_tl_override = cand
                            break

                for mk in mv_keys:
                    if vl_tl_override:
                        # Only load character (+ optional camera for [C] Director Cam); VL timeline owns stage/light/effect/fog
                        subs = ("character", "camera")
                    else:
                        # Legacy fallback when no VL-specific timeline exists
                        subs = ("stage", "character", "camera", "light", "effect", "penlight")
                    base_tls = [
                        f"live_pv/timeline/{mk}/{sub}"
                        for sub in subs
                        if f"live_pv/timeline/{mk}/{sub}" in sizes
                    ]
                    if base_tls or f"live_pv/mv_data/{mk}" in sizes:
                        tl_bundles.extend(base_tls)
                        matched_mk = mk
                        if f"live_pv/mv_data/{mk}" in sizes:
                            mv_data_bundle = f"live_pv/mv_data/{mk}"
                        if f"virtual_live/live/music_extension_model/{mk}" in sizes:
                            music_ext_bundle = f"virtual_live/live/music_extension_model/{mk}"
                        break

                if not music_ext_bundle:
                    for mk in mv_keys:
                        if f"virtual_live/live/music_extension_model/{mk}" in sizes:
                            music_ext_bundle = f"virtual_live/live/music_extension_model/{mk}"
                            break

                if vl_tl_override and vl_tl_override not in tl_bundles:
                    tl_bundles.append(vl_tl_override)

                tl_bundle = tl_bundles[0] if tl_bundles else ""

                perf_bundle = f"virtual_live/live/performance_data/{s_ab}" if f"virtual_live/live/performance_data/{s_ab}" in sizes else ""
                vocal_ab = str(v_info.get("assetbundleName") or "")
                music_bundle = f"music/long/{vocal_ab}" if vocal_ab and f"music/long/{vocal_ab}" in sizes else ""
                if not music_bundle and vocal_ab and f"music/short/{vocal_ab}" in sizes:
                    music_bundle = f"music/short/{vocal_ab}"

                char3d_ids: list[int] = []
                char_ids: list[int] = []
                for k in ("character3dId1", "character3dId2", "character3dId3", "character3dId4", "character3dId5", "character3dId6"):
                    v = int(s.get(k) or 0)
                    if v > 0:
                        char3d_ids.append(v)
                        c3d = self._char3ds.get(v)
                        if c3d:
                            char_ids.append(int(c3d.get("characterId") or 0))

                chapters.append({
                    "seq": seq,
                    "kind": "music",
                    "title": str(m_info.get("title") or f"Song #{song_num}"),
                    "subtitle": str(v_info.get("caption") or f"Music ID {music_id}"),
                    "assetbundleName": s_ab,
                    "mvKey": matched_mk or (f"{music_id:04d}" if music_id else ""),
                    "timelineBundle": tl_bundle,
                    "timelineBundles": tl_bundles,
                    "vlTimelineBundle": vl_tl_override,
                    "mvDataBundle": mv_data_bundle,
                    "musicExtensionBundle": music_ext_bundle,
                    "performanceBundle": perf_bundle,
                    "musicBundle": music_bundle,
                    "musicId": music_id,
                    "musicVocalId": vocal_id,
                    "stageId": stage_id,
                    "character3dIds": char3d_ids,
                    "characterIds": char_ids or summary["characterIds"],
                })

        return {
            "ok": True,
            "live": summary,
            "chapters": chapters,
            "archives": [],
            "connectNote": "",
        }
