using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Sekai;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Timeline.Common;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Timeline;
using UTJ;

public partial class VirtualLiveViewer
{
    private AudioSource CreateAudioSource(string name, bool loop)
    {
        var go = new GameObject(name);
        go.transform.SetParent(_worldRoot.transform, false);
        var src = go.AddComponent<AudioSource>();
        src.playOnAwake = false;
        src.loop = loop;
        src.spatialBlend = 0f;
        return src;
    }

    private void ApplyAudioVolumes()
    {
        float v = _muted ? 0f : _volume;
        if (_musicSource != null) _musicSource.volume = v;
        if (_audienceSource != null) _audienceSource.volume = v * 0.45f;
        if (_bgmSource != null) _bgmSource.volume = v * 0.55f;
        if (_voiceSource != null) _voiceSource.volume = v;
        if (_seSource != null) _seSource.volume = v * 0.75f;
    }

    private static void ResumeAudioSource(AudioSource src, float desiredTime, bool allowLoop)
    {
        if (src == null || src.clip == null) return;
        float len = src.clip.length;
        if (len <= 0.05f) return;
        if (!allowLoop && desiredTime >= len - 0.02f)
        {
            if (src.isPlaying) src.Stop();
            return;
        }
        float clamped = allowLoop ? (desiredTime % len) : Mathf.Clamp(desiredTime, 0f, len - 0.02f);
        src.time = clamped;
        if (!src.isPlaying) src.Play();
        else src.UnPause();
    }

    private void SyncAudioPauseState()
    {
        if (_paused)
        {
            if (_musicSource != null && _musicSource.isPlaying) _musicSource.Pause();
            if (_audienceSource != null && _audienceSource.isPlaying) _audienceSource.Pause();
            if (_bgmSource != null && _bgmSource.isPlaying) _bgmSource.Pause();
            if (_voiceSource != null && _voiceSource.isPlaying) _voiceSource.Pause();
        }
        else
        {
            if (_chapter != null && _chapter.kind == "mc")
            {
                if (_bgmSource != null && _bgmSource.clip != null && !_bgmSource.isPlaying)
                    _bgmSource.Play();
                // Re-sync active talk clip cleanly if we paused + scrubbed
                if (_activeTalkIdx >= 0 && _chapter.events != null && _activeTalkIdx < _chapter.events.Length)
                {
                    var tev = _chapter.events[_activeTalkIdx];
                    ResumeAudioSource(_voiceSource, _time - tev.time, allowLoop: false);
                }
            }
            else
            {
                ResumeAudioSource(_musicSource, _time, allowLoop: false);
                ResumeAudioSource(_audienceSource, _time, allowLoop: false);
            }
        }
    }

    private void StopAllAudio()
    {
        if (_musicSource != null) { _musicSource.Stop(); _musicSource.clip = null; }
        if (_audienceSource != null) { _audienceSource.Stop(); _audienceSource.clip = null; }
        if (_bgmSource != null) { _bgmSource.Stop(); _bgmSource.clip = null; }
        if (_voiceSource != null) { _voiceSource.Stop(); _voiceSource.clip = null; }
        if (_seSource != null) { _seSource.Stop(); _seSource.clip = null; }
    }

    private void DisposeChapterAudioClips()
    {
        StopAllAudio();
        foreach (var clip in _chapterWavCache.Values)
        {
            if (clip != null) Destroy(clip);
        }
        _chapterWavCache.Clear();
    }

    private AudioClip LoadWavCached(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (_chapterWavCache.TryGetValue(path, out var clip) && clip != null) return clip;
        try
        {
            clip = WavLoader.LoadClip(path);
            if (clip != null) _chapterWavCache[path] = clip;
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[VirtualLiveViewer] Failed loading WAV '{path}': {ex.Message}");
            return null;
        }
    }

    private void UpdateVoiceRms()
    {
        if (_voiceSource != null && _voiceSource.isPlaying)
        {
            _voiceSource.GetOutputData(_audioSampleBuf, 0);
            float sum = 0f;
            for (int i = 0; i < _audioSampleBuf.Length; i++)
                sum += _audioSampleBuf[i] * _audioSampleBuf[i];
            float rms = Mathf.Sqrt(sum / _audioSampleBuf.Length);
            _voiceRms = Mathf.Lerp(_voiceRms, Mathf.Clamp01(rms * 6.5f), 0.45f);
        }
        else
        {
            _voiceRms = Mathf.Lerp(_voiceRms, 0f, 0.35f);
        }
    }

