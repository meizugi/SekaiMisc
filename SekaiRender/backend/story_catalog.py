"""Project SEKAI Story Reader catalog, dependency resolver, and CriWare voice/BGM/SE decoder."""

from __future__ import annotations

import json
import os
import re
import subprocess
import warnings
from pathlib import Path
from typing import Any

import UnityPy

from .abcache_index import AbcacheIndex, scan_local_bundles
from .config import (
    AUDIO_DIR,
    BUNDLES_DIR,
    MASTER_DIR,
    UNITY_FALLBACK_VERSION,
    VGMSTREAM_CLI_EXE,
)
from .downloader import download_bundles
from .master_db import ensure_story_master_db

UnityPy.config.FALLBACK_UNITY_VERSION = UNITY_FALLBACK_VERSION
warnings.filterwarnings("ignore", category=UserWarning, module=r"UnityPy(\.|$)")

_NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0

UNIT_LABELS = {
    "light_sound": "Leo/need",
    "idol": "MORE MORE JUMP!",
    "street": "Vivid BAD SQUAD",
    "theme_park": "Wonderlands×Showtime",
    "school_refusal": "25-ji, Nightcord de.",
    "piapro": "VIRTUAL SINGER",
}


class StoryCatalog:
    """Lazy catalog for Event Stories, Unit Stories, Card Side Stories, and Special Stories."""

    def __init__(self, abcache: AbcacheIndex) -> None:
        self.abcache = abcache
        self._loaded = False
        self.character2ds: dict[int, dict[str, Any]] = {}
        self.events_by_id: dict[int, dict[str, Any]] = {}
        self.cards_by_id: dict[int, dict[str, Any]] = {}
        self.event_stories: list[dict[str, Any]] = []
        self.unit_stories: list[dict[str, Any]] = []
        self.special_stories: list[dict[str, Any]] = []
        self.card_stories: list[dict[str, Any]] = []
        self.episodes_by_uid: dict[str, dict[str, Any]] = {}

    def ensure_loaded(self, force_reload: bool = False) -> None:
        if self._loaded and not force_reload:
            return
        ensure_story_master_db(force=False)
        if not self.abcache.sizes:
            self.abcache.load(force_rebuild=False)

        self.character2ds.clear()
        self.events_by_id.clear()
        self.cards_by_id.clear()
        self.event_stories.clear()
        self.unit_stories.clear()
        self.special_stories.clear()
        self.card_stories.clear()
        self.episodes_by_uid.clear()

        def _read(fn: str) -> list[dict[str, Any]]:
            p = MASTER_DIR / fn
            return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else []

        for c2 in _read("character2ds.json"):
            self.character2ds[int(c2["id"])] = c2
        for ev in _read("events.json"):
            self.events_by_id[int(ev["id"])] = ev
        for cd in _read("cards.json"):
            self.cards_by_id[int(cd["id"])] = cd

        char_names: dict[int, str] = {}
        for ch in _read("gameCharacters.json"):
            cid = int(ch["id"])
            full = f"{ch.get('firstName', '')} {ch.get('givenName', '')}".strip() or f"Char {cid}"
            char_names[cid] = full

        sizes = self.abcache.sizes

        # 1. Event Stories (newest first)
        for es in sorted(_read("eventStories.json"), key=lambda x: int(x.get("eventId", 0)), reverse=True):
            ev_id = int(es.get("eventId", es.get("id", 0)))
            ev = self.events_by_id.get(ev_id, {})
            ab = str(es.get("assetbundleName") or ev.get("assetbundleName") or "")
            scen_bundle = f"event_story/{ab}/scenario"
            if scen_bundle not in sizes:
                continue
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
                    "title": str(ev.get("name") or f"Event #{ev_id}"),
                    "subtitle": f"Event #{ev_id} · {len(eps_out)} episodes",
                    "outline": str(es.get("outline") or ""),
                    "assetbundleName": ab,
                    "episodes": eps_out,
                })

        # 2. Unit Stories
        for us in sorted(_read("unitStories.json"), key=lambda x: int(x.get("seq", 99))):
            unit = str(us.get("unit") or "")
            unit_label = UNIT_LABELS.get(unit, unit)
            eps_out = []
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
                    item = {
                        "uid": uid,
                        "category": "unit",
                        "groupId": unit,
                        "groupTitle": unit_label,
                        "episodeNo": int(ep.get("episodeNo") or 0),
                        "title": str(ep.get("title") or scen_id),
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
                    "category": "unit",
                    "title": unit_label,
                    "subtitle": f"Main Story · {len(eps_out)} episodes",
                    "outline": "",
                    "episodes": eps_out,
                })

        # 3. Special Stories
        for sp in sorted(_read("specialStories.json"), key=lambda x: int(x.get("seq", 9999))):
            sp_id = int(sp.get("id") or 0)
            ab = str(sp.get("assetbundleName") or "")
            scen_bundle = f"scenario/special/{ab}"
            if scen_bundle not in sizes:
                continue
            eps_out = []
            for ep in sp.get("episodes") or []:
                scen_id = str(ep.get("scenarioId") or "")
                if not scen_id:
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
                    "title": str(sp.get("title") or f"Special #{sp_id}"),
                    "subtitle": f"Special · {len(eps_out)} episodes",
                    "outline": "",
                    "episodes": eps_out,
                })

        # 4. Card Side Stories (grouped by card, newest card IDs first)
        card_eps_map: dict[int, list[dict[str, Any]]] = {}
        for ce in _read("cardEpisodes.json"):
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
            eps_out = []
            for idx, ce in enumerate(sorted(card_eps_map[cid], key=lambda x: int(x.get("seq", 0))), start=1):
                scen_id = str(ce.get("scenarioId") or "")
                if not scen_id:
                    continue
                voice_b = f"sound/card_scenario/voice/{scen_id}"
                uid = f"card:{cid}:{scen_id}"
                item = {
                    "uid": uid,
                    "category": "card",
                    "groupId": str(cid),
                    "groupTitle": f"[{cname}] {prefix}",
                    "episodeNo": idx,
                    "title": str(ce.get("title") or f"Part {idx}"),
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
                    "category": "card",
                    "title": f"[{cname}] {prefix}",
                    "subtitle": f"Card #{cid} · {card.get('cardRarityType', '')}",
                    "outline": "",
                    "episodes": eps_out,
                })

        self._loaded = True

    def list_stories(self, category: str = "event", query: str = "", limit: int = 80) -> list[dict[str, Any]]:
        self.ensure_loaded()
        cat = (category or "event").lower()
        source = {
            "event": self.event_stories,
            "unit": self.unit_stories,
            "special": self.special_stories,
            "card": self.card_stories,
        }.get(cat, self.event_stories)

        q = (query or "").strip().lower()
        if not q:
            return source[:limit]

        out: list[dict[str, Any]] = []
        for grp in source:
            hay = f"{grp.get('title', '')} {grp.get('subtitle', '')} {grp.get('outline', '')}".lower()
            if q in hay or any(q in (ep.get("title", "").lower() + " " + ep.get("scenarioId", "").lower()) for ep in grp.get("episodes", [])):
                out.append(grp)
                if len(out) >= limit:
                    break
        return out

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

        # 2. FirstBackground & SpecialEffect backgrounds/stills
        first_bg = str(tt.get("FirstBackground") or "")
        if first_bg:
            cand = f"scenario/background/{first_bg}"
            if cand in sizes:
                needed_non_audio.add(cand)

        need_extra_stills = False
        for ef in tt.get("SpecialEffectData") or []:
            etype = int(ef.get("EffectType") or 0)
            sv = str(ef.get("StringVal") or "")
            sv_sub = str(ef.get("StringValSub") or "")
            if etype in (7, 11, 17):  # ChangeBackground / ChangeCardStill / ChangeBackgroundStill
                for k in (sv, sv_sub):
                    if k and f"scenario/background/{k}" in sizes:
                        needed_non_audio.add(f"scenario/background/{k}")
                if etype in (11, 17):
                    need_extra_stills = True
            for k in (sv, sv_sub):
                if k and k in sizes:
                    needed_non_audio.add(k)

        if need_extra_stills:
            for eb in ep.get("extraBundles") or []:
                if eb in sizes and ("image" in eb):
                    needed_non_audio.add(eb)

        # 3. Live2D models & character motion bases
        costumes: set[str] = set()
        char2d_ids: set[int] = set()
        for ac in tt.get("AppearCharacters") or []:
            if ac.get("CostumeType"):
                costumes.add(str(ac["CostumeType"]))
            if ac.get("Character2dId"):
                char2d_ids.add(int(ac["Character2dId"]))
        for fl in tt.get("FirstLayout") or []:
            if fl.get("CostumeType"):
                costumes.add(str(fl["CostumeType"]))
            if fl.get("Character2dId"):
                char2d_ids.add(int(fl["Character2dId"]))
        for ld in tt.get("LayoutData") or []:
            if ld.get("CostumeType"):
                costumes.add(str(ld["CostumeType"]))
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

        # Expand transitive abcache dependencies
        all_needed = set(needed_non_audio) | set(needed_audio)
        queue = list(all_needed)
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


