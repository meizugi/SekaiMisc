"""Project SEKAI Story Reader catalog and episode dependency resolver."""

from __future__ import annotations

import json
import re
import warnings
from pathlib import Path
from typing import Any

import UnityPy

from .abcache_index import AbcacheIndex, scan_local_bundles
from .config import BUNDLES_DIR, MASTER_DIR, UNITY_FALLBACK_VERSION
from .downloader import download_bundles, warm_abcache_downloader_async
from .master_db import ensure_story_master_db

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

UNIT_LABELS = {
    "light_sound": "Leo/need",
    "idol": "MORE MORE JUMP!",
    "street": "Vivid BAD SQUAD",
    "theme_park": "Wonderlands×Showtime",
    "school_refusal": "25-ji, Nightcord de.",
    "piapro": "VIRTUAL SINGER",
}

RARITY_LABELS = {
    "rarity_4": "4★",
    "rarity_birthday": "Birthday",
    "rarity_3": "3★",
    "rarity_2": "2★",
    "rarity_1": "1★",
}

# Verified real JP scenario/background/* bundle names for each areas.json id
# (Area Conversation ScenarioSceneData entries leave FirstBackground empty).
AREA_FALLBACK_BG: dict[int, str] = {
    1: "bg_a002301",   # Scramble Crossing
    2: "bg_a002401",   # Shibuya Center Street
    3: "bg_a001701",   # Shopping Mall
    4: "bg_a001801",   # Music Shop
    5: "bg_f000101",   # School SEKAI (Classroom)
    7: "bg_b001001",   # Stage SEKAI
    8: "bg_c000501",   # Street SEKAI (Crase Cafe)
    9: "bg_d000401",   # Wonderland SEKAI
    10: "bg_e000501",  # Empty SEKAI
    11: "bg_a000101",  # Kamiyama High School
    12: "bg_d000301",  # Phoenix Wonderland
    13: "bg_a000201",  # Miyamasuzaka Girls Academy
    14: "bg_i000101",  # Evillious Collab SEKAI
    15: "bg_a000401",  # Mikudemy Classroom
    16: "bg_a000901",  # Mikudemy Track Field
    17: "bg_f001503",        # School SEKAI (Station)
    18: "bg_b003101",        # Stage SEKAI (Flower Field)
    19: "bg_c003501",        # Street SEKAI (Plaza)
    20: "bg_d002501",        # Wonderland SEKAI (Port)
    21: "bg_e002201",        # Empty SEKAI (Lake)
    22: "bg_i000113",        # Puroland SEKAI (Sanrio Collab)
    23: "bg_i000114",        # Mysterious Time SEKAI (Past?)
    24: "bg_i000115",        # Mysterious Time SEKAI (Future?)
    25: "area/area25:bg",    # SEKAI of the Open Window (Miku Movie)
    26: "bg_i000118",        # ASTRO FES Venue (Enstars Collab)
    27: "bg_a006601",        # ??? SEKAI (Giant Tree)
    28: "area/area28:house", # Mysterious Village SEKAI (April Fools 2026)
}

VS_SUBGROUP_PREFIXES = (
    ("vsleo_", "Leo/need SEKAI"),
    ("vsmmj_", "MORE MORE JUMP! SEKAI"),
    ("vsstreet_", "Vivid BAD SQUAD SEKAI"),
    ("vswonder_", "Wonderlands×Showtime SEKAI"),
    ("vsnightcode_", "25-ji, Nightcord de. SEKAI"),
)


