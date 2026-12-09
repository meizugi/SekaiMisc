"""Prepare assets, parse MC/Music/Connect Live chapters, and launch SekaiMvPlayer.exe in Virtual Live mode."""

from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path
from typing import Any, Callable


from .audio_decoder import decode_vocal_bundle_to_wav, probe_duration
from .bundle_retarget import WIN64_BUNDLES_DIR, ensure_win64_bundles
from .config import (
    AUDIO_DIR,
    BUNDLES_DIR,
    DATA_DIR,
    ensure_dirs,
    find_standalone_player,
)
from .downloader import download_bundles
from .mv_catalog import BASE_SHADER_BUNDLES
from .story_audio import decode_story_audio_bundle
from .vl_catalog import VirtualLiveCatalog


ProgressCallback = Callable[[dict[str, Any]], None]
VL_CONFIG_PATH = DATA_DIR / "vl_config.json"


from .vl_mc_parser import (
    _expand_deps,
    _parse_mc_scenario,
    _parse_mc_timeline,
    _parse_mv_data_for_vl,
    _resolve_facial_bundle,
)


def _collect_char_bundles(char_cfg: dict[str, Any], sizes: dict[str, int]) -> list[str]:
    res: list[str] = []
    bn = char_cfg.get("bodyName") or ""
    bt = char_cfg.get("bodyType") or "ladies_m"
    bc = char_cfg.get("bodyColorBundle") or ""
    fn = char_cfg.get("faceName") or ""
    hn = char_cfg.get("headName") or ""
    hc = char_cfg.get("headColorBundle") or ""

    for cand in (
        f"live_pv/model/characterv2/body/{bn}/{bt}" if bn else "",
        bc,
        f"live_pv/model/characterv2/face/{fn}" if fn else "",
        f"live_pv/model/characterv2/head_optional/{hn}" if hn else "",
        hc,
    ):
        if cand and cand in sizes:
            res.append(cand)
    return res


