"""Lazy-loaded JP V2 costume catalog with a cached msgpack index."""

from __future__ import annotations

import json
from typing import Any

import msgpack

from .abcache_index import AbcacheIndex, scan_local_bundles
from .config import DATA_DIR, MASTER_DIR

COSTUME_CACHE_PATH = DATA_DIR / "costumes_index.msgpack"
COSTUME_CACHE_VERSION = 3


class CostumeCatalog:
    """Indexes V2 bodies, hairstyles, and head accessories on first demand (cached to disk)."""

    def __init__(self, abcache: AbcacheIndex) -> None:
        self._ab = abcache
        self._characters: dict[int, dict[str, Any]] = {}
        self._by_char: dict[int, dict[str, list[dict[str, Any]]]] = {}
        self._name_lookup: dict[tuple[int, str, str], str] = {}
        self._thumb_lookup: dict[tuple[int, str, str], str] = {}
        self._loaded = False

    def reset(self, characters: dict[int, dict[str, Any]]) -> None:
        self._characters = characters
        self._by_char.clear()
        self._name_lookup.clear()
        self._thumb_lookup.clear()
        self._loaded = False

    def _cache_signature(self) -> list[int]:
        sig: list[int] = [self._ab.source_sig[0], self._ab.source_sig[1]]
        for fn in ("costume3ds.json", "costume3dModels.json", "costume3dModelOptionals.json"):
            p = MASTER_DIR / fn
            if p.is_file():
                st = p.stat()
                sig.extend([st.st_size, st.st_mtime_ns])
            else:
                sig.extend([0, 0])
        return sig

    def ensure_loaded(self) -> None:
        if self._loaded:
            return
        sig = self._cache_signature()
        if not self._try_load_cache(sig):
            self._build_from_master()
            self._save_cache(sig)
        self._build_name_lookup()
        self._loaded = True

    def _try_load_cache(self, sig: list[int]) -> bool:
        if not COSTUME_CACHE_PATH.is_file():
            return False
        try:
            data = msgpack.unpackb(COSTUME_CACHE_PATH.read_bytes(), raw=False, strict_map_key=False)
            if isinstance(data, dict) and data.get("v") == COSTUME_CACHE_VERSION and data.get("sig") == sig:
                raw_chars = data.get("by_char") or {}
                self._by_char = {int(k): v for k, v in raw_chars.items()}
                return True
        except Exception:
            pass
        return False

    def _save_cache(self, sig: list[int]) -> None:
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

        per_char: dict[int, dict[str, dict[str, dict[str, Any]]]] = {
            cid: {"body": {}, "hair": {}, "head": {}} for cid in self._characters
        }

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

            if pt == "body" and ab:
                base_bundle = f"live_pv/model/characterv2/body/{ab}/{btype}"
                if sizes and base_bundle not in sizes:
                    continue
                color_bundle = ""
                if color_id > 1:
                    cand_a = f"live_pv/model/characterv2/color_variation/body/{ab}/{btype}/{color_id - 1:02d}"
                    cand_b = f"live_pv/model/characterv2/color_variation/body/{ab}/{btype}/{color_id:02d}"
                    if cand_a in sizes:
                        color_bundle = cand_a
                    elif cand_b in sizes:
                        color_bundle = cand_b
                    else:
                        continue
                key = f"{ab}#{color_id}"
                if key not in per_char[cid]["body"]:
                    per_char[cid]["body"][key] = {
                        "id": int(c["id"]),
                        "assetName": ab,
                        "name": name,
                        "thumb": thumb,
                        "colorId": color_id,
                        "colorName": color_name,
                        "bundle": base_bundle,
                        "colorBundle": color_bundle,
                        "size": sizes.get(base_bundle, 0) + (sizes.get(color_bundle, 0) if color_bundle else 0),
                    }

            elif pt == "hair" and ab:
                norm_ab = f"{ab[:-5]}/0001" if ab.endswith("/0000") else ab
                face_bundle = f"live_pv/model/characterv2/face/{norm_ab}"
                if sizes and face_bundle not in sizes:
                    continue
                if norm_ab not in per_char[cid]["hair"]:
                    per_char[cid]["hair"][norm_ab] = {
                        "id": int(c["id"]),
                        "assetName": norm_ab,
                        "name": name,
                        "thumb": thumb,
                        "bundle": face_bundle,
                        "size": sizes.get(face_bundle, 0),
                    }

            elif pt == "head":
                opt = opt_by_model.get(int(m["id"]))
                opt_ab = (opt.get("assetbundleName") if opt else None) or ab
                if not opt_ab:
                    continue
                head_bundle = f"live_pv/model/characterv2/head_optional/{opt_ab}"
                if sizes and head_bundle not in sizes:
                    continue
                color_bundle = ""
                if color_id > 1:
                    cand_a = f"live_pv/model/characterv2/color_variation/head_optional/{opt_ab}/{color_id - 1:02d}"
                    cand_b = f"live_pv/model/characterv2/color_variation/head_optional/{opt_ab}/{color_id:02d}"
                    if cand_a in sizes:
                        color_bundle = cand_a
                    elif cand_b in sizes:
                        color_bundle = cand_b
                    else:
                        continue
                key = f"{opt_ab}#{color_id}"
                if key not in per_char[cid]["head"]:
                    per_char[cid]["head"][key] = {
                        "id": int(c["id"]),
                        "assetName": opt_ab,
                        "part": opt.get("part", "") if opt else "",
                        "name": name,
                        "thumb": thumb,
                        "colorId": color_id,
                        "colorName": color_name,
                        "bundle": head_bundle,
                        "colorBundle": color_bundle,
                        "size": sizes.get(head_bundle, 0) + (sizes.get(color_bundle, 0) if color_bundle else 0),
                    }

        self._by_char = {}
        for cid in self._characters:
            def_face = f"{cid:02d}/0001"
            def_face_bundle = f"live_pv/model/characterv2/face/{def_face}"
            if def_face not in per_char[cid]["hair"] and def_face_bundle in sizes:
                per_char[cid]["hair"][def_face] = {
                    "id": 0,
                    "assetName": def_face,
                    "name": "Default Hair",
                    "thumb": f"hair_default_{cid:02d}",
                    "bundle": def_face_bundle,
                    "size": sizes.get(def_face_bundle, 0),
                }
            bodies = sorted(
                per_char[cid]["body"].values(),
                key=lambda x: (0 if not x["assetName"].startswith("99/") else 1, x["assetName"], x["colorId"]),
            )
            hairs = sorted(
                per_char[cid]["hair"].values(),
                key=lambda x: (0 if x["assetName"].endswith("/0001") else 1, x["assetName"]),
            )
            heads = [
                {
                    "id": 0,
                    "assetName": "",
                    "part": "",
                    "name": "None",
                    "thumb": "",
                    "colorId": 1,
                    "colorName": "-",
                    "bundle": "",
                    "colorBundle": "",
                    "size": 0,
                }
            ] + sorted(per_char[cid]["head"].values(), key=lambda x: (x["assetName"], x["colorId"]))
            self._by_char[cid] = {"body": bodies, "hair": hairs, "head": heads}

    def _build_name_lookup(self) -> None:
        self._name_lookup.clear()
        self._thumb_lookup.clear()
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
                if item["assetName"] and item.get("colorId", 1) == 1:
                    self._name_lookup[(cid, "head", item["assetName"])] = item["name"]
                    if item.get("thumb"):
                        self._thumb_lookup[(cid, "head", item["assetName"])] = item["thumb"]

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