class StoryCatalog:
    """Lazy catalog for Main/Event Stories, Card Side Stories, Special Stories, and Area Conversations."""

    def __init__(self, abcache: AbcacheIndex) -> None:
        self.abcache = abcache
        self._loaded = False
        self.character2ds: dict[int, dict[str, Any]] = {}
        self.events_by_id: dict[int, dict[str, Any]] = {}
        self.cards_by_id: dict[int, dict[str, Any]] = {}
        self.areas_by_id: dict[int, dict[str, Any]] = {}
        self.areas_list: list[dict[str, Any]] = []
        self.event_stories: list[dict[str, Any]] = []
        self.unit_stories: list[dict[str, Any]] = []
        self.special_stories: list[dict[str, Any]] = []
        self.card_stories: list[dict[str, Any]] = []
        self.area_convos: list[dict[str, Any]] = []
        self.episodes_by_uid: dict[str, dict[str, Any]] = {}

    @staticmethod
    def _read_master_list(filename: str) -> list[dict[str, Any]]:
        p = MASTER_DIR / filename
        return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else []

    def ensure_loaded(self, force_reload: bool = False) -> None:
        if self._loaded and not force_reload:
            return
        ensure_story_master_db(force=False)
        warm_abcache_downloader_async()
        if not self.abcache.sizes:
            self.abcache.load(force_rebuild=False)

        self.character2ds.clear()
        self.events_by_id.clear()
        self.cards_by_id.clear()
        self.areas_by_id.clear()
        self.areas_list.clear()
        self.event_stories.clear()
        self.unit_stories.clear()
        self.special_stories.clear()
        self.card_stories.clear()
        self.area_convos.clear()
        self.episodes_by_uid.clear()

        for c2 in self._read_master_list("character2ds.json"):
            self.character2ds[int(c2["id"])] = c2
        for ev in self._read_master_list("events.json"):
            self.events_by_id[int(ev["id"])] = ev
        for cd in self._read_master_list("cards.json"):
            self.cards_by_id[int(cd["id"])] = cd
        for ar in self._read_master_list("areas.json"):
            self.areas_by_id[int(ar["id"])] = ar

        gcu_unit = {
            int(gcu["id"]): str(gcu.get("unit") or "")
            for gcu in self._read_master_list("gameCharacterUnits.json")
        }
        char_names = {
            int(ch["id"]): (f"{ch.get('firstName', '')} {ch.get('givenName', '')}".strip() or f"Char {ch['id']}")
            for ch in self._read_master_list("gameCharacters.json")
        }
        outside_names = {
            int(oc["id"]): str(oc.get("name") or f"NPC {oc['id']}")
            for oc in self._read_master_list("outsideCharacters.json")
        }

        sizes = self.abcache.sizes
        self._load_event_stories(sizes, gcu_unit)
        self._load_unit_stories(sizes)
        self._load_special_stories(sizes)
        self._load_card_stories(sizes, char_names)
        self._load_area_convos(sizes, char_names, outside_names)
        self._loaded = True

    def _load_event_stories(self, sizes: dict[str, int], gcu_unit: dict[int, str]) -> None:
        for es in sorted(self._read_master_list("eventStories.json"), key=lambda x: int(x.get("eventId", 0)), reverse=True):
            ev_id = int(es.get("eventId", es.get("id", 0)))
            ev = self.events_by_id.get(ev_id, {})
            ab = str(es.get("assetbundleName") or ev.get("assetbundleName") or "")
            scen_bundle = f"event_story/{ab}/scenario"
            if scen_bundle not in sizes:
                continue
            ev_unit = str(ev.get("unit") or "none")
            banner_gcu = int(es.get("bannerGameCharacterUnitId") or 0)
            banner_unit = gcu_unit.get(banner_gcu, "")
            eff_unit = ev_unit if ev_unit != "none" else (banner_unit if banner_unit == "piapro" else "none")
            banner_asset = ab if ab and f"home/banner/{ab}" in sizes else ""

            eps_out: list[dict[str, Any]] = []
            for ep in es.get("eventStoryEpisodes") or []:
                scen_id = str(ep.get("scenarioId") or "")
                if not scen_id:
                    continue
                voice_b = f"sound/scenario/voice/{scen_id}"
                uid = f"event:{ev_id}:{scen_id}"
                item = {
                    "uid": uid,
                    "category": "event",
                    "groupId": str(ev_id),
                    "groupTitle": str(ev.get("name") or f"Event #{ev_id}"),
                    "episodeNo": int(ep.get("episodeNo") or 0),
                    "title": str(ep.get("title") or scen_id),
                    "scenarioId": scen_id,
                    "scenarioBundle": scen_bundle,
                    "voiceBundle": voice_b if voice_b in sizes else "",
                    "extraBundles": [
                        b for b in (
                            f"event_story/{ab}/scenario_se",
                            f"event_story/{ab}/episode_image",
                            f"event_story/{ab}/screen_image",
                        ) if b in sizes
                    ],
                }
                eps_out.append(item)
                self.episodes_by_uid[uid] = item
            if eps_out:
                self.event_stories.append({
                    "id": f"event:{ev_id}",
                    "eventId": ev_id,
                    "category": "event",
                    "unit": eff_unit,
                    "unitLabel": UNIT_LABELS.get(eff_unit, "Mixed Event"),
                    "eventType": str(ev.get("eventType") or ""),
                    "title": str(ev.get("name") or f"Event #{ev_id}"),
                    "subtitle": f"Event #{ev_id} · {len(eps_out)} episodes",
                    "outline": str(es.get("outline") or ""),
                    "assetbundleName": ab,
                    "bannerAsset": banner_asset,
                    "episodes": eps_out,
                })

    def _load_unit_stories(self, sizes: dict[str, int]) -> None:
        for us in sorted(self._read_master_list("unitStories.json"), key=lambda x: int(x.get("seq", 99))):
            unit = str(us.get("unit") or "")
            unit_label = UNIT_LABELS.get(unit, unit)
            eps_out: list[dict[str, Any]] = []
            for ch in us.get("chapters") or []:
                ch_ab = str(ch.get("assetbundleName") or "")
                scen_bundle = f"scenario/unitstory/{ch_ab}"
                if scen_bundle not in sizes:
                    continue
                for ep in ch.get("episodes") or []:
                    scen_id = str(ep.get("scenarioId") or "")
                    if not scen_id:
                        continue
                    voice_b = f"sound/scenario/voice/{scen_id}"
                    uid = f"unit:{unit}:{scen_id}"
                    sub_group = ""
                    if unit == "piapro":
                        for pfx, lbl in VS_SUBGROUP_PREFIXES:
                            if scen_id.startswith(pfx):
                                sub_group = lbl
                                break
                    item = {
                        "uid": uid,
                        "category": "unit",
                        "groupId": unit,
                        "groupTitle": unit_label,
                        "episodeNo": int(ep.get("episodeNo") or 0),
                        "title": str(ep.get("title") or scen_id),
                        "subGroup": sub_group,
                        "scenarioId": scen_id,
                        "scenarioBundle": scen_bundle,
                        "voiceBundle": voice_b if voice_b in sizes else "",
                        "extraBundles": [
                            b for b in (
                                f"unit_story/main_{unit}/screen_image",
                                f"unit_story/main_{unit}/bgm",
                            ) if b in sizes
                        ],
                    }
                    eps_out.append(item)
                    self.episodes_by_uid[uid] = item
            if eps_out:
                self.unit_stories.append({
                    "id": f"unit:{unit}",
                    "unit": unit,
                    "unitLabel": unit_label,
                    "logoPath": f"assets/unit_logos/{unit}.webp",
                    "category": "unit",
                    "title": unit_label,
                    "subtitle": f"Main Story · {len(eps_out)} episodes",
                    "outline": "Includes all 5 SEKAI VIRTUAL SINGER main story arcs." if unit == "piapro" else f"{unit_label} Main Story Chapter 1",
                    "episodes": eps_out,
                })

    def _load_special_stories(self, sizes: dict[str, int]) -> None:
        for sp in sorted(self._read_master_list("specialStories.json"), key=lambda x: (int(x.get("seq", 9999)), int(x.get("id", 0)))):
            sp_id = int(sp.get("id") or 0)
            parent_ab = str(sp.get("assetbundleName") or "")
            eps_out: list[dict[str, Any]] = []
            for ep in sp.get("episodes") or []:
                scen_id = str(ep.get("scenarioId") or "")
                if not scen_id:
                    continue
                ep_ab = str(ep.get("assetbundleName") or parent_ab)
                scen_bundle = ""
                for cand in (f"scenario/special/{ep_ab}", f"scenario/special/{parent_ab}"):
                    if cand in sizes:
                        scen_bundle = cand
                        break
                if not scen_bundle:
                    continue
                voice_b = f"sound/scenario/voice/{scen_id}"
                uid = f"special:{sp_id}:{scen_id}"
                item = {
                    "uid": uid,
                    "category": "special",
                    "groupId": str(sp_id),
                    "groupTitle": str(sp.get("title") or f"Special #{sp_id}"),
                    "episodeNo": int(ep.get("episodeNo") or 0),
                    "title": str(ep.get("title") or scen_id),
                    "scenarioId": scen_id,
                    "scenarioBundle": scen_bundle,
                    "voiceBundle": voice_b if voice_b in sizes else "",
                    "extraBundles": [],
                }
                eps_out.append(item)
                self.episodes_by_uid[uid] = item
            if eps_out:
                self.special_stories.append({
                    "id": f"special:{sp_id}",
                    "category": "special",
                    "unit": "special",
                    "unitLabel": "Special",
                    "title": str(sp.get("title") or f"Special #{sp_id}"),
                    "subtitle": f"Special · {len(eps_out)} episodes",
                    "outline": "",
                    "episodes": eps_out,
                })

    def _load_card_stories(self, sizes: dict[str, int], char_names: dict[int, str]) -> None:
        card_eps_map: dict[int, list[dict[str, Any]]] = {}
        for ce in self._read_master_list("cardEpisodes.json"):
            cid = int(ce.get("cardId") or 0)
            card_eps_map.setdefault(cid, []).append(ce)

        for cid in sorted(card_eps_map.keys(), reverse=True):
            card = self.cards_by_id.get(cid)
            if not card:
                continue
            ab = str(card.get("assetbundleName") or "")
            scen_bundle = f"character/member/{ab}"
            if scen_bundle not in sizes:
                continue
            char_id = int(card.get("characterId") or 0)
            cname = char_names.get(char_id, f"Char {char_id}")
            prefix = str(card.get("prefix") or ab)
            rarity = str(card.get("cardRarityType") or "")
            rarity_lbl = RARITY_LABELS.get(rarity, rarity)
            card_art_asset = ab if ab and f"character/member_small/{ab}" in sizes else ""

            eps_out: list[dict[str, Any]] = []
            for idx, ce in enumerate(sorted(card_eps_map[cid], key=lambda x: int(x.get("seq", 0))), start=1):
                scen_id = str(ce.get("scenarioId") or "")
                if not scen_id:
                    continue
                voice_b = f"sound/card_scenario/voice/{scen_id}"
                uid = f"card:{cid}:{scen_id}"
                part_lbl = "Part 1 · 前編" if idx == 1 else ("Part 2 · 後編" if idx == 2 else f"Part {idx}")
                item = {
                    "uid": uid,
                    "category": "card",
                    "groupId": str(cid),
                    "groupTitle": f"[{cname}] {prefix}",
                    "episodeNo": idx,
                    "partLabel": part_lbl,
                    "title": str(ce.get("title") or part_lbl),
                    "scenarioId": scen_id,
                    "scenarioBundle": scen_bundle,
                    "voiceBundle": voice_b if voice_b in sizes else "",
                    "extraBundles": [],
                }
                eps_out.append(item)
                self.episodes_by_uid[uid] = item
            if eps_out:
                self.card_stories.append({
                    "id": f"card:{cid}",
                    "cardId": cid,
                    "characterId": char_id,
                    "characterName": cname,
                    "prefix": prefix,
                    "rarity": rarity,
                    "rarityLabel": rarity_lbl,
                    "assetbundleName": ab,
                    "cardArtAsset": card_art_asset,
                    "category": "card",
                    "title": f"[{cname}] {prefix}",
                    "subtitle": f"{rarity_lbl} · {cname} · #{cid}",
                    "outline": "",
                    "episodes": eps_out,
                })

    def _load_area_convos(
        self,
        sizes: dict[str, int],
        char_names: dict[int, str],
        outside_names: dict[int, str],
    ) -> None:
        area_counts: dict[int, int] = {}
        for act in sorted(self._read_master_list("actionSets.json"), key=lambda x: int(x.get("id") or 0), reverse=True):
            scen_id = str(act.get("scenarioId") or "")
            if not scen_id:
                continue
            as_id = int(act.get("id") or 0)
            scen_bundle = f"scenario/actionset/group{as_id // 100}"
            if scen_bundle not in sizes:
                continue

            area_id = int(act.get("areaId") or 0)
            area_obj = self.areas_by_id.get(area_id, {})
            a_name = str(area_obj.get("name") or f"Area #{area_id}")
            a_sub = str(area_obj.get("subName") or "")
            area_label = f"{a_name} ({a_sub})" if a_sub else a_name
            fallback_bg = AREA_FALLBACK_BG.get(area_id, "bg_a002301")

            char_ids: list[int] = []
            char_labels: list[str] = []
            seen_cids: set[int] = set()
            for c2id in act.get("characterIds") or []:
                c2 = self.character2ds.get(int(c2id))
                if not c2:
                    continue
                ctype = str(c2.get("characterType") or "")
                cid_raw = int(c2.get("characterId") or 0)
                if ctype == "game_character" and 1 <= cid_raw <= 26:
                    if cid_raw not in seen_cids:
                        seen_cids.add(cid_raw)
                        char_ids.append(cid_raw)
                        char_labels.append(char_names.get(cid_raw, f"Char {cid_raw}"))
                elif cid_raw in outside_names:
                    nm = outside_names[cid_raw]
                    if nm not in char_labels:
                        char_labels.append(nm)

            voice_b = f"sound/actionset/voice/{scen_id}"
            uid = f"area:{as_id}:{scen_id}"
            cast_title = " × ".join(char_labels[:4]) + (" +" if len(char_labels) > 4 else "") or scen_id

            item = {
                "uid": uid,
                "actionSetId": as_id,
                "category": "area",
                "groupId": str(area_id),
                "groupTitle": area_label,
                "areaId": area_id,
                "areaName": area_label,
                "areaType": str(area_obj.get("areaType") or "reality_world"),
                "fallbackBackground": fallback_bg,
                "characterIds": char_ids,
                "characterNames": char_labels,
                "episodeNo": 0,
                "title": cast_title,
                "scenarioId": scen_id,
                "scenarioBundle": scen_bundle,
                "voiceBundle": voice_b if voice_b in sizes else "",
                "hasVoice": voice_b in sizes,
                "extraBundles": [],
            }
            self.area_convos.append(item)
            self.episodes_by_uid[uid] = item
            area_counts[area_id] = area_counts.get(area_id, 0) + 1

        for ar in sorted(self.areas_by_id.values(), key=lambda x: (int(x.get("seq") or 999), int(x.get("id") or 0))):
            aid = int(ar["id"])
            cnt = area_counts.get(aid, 0)
            if cnt <= 0:
                continue
            a_name = str(ar.get("name") or f"Area #{aid}")
            a_sub = str(ar.get("subName") or "")
            self.areas_list.append({
                "id": aid,
                "name": f"{a_name} ({a_sub})" if a_sub else a_name,
                "shortName": a_name,
                "subName": a_sub,
                "areaType": str(ar.get("areaType") or "reality_world"),
                "fallbackBackground": AREA_FALLBACK_BG.get(aid, "bg_a002301"),
                "count": cnt,
            })

    def get_hub_meta(self) -> dict[str, Any]:
        self.ensure_loaded()
        return {
            "counts": {
                "unit": len(self.unit_stories),
                "event": len(self.event_stories),
                "special": len(self.special_stories),
                "mainEventTotal": len(self.unit_stories) + len(self.event_stories) + len(self.special_stories),
                "card": len(self.card_stories),
                "area": len(self.area_convos),
            },
            "areas": self.areas_list,
            "units": [
                {"id": u, "label": lbl, "logoPath": f"assets/unit_logos/{u}.webp"}
                for u, lbl in UNIT_LABELS.items()
            ],
        }

    def list_main_and_event(
        self,
        unit: str = "all",
        query: str = "",
        limit: int = 300,
    ) -> dict[str, Any]:
        self.ensure_loaded()
        u = (unit or "all").strip().lower()
        q = (query or "").strip().lower()

        def _match_grp(grp: dict[str, Any]) -> bool:
            if not q:
                return True
            hay = f"{grp.get('title', '')} {grp.get('subtitle', '')} {grp.get('outline', '')} {grp.get('unitLabel', '')}".lower()
            if q in hay:
                return True
            return any(
                q in (ep.get("title", "").lower() + " " + ep.get("scenarioId", "").lower() + " " + ep.get("subGroup", "").lower())
                for ep in grp.get("episodes", [])
            )

        units_out: list[dict[str, Any]] = []
        if u in ("all", *UNIT_LABELS.keys()):
            for grp in self.unit_stories:
                if u != "all" and grp.get("unit") != u:
                    continue
                if _match_grp(grp):
                    units_out.append(grp)

        events_out: list[dict[str, Any]] = []
        if u != "special":
            for grp in self.event_stories:
                if u == "mixed":
                    if grp.get("unit") != "none":
                        continue
                elif u != "all":
                    if grp.get("unit") != u:
                        continue
                if _match_grp(grp):
                    events_out.append(grp)
                    if len(events_out) >= limit:
                        break

        specials_out: list[dict[str, Any]] = []
        if u == "special" or (u == "all" and bool(q)):
            for grp in self.special_stories:
                if _match_grp(grp):
                    specials_out.append(grp)

        return {
            "unitStories": units_out,
            "eventStories": events_out,
            "specialStories": specials_out,
        }

    def list_card_stories(
        self,
        char_id: int = 0,
        rarity: str = "all",
        query: str = "",
        limit: int = 120,
        offset: int = 0,
    ) -> dict[str, Any]:
        self.ensure_loaded()
        cid = int(char_id or 0)
        rar = (rarity or "all").strip().lower()
        q = (query or "").strip().lower()

        matched: list[dict[str, Any]] = []
        for grp in self.card_stories:
            if cid > 0 and grp.get("characterId") != cid:
                continue
            if rar != "all" and grp.get("rarity") != rar:
                continue
            if q:
                hay = f"{grp.get('title', '')} {grp.get('prefix', '')} {grp.get('characterName', '')} {grp.get('cardId', '')}".lower()
                if q not in hay and not any(q in (ep.get("title", "").lower() + " " + ep.get("scenarioId", "").lower()) for ep in grp.get("episodes", [])):
                    continue
            matched.append(grp)

        start = max(0, int(offset or 0))
        end = start + max(1, int(limit or 120))
        return {
            "items": matched[start:end],
            "total": len(matched),
            "offset": start,
            "limit": end - start,
        }

    def list_area_locations(
        self,
        char_id: int = 0,
        area_type: str = "all",
        query: str = "",
    ) -> dict[str, Any]:
        """Return the 27 Real World / SEKAI location cards with matching talk counts for Option B."""
        self.ensure_loaded()
        cid = int(char_id or 0)
        atype = (area_type or "all").strip().lower()
        q = (query or "").strip().lower()

        filtered_counts: dict[int, int] = {}
        sample_chars: dict[int, list[int]] = {}
        for item in self.area_convos:
            if cid > 0 and cid not in (item.get("characterIds") or ()):
                continue
            aid = int(item.get("areaId") or 0)
            filtered_counts[aid] = filtered_counts.get(aid, 0) + 1
            if aid not in sample_chars:
                sample_chars[aid] = []
            if len(sample_chars[aid]) < 6:
                for ch_id in item.get("characterIds") or ():
                    if ch_id not in sample_chars[aid] and len(sample_chars[aid]) < 6:
                        sample_chars[aid].append(ch_id)

        locs: list[dict[str, Any]] = []
        total_talks = 0
        for ar in self.areas_list:
            aid = int(ar["id"])
            if atype in ("reality_world", "spirit_world") and ar.get("areaType") != atype:
                continue
            cnt = filtered_counts.get(aid, 0)
            if cnt <= 0:
                continue
            if q and q not in (ar.get("name") or "").lower():
                # Also match if any convo inside this location matches query
                has_hit = any(
                    c.get("areaId") == aid
                    and (cid <= 0 or cid in (c.get("characterIds") or ()))
                    and q in f"{c.get('title', '')} {c.get('scenarioId', '')} {' '.join(c.get('characterNames') or ())}".lower()
                    for c in self.area_convos
                )
                if not has_hit:
                    continue
            locs.append({
                **ar,
                "matchCount": cnt,
                "sampleCharacterIds": sample_chars.get(aid, []),
            })
            total_talks += cnt

        return {"locations": locs, "totalTalks": total_talks}

    def list_area_convos(
        self,
        char_id: int = 0,
        area_id: int = 0,
        query: str = "",
        limit: int = 120,
        offset: int = 0,
    ) -> dict[str, Any]:
        self.ensure_loaded()
        cid = int(char_id or 0)
        aid = int(area_id or 0)
        q = (query or "").strip().lower()

        matched: list[dict[str, Any]] = []
        for item in self.area_convos:
            if cid > 0 and cid not in (item.get("characterIds") or ()):
                continue
            if aid > 0 and item.get("areaId") != aid:
                continue
            if q:
                hay = f"{item.get('title', '')} {item.get('areaName', '')} {item.get('scenarioId', '')} {' '.join(item.get('characterNames') or ())}".lower()
                if q not in hay:
                    continue
            matched.append(item)

        start = max(0, int(offset or 0))
        end = start + max(1, int(limit or 120))
        return {
            "items": matched[start:end],
            "total": len(matched),
            "offset": start,
            "limit": end - start,
        }

    def get_episode(self, uid: str) -> dict[str, Any] | None:
        self.ensure_loaded()
        return self.episodes_by_uid.get(uid)

    def resolve_episode_plan(self, uid: str) -> dict[str, Any]:
        """Download the tiny scenario bundle if missing, parse ScenarioSceneData, and return exact needed bundles."""
        ep = self.get_episode(uid)
        if not ep:
            raise KeyError(f"Unknown story episode: {uid}")

        scen_bundle = ep["scenarioBundle"]
        scen_path = BUNDLES_DIR / scen_bundle
        if not scen_path.is_file():
            res = download_bundles([scen_bundle])
            if not res.get("ok") or not scen_path.is_file():
                raise RuntimeError(f"Failed to download scenario bundle {scen_bundle}: {res.get('error', '')}")

        tt = self._read_scenario_typetree(scen_path, ep["scenarioId"])
        if tt is None:
            raise RuntimeError(f"ScenarioSceneData '{ep['scenarioId']}' not found inside {scen_bundle}")

        sizes = self.abcache.sizes
        deps = self.abcache.deps

        needed_non_audio: set[str] = {scen_bundle}
        needed_audio: set[str] = set()

        # 1. Explicit NeedBundleNames & IncludeSoundDataBundleNames
        for b in list(tt.get("NeedBundleNames") or []) + list(tt.get("IncludeSoundDataBundleNames") or []):
            if not b:
                continue
            if b in sizes:
                if b.startswith("sound/"):
                    needed_audio.add(b)
                else:
                    needed_non_audio.add(b)

        # 2. FirstBackground (or Area fallbackBackground) & SpecialEffect backgrounds/stills
        def _resolve_bg_bundle(bg_name: str) -> str:
            if not bg_name:
                return ""
            if ":" in bg_name:
                c = bg_name.split(":", 1)[0]
                return c if c in sizes else ""
            if f"scenario/background/{bg_name}" in sizes:
                return f"scenario/background/{bg_name}"
            if bg_name in sizes:
                return bg_name
            m_bg = re.match(r"^bg(\d{5})$", bg_name.lower())
            if m_bg:
                c2 = f"scenario/background/bg_a0{m_bg.group(1)}"
                if c2 in sizes:
                    return c2
            return ""

        first_bg = str(tt.get("FirstBackground") or "") or str(ep.get("fallbackBackground") or "")
        bg_cand = _resolve_bg_bundle(first_bg)
        if bg_cand:
            needed_non_audio.add(bg_cand)

        need_extra_stills = False
        need_sekai_se = False
        for ef in tt.get("SpecialEffectData") or []:
            etype = int(ef.get("EffectType") or 0)
            sv = str(ef.get("StringVal") or "")
            sv_sub = str(ef.get("StringValSub") or "")
            if etype in (7, 11, 17):  # ChangeBackground / ChangeCardStill / ChangeBackgroundStill
                for k in (sv, sv_sub):
                    bk = _resolve_bg_bundle(k)
                    if bk:
                        needed_non_audio.add(bk)
                if etype in (11, 17):
                    need_extra_stills = True
            elif etype == 15 and sv:  # PlayScenarioEffect
                eff_cand = sv if sv.startswith("scenario/effect/") else f"scenario/effect/{sv}"
                if eff_cand in sizes:
                    needed_non_audio.add(eff_cand)
            elif etype in (20, 21, 40, 41):  # SekaiIn / SekaiOut / SekaiIn3anv / SekaiOut3anv
                need_sekai_se = True
            for k in (sv, sv_sub):
                if k and k in sizes:
                    needed_non_audio.add(k)

        if need_sekai_se:
            for cand in ("sound/scenario/se/se_pack00001", "sound/common/se/se_common"):
                if cand in sizes:
                    needed_audio.add(cand)

        if need_extra_stills:
            for eb in ep.get("extraBundles") or []:
                if eb in sizes and ("image" in eb):
                    needed_non_audio.add(eb)

        # 3. Live2D models & character motion bases
        def _norm_costume(c_name: str) -> str:
            s = str(c_name or "").strip()
            if s.lower().startswith("v2_v2_"):
                s = "v2_" + s[6:]
            elif s.lower() == "miku_normal":
                s = "21miku_normal"
            return s

        costumes: set[str] = set()
        char2d_ids: set[int] = set()
        for ac in tt.get("AppearCharacters") or []:
            if ac.get("CostumeType"):
                costumes.add(_norm_costume(ac["CostumeType"]))
            if ac.get("Character2dId"):
                char2d_ids.add(int(ac["Character2dId"]))
        for fl in tt.get("FirstLayout") or []:
            if fl.get("CostumeType"):
                costumes.add(_norm_costume(fl["CostumeType"]))
            if fl.get("Character2dId"):
                char2d_ids.add(int(fl["Character2dId"]))
        for ld in tt.get("LayoutData") or []:
            if ld.get("CostumeType"):
                costumes.add(_norm_costume(ld["CostumeType"]))
            if ld.get("Character2dId"):
                char2d_ids.add(int(ld["Character2dId"]))

        for c in costumes:
            mb = f"live2d/model/{c}"
            if mb in sizes:
                needed_non_audio.add(mb)

        # Resolve motion_base bundles for every appearing character
        motion_candidates: set[str] = set()
        for c2id in char2d_ids:
            c2 = self.character2ds.get(c2id)
            if not c2:
                continue
            an = str(c2.get("assetName") or "")
            if not an:
                continue
            base_an = an[3:] if an.startswith("v2_") else an
            for cand in (
                f"live2d/motion/{an}_motion_base",
                f"live2d/motion/{base_an}_motion_base",
                f"live2d/motion/v2_{base_an}_motion_base",
            ):
                if cand in sizes:
                    motion_candidates.add(cand)
        for c in costumes:
            # Also extract prefix like 18mafuyu from v2_18mafuyu_casual
            m = re.match(r"^(?:v2_)?(\d+[a-z]+)", c.lower())
            if m:
                prefix = m.group(1)
                for cand in (
                    f"live2d/motion/{prefix}_motion_base",
                    f"live2d/motion/v2_{prefix}_motion_base",
                ):
                    if cand in sizes:
                        motion_candidates.add(cand)
        needed_non_audio.update(motion_candidates)

        # 4. Audio bundles: Voices, BGM, SE
        if ep.get("voiceBundle") and ep["voiceBundle"] in sizes:
            needed_audio.add(ep["voiceBundle"])

        first_bgm = str(tt.get("FirstBgm") or "")
        if first_bgm and first_bgm != "bgm00000":
            b = f"sound/scenario/bgm/{first_bgm}"
            if b in sizes:
                needed_audio.add(b)

        has_se = False
        for sd in tt.get("SoundData") or []:
            bgm = str(sd.get("Bgm") or "")
            if bgm and bgm != "bgm00000":
                b = f"sound/scenario/bgm/{bgm}"
                if b in sizes:
                    needed_audio.add(b)
            se = str(sd.get("Se") or "")
            se_b = str(sd.get("SeBundleName") or "")
            if se_b and se_b in sizes:
                needed_audio.add(se_b)
                has_se = True
            elif se:
                has_se = True
                for cand in (f"sound/scenario/se/{se}", "sound/scenario/se/se_pack00001"):
                    if cand in sizes:
                        needed_audio.add(cand)
        if has_se:
            for eb in ep.get("extraBundles") or []:
                if eb in sizes and eb.endswith("scenario_se"):
                    needed_audio.add(eb)

        # Expand transitive abcache dependencies (skip area/* map bundles because we only read their standalone bg Texture2D)
        all_needed = set(needed_non_audio) | set(needed_audio)
        queue = [b for b in all_needed if not b.startswith("area/")]
        while queue:
            cur = queue.pop()
            for dep in deps.get(cur) or ():
                if dep in sizes and dep not in all_needed:
                    all_needed.add(dep)
                    if dep.startswith("sound/"):
                        needed_audio.add(dep)
                    else:
                        needed_non_audio.add(dep)
                    queue.append(dep)

        local = scan_local_bundles(BUNDLES_DIR)
        missing = sorted([b for b in all_needed if b not in local])
        missing_bytes = sum(int(sizes.get(b, 0)) for b in missing)
        total_bytes = sum(int(sizes.get(b, 0)) for b in all_needed)

        return {
            "episode": ep,
            "scenarioId": str(tt.get("ScenarioId") or ep["scenarioId"]),
            "talksCount": len(tt.get("TalkData") or []),
            "snippetsCount": len(tt.get("Snippets") or []),
            "appearCharacters": sorted(costumes),
            "nonAudioBundles": sorted(needed_non_audio),
            "audioBundles": sorted(needed_audio),
            "allBundles": sorted(all_needed),
            "missingBundles": missing,
            "missingBytes": missing_bytes,
            "totalBytes": total_bytes,
            "cachedBundles": len(all_needed) - len(missing),
        }

    def _read_scenario_typetree(self, bundle_path: Path, target_scenario_id: str) -> dict[str, Any] | None:
        env = UnityPy.load(str(bundle_path))
        fallback = None
        for obj in env.objects:
            if obj.type.name != "MonoBehaviour":
                continue
            try:
                tt = obj.read_typetree()
            except Exception:
                continue
            if "Snippets" not in tt or "TalkData" not in tt:
                continue
            if fallback is None:
                fallback = tt
            sid = str(tt.get("ScenarioId") or "")
            name = str(tt.get("m_Name") or "")
            if sid.lower() == target_scenario_id.lower() or name.lower() == target_scenario_id.lower():
                return tt
        return fallback