def decode_story_audio_bundle(bundle_rel: str, out_dir: Path) -> dict[str, str]:
    """Extract CriWare .acb/.awb TextAssets from a JP audio bundle and batch-decode all named cues to WAV."""
    src = BUNDLES_DIR / bundle_rel
    if not src.is_file():
        return {}
    if not VGMSTREAM_CLI_EXE.is_file():
        raise FileNotFoundError(f"vgmstream-cli.exe missing at {VGMSTREAM_CLI_EXE}")

    out_dir.mkdir(parents=True, exist_ok=True)
    marker = out_dir / ".decoded_cues.json"
    sig = f"{src.stat().st_size}:{src.stat().st_mtime_ns}"
    if marker.is_file():
        try:
            cached = json.loads(marker.read_text(encoding="utf-8"))
            if cached.get("sig") == sig and isinstance(cached.get("cues"), dict):
                if all(Path(p).is_file() for p in cached["cues"].values()):
                    return cached["cues"]
        except Exception:
            pass

    env = UnityPy.load(str(src))
    acb_files: list[Path] = []
    for obj in env.objects:
        if obj.type.name != "TextAsset":
            continue
        ta = obj.read()
        raw = ta.m_Script.encode("utf-8", "surrogateescape") if isinstance(ta.m_Script, str) else bytes(ta.m_Script)
        name = str(ta.m_Name or "audio.acb")
        dst = out_dir / name
        dst.write_bytes(raw)
        if name.lower().endswith(".acb"):
            acb_files.append(dst)

    cues: dict[str, str] = {}
    for acb in acb_files:
        # Decode all subsongs in one single vgmstream-cli call using cue stream name (?n)
        out_pat = str(out_dir / "?n.wav")
        proc = subprocess.run(
            [str(VGMSTREAM_CLI_EXE), "-S", "0", "-o", out_pat, str(acb)],
            capture_output=True,
            text=True,
            creationflags=_NO_WINDOW,
        )
        if proc.returncode != 0:
            # Fallback single-stream decode (e.g. single BGM track)
            single_wav = out_dir / f"{acb.stem}.wav"
            p2 = subprocess.run(
                [str(VGMSTREAM_CLI_EXE), "-o", str(single_wav), str(acb)],
                capture_output=True,
                text=True,
                creationflags=_NO_WINDOW,
            )
            if p2.returncode == 0 and single_wav.is_file():
                cues[acb.stem] = str(single_wav.resolve())

        for wav in out_dir.glob("*.wav"):
            if wav.stat().st_size > 44:
                cues[wav.stem] = str(wav.resolve())
        # Also alias bundle stem (e.g. bgm00170) to the first decoded wav if single track
        if acb.stem not in cues and len(cues) == 1:
            cues[acb.stem] = next(iter(cues.values()))

    marker.write_text(json.dumps({"sig": sig, "cues": cues}, indent=2), encoding="utf-8")
    return cues


def decode_story_audio_bundles(audio_bundles: list[str], scenario_id: str) -> dict[str, str]:
    """Decode all voice, BGM, and SE bundles for a story episode into a unified {cueName: wavPath} map."""
    audio_map: dict[str, str] = {}
    for b in audio_bundles:
        safe = b.replace("/", "__").replace("\\", "__")
        if "/bgm/" in b:
            out_dir = AUDIO_DIR / "story_bgm" / Path(b).name
        elif "/se/" in b or b.endswith("scenario_se"):
            out_dir = AUDIO_DIR / "story_se" / safe
        else:
            out_dir = AUDIO_DIR / "story_voice" / (scenario_id or safe)
        cues = decode_story_audio_bundle(b, out_dir)
        audio_map.update(cues)
    return audio_map
