"""Character, 3DMV song, mv_data, and bundle dependency catalog."""

from __future__ import annotations

import json
from typing import Any

import UnityPy

from .abcache_index import AbcacheIndex, scan_local_bundles
from .config import BUNDLES_DIR, MASTER_DIR, UNIT_COLORS, UNIT_LABELS, UNITY_FALLBACK_VERSION, get_body_type
from .costume_catalog import CostumeCatalog

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION

BASE_SHADER_BUNDLES = [
    "shader/common",
    "shader/live",
    "shader/extend_live",
    "shader/particles",
    "shader/rp_common",
    "shader/sandbox",
    "shader/unlit",
    "live_pv/model/characterv2/face/common",
    "live_pv/model/character_settings/water_eye_preset",
]


def resolve_music_id(mv_id: str) -> int:
    """Resolve the 4-digit musicId in musics.json for both base 4-digit and 6-digit variant MVs."""
    if not mv_id or not mv_id.isdigit():
        return -1
    if len(mv_id) == 6 and mv_id[0] in ("1", "2", "3"):
        return int(mv_id[1:5])
    return int(mv_id)


class MvCatalog:
    """Indexes characters, musics, vocals, 3DMVs, and per-MV bundle dependency trees."""

    def __init__(self, abcache: AbcacheIndex, costumes: CostumeCatalog) -> None:
        self._ab = abcache
        self._costumes = costumes
        self.characters: dict[int, dict[str, Any]] = {}
        self.char_unit_to_char: dict[int, int] = {}
        self.outside_characters: dict[int, str] = {}
        self.musics: dict[int, dict[str, Any]] = {}
        self.vocals_by_music: dict[int, list[dict[str, Any]]] = {}
        self.mv_list: list[dict[str, Any]] = []

    def load(self) -> None:
        local = scan_local_bundles()
        self._load_characters()
        self._load_musics(local)

    def _load_characters(self) -> None:
        raw = json.loads((MASTER_DIR / "gameCharacters.json").read_text(encoding="utf-8"))
        out_path = MASTER_DIR / "outsideCharacters.json"
        self.outside_characters = {}
        if out_path.is_file():
            try:
                for oc in json.loads(out_path.read_text(encoding="utf-8")):
                    self.outside_characters[int(oc["id"])] = str(oc.get("name") or f"Guest {oc['id']}")
            except Exception:
                pass

        unit_by_char: dict[int, dict[str, Any]] = {}
        self.char_unit_to_char = {}
        gcu_path = MASTER_DIR / "gameCharacterUnits.json"
        if gcu_path.is_file():
            for u in json.loads(gcu_path.read_text(encoding="utf-8")):
                uid = int(u["id"])
                cid = int(u["gameCharacterId"])
                self.char_unit_to_char[uid] = cid
                if cid not in unit_by_char:
                    unit_by_char[cid] = u

        sizes = self._ab.sizes
        self.characters = {}
        for c in raw:
            cid = int(c["id"])
            unit = c.get("unit", "piapro")
            uinfo = unit_by_char.get(cid, {})
            first_en = (c.get("firstNameEnglish") or "").strip().title()
            given_en = (c.get("givenNameEnglish") or "").strip().title()
            if cid in (25, 26) and given_en:
                given_en = given_en.upper()
            full_en = f"{first_en} {given_en}".strip() if first_en else given_en
            short_name = given_en or full_en or str(c.get("givenName") or f"Char {cid}")
            jp_name = f"{c.get('firstName', '')} {c.get('givenName', '')}".strip()
            btype = get_body_type(c.get("figure", "ladies"), c.get("breastSize", "m"))
            bnw_cand = f"{cid:02d}/9001"
            bnw_bundle = f"live_pv/model/characterv2/body/{bnw_cand}/{btype}"
            bnw_body = bnw_cand if (not sizes or bnw_bundle in sizes) else f"{cid:02d}/0001"
            self.characters[cid] = {
                "id": cid,
                "name": full_en or jp_name,
                "shortName": short_name,
                "jpName": jp_name,
                "unit": unit,
                "unitLabel": UNIT_LABELS.get(unit, unit),
                "color": uinfo.get("colorCode") or UNIT_COLORS.get(unit, "#33ccbb"),
                "skinColor": uinfo.get("skinColorCode") or "#fff5e8",
                "skinShadow1": uinfo.get("skinShadowColorCode1") or "#f4b6cd",
                "skinShadow2": uinfo.get("skinShadowColorCode2") or "#e982a5",
                "height": float(c.get("height", 158.0)),
                "figure": c.get("figure", "ladies"),
                "breastSize": c.get("breastSize", "m"),
                "bodyType": btype,
                "defaultBody": f"{cid:02d}/0001",
                "bnwBody": bnw_body,
                "defaultFace": f"{cid:02d}/0001",
                "defaultBodyThumb": f"body_default_{cid:02d}",
                "bnwBodyThumb": f"cos_3rd_body_{cid:02d}",
                "defaultFaceThumb": f"hair_default_{cid:02d}",
            }

    def _format_vocal_caption(self, v: dict[str, Any]) -> str:
        vtype = str(v.get("musicVocalType") or "")
        base_cap = str(v.get("caption") or v.get("assetbundleName") or "")
        singers: list[str] = []
        for entry in v.get("characters") or []:
            ctype = entry.get("characterType")
            cid = int(entry.get("characterId", 0) or 0)
            if ctype == "game_character":
                ch = self.characters.get(cid)
                singers.append(ch["shortName"] if ch else f"Char {cid}")
            elif ctype == "outside_character":
                singers.append(self.outside_characters.get(cid, f"Guest {cid}"))

        singer_str = " & ".join(singers) if len(singers) <= 2 else (", ".join(singers[:3]) + (f" +{len(singers)-3}" if len(singers) > 3 else ""))
        if vtype == "another_vocal":
            return f"Another Vocal: {singer_str}" if singer_str else base_cap
        if vtype == "original_song":
            return f"Original ({singer_str})" if singer_str else f"Original / {base_cap}"
        if vtype == "virtual_singer":
            if len(singers) == 6 and set(singers) == {"Miku", "Rin", "Len", "Luka", "MEIKO", "KAITO"}:
                return "VS ver. (All 6)"
            return f"VS ver. ({singer_str})" if singer_str else base_cap
        if vtype == "instrumental":
            return "Instrumental"
        return base_cap

    def _load_musics(self, local: set[str]) -> None:
        sizes = self._ab.sizes
        musics_raw = json.loads((MASTER_DIR / "musics.json").read_text(encoding="utf-8"))
        vocals_raw = json.loads((MASTER_DIR / "musicVocals.json").read_text(encoding="utf-8"))
        self.musics = {int(m["id"]): m for m in musics_raw}

        # Resolve true 3DMV performer counts from musicVideoCharacters.json (grouped by defaultMusicType)
        # with musicDanceMembers.json fallback (musics.json dancerCount defaults to 1 on most songs).
        mvc_counts: dict[int, dict[str, int]] = {}
        mvc_path = MASTER_DIR / "musicVideoCharacters.json"
        if mvc_path.is_file():
            try:
                for row in json.loads(mvc_path.read_text(encoding="utf-8")):
                    mid = int(row.get("musicId") or 0)
                    mtype = str(row.get("defaultMusicType") or "")
                    if mid > 0:
                        by_t = mvc_counts.setdefault(mid, {})
                        by_t[mtype] = by_t.get(mtype, 0) + 1
            except Exception:
                pass
        mdm_counts: dict[int, int] = {}
        mdm_path = MASTER_DIR / "musicDanceMembers.json"
        if mdm_path.is_file():
            try:
                for row in json.loads(mdm_path.read_text(encoding="utf-8")):
                    mid = int(row.get("musicId") or 0)
                    if mid > 0:
                        cnt = sum(1 for k in ("characterId1", "characterId2", "characterId3", "characterId4", "characterId5") if row.get(k))
                        if cnt > mdm_counts.get(mid, 0):
                            mdm_counts[mid] = cnt
            except Exception:
                pass
        self.vocals_by_music = {}
        for v in vocals_raw:
            mid = int(v["musicId"])
            ab = v.get("assetbundleName", "")
            bundle = f"music/long/{ab}"
            if sizes and bundle not in sizes:
                continue
            self.vocals_by_music.setdefault(mid, []).append(
                {
                    "id": int(v["id"]),
                    "type": v.get("musicVocalType", ""),
                    "caption": self._format_vocal_caption(v),
                    "rawCaption": v.get("caption", ab),
                    "assetbundleName": ab,
                    "bundle": bundle,
                    "downloaded": bundle in local,
                    "size": sizes.get(bundle, 0),
                }
            )

        mv_bundles = sorted(b for b in sizes if b.startswith("live_pv/mv_data/"))
        mvs: list[dict[str, Any]] = []
        base_mv_ids: set[str] = set()
        for b in mv_bundles:
            mv_id = b.split("/")[-1]
            if len(mv_id) != 4 or not mv_id.isdigit():
                continue
            music_id = int(mv_id)
            m = self.musics.get(music_id)
            if not m:
                continue
            base_mv_ids.add(mv_id)
            tl_bundles = [
                f"live_pv/timeline/{mv_id}/{t}"
                for t in ("character", "camera", "stage", "effect", "light", "penlight")
                if f"live_pv/timeline/{mv_id}/{t}" in sizes
            ]
            has_cutin = (
                f"live_pv/timeline/{mv_id}/cutin" in sizes
                and (
                    f"live_pv/mv_data/1{mv_id}0" in sizes
                    or f"live_pv/mv_data/2{mv_id}0" in sizes
                )
            )
            solo_vl_cand = f"3{mv_id}0"
            solo_vl_mv_id = solo_vl_cand if f"live_pv/mv_data/{solo_vl_cand}" in sizes else ""
            featured = mv_id in ("0730", "0585")
            if featured:
                dancer_cnt = 26
            else:
                by_t = mvc_counts.get(music_id)
                dancer_cnt = max(by_t.values()) if by_t else (mdm_counts.get(music_id) or int(m.get("dancerCount", 0) or 0) or 1)
            mvs.append(
                {
                    "mvId": mv_id,
                    "musicId": music_id,
                    "baseMvId": mv_id,
                    "soloVlMvId": solo_vl_mv_id,
                    "isSoloVl": False,
                    "title": m.get("title") or f"MV {mv_id}",
                    "composer": m.get("composer") or "",
                    "fillerSec": float(m.get("fillerSec", 0.0) or 0.0),
                    "durationEst": float(m.get("secForMusicScoreMaker", 120.0) or 120.0),
                    "dancerCount": dancer_cnt,
                    "jacketAsset": m.get("assetbundleName") or "",
                    "timelineBytes": sum(sizes.get(tb, 0) for tb in tl_bundles),
                    "mvDataDownloaded": b in local,
                    "timelinesDownloaded": bool(tl_bundles) and all(tb in local for tb in tl_bundles),
                    "hasCutIn": has_cutin,
                    "vocals": self.vocals_by_music.get(music_id, []),
                    "featured": featured,
                }
            )

        # Include Solo Virtual Live 3DMVs (30xxxx) that do not have a 4-digit base 3DMV
        for b in mv_bundles:
            mv_id = b.split("/")[-1]
            if len(mv_id) != 6 or not mv_id.startswith("3") or not mv_id.isdigit():
                continue
            base_id = mv_id[1:5]
            if base_id in base_mv_ids:
                continue
            music_id = int(base_id)
            m = self.musics.get(music_id)
            if not m:
                continue
            tl_bundles = [
                f"live_pv/timeline/{mv_id}/{t}"
                for t in ("character", "camera", "stage", "effect", "light", "penlight")
                if f"live_pv/timeline/{mv_id}/{t}" in sizes
            ]
            mvs.append(
                {
                    "mvId": mv_id,
                    "musicId": music_id,
                    "baseMvId": mv_id,
                    "soloVlMvId": mv_id,
                    "isSoloVl": True,
                    "title": m.get("title") or f"MV {mv_id}",
                    "composer": m.get("composer") or "",
                    "fillerSec": float(m.get("fillerSec", 0.0) or 0.0),
                    "durationEst": float(m.get("secForMusicScoreMaker", 120.0) or 120.0),
                    "dancerCount": 1,
                    "jacketAsset": m.get("assetbundleName") or "",
                    "timelineBytes": sum(sizes.get(tb, 0) for tb in tl_bundles),
                    "mvDataDownloaded": b in local,
                    "timelinesDownloaded": bool(tl_bundles) and all(tb in local for tb in tl_bundles),
                    "hasCutIn": False,
                    "vocals": self.vocals_by_music.get(music_id, []),
                    "featured": False,
                }
            )

        def sort_key(item: dict[str, Any]) -> tuple[int, str, int]:
            if item["mvId"] == "0730":
                return (0, "0", 0)
            if item["mvId"] == "0585":
                return (1, "0", 0)
            return (2, f"{item['musicId']:04d}", 1 if item.get("isSoloVl") else 0)

        mvs.sort(key=sort_key)
        self.mv_list = mvs

    def read_mv_data(self, mv_id: str) -> dict[str, Any] | None:
        """Read `live_pv/mv_data/{mv_id}` via UnityPy and resolve slot & stage metadata."""
        p = BUNDLES_DIR / "live_pv" / "mv_data" / mv_id
        if not p.is_file():
            return None
        sizes = self._ab.sizes
        env = UnityPy.load(str(p))
        for obj in env.objects:
            if obj.type.name != "MonoBehaviour":
                continue
            tree = obj.read_typetree()
            if "characterInfos" not in tree or "stageInfo" not in tree:
                continue

            slots: list[dict[str, Any]] = []
            for idx, ci in enumerate(tree.get("characterInfos", [])):
                raw_id = int(ci.get("id", 21))
                cid = self.char_unit_to_char.get(raw_id, raw_id)
                ch = self.characters.get(cid, self.characters.get(21, {}))
                btype = ch.get("bodyType", "ladies_s")
                body_name = ci.get("body") or f"{raw_id:02d}/0001"
                hair_name = ci.get("face") or f"{raw_id:02d}/0001"
                head_opt = ci.get("headOptional") or ""
                if hair_name.endswith("/0000"):
                    hair_name = f"{raw_id:02d}/0001"

                body_bundle = f"live_pv/model/characterv2/body/{body_name}/{btype}"
                if body_bundle not in sizes:
                    alt = f"live_pv/model/characterv2/body/{cid:02d}/0001/{btype}"
                    if alt in sizes:
                        body_name = f"{cid:02d}/0001"
                        body_bundle = alt
                face_bundle = f"live_pv/model/characterv2/face/{hair_name}"
                if face_bundle not in sizes:
                    alt_face = f"live_pv/model/characterv2/face/{cid:02d}/0001"
                    if alt_face in sizes:
                        hair_name = f"{cid:02d}/0001"
                        face_bundle = alt_face

                head_color_bundle = ci.get("headOptionalColorVariation") or ""
                head_display = self._costumes.resolve_name(cid, "head", head_opt, "None") if head_opt else "None"
                head_thumb = self._costumes.resolve_thumb(cid, "head", head_opt) if head_opt else ""
                if not head_opt:
                    split = self._costumes.split_official_face(cid, hair_name)
                    if split:
                        hair_name = split["faceName"]
                        head_opt = split["headName"]
                        head_display = split["headDisplayName"]
                        head_thumb = split["headThumb"]
                        head_color_bundle = split["headColorBundle"]
                        face_bundle = f"live_pv/model/characterv2/face/{hair_name}"

                music_items = [
                    {
                        "id": int(mi.get("id", 0) or 0),
                        "useNonDefaultShader": bool(mi.get("useNonDefaultShader", 0)),
                    }
                    for mi in (ci.get("musicItemInfos") or [])
                    if int(mi.get("id", 0) or 0) > 0
                ]

                slots.append(
                    {
                        "slot": idx,
                        "characterId": cid,
                        "isInsertCharacter": bool(ci.get("isInsertCharacter", 0)),
                        "prefabType": int(ci.get("prefabType", 0)),
                        "isHeelOffset": bool(ci.get("isHeelOffset", 1)),
                        "defaultHeelOffset": float(ci.get("defaultHeelOffset", 0.0)),
                        "useHairShadow": bool(ci.get("useHairShadow", 1)),
                        "musicItems": music_items,
                        "bodyName": body_name,
                        "bodyDisplayName": self._costumes.resolve_name(cid, "body", body_name, body_name),
                        "bodyThumb": self._costumes.resolve_thumb(cid, "body", body_name),
                        "bodyColorId": 1,
                        "bodyColorBundle": ci.get("colorVariation") or "",
                        "faceName": hair_name,
                        "faceDisplayName": self._costumes.resolve_name(cid, "hair", hair_name, hair_name),
                        "faceThumb": self._costumes.resolve_thumb(cid, "hair", hair_name),
                        "headName": head_opt,
                        "headDisplayName": head_display,
                        "headThumb": head_thumb,
                        "headColorBundle": head_color_bundle,
                        "bodyBundle": body_bundle,
                        "faceBundle": face_bundle,
                    }
                )

            stage_info = tree.get("stageInfo", {})
            stage_decos = [
                int(d.get("id", 0))
                for d in (stage_info.get("stageDecorationInfos") or [])
                if int(d.get("id", 0)) > 0
            ]
            music_item_ids = sorted(
                {mi["id"] for s in slots for mi in s.get("musicItems", []) if mi["id"] > 0}
            )
            cam_info = tree.get("cameraInfo", {})
            post_info = tree.get("postEffectInfo", {})
            cutin_info = tree.get("cutinInfo") or {}
            child_ids = [
                f"{int(cid):06d}"
                for cid in (cutin_info.get("ChildIds") or [])
                if int(cid) > 0
            ]
            return {
                "mvId": mv_id,
                "slotCount": len(slots),
                "slots": slots,
                "stageId": int(stage_info.get("id", 0) or 0),
                "overrideTexture": bool(stage_info.get("overrideTexture", 0)),
                "inheritStage": bool(stage_info.get("inheritStage", 0)),
                "stageDecorationIds": stage_decos,
                "musicItemIds": music_item_ids,
                "penlightId": int((stage_info.get("penlightInfo") or {}).get("id", 0) or 0),
                "enableLensFlare": bool(stage_info.get("enableLensFlare", 0)),
                "enableWaterCaustics": bool(stage_info.get("enableWaterCaustics", 0)),
                "enableHeightFog": bool(stage_info.get("enableHeightFog", 0)),
                "enablePlanarReflection": bool(stage_info.get("enablePlanarReflection", 0)),
                "enableEffectDistortion": bool(stage_info.get("enableEffectDistortion", 0)),
                "skipBaseStageLoad": bool(stage_info.get("skipBaseStageLoad", 0)),
                "hasCameraDecoration": bool(cam_info.get("hasCameraDecoration", 0)),
                "useSubCamera": bool(cam_info.get("useSubCamera", 0)),
                "enableMeshFlarePara": bool(post_info.get("enableMeshFlarePara", 0)),
                "cutInChildIds": child_ids,
            }
        return None

    def _add_mv_scene_roots(self, mv_id: str, mv_data: dict[str, Any] | None, roots: list[str]) -> None:
        sizes = self._ab.sizes
        roots.append(f"live_pv/mv_data/{mv_id}")
        for tl in ("character", "camera", "stage", "effect", "light", "penlight"):
            b = f"live_pv/timeline/{mv_id}/{tl}"
            if b in sizes:
                roots.append(b)

        if not mv_data:
            return
        if mv_data["stageId"] > 0 and not mv_data.get("skipBaseStageLoad"):
            roots.append(f"live_pv/model/stage/{mv_data['stageId']:04d}")
        for did in mv_data["stageDecorationIds"]:
            roots.append(f"live_pv/model/stage_decoration/{did:04d}")
        if mv_data.get("overrideTexture"):
            b = f"live_pv/model/stage_override_texture/{mv_id}"
            if b in sizes:
                roots.append(b)
        for mid in mv_data.get("musicItemIds", []):
            b = f"live_pv/model/music_item/{mid:04d}"
            if b in sizes:
                roots.append(b)
        if mv_data["penlightId"] > 0:
            b = f"live_pv/model/penlight/{mv_data['penlightId']:04d}"
            if b in sizes:
                roots.append(b)
        if mv_data["hasCameraDecoration"]:
            b = f"live_pv/model/camera_decoration/{mv_id}"
            if b in sizes:
                roots.append(b)
        if mv_data["enableMeshFlarePara"]:
            for b in (
                "live_pv/model/mesh_flare_para/common",
                f"live_pv/model/mesh_flare_para/textures/{mv_id}",
            ):
                if b in sizes:
                    roots.append(b)
        if mv_data.get("enableHeightFog"):
            b = f"live_pv/model/height_fog/{mv_id}"
            if b in sizes:
                roots.append(b)
        if mv_data.get("enableLensFlare"):
            for b in (
                "live_pv/model/sekai_lens_flare/presets/mega_presets/mega_atlas",
                "live_pv/model/sekai_lens_flare/presets/mega_presets/flare_presets",
                "live_pv/model/sekai_lens_flare/presets/controlgroup_lensflare_presets",
                f"live_pv/model/sekai_lens_flare/{mv_id}",
            ):
                if b in sizes:
                    roots.append(b)
        if mv_data.get("enableWaterCaustics"):
            b = "live_pv/model/water_caustics"
            if b in sizes:
                roots.append(b)

    def collect_mv_bundles(
        self,
        mv_id: str,
        slots: list[dict[str, Any]],
        vocal_bundle: str | None = None,
        enable_cutin: bool = False,
    ) -> dict[str, Any]:
        """Compute all required bundles + transitive dependencies for an MV setup."""
        sizes = self._ab.sizes
        roots: list[str] = list(BASE_SHADER_BUNDLES)
        mv_data = self.read_mv_data(mv_id)
        self._add_mv_scene_roots(mv_id, mv_data, roots)

        if enable_cutin and mv_data and mv_data.get("cutInChildIds"):
            cutin_tl = f"live_pv/timeline/{mv_id}/cutin"
            if cutin_tl in sizes:
                roots.append(cutin_tl)
            child_ids = mv_data["cutInChildIds"]
            missing_child_meta = [
                f"live_pv/mv_data/{cid}"
                for cid in child_ids
                if not (BUNDLES_DIR / "live_pv" / "mv_data" / cid).is_file() and f"live_pv/mv_data/{cid}" in sizes
            ]
            if missing_child_meta:
                from .downloader import download_bundles

                download_bundles(missing_child_meta, workers=4)
            for cid in child_ids:
                child_mv = self.read_mv_data(cid)
                self._add_mv_scene_roots(cid, child_mv, roots)

        for s in slots:
            cid = int(s["characterId"])
            ch = self.characters.get(cid, {})
            btype = ch.get("bodyType", "ladies_m")
            body_name = s.get("bodyName") or f"{cid:02d}/0001"
            face_name, head_name, head_color_bundle = self._costumes.resolve_effective_head_face(
                cid,
                s.get("faceName") or f"{cid:02d}/0001",
                s.get("headName") or "",
                s.get("headColorBundle") or "",
            )
            roots.append(f"live_pv/model/characterv2/body/{body_name}/{btype}")
            if s.get("bodyColorBundle"):
                roots.append(s["bodyColorBundle"])
            roots.append(f"live_pv/model/characterv2/face/{face_name}")
            if head_name:
                v2_h = f"live_pv/model/characterv2/head_optional/{head_name}"
                v1_h = f"live_pv/model/character/head_optional/{head_name}"
                roots.append(v2_h if v2_h in sizes else (v1_h if v1_h in sizes else v2_h))
            if head_color_bundle:
                roots.append(head_color_bundle)

        if vocal_bundle:
            roots.append(vocal_bundle)

        music_id = resolve_music_id(mv_id)
        m = self.musics.get(music_id)
        if m and m.get("assetbundleName"):
            roots.append(f"music/jacket/{m['assetbundleName']}")

        all_bundles = self._ab.expand_dependencies(roots)
        local = scan_local_bundles()
        missing = [b for b in all_bundles if b not in local]
        return {
            "all": all_bundles,
            "missing": missing,
            "totalCount": len(all_bundles),
            "missingCount": len(missing),
            "totalBytes": sum(sizes.get(b, 0) for b in all_bundles),
            "missingBytes": sum(sizes.get(b, 0) for b in missing),
        }