    private void ApplyActiveCamera()
    {
        bool useDir = _useDirectorCam && _directorCam != null;
        if (_freeCam != null) _freeCam.enabled = !useDir;
        if (_freePostEffect != null) _freePostEffect.enabled = !useDir;
        if (_directorCam != null) _directorCam.enabled = useDir;
        if (_directorPostEffect != null) _directorPostEffect.enabled = useDir;
        Shader.SetGlobalVector(ShaderPropertyID.CoCParams, Vector4.zero);
        // Point rim lights at active camera
        var activeCam = useDir ? _directorCam : _freeCam;
        for (int i = 0; i < _rimLights.Count; i++)
        {
            if (_rimLights[i] != null && activeCam != null)
            {
                try { _rimLights[i].Setup(i, activeCam, Sekai.Constants.CharacterLightConstants.CHARACTER_RIM_LIGHT_RANGE); } catch { }
            }
        }
    }

    private void EnsureGuiStyles()
    {
        if (_jpFontRegular == null)
            _jpFontRegular = Resources.Load<Font>("font/fot-rodinntlgpro-db");
        if (_jpFontBold == null)
            _jpFontBold = Resources.Load<Font>("font/fot-rodinntlgpro-eb") ?? _jpFontRegular;

        if (_solidTex == null)
        {
            _solidTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _solidTex.SetPixel(0, 0, Color.white);
            _solidTex.Apply();
        }
        if (_hudBgTex == null)
            _hudBgTex = MakeBgTex(new Color(0.05f, 0.08f, 0.14f, 0.80f));
        if (_subBgTex == null)
            _subBgTex = MakeBgTex(new Color(0.04f, 0.07f, 0.13f, 0.84f));

        if (_boxStyle == null)
        {
            _boxStyle = new GUIStyle(GUI.skin.box);
            _boxStyle.normal.background = _hudBgTex;
            _boxStyle.padding = new RectOffset(10, 10, 8, 8);
        }
        if (_subBoxStyle == null)
        {
            _subBoxStyle = new GUIStyle(GUI.skin.box);
            _subBoxStyle.normal.background = _subBgTex;
            _subBoxStyle.padding = new RectOffset(14, 14, 10, 10);
        }
        if (_titleStyle == null)
        {
            // fot-rodinntlgpro-db / -eb are already bold weights; avoid FontStyle.Bold synthetic double-bolding on kanji!
            _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, fontStyle = FontStyle.Normal, font = _jpFontBold };
            _titleStyle.normal.textColor = new Color(0.95f, 0.98f, 1f);
        }
        if (_labelStyle == null)
        {
            _labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, font = _jpFontRegular };
            _labelStyle.normal.textColor = new Color(0.84f, 0.90f, 0.96f);
        }
        if (_btnStyle == null)
        {
            _btnStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, font = _jpFontRegular };
        }
        if (_btnActiveStyle == null)
        {
            _btnActiveStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, fontStyle = FontStyle.Normal, font = _jpFontBold };
            _btnActiveStyle.normal.textColor = new Color(0.28f, 0.95f, 0.86f);
        }
        if (_subNameStyle == null)
        {
            _subNameStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Normal, font = _jpFontRegular };
            _subNameStyle.normal.textColor = new Color(0.42f, 0.96f, 0.89f);
        }
        if (_subNameShadowStyle == null)
        {
            _subNameShadowStyle = new GUIStyle(_subNameStyle);
            _subNameShadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
        }
        if (_subTextStyle == null)
        {
            _subTextStyle = new GUIStyle(GUI.skin.label) { fontSize = 19, wordWrap = true, font = _jpFontRegular };
            _subTextStyle.normal.textColor = Color.white;
        }
        if (_subTextShadowStyle == null)
        {
            _subTextShadowStyle = new GUIStyle(_subTextStyle);
            _subTextShadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
        }
    }

    private static Texture2D MakeBgTex(Color col)
    {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        t.SetPixel(0, 0, col);
        t.Apply();
        return t;
    }

    private static string FormatTime(float sec)
    {
        int s = Mathf.Max(0, Mathf.FloorToInt(sec));
        return $"{s / 60:00}:{s % 60:00}";
    }

    private void OnGUI()
    {
        EnsureGuiStyles();
        _hudRects.Clear();

        // Screen fade overlay (MC ScreenFadeEvent / FadeClip with real RGBA color)
        if (_fadeColor.a > 0.01f)
        {
            Color prev = GUI.color;
            GUI.color = new Color(_fadeColor.r, _fadeColor.g, _fadeColor.b, Mathf.Clamp01(_fadeColor.a));
            GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), _solidTex);
            GUI.color = prev;
        }

        // Sleek Sekai-styled talk subtitle box with dynamic height so 2-4 line dialogue is 100% visible
        if (_showSubtitles && !string.IsNullOrEmpty(_activeSerif))
        {
            bool hasSpeaker = !string.IsNullOrEmpty(_activeSpeaker);
            float sw = Mathf.Min(880f, Screen.width - 72f);
            float textW = sw - 36f;
            float calcH = _subTextStyle.CalcHeight(new GUIContent(_activeSerif), textW);
            float textH = Mathf.Max(56f, calcH + 10f);
            float headerH = hasSpeaker ? 42f : 14f;
            float sh = headerH + textH + 14f;
            float sx = (Screen.width - sw) * 0.5f;
            float bottomMargin = _showHud ? 68f : 22f;
            float sy = Mathf.Max(112f, Screen.height - bottomMargin - sh);
            Rect subRect = new Rect(sx, sy, sw, sh);
            GUI.Box(subRect, GUIContent.none, _subBoxStyle);

            // Sekai teal left accent bar + hairline under speaker name
            Color prevC = GUI.color;
            GUI.color = new Color(0.0f, 0.78f, 0.72f, 0.95f);
            GUI.DrawTexture(new Rect(sx, sy, 4f, sh), _solidTex);
            if (hasSpeaker)
            {
                GUI.color = new Color(1f, 1f, 1f, 0.25f);
                GUI.DrawTexture(new Rect(sx + 18f, sy + 35f, textW, 1.5f), _solidTex);
            }
            GUI.color = prevC;

            if (hasSpeaker)
            {
                Rect nameRect = new Rect(sx + 18f, sy + 7f, textW, 28f);
                GUI.Label(new Rect(nameRect.x + 1.2f, nameRect.y + 1.2f, nameRect.width, nameRect.height), _activeSpeaker, _subNameShadowStyle);
                GUI.Label(nameRect, _activeSpeaker, _subNameStyle);
            }

            Rect txtRect = new Rect(sx + 18f, sy + headerH, textW, textH);
            GUI.Label(new Rect(txtRect.x + 1.5f, txtRect.y + 1.5f, txtRect.width, txtRect.height), _activeSerif, _subTextShadowStyle);
            GUI.Label(txtRect, _activeSerif, _subTextStyle);
        }

        if (!_showHud || _chapter == null) return;

        // Top-left control bar
        float topW = Mathf.Min(920f, Screen.width - 24f);
        Rect topRect = new Rect(12f, 12f, topW, 94f);
        _hudRects.Add(topRect);
        GUI.Box(topRect, GUIContent.none, _boxStyle);

        string chTag = $"[{_chapterIndex + 1}/{_cfg.chapters.Length}] {_chapter.title}";
        if (_chapter.kind == "connect_music")
            chTag += "  (Stage Show Only)";
        GUI.Label(new Rect(22, 18, topW - 24, 24), $"{_cfg.liveName}  —  {chTag}", _titleStyle);

        float x = 22f;
        float y = 46f;
        if (GUI.Button(new Rect(x, y, 76, 24), _paused ? "Play" : "Pause", _btnStyle))
        {
            _paused = !_paused;
            SyncAudioPauseState();
        }
        x += 80;
        if (GUI.Button(new Rect(x, y, 56, 24), "Prev", _btnStyle) && _chapterIndex > 0)
            _pendingChapterLoad = _chapterIndex - 1;
        x += 60;
        if (GUI.Button(new Rect(x, y, 56, 24), "Next", _btnStyle) && _chapterIndex + 1 < _cfg.chapters.Length)
            _pendingChapterLoad = _chapterIndex + 1;
        x += 60;
        if (GUI.Button(new Rect(x, y, 98, 24), _showChapterDrawer ? "Chapters ▲" : "Chapters ▼", _showChapterDrawer ? _btnActiveStyle : _btnStyle))
            _showChapterDrawer = !_showChapterDrawer;
        x += 102;
        if (GUI.Button(new Rect(x, y, 82, 24), _muted ? "Muted" : "Audio On", _muted ? _btnStyle : _btnActiveStyle))
        {
            _muted = !_muted;
            ApplyAudioVolumes();
        }
        x += 86;
        if (_directorCam != null)
        {
            if (GUI.Button(new Rect(x, y, 120, 24), _useDirectorCam ? "Cam: Stage [C]" : "Cam: Free [C]", _useDirectorCam ? _btnActiveStyle : _btnStyle))
            {
                _useDirectorCam = !_useDirectorCam;
                ApplyActiveCamera();
            }
            x += 124;
        }
        if (GUI.Button(new Rect(x, y, 108, 24), "Hide HUD [H]", _btnStyle))
            _showHud = false;
        x += 112;
        if (GUI.Button(new Rect(x, y, 96, 24), _showSubtitles ? "Sub: On [T]" : "Sub: Off [T]", _showSubtitles ? _btnActiveStyle : _btnStyle))
            _showSubtitles = !_showSubtitles;
        x += 100;
        if (GUI.Button(new Rect(x, y, 134, 24), _showCrowdPenlights ? "Penlights: On [P]" : "Penlights: Off [P]", _showCrowdPenlights ? _btnActiveStyle : _btnStyle))
        {
            _showCrowdPenlights = !_showCrowdPenlights;
            if (_crowdPenlightsRoot != null) _crowdPenlightsRoot.SetActive(_showCrowdPenlights);
        }

        float px = 22f;
        float py = 74f;
        string[] presetLabels = { "[1] Pit", "[2] Front", "[3] Balcony", "[4] Stage", "[5] Wing" };
        float[] presetWidths = { 66f, 76f, 88f, 76f, 72f };
        for (int i = 0; i < presetLabels.Length; i++)
        {
            float bw = presetWidths[i];
            if (GUI.Button(new Rect(px, py, bw, 22), presetLabels[i], (!_useDirectorCam && _activePreset == i) ? _btnActiveStyle : _btnStyle))
                ApplyCameraPreset(i);
            px += bw + 4f;
        }
        GUI.Label(new Rect(px + 8, py + 2, topW - (px - 12) - 16, 20), "Drag: Look  |  WASD/QE: Fly  |  Shift: Fast  |  Scroll: Zoom", _labelStyle);

        // Scrollable chapter quick-jump drawer (supports all chapters, no 12-item cap)
        if (_showChapterDrawer)
        {
            int count = _cfg.chapters.Length;
            float contentH = count * 28f + 8f;
            float dh = Mathf.Min(360f, contentH + 16f);
            Rect drawerRect = new Rect(12f, 112f, 360f, dh);
            _hudRects.Add(drawerRect);
            GUI.Box(drawerRect, GUIContent.none, _boxStyle);

            _drawerScroll = GUI.BeginScrollView(
                new Rect(18f, 118f, 348f, dh - 12f),
                _drawerScroll,
                new Rect(0f, 0f, 326f, contentH)
            );
            for (int i = 0; i < count; i++)
            {
                var ch = _cfg.chapters[i];
                string kindIcon = ch.kind == "mc" ? "MC" : (ch.kind == "connect_music" ? "CL" : "MV");
                string label = $"{i + 1}. [{kindIcon}] {ch.title}";
                if (GUI.Button(new Rect(0f, i * 28f, 324f, 25f), label, i == _chapterIndex ? _btnActiveStyle : _btnStyle))
                {
                    _showChapterDrawer = false;
                    _pendingChapterLoad = i;
                }
            }
            GUI.EndScrollView();
        }

        // Bottom timeline scrubber bar (fires SeekTo only on GUI.changed)
        float barW = Screen.width - 24f;
        Rect barRect = new Rect(12f, Screen.height - 54f, barW, 42f);
        _hudRects.Add(barRect);
        GUI.Box(barRect, GUIContent.none, _boxStyle);

        GUI.Label(new Rect(22, Screen.height - 44f, 116, 22), $"{FormatTime(_time)} / {FormatTime(_duration)}", _titleStyle);
        float sliderX = 140f;
        float sliderW = Mathf.Max(120f, barW - 152f);
        GUI.changed = false;
        float newT = GUI.HorizontalSlider(new Rect(sliderX, Screen.height - 39f, sliderW, 20f), _time, 0f, Mathf.Max(0.1f, _duration));
        if (GUI.changed && Mathf.Abs(newT - _time) > 0.08f)
            SeekTo(newT);
    }

    private bool IsMouseOverHud()
    {
        Vector2 guiPos = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        for (int i = 0; i < _hudRects.Count; i++)
        {
            if (_hudRects[i].Contains(guiPos))
                return true;
        }
        return false;
    }
}
