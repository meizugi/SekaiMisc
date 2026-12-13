using System.IO;
using Sekai;
using UnityEngine;

public partial class StoryViewer
{
    // =========================================================================
    // Story BGM / SE / Voice Playback & Official Live2DVoice Nonlinear Lip-Sync
    // =========================================================================
    private float _activeBgmLoopStartSec;
    private float _activeBgmLoopEndSec;

    private static readonly System.Collections.Generic.HashSet<int> _boostedLipSyncCharIds =
        new System.Collections.Generic.HashSet<int> { 1, 4, 8, 12, 17, 18 };

    private void PlayBgm(string bgmKey, float volume, float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
            _activeBgmEvent.endSec = _storyTimeSec;

        if (!_audioPaths.TryGetValue(bgmKey, out string wavPath) || !File.Exists(wavPath))
            return;

        float loopStart = 0f;
        float loopEnd = 0f;
        if (_bgmLoops.TryGetValue(bgmKey, out var lm) && lm != null && lm.loopEndSec > lm.loopStartSec + 0.2f)
        {
            loopStart = lm.loopStartSec;
            loopEnd = lm.loopEndSec;
        }
        _activeBgmLoopStartSec = loopStart;
        _activeBgmLoopEndSec = loopEnd;

        _activeBgmEvent = new AudioTimelineEvent
        {
            kind = "bgm",
            key = bgmKey,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = 0.0,
            volume = volume * _bgmBaseVolume,
            loop = true,
            loopStartSec = loopStart,
            loopEndSec = loopEnd,
        };
        _audioEvents.Add(_activeBgmEvent);

        if (!_renderMode && _bgmSource != null)
        {
            var clip = GetOrLoadWavClip(bgmKey, wavPath, computeEnvelope: false);
            if (clip != null)
            {
                _bgmSource.clip = clip;
                _bgmSource.time = 0f;
                _bgmCurrentVolume = 0f;
                _bgmTargetVolume = Mathf.Clamp01(volume);
                _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
                _bgmSource.Play();
            }
        }
    }

    private void UpdateBgmLooping()
    {
        if (_renderMode || _bgmSource == null || !_bgmSource.isPlaying || _bgmSource.clip == null)
            return;
        if (_activeBgmLoopEndSec > _activeBgmLoopStartSec + 0.2f)
        {
            float loopEnd = Mathf.Min(_activeBgmLoopEndSec, _bgmSource.clip.length - 0.04f);
            if (_bgmSource.time >= loopEnd)
                _bgmSource.time = Mathf.Min(_activeBgmLoopStartSec, loopEnd * 0.5f);
        }
    }

    private void StopBgm(float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
        {
            _activeBgmEvent.endSec = _storyTimeSec;
            _activeBgmEvent = null;
        }
        _activeBgmLoopStartSec = 0f;
        _activeBgmLoopEndSec = 0f;
        _bgmTargetVolume = 0f;
        _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
    }

    private void StopSe()
    {
        if (!_renderMode && _seSource != null && _seSource.isPlaying)
            _seSource.Stop();
    }

    private void PlaySe(string seKey, float volume)
    {
        if (!_audioPaths.TryGetValue(seKey, out string wavPath) || !File.Exists(wavPath))
            return;

        _audioEvents.Add(new AudioTimelineEvent
        {
            kind = "se",
            key = seKey,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = 0.0,
            volume = volume * 0.85f,
            loop = false,
        });

        if (!_renderMode && _seSource != null && !_muted)
        {
            var clip = GetOrLoadWavClip(seKey, wavPath, computeEnvelope: false);
            if (clip != null)
                _seSource.PlayOneShot(clip, Mathf.Clamp01(volume));
        }
    }

    private float PlayVoice(string voiceId, float volume)
    {
        if (!_audioPaths.TryGetValue(voiceId, out string wavPath) || !File.Exists(wavPath))
            return 0f;

        var clip = GetOrLoadWavClip(voiceId, wavPath, computeEnvelope: true);
        if (clip == null) return 0f;

        _audioEvents.Add(new AudioTimelineEvent
        {
            kind = "voice",
            key = voiceId,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = _storyTimeSec + clip.length,
            volume = volume,
            loop = false,
        });

        if (!_renderMode && _voiceSource != null)
        {
            _voiceSource.Stop();
            _voiceSource.clip = clip;
            _voiceSource.volume = (_muted || _cfg.muteVoices) ? 0f : Mathf.Clamp01(volume);
            _voiceSource.Play();
        }
        return clip.length;
    }

    private void ReplayLogVoice(string voiceId)
    {
        if (_renderMode || _voiceSource == null || string.IsNullOrEmpty(voiceId)) return;
        if (!_audioPaths.TryGetValue(voiceId, out string wavPath) || !File.Exists(wavPath)) return;
        var clip = GetOrLoadWavClip(voiceId, wavPath, computeEnvelope: false);
        if (clip == null) return;
        _voiceSource.Stop();
        _voiceSource.clip = clip;
        _voiceSource.volume = _muted ? 0f : 1f;
        _voiceSource.Play();
    }

    /// <summary>
    /// Exact Project SEKAI Live2DVoice.LipSync() nonlinear curve:
    ///   v = (rms * scale) * pow(rms * scale + 1, 1.75)
    ///   gate &lt; 0.06 -> 0, else clamp(v, 0.20, 1.0)
    /// with 1.25x scale boost for Character2dIds {1, 4, 8, 12, 17, 18}.
    /// </summary>
    private float SampleActiveVoiceMouthTargetForActor(int character2dId)
    {
        if (_currentLipSyncMode == ScenarioSnippetTalk.LipSyncMode.Close)
            return 0f;

        if (!string.IsNullOrEmpty(_activeVoiceKey) && _voiceEnvelopeCache.TryGetValue(_activeVoiceKey, out var env) && env.Length > 0)
        {
            int idx = Mathf.FloorToInt(_activeVoiceElapsed * 60f);
            if (idx >= 0 && idx < env.Length)
            {
                float rms = env[idx];
                // Base gain 2.4 maps WavLoader normalized RMS to CriAtomExOutputAnalyzer.GetRms(0) range
                float scale = (_boostedLipSyncCharIds.Contains(character2dId) ? 1.25f : 1.0f) * 2.4f;
                float s = rms * scale;
                float v = s * Mathf.Pow(s + 1f, 1.75f);
                if (v < 0.06f) return 0f;
                return Mathf.Clamp(v, 0.20f, 1.0f);
            }
            return 0f;
        }

        if (_waitingForTalkAdvance && !_typewriterDone)
        {
            return 0.15f + 0.55f * Mathf.Abs(Mathf.Sin((float)_storyTimeSec * 21f));
        }
        return 0f;
    }

    private AudioClip GetOrLoadWavClip(string cacheKey, string wavPath, bool computeEnvelope)
    {
        if (_audioClipCache.TryGetValue(cacheKey, out var cached))
            return cached;

        AudioClip clip = WavLoader.LoadClip(wavPath, cacheKey, computeEnvelope, out float[] env);
        if (clip == null) return null;

        if (computeEnvelope && env != null)
            _voiceEnvelopeCache[cacheKey] = env;
        _audioClipCache[cacheKey] = clip;
        return clip;
    }
}