def launch_virtual_live(
    vl_catalog: VirtualLiveCatalog,
    req: dict[str, Any],
    on_progress: ProgressCallback | None = None,
    proc_sink: list[Any] | None = None,
    cancel_event: Any = None,
) -> dict[str, Any]:
    """Download/retarget required Virtual Live bundles, decode audio, and launch SekaiMvPlayer.exe."""
    ensure_dirs()
    vl_id = int(req.get("virtualLiveId") or 0)
    start_chapter_idx = int(req.get("startChapter") or 0)
    single_chapter = bool(req.get("singleChapter", False))

    detail = vl_catalog.get_live_detail(vl_id)
    if not detail.get("ok"):
        return detail

    live = detail["live"]
    chapters = detail.get("chapters") or []
    if not chapters:
        return {"ok": False, "error": "No playable chapters found for this Virtual Live."}

    if start_chapter_idx < 0 or start_chapter_idx >= len(chapters):
        start_chapter_idx = 0

    selected_chapters = [chapters[start_chapter_idx]] if single_chapter else chapters
    effective_start = 0 if single_chapter else start_chapter_idx

    sizes = vl_catalog._ab.sizes
    deps = vl_catalog._ab.deps

    # Step 1: Download any MC scenario/timeline bundles first so we can parse their motions/voices/facials
    if on_progress:
        on_progress({"stage": "vl_meta", "percent": 10, "message": "Inspecting Virtual Live chapters & scripts..."})

    meta_bundles: list[str] = []
    for ch in selected_chapters:
        if ch["kind"] in ("mc_scenario", "mc_timeline") and ch.get("mcBundle"):
            if not (BUNDLES_DIR / ch["mcBundle"]).is_file():
                meta_bundles.append(ch["mcBundle"])
        elif ch["kind"] == "music" and ch.get("mvDataBundle"):
            if not (BUNDLES_DIR / ch["mvDataBundle"]).is_file():
                meta_bundles.append(ch["mvDataBundle"])
    meta_bundles = sorted(set(meta_bundles))
    if meta_bundles:
        dl = download_bundles(meta_bundles, on_progress=on_progress, workers=8, cancel_event=cancel_event)
        if dl.get("cancelled"):
            return {"ok": False, "cancelled": True, "error": "Cancelled."}
        if not dl.get("ok"):
            return dl

    # Parse all MC chapters & collect every required bundle across all selected chapters
    root_bundles: set[str] = {b for b in BASE_SHADER_BUNDLES if b in sizes}
    shader_dir = BUNDLES_DIR / "shader"
    if shader_dir.is_dir():
        for f in shader_dir.iterdir():
            rel = f"shader/{f.name}"
            if f.is_file() and rel in sizes:
                root_bundles.add(rel)

    # Always include common virtual live performer breath/wait motion if available
    parsed_mcs: dict[int, dict[str, Any]] = {}
    parsed_mvs: dict[int, dict[str, Any]] = {}
    all_char3d_ids: set[int] = set()
    audio_dl_bundles: set[str] = set()
    connect_data_tree: dict[str, Any] = {}
    if live["type"] == "streaming":
        connect_data_tree = vl_catalog._parse_connect_live_data(live["assetbundleName"])

    for ci, ch in enumerate(selected_chapters):
        kind = ch["kind"]
        if kind in ("mc_scenario", "mc_timeline"):
            parsed = (
                _parse_mc_scenario(ch["mcBundle"], vl_catalog)
                if kind == "mc_scenario"
                else _parse_mc_timeline(ch["mcBundle"], vl_catalog)
            )
            parsed_mcs[ci] = parsed
            all_char3d_ids.update(parsed["char3dIds"])

            stage_id = int(ch.get("stageId") or 1)
            for cand in (
                f"live_pv/model/stage/{stage_id:04d}",
                f"virtual_live/stage_settings/{stage_id:04d}",
                f"virtual_live/live/stage_performance/{stage_id:04d}",
            ):
                if cand in sizes:
                    root_bundles.add(cand)

            for mk in parsed["motionKeys"]:
                mb = f"virtual_live/performer/motion/{mk}"
                if mb in sizes:
                    root_bundles.add(mb)

            for c3d_id, fk in parsed["facialPairs"]:
                c_cfg = vl_catalog.resolve_character3d(c3d_id)
                fb = _resolve_facial_bundle(fk, c_cfg["characterId"], sizes)
                if fb:
                    root_bundles.add(fb)

            if ch.get("voiceBundle") and ch["voiceBundle"] in sizes:
                audio_dl_bundles.add(ch["voiceBundle"])
            for bk in parsed["bgmKeys"]:
                for cand in (f"virtual_live/mc/bgm/{bk}", f"virtual_live/mc/bgm/{bk.lower()}"):
                    if cand in sizes:
                        audio_dl_bundles.add(cand)
                        break
            if parsed["seKeys"] and "virtual_live/sound/se" in sizes:
                audio_dl_bundles.add("virtual_live/sound/se")

        elif kind == "music":
            stage_id = int(ch.get("stageId") or 1)
            mv_meta = _parse_mv_data_for_vl(ch.get("mvDataBundle") or "")
            parsed_mvs[ci] = mv_meta
            mv_key = str(ch.get("mvKey") or "")
            extra_bundles: list[str] = []
            for did in mv_meta["decoIds"]:
                extra_bundles.append(f"live_pv/model/stage_decoration/{did:04d}")
            if mv_meta["overrideTexture"] and mv_key:
                extra_bundles.append(f"live_pv/model/stage_override_texture/{mv_key}")
            if ch.get("musicExtensionBundle"):
                extra_bundles.append(ch["musicExtensionBundle"])
            for slot in mv_meta["charSlots"]:
                for mi in slot["musicItems"]:
                    extra_bundles.append(f"live_pv/model/music_item/{mi['id']:04d}")

            for cand in [
                f"live_pv/model/stage/{stage_id:04d}",
                f"virtual_live/stage_settings/{stage_id:04d}",
                ch.get("timelineBundle") or "",
                *(ch.get("timelineBundles") or []),
                ch.get("mvDataBundle") or "",
                ch.get("performanceBundle") or "",
                *extra_bundles,
            ]:
                if cand and cand in sizes:
                    root_bundles.add(cand)
            if ch.get("musicBundle") and ch["musicBundle"] in sizes:
                audio_dl_bundles.add(ch["musicBundle"])
            all_char3d_ids.update(ch.get("character3dIds") or [])

        elif kind == "connect_music":
            sname = str(ch.get("stageName") or "base")
            for cand in (
                f"streaming_live/model/stage/{sname}",
                ch.get("timelineBundle") or "",
                "virtual_live/performer/motion/m_apose_wait_01",
                "virtual_live/performer/motion/w_normal_wait_01",
            ):
                if cand and cand in sizes:
                    root_bundles.add(cand)
            for deco in ch.get("decorations") or []:
                for cand in (
                    f"streaming_live/model/stage_prop/{deco}",
                    f"streaming_live/model/stage_object/{deco}",
                ):
                    if cand in sizes:
                        root_bundles.add(cand)
            if ch.get("cueBundle") and ch["cueBundle"] in sizes:
                audio_dl_bundles.add(ch["cueBundle"])

    # Resolve all character3d costumes & add their bundles
    char3d_configs: dict[int, dict[str, Any]] = {}
    for c3d_id in sorted(all_char3d_ids):
        cfg = vl_catalog.resolve_character3d(c3d_id)
        char3d_configs[c3d_id] = cfg
        for b in _collect_char_bundles(cfg, sizes):
            root_bundles.add(b)

    # Also resolve Connect Live cast costumes for each connect_music chapter
    connect_char_configs: dict[int, list[dict[str, Any]]] = {}
    if live["type"] == "streaming":
        sl_chars = connect_data_tree.get("characters") or []
        for ci, ch in enumerate(selected_chapters):
            if ch["kind"] != "connect_music":
                continue
            cast_list: list[dict[str, Any]] = []
            for cd in ch.get("characterDatas") or []:
                cidx = int(cd.get("CharacterIndex") or 0)
                kidx = int(cd.get("CostumeIndex") or 0)
                if 0 <= cidx < len(sl_chars):
                    costumes = sl_chars[cidx].get("CostumeData") or []
                    if 0 <= kidx < len(costumes):
                        co = costumes[kidx]
                        cid = int(co.get("CharacterDataId") or 21)
                        if not (1 <= cid <= 26):
                            continue
                        char_meta = vl_catalog._mv.characters.get(cid, {})
                        bt = str(char_meta.get("bodyType") or "ladies_m")
                        bn = str(co.get("BodyCostumeModelName") or char_meta.get("defaultBody") or f"{cid:02d}/0001")
                        fn = str(co.get("FaceCostumeModelName") or char_meta.get("defaultFace") or f"{cid:02d}/0001")
                        hn = str(co.get("AccessoryCostmeModelName") or "")
                        if f"live_pv/model/characterv2/body/{bn}/{bt}" not in sizes:
                            bn = str(char_meta.get("defaultBody") or f"{cid:02d}/0001")
                        if f"live_pv/model/characterv2/face/{fn}" not in sizes:
                            fn = str(char_meta.get("defaultFace") or f"{cid:02d}/0001")
                        if hn and f"live_pv/model/characterv2/head_optional/{hn}" not in sizes:
                            hn = ""
                        c_cfg = {
                            "character3dId": 90000 + len(cast_list),
                            "characterId": cid,
                            "name": str(char_meta.get("shortName") or f"Char {cid}"),
                            "heightCm": float(char_meta.get("height", 158.0)),
                            "isMale": char_meta.get("figure") in ("mens", "boys"),
                            "bodyType": bt,
                            "skinColor": str(char_meta.get("skinColor") or "#fff5e8"),
                            "skinShadow1": str(char_meta.get("skinShadow1") or "#f4b6cd"),
                            "skinShadow2": str(char_meta.get("skinShadow2") or "#e982a5"),
                            "bodyName": bn,
                            "bodyColorBundle": "",
                            "faceName": fn,
                            "headName": hn,
                            "headColorBundle": "",
                        }
                        cast_list.append(c_cfg)
                        for b in _collect_char_bundles(c_cfg, sizes):
                            root_bundles.add(b)
            connect_char_configs[ci] = cast_list

    # Expand transitive abcache dependencies for Unity bundles (exclude raw audio bundles from Win64 retargeting)
    unity_bundles = _expand_deps(sorted(root_bundles), deps, sizes)
    all_download = sorted((set(unity_bundles) | audio_dl_bundles))
    missing = [b for b in all_download if not (BUNDLES_DIR / b).is_file()]

    if missing:
        if on_progress:
            on_progress({"stage": "vl_download", "percent": 25, "message": f"Downloading {len(missing)} Virtual Live bundle(s)..."})
        dl = download_bundles(missing, on_progress=on_progress, workers=12, cancel_event=cancel_event)
        if dl.get("cancelled"):
            return {"ok": False, "cancelled": True, "error": "Virtual Live download cancelled."}
        if not dl.get("ok"):
            return dl

    if cancel_event is not None and cancel_event.is_set():
        return {"ok": False, "cancelled": True, "error": "Virtual Live preparation cancelled."}

    # Step 2: Retarget Unity bundles to Win64 LZ4 RGBA32
    if on_progress:
        on_progress({"stage": "vl_retarget", "percent": 60, "message": f"Preparing {len(unity_bundles)} 3D stage & character bundles..."})
    ensure_win64_bundles(unity_bundles, on_progress=on_progress, workers=8)

    # Step 3: Decode audio bundles (songs, MC voices, MC BGM, SE, Connect Live music)
    if on_progress:
        on_progress({"stage": "vl_audio", "percent": 80, "message": "Decoding concert audio & MC voices..."})

    se_cue_map: dict[str, str] = {}
    if "virtual_live/sound/se" in audio_dl_bundles:
        se_cue_map = decode_story_audio_bundle("virtual_live/sound/se", AUDIO_DIR / "vl_se")

    bgm_cue_map: dict[str, str] = {}
    for ab in audio_dl_bundles:
        if ab.startswith("virtual_live/mc/bgm/"):
            stem = Path(ab).name
            cues = decode_story_audio_bundle(ab, AUDIO_DIR / "vl_bgm" / stem)
            bgm_cue_map.update(cues)
            if cues and stem not in bgm_cue_map:
                bgm_cue_map[stem] = next(iter(cues.values()))

    # Build final Unity payload chapters
    def _win64(rel: str) -> str:
        p = WIN64_BUNDLES_DIR / rel
        return str(p.resolve()) if rel and p.is_file() else ""

    unity_chapters: list[dict[str, Any]] = []
    for ci, ch in enumerate(selected_chapters):
        kind = ch["kind"]
        if kind in ("mc_scenario", "mc_timeline"):
            parsed = parsed_mcs[ci]
            voice_cues: dict[str, str] = {}
            if ch.get("voiceBundle"):
                voice_cues = decode_story_audio_bundle(
                    ch["voiceBundle"],
                    AUDIO_DIR / "vl_voice" / Path(ch["voiceBundle"]).name,
                )

            # Attach exact WAV paths + resolved facial bundle paths to events
            norm_events: list[dict[str, Any]] = []
            for ev in parsed["events"]:
                ev_copy = dict(ev)
                if ev["kind"] == "talk":
                    vk = ev.get("voiceKey") or ""
                    wav = voice_cues.get(vk) or ""
                    if not wav and vk:
                        # Case-insensitive fallback
                        vkl = vk.lower()
                        for k, p in voice_cues.items():
                            if k.lower() == vkl:
                                wav = p
                                break
                    ev_copy["wavPath"] = wav
                    if wav and Path(wav).is_file():
                        wd = probe_duration(Path(wav))
                        if wd > 0.1:
                            ev_copy["duration"] = max(ev_copy["duration"], wd)
                elif ev["kind"] == "bgm":
                    bk = ev.get("bgmKey") or ""
                    ev_copy["wavPath"] = bgm_cue_map.get(bk) or bgm_cue_map.get(bk.lower()) or ""
                elif ev["kind"] == "se":
                    sk = ev.get("seKey") or ""
                    ev_copy["wavPath"] = se_cue_map.get(sk) or se_cue_map.get(sk.lower()) or ""

                # Resolve motion/facial Win64 bundle paths directly
                if ev.get("motionKey"):
                    ev_copy["motionBundle"] = _win64(f"virtual_live/performer/motion/{ev['motionKey']}")
                if ev.get("moveKey"):
                    ev_copy["moveBundle"] = _win64(f"virtual_live/performer/motion/{ev['moveKey']}")
                if ev.get("facialKey") and ev.get("char3dId"):
                    c_cfg = char3d_configs.get(int(ev["char3dId"]))
                    if c_cfg:
                        fb = _resolve_facial_bundle(ev["facialKey"], c_cfg["characterId"], sizes)
                        ev_copy["facialBundle"] = _win64(fb) if fb else ""
                norm_events.append(ev_copy)

            # Recalculate duration using real decoded voice WAV lengths
            real_dur = parsed["duration"]
            for ev in norm_events:
                real_dur = max(real_dur, float(ev.get("time") or 0.0) + float(ev.get("duration") or 0.0) + 1.0)

            stage_id = int(ch.get("stageId") or 1)
            stage_rel = f"live_pv/model/stage/{stage_id:04d}"
            stage_bundles = [_win64(b) for b in _expand_deps([stage_rel], deps, sizes) if _win64(b)]

            unity_chapters.append({
                "kind": "mc",
                "title": ch["title"],
                "subtitle": ch["subtitle"],
                "duration": real_dur,
                "stageId": stage_id,
                "stageBundle": _win64(stage_rel),
                "stageDeps": stage_bundles,
                "characters": [char3d_configs[c3d] for c3d in parsed["char3dIds"] if c3d in char3d_configs],
                "events": norm_events,
            })

        elif kind == "music":
            stage_id = int(ch.get("stageId") or 1)
            stage_rel = f"live_pv/model/stage/{stage_id:04d}"
            tl_rels = list(ch.get("timelineBundles") or [])
            if not tl_rels and ch.get("timelineBundle"):
                tl_rels = [ch["timelineBundle"]]
            mv_data_rel = ch.get("mvDataBundle") or ""
            mv_meta = parsed_mvs.get(ci) or {"decoIds": [], "overrideTexture": False, "charSlots": []}
            mv_key = str(ch.get("mvKey") or "")
            deco_rels = [
                f"live_pv/model/stage_decoration/{did:04d}"
                for did in mv_meta["decoIds"]
                if f"live_pv/model/stage_decoration/{did:04d}" in sizes
            ]
            override_tex_rel = (
                f"live_pv/model/stage_override_texture/{mv_key}"
                if mv_meta["overrideTexture"] and mv_key and f"live_pv/model/stage_override_texture/{mv_key}" in sizes
                else ""
            )
            music_ext_rel = ch.get("musicExtensionBundle") or ""
            if music_ext_rel and music_ext_rel not in sizes:
                music_ext_rel = ""

            # Build per-slot character list with prefabType, isHeelOffset, and musicItems (instruments/props)
            music_chars: list[dict[str, Any]] = []
            item_rels: list[str] = []
            raw_c3d_ids = [c3d for c3d in (ch.get("character3dIds") or []) if c3d in char3d_configs]
            for s_idx, c3d in enumerate(raw_c3d_ids):
                c_copy = dict(char3d_configs[c3d])
                if s_idx < len(mv_meta["charSlots"]):
                    slot = mv_meta["charSlots"][s_idx]
                    c_copy["prefabType"] = int(slot.get("prefabType") or 0)
                    c_copy["isHeelOffset"] = bool(slot.get("isHeelOffset"))
                    c_copy["musicItems"] = list(slot.get("musicItems") or [])
                    for mi in c_copy["musicItems"]:
                        ir = f"live_pv/model/music_item/{mi['id']:04d}"
                        if ir in sizes:
                            item_rels.append(ir)
                else:
                    c_copy["prefabType"] = 0
                    c_copy["isHeelOffset"] = False
                    c_copy["musicItems"] = []
                music_chars.append(c_copy)

            song_wav = ""
            song_dur = 120.0
            mb = ch.get("musicBundle") or ""
            if mb.startswith("music/long/"):
                try:
                    wp, wd = decode_vocal_bundle_to_wav(Path(mb).name)
                    song_wav = str(wp.resolve())
                    if wd > 1.0:
                        song_dur = wd
                except Exception:
                    pass
            elif mb:
                cues = decode_story_audio_bundle(mb, AUDIO_DIR / "vl_music" / Path(mb).name)
                if cues:
                    song_wav = next(iter(cues.values()))
                    wd = probe_duration(Path(song_wav))
                    if wd > 1.0:
                        song_dur = wd

            ch_roots = [
                r
                for r in [
                    stage_rel,
                    *tl_rels,
                    mv_data_rel,
                    ch.get("performanceBundle") or "",
                    *deco_rels,
                    override_tex_rel,
                    music_ext_rel,
                    *item_rels,
                ]
                if r and r in sizes
            ]
            ch_deps = [_win64(b) for b in _expand_deps(ch_roots, deps, sizes) if _win64(b)]
            tl_win64 = [_win64(r) for r in tl_rels if _win64(r)]

            unity_chapters.append({
                "kind": "music",
                "title": ch["title"],
                "subtitle": ch["subtitle"],
                "duration": song_dur,
                "stageId": stage_id,
                "stageBundle": _win64(stage_rel),
                "decorationBundles": [_win64(r) for r in deco_rels if _win64(r)],
                "stageOverrideTextureBundle": _win64(override_tex_rel),
                "stageOverrideTextureFolder": override_tex_rel,
                "musicExtensionBundle": _win64(music_ext_rel),
                "timelineBundle": tl_win64[0] if tl_win64 else "",
                "timelineBundles": tl_win64,
                "mvDataBundle": _win64(mv_data_rel),
                "stageDeps": ch_deps,
                "audioPath": song_wav,
                "audienceAudioPath": "",
                "characters": music_chars,
                "events": [],
            })

        elif kind == "connect_music":
            sname = str(ch.get("stageName") or "base")
            stage_rel = f"streaming_live/model/stage/{sname}"
            tl_rel = ch.get("timelineBundle") or ""
            cue_rel = ch.get("cueBundle") or ""
            song_wav = ""
            aud_wav = ""
            song_dur = 180.0
            if cue_rel:
                cues = decode_story_audio_bundle(cue_rel, AUDIO_DIR / "vl_connect_music" / Path(cue_rel).name)
                # Prefer full/main track over _aud audience track
                for k, p in cues.items():
                    if k.lower().endswith("_aud"):
                        aud_wav = p
                    elif not song_wav or k.lower().endswith("_full"):
                        song_wav = p
                if not song_wav and cues:
                    song_wav = next(iter(cues.values()))
                if song_wav and Path(song_wav).is_file():
                    wd = probe_duration(Path(song_wav))
                    if wd > 1.0:
                        song_dur = wd

            deco_rels = []
            for d in ch.get("decorations") or []:
                for cand in (f"streaming_live/model/stage_prop/{d}", f"streaming_live/model/stage_object/{d}"):
                    if cand in sizes:
                        deco_rels.append(cand)
                        break

            ch_roots = [r for r in [stage_rel, tl_rel, *deco_rels] if r and r in sizes]
            ch_deps = [_win64(b) for b in _expand_deps(ch_roots, deps, sizes) if _win64(b)]

            unity_chapters.append({
                "kind": "connect_music",
                "title": ch["title"],
                "subtitle": ch["subtitle"],
                "duration": song_dur,
                "stageId": 0,
                "stageName": sname,
                "stageBundle": _win64(stage_rel),
                "decorationBundles": [_win64(r) for r in deco_rels if _win64(r)],
                "timelineBundle": _win64(tl_rel),
                "timelineBundles": [_win64(tl_rel)] if _win64(tl_rel) else [],
                "mvDataBundle": "",
                "stageDeps": ch_deps,
                "audioPath": song_wav,
                "audienceAudioPath": aud_wav,
                "characters": connect_char_configs.get(ci, []),
                "events": [],
            })

    # Collect core shader bundles + all unique Win64 character/motion/facial bundles
    core_win64 = [
        _win64(b)
        for b in sorted(b for b in unity_bundles if b.startswith("shader/"))
        if _win64(b)
    ]
    all_win64 = [_win64(b) for b in unity_bundles if _win64(b)]

    payload = {
        "appMode": "virtuallive",
        "virtualLiveId": vl_id,
        "liveName": live["name"],
        "liveType": live["type"],
        "startChapter": effective_start,
        "coreBundleFiles": core_win64,
        "allBundleFiles": all_win64,
        "chapters": unity_chapters,
    }
    VL_CONFIG_PATH.write_text(json.dumps(payload, indent=2, ensure_ascii=False), encoding="utf-8")

    if on_progress:
        on_progress({"stage": "vl_launch", "percent": 95, "message": "Launching Virtual Live Free-Roam Viewer..."})

    player_exe = find_standalone_player()
    if not player_exe:
        return {"ok": False, "error": "Standalone SekaiMvPlayer.exe not found."}

    log_path = DATA_DIR / "virtuallive_viewer.log"
    env = os.environ.copy()
    env["SEKAI_MV_CONFIG"] = str(VL_CONFIG_PATH.resolve())
    cmd = [
        str(player_exe),
        "-force-glcore",
        "-screen-fullscreen", "0",
        "-screen-width", "1280",
        "-screen-height", "720",
        "-logFile", str(log_path),
    ]
    proc = subprocess.Popen(cmd, env=env)
    if proc_sink is not None:
        proc_sink.append(proc)
    return {
        "ok": True,
        "pid": proc.pid,
        "chapters": len(unity_chapters),
        "liveName": live["name"],
        "configPath": str(VL_CONFIG_PATH.resolve()),
    }
