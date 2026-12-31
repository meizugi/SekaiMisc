"""Lazy-loaded JP V2 costume catalog with a cached msgpack index."""

from __future__ import annotations

import json
from typing import Any

import msgpack

from .abcache_index import AbcacheIndex, scan_local_bundles
from .config import DATA_DIR, MASTER_DIR, UNIT_LABELS

COSTUME_CACHE_PATH = DATA_DIR / "costumes_index.msgpack"
COSTUME_CACHE_VERSION = 12


class CostumeCatalog:
    """Indexes V2 bodies, hairstyles, and head accessories on first demand (cached to disk)."""

    def __init__(self, abcache: AbcacheIndex) -> None:
        self._ab = abcache
        self._characters: dict[int, dict[str, Any]] = {}
        self._by_char: dict[int, dict[str, list[dict[str, Any]]]] = {}
        self._name_lookup: dict[tuple[int, str, str], str] = {}
        self._thumb_lookup: dict[tuple[int, str, str], str] = {}
        self._hah_by_head_key: dict[tuple[int, str, str], tuple[str, str]] = {}
        self._hah_by_face: dict[tuple[int, str], dict[str, str]] = {}
        self._loaded = False

    def reset(self, characters: dict[int, dict[str, Any]]) -> None:
        self._characters = characters
        self._by_char.clear()
        self._name_lookup.clear()
        self._thumb_lookup.clear()
        self._hah_by_head_key.clear()
        self._hah_by_face.clear()
        self._loaded = False

    def _cache_signature(self) -> list[int]:
        sig: list[int] = [self._ab.source_sig[0], self._ab.source_sig[1]]
        for fn in ("costume3ds.json", "costume3dModels.json", "costume3dModelOptionals.json", "cardCostume3ds.json", "cards.json"):
            p = MASTER_DIR / fn
            if p.is_file():
                st = p.stat()
                sig.extend([st.st_size, st.st_mtime_ns])
            else:
                sig.extend([0, 0])
        return sig

    def ensure_loaded(self) -> None:
        if self._loaded and self._by_char:
            return
        if not self._ab.sizes:
            self._ab.load()
        sig = self._cache_signature()
        if not self._try_load_cache(sig):
            self._build_from_master()
            if self._by_char:
                self._save_cache(sig)
        self._build_name_lookup()
        self._loaded = bool(self._by_char)

    def _try_load_cache(self, sig: list[int]) -> bool:
        if not COSTUME_CACHE_PATH.is_file():
            return False
        try:
            data = msgpack.unpackb(COSTUME_CACHE_PATH.read_bytes(), raw=False, strict_map_key=False)
            if isinstance(data, dict) and data.get("v") == COSTUME_CACHE_VERSION and data.get("sig") == sig:
                raw_chars = data.get("by_char") or {}
                if raw_chars:
                    self._by_char = {int(k): v for k, v in raw_chars.items()}
                    return True
        except Exception:
            pass
        return False

    def _save_cache(self, sig: list[int]) -> None:
        if not self._by_char:
            return
        try:
            COSTUME_CACHE_PATH.parent.mkdir(parents=True, exist_ok=True)
            blob = msgpack.packb(
                {"v": COSTUME_CACHE_VERSION, "sig": sig, "by_char": self._by_char},
                use_bin_type=True,
            )
            tmp = COSTUME_CACHE_PATH.with_suffix(".tmp")
            tmp.write_bytes(blob)
            tmp.replace(COSTUME_CACHE_PATH)
        except Exception:
            pass

    def _read_master_json(self, fn: str) -> Any:
        p = MASTER_DIR / fn
        try:
            return json.loads(p.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            from .master_db import download_master_file

            download_master_file(fn)
            return json.loads(p.read_text(encoding="utf-8"))

    def _build_from_master(self) -> None:
        sizes = self._ab.sizes
        c3ds = {int(r["id"]): r for r in self._read_master_json("costume3ds.json")}
        c3dm = self._read_master_json("costume3dModels.json")
        opt_by_model = {
            int(r["costume3dModelId"]): r
            for r in self._read_master_json("costume3dModelOptionals.json")
        }

        # Map each card-unlocked costume's base assetbundleName (and model asset) to its card owner characterId.
        card_owner_by_thumb: dict[str, int] = {}
        card_owner_by_model: dict[tuple[str, str], int] = {}
        try:
            cards_by_id = {
                int(r["id"]): int(r["characterId"])
                for r in self._read_master_json("cards.json")
                if r.get("id") and r.get("characterId")
            }
            cc3d_rows = self._read_master_json("cardCostume3ds.json")
            c3dm_by_cos: dict[int, list[dict[str, Any]]] = {}
            for mr in c3dm:
                c3dm_by_cos.setdefault(int(mr["costume3dId"]), []).append(mr)
            for row in cc3d_rows:
                owner_cid = cards_by_id.get(int(row.get("cardId") or 0), 0)
                cos_id = int(row.get("costume3dId") or 0)
                cos_row = c3ds.get(cos_id)
                if not owner_cid or not cos_row:
                    continue
                t_ab = str(cos_row.get("assetbundleName") or "")
                if t_ab:
                    card_owner_by_thumb.setdefault(t_ab, owner_cid)
                pt_c = str(cos_row.get("partType") or "")
                for mr in c3dm_by_cos.get(cos_id, ()):
                    mab = str(mr.get("assetbundleName") or "")
                    if mab:
                        card_owner_by_model.setdefault((pt_c, mab), owner_cid)
                    opt_r = opt_by_model.get(int(mr["id"]))
                    if opt_r and opt_r.get("assetbundleName"):
                        card_owner_by_model.setdefault((pt_c, str(opt_r["assetbundleName"])), owner_cid)
        except Exception:
            pass

        def _resolve_card_owner(part_type: str, model_ab: str, thumb_name: str, opt_ab: str = "") -> int:
            if model_ab and (part_type, model_ab) in card_owner_by_model:
                return card_owner_by_model[(part_type, model_ab)]
            if opt_ab and (part_type, opt_ab) in card_owner_by_model:
                return card_owner_by_model[(part_type, opt_ab)]
            if thumb_name:
                if thumb_name in card_owner_by_thumb:
                    return card_owner_by_thumb[thumb_name]
                if len(thumb_name) > 3 and thumb_name[-3] == "_" and thumb_name[-2:].isdigit():
                    base_t = thumb_name[:-3]
                    if base_t in card_owner_by_thumb:
                        return card_owner_by_thumb[base_t]
            return 0

        per_char: dict[int, dict[str, dict[str, dict[str, Any]]]] = {
            cid: {"body": {}, "hair": {}, "head": {}} for cid in self._characters
        }
        hair_by_cid_group: dict[tuple[int, int], str] = {}
        hair_by_cid_name: dict[tuple[int, str], str] = {}
        hah_entries: list[dict[str, Any]] = []
        head_only_by_key: dict[tuple[int, str, int], dict[str, Any]] = {}

        for m in c3dm:
            c = c3ds.get(int(m["costume3dId"]))
            if not c:
                continue
            cid = int(c["characterId"])
            ch = self._characters.get(cid)
            if not ch:
                continue
            btype = ch["bodyType"]
            pt = c.get("partType")
            ab = m.get("assetbundleName") or ""
            color_id = int(c.get("colorId", 1) or 1)
            color_name = c.get("colorName") or f"Color {color_id}"
            name = c.get("name") or ab
            thumb = c.get("assetbundleName") or ""
            group_id = int(c.get("costume3dGroupId") or 0)
            raw_pub = int(c.get("publishedAt") or 0)
            pub_ms = 0 if raw_pub >= 4_000_000_000_000 else raw_pub
            seq = int(c.get("seq") or 0)

            if pt == "body" and ab:
                base_bundle = f"live_pv/model/characterv2/body/{ab}/{btype}"
                if sizes and base_bundle not in sizes:
                    continue
                color_bundle = ""
                if color_id > 1:
                    for pref_root in (
                        "live_pv/model/characterv2/color_variation/body",
                        "live_pv/model/character/color_variation/body",
                    ):
                        cand_a = f"{pref_root}/{ab}/{btype}/{color_id - 1:02d}"
                        cand_b = f"{pref_root}/{ab}/{btype}/{color_id:02d}"
                        if cand_a in sizes:
                            color_bundle = cand_a
                            break
                        if cand_b in sizes:
                            color_bundle = cand_b
                            break
                    if not color_bundle:
                        continue
                key = f"{ab}#{color_id}"
                if key not in per_char[cid]["body"]:
                    per_char[cid]["body"][key] = {
                        "id": int(c["id"]),
                        "groupId": group_id,
                        "assetName": ab,
                        "name": name,
                        "thumb": thumb,
                        "colorId": color_id,
                        "colorName": color_name,
                        "bundle": base_bundle,
                        "colorBundle": color_bundle,
                        "size": sizes.get(base_bundle, 0) + (sizes.get(color_bundle, 0) if color_bundle else 0),
                        "cardOwnerId": _resolve_card_owner("body", ab, thumb),
                        "_pub": pub_ms,
                        "_seq": seq,
                    }

            elif pt == "hair" and ab:
                norm_ab = f"{ab[:-5]}/0001" if ab.endswith("/0000") else ab
                face_bundle = f"live_pv/model/characterv2/face/{norm_ab}"
                if sizes and face_bundle not in sizes:
                    continue
                if norm_ab not in per_char[cid]["hair"]:
                    per_char[cid]["hair"][norm_ab] = {
                        "id": int(c["id"]),
                        "groupId": group_id,
                        "assetName": norm_ab,
                        "name": name,
                        "thumb": thumb,
                        "bundle": face_bundle,
                        "size": sizes.get(face_bundle, 0),
                        "cardOwnerId": _resolve_card_owner("hair", ab, thumb),
                        "_pub": pub_ms,
                        "_seq": seq,
                    }
                if group_id:
                    hair_by_cid_group.setdefault((cid, group_id), norm_ab)
                if name:
                    hair_by_cid_name.setdefault((cid, name), norm_ab)

            elif pt == "head":
                if m.get("headCostume3dAssetbundleType") == "head_and_hair" and ab:
                    face_bundle = f"live_pv/model/characterv2/face/{ab}"
                    if sizes and face_bundle not in sizes:
                        continue
                    hah_entries.append({
                        "cid": cid,
                        "id": int(c["id"]),
                        "groupId": group_id,
                        "ab": ab,
                        "name": name,
                        "thumb": thumb,
                        "colorId": color_id,
                        "colorName": color_name,
                        "bundle": face_bundle,
                        "size": sizes.get(face_bundle, 0),
                        "cardOwnerId": _resolve_card_owner("head", ab, thumb),
                        "_pub": pub_ms,
                        "_seq": seq,
                    })
                    continue

                opt = opt_by_model.get(int(m["id"]))
                opt_ab = (opt.get("assetbundleName") if opt else None) or ab
                if not opt_ab:
                    continue
                v2_head = f"live_pv/model/characterv2/head_optional/{opt_ab}"
                v1_head = f"live_pv/model/character/head_optional/{opt_ab}"
                if not sizes or v2_head in sizes:
                    head_bundle = v2_head
                elif v1_head in sizes:
                    head_bundle = v1_head
                else:
                    continue
                color_bundle = ""
                if color_id > 1:
                    for pref_root in (
                        "live_pv/model/characterv2/color_variation/head_optional",
                        "live_pv/model/character/color_variation/head_optional",
                    ):
                        cand_a = f"{pref_root}/{opt_ab}/{color_id - 1:02d}"
                        cand_b = f"{pref_root}/{opt_ab}/{color_id:02d}"
                        if cand_a in sizes:
                            color_bundle = cand_a
                            break
                        if cand_b in sizes:
                            color_bundle = cand_b
                            break
                    if not color_bundle:
                        continue
                key = f"{opt_ab}#{color_id}"
                if key not in per_char[cid]["head"]:
                    entry = {
                        "id": int(c["id"]),
                        "groupId": group_id,
                        "assetName": opt_ab,
                        "part": opt.get("part", "") if opt else "",
                        "name": name,
                        "thumb": thumb,
                        "colorId": color_id,
                        "colorName": color_name,
                        "bundle": head_bundle,
                        "colorBundle": color_bundle,
                        "size": sizes.get(head_bundle, 0) + (sizes.get(color_bundle, 0) if color_bundle else 0),
                        "cardOwnerId": _resolve_card_owner("head", ab, thumb, opt_ab),
                        "_pub": pub_ms,
                        "_seq": seq,
                    }
                    per_char[cid]["head"][key] = entry
                    head_only_by_key.setdefault((cid, name, color_id), entry)

        # Attach head_and_hair bundles onto matching Accessory items (so Accessory stays deduplicated
        # and Hairstyle stays strictly hairstyles). Items with no head_only fallback are added directly
        # to Accessory using `hah:{ab}` as their assetName.
        for h in hah_entries:
            cid = h["cid"]
            gid = h["groupId"]
            nm = h["name"]
            col_id = h["colorId"]
            ab = h["ab"]
            # For SEKAI Virtual Singer outfits without a bespoke hairstyle (e.g. Leo/need Miku 27/9001),
            # pair with that SEKAI unit's default hairstyle (27/0001) rather than generic 21/0001.
            unit_pref = ab.split("/", 1)[0] if "/" in ab else ""
            unit_def_face = (
                f"{unit_pref}/0001"
                if (unit_pref.isdigit() and f"{unit_pref}/0001" in per_char[cid]["hair"])
                else f"{cid:02d}/0001"
            )
            req_face = (
                unit_def_face
                if nm == "デフォルト"
                else (
                    (hair_by_cid_group.get((cid, gid)) if gid else None)
                    or hair_by_cid_name.get((cid, nm))
                    or unit_def_face
                )
            )
            matched = head_only_by_key.get((cid, nm, col_id))
            if matched is not None:
                matched["combinedFace"] = ab
                matched["combinedRequiredFace"] = req_face
                matched["combinedFaceBundle"] = h["bundle"]
                matched["combinedFaceSize"] = h["size"]
                if gid:
                    matched["groupId"] = gid
                if h.get("cardOwnerId") and not matched.get("cardOwnerId"):
                    matched["cardOwnerId"] = h["cardOwnerId"]
            else:
                hah_asset = f"hah:{ab}"
                key = f"{hah_asset}#{col_id}"
                if key not in per_char[cid]["head"]:
                    per_char[cid]["head"][key] = {
                        "id": h["id"],
                        "groupId": gid,
                        "groupKey": f"hah#{gid}" if gid else f"hah:{nm}",
                        "assetName": hah_asset,
                        "part": "",
                        "name": nm,
                        "thumb": h["thumb"],
                        "colorId": col_id,
                        "colorName": h["colorName"],
                        "bundle": h["bundle"],
                        "colorBundle": "",
                        "combinedFace": ab,
                        "combinedRequiredFace": req_face,
                        "combinedFaceBundle": h["bundle"],
                        "combinedFaceSize": h["size"],
                        "size": h["size"],
                        "cardOwnerId": h.get("cardOwnerId", 0),
                        "_pub": h["_pub"],
                        "_seq": h["_seq"],
                    }

        # Normalize groupIds for hairstyles & accessories whose SEGA masterdata assigns a different
        # costume3dGroupId than their same-named body (e.g. 6 Miku & 10 KAITO hairstyles + 2 accessories).
        for cid in self._characters:
            body_gids_by_name: dict[str, set[int]] = {}
            for b in per_char[cid]["body"].values():
                bnm = str(b.get("name") or "")
                bgid = int(b.get("groupId") or 0)
                if bnm and bgid and "デフォルト" not in bnm:
                    body_gids_by_name.setdefault(bnm, set()).add(bgid)
            for pkey in ("hair", "head"):
                for it in per_char[cid][pkey].values():
                    nm = str(it.get("name") or "")
                    if not nm or "デフォルト" in nm:
                        continue
                    bgids = body_gids_by_name.get(nm)
                    if bgids and len(bgids) == 1:
                        target_gid = next(iter(bgids))
                        if int(it.get("groupId") or 0) != target_gid:
                            it["groupId"] = target_gid

        # Disambiguate Virtual Singer (cid 21..26) multi-SEKAI items that share the same name (e.g. 6x "デフォルト")
        vs_gcu_unit: dict[int, tuple[int, str]] = {}
        try:
            for row in self._read_master_json("gameCharacterUnits.json"):
                gid = int(row.get("id", 0) or 0)
                gcid = int(row.get("gameCharacterId", 0) or 0)
                unit_key = str(row.get("unit") or "")
                if gid >= 21 and 21 <= gcid <= 26:
                    vs_gcu_unit[gid] = (gcid, UNIT_LABELS.get(unit_key, unit_key))
        except Exception:
            pass

        self._by_char = {}
        for cid in self._characters:
            def_face = f"{cid:02d}/0001"
            def_face_bundle = f"live_pv/model/characterv2/face/{def_face}"
            if def_face not in per_char[cid]["hair"] and def_face_bundle in sizes:
                per_char[cid]["hair"][def_face] = {
                    "id": 0,
                    "groupId": 0,
                    "assetName": def_face,
                    "name": "Default Hair",
                    "thumb": f"hair_default_{cid:02d}",
                    "bundle": def_face_bundle,
                    "size": sizes.get(def_face_bundle, 0),
                }

        # Normalize Default ("デフォルト") sets so each character (and each SEKAI unit for Virtual Singers,
        # e.g. 21/0001 VS Miku vs 27/0001 Leo/need Miku) shares one unique per-unit groupId across body/hair/head.
        for cid in self._characters:
            for pkey in ("body", "hair", "head"):
                for it in per_char[cid][pkey].values():
                    nm = str(it.get("name") or "")
                    if "デフォルト" not in nm:
                        continue
                    raw_ab = str(it.get("assetName") or "")
                    if raw_ab.startswith("hah:"):
                        raw_ab = raw_ab[4:]
                    if raw_ab.endswith("/0001") and "/" in raw_ab:
                        pref = raw_ab.split("/", 1)[0]
                        if len(pref) == 2 and pref.isdigit():
                            it["groupId"] = 900000 + int(pref)

            if 21 <= cid <= 26 and vs_gcu_unit:
                for pkey in ("body", "hair", "head"):
                    by_name_units: dict[str, set[int]] = {}
                    for it in per_char[cid][pkey].values():
                        ab_name = str(it.get("assetName") or "")
                        if ab_name.startswith("hah:"):
                            ab_name = ab_name[4:]
                        pref = ab_name.split("/", 1)[0] if "/" in ab_name else ""
                        if len(pref) == 2 and pref.isdigit():
                            gid = int(pref)
                            if gid in vs_gcu_unit and vs_gcu_unit[gid][0] == cid:
                                by_name_units.setdefault(str(it.get("name") or ""), set()).add(gid)
                    for it in per_char[cid][pkey].values():
                        base_nm = str(it.get("name") or "")
                        if len(by_name_units.get(base_nm, ())) > 1:
                            ab_name = str(it.get("assetName") or "")
                            if ab_name.startswith("hah:"):
                                ab_name = ab_name[4:]
                            pref = ab_name.split("/", 1)[0] if "/" in ab_name else ""
                            if len(pref) == 2 and pref.isdigit():
                                gid = int(pref)
                                if gid in vs_gcu_unit and vs_gcu_unit[gid][0] == cid:
                                    it["name"] = f"{base_nm} ({vs_gcu_unit[gid][1]})"

            def _release_key(x: dict[str, Any], default_first: bool) -> tuple:
                return (
                    0 if default_first else 1,
                    int(x.get("_pub") or 0),
                    int(x.get("_seq") or 0),
                    int(x.get("id") or 0),
                    x.get("assetName", ""),
                    int(x.get("colorId") or 1),
                )

            bodies = sorted(
                per_char[cid]["body"].values(),
                key=lambda x: _release_key(x, "デフォルト" in str(x.get("name") or "") or x["assetName"].endswith("/0001")),
            )
            hairs = sorted(
                per_char[cid]["hair"].values(),
                key=lambda x: _release_key(x, x["assetName"].endswith("/0001")),
            )
            heads = [
                {
                    "id": 0,
                    "groupId": 0,
                    "assetName": "",
                    "part": "",
                    "name": "None",
                    "thumb": "",
                    "colorId": 1,
                    "colorName": "-",
                    "bundle": "",
                    "colorBundle": "",
                    "size": 0,
                    "cardOwnerId": 0,
                }
            ] + sorted(
                per_char[cid]["head"].values(),
                key=lambda x: _release_key(x, "デフォルト" in str(x.get("name") or "")),
            )
            for grp in (bodies, hairs, heads):
                for item in grp:
                    item.pop("_pub", None)
                    item.pop("_seq", None)
            self._by_char[cid] = {"body": bodies, "hair": hairs, "head": heads}

    def _build_name_lookup(self) -> None:
        self._name_lookup.clear()
        self._thumb_lookup.clear()
        self._hah_by_head_key.clear()
        self._hah_by_face.clear()
        for cid, cat in self._by_char.items():
            for item in cat["body"]:
                if item.get("colorId", 1) == 1:
                    self._name_lookup[(cid, "body", item["assetName"])] = item["name"]
                    if item.get("thumb"):
                        self._thumb_lookup[(cid, "body", item["assetName"])] = item["thumb"]
            for item in cat["hair"]:
                self._name_lookup[(cid, "hair", item["assetName"])] = item["name"]
                if item.get("thumb"):
                    self._thumb_lookup[(cid, "hair", item["assetName"])] = item["thumb"]
            for item in cat["head"]:
                ab = item.get("assetName") or ""
                if ab and item.get("colorId", 1) == 1:
                    self._name_lookup[(cid, "head", ab)] = item["name"]
                    if item.get("thumb"):
                        self._thumb_lookup[(cid, "head", ab)] = item["thumb"]
                cface = item.get("combinedFace") or ""
                req_face = item.get("combinedRequiredFace") or ""
                if ab and cface:
                    cb = item.get("colorBundle") or ""
                    self._hah_by_head_key[(cid, ab, cb)] = (cface, req_face)
                    col_id = int(item.get("colorId", 1) or 1)
                    disp = f"{item['name']} (C{col_id})" if col_id > 1 else item["name"]
                    self._hah_by_face.setdefault(
                        (cid, cface),
                        {
                            "faceName": req_face or f"{cid:02d}/0001",
                            "headName": ab,
                            "headDisplayName": disp,
                            "headThumb": item.get("thumb") or "",
                            "headColorBundle": cb,
                        },
                    )

    def resolve_effective_head_face(
        self,
        cid: int,
        face_name: str,
        head_name: str,
        head_color_bundle: str = "",
    ) -> tuple[str, str, str]:
        """Resolve UI (hairstyle, accessory) into runtime (faceName, headOptionalName, headColorBundle)."""
        self.ensure_loaded()
        cid_i = int(cid)
        face = face_name or f"{cid_i:02d}/0001"
        head = head_name or ""
        hcb = head_color_bundle or ""
        if not head:
            return face, "", ""
        if head.startswith("hah:"):
            return head[4:], "", ""
        pair = self._hah_by_head_key.get((cid_i, head, hcb))
        if pair:
            cface, req_face = pair
            if not req_face or face == req_face:
                return cface, "", ""
        # Standalone head_optional accessory on default hair (XX/0001): switch to the bare
        # default hair bundle (XX/0000) when available so default hairpieces don't overlap and
        # characters whose /0001 omits a01..a09 sockets (e.g. Nene 15/0001) attach properly.
        if face.endswith("/0001"):
            bare = f"{face[:-5]}/0000"
            if f"live_pv/model/characterv2/face/{bare}" in self._ab.sizes:
                face = bare
        return face, head, hcb

    def split_official_face(self, cid: int, raw_face_name: str) -> dict[str, str] | None:
        """If an official MV slot's faceName is a head_and_hair bundle, split it into (Hairstyle, Accessory)."""
        if not raw_face_name:
            return None
        self.ensure_loaded()
        hit = self._hah_by_face.get((int(cid), raw_face_name))
        return dict(hit) if hit else None

    def resolve_name(self, cid: int, part: str, asset_name: str, fallback: str = "") -> str:
        if not asset_name:
            return fallback
        self.ensure_loaded()
        return self._name_lookup.get((cid, part, asset_name), fallback or asset_name)

    def resolve_thumb(self, cid: int, part: str, asset_name: str) -> str:
        if not asset_name:
            return ""
        self.ensure_loaded()
        return self._thumb_lookup.get((cid, part, asset_name), "")

    def search_for_char(self, character_id: int, search: str = "", limit: int = 0) -> dict[str, Any]:
        self.ensure_loaded()
        cid = int(character_id)
        cat = self._by_char.get(cid, {"body": [], "hair": [], "head": []})
        q = (search or "").strip().lower()
        local = scan_local_bundles()

        def filt(items: list[dict[str, Any]]) -> list[dict[str, Any]]:
            out = []
            for it in items:
                if q:
                    hay = f"{it.get('name', '')} {it.get('colorName', '')} {it.get('assetName', '')}".lower()
                    if q not in hay:
                        continue
                b = it.get("bundle", "")
                cb = it.get("colorBundle", "")
                copy = dict(it)
                copy["downloaded"] = (not b or b in local) and (not cb or cb in local)
                out.append(copy)
                if limit > 0 and len(out) >= limit:
                    break
            return out

        return {
            "ok": True,
            "characterId": cid,
            "body": filt(cat["body"]),
            "hair": filt(cat["hair"]),
            "head": filt(cat["head"]),
            "totalBody": len(cat["body"]),
            "totalHair": len(cat["hair"]),
            "totalHead": len(cat["head"]),
        }
