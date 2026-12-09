using System.IO;
using Sekai;
using UnityEngine;

public partial class StoryViewer
{
    // =========================================================================
    // Story BGM / SE / Voice Playback & RMS Envelope Lip-Sync
    // =========================================================================
    private void PlayBgm(string bgmKey, float volume, float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
            _activeBgmEvent.endSec = _storyTimeSec;

        if (!_audioPaths.TryGetValue(bgmKey, out string wavPath) || !File.Exists(wavPath))
            return;

        _activeBgmEvent = new AudioTimelineEvent
        {
            kind = "bgm",
            key = bgmKey,
            path = wavPath,
            startSec = _storyTimeSec,
            endSec = 0.0,
            volume = volume * _bgmBaseVolume,
            loop = true,
        };
        _audioEvents.Add(_activeBgmEvent);

        if (!_renderMode && _bgmSource != null)
        {
            var clip = GetOrLoadWavClip(bgmKey, wavPath, computeEnvelope: false);
            if (clip != null)
            {
                _bgmSource.clip = clip;
                _bgmCurrentVolume = 0f;
                _bgmTargetVolume = Mathf.Clamp01(volume);
                _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
                _bgmSource.Play();
            }
        }
    }

    private void StopBgm(float fadeSec)
    {
        if (_activeBgmEvent != null && _activeBgmEvent.endSec <= 0.001)
        {
            _activeBgmEvent.endSec = _storyTimeSec;
            _activeBgmEvent = null;
        }
        _bgmTargetVolume = 0f;
        _bgmFadeSpeed = 1f / Mathf.Max(0.15f, fadeSec);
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

    private float SampleActiveVoiceMouthOpening()
    {
        if (_currentLipSyncMode == ScenarioSnippetTalk.LipSyncMode.Close)
            return 0f;

        if (!string.IsNullOrEmpty(_activeVoiceKey) && _voiceEnvelopeCache.TryGetValue(_activeVoiceKey, out var env) && env.Length > 0)
        {
            int idx = Mathf.FloorToInt(_activeVoiceElapsed * 60f);
            if (idx >= 0 && idx < env.Length)
                return Mathf.Clamp01(env[idx] * 3.6f);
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
