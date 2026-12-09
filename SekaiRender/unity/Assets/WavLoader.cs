using System;
using System.IO;
using UnityEngine;

/// <summary>
/// Shared PCM WAV decoder (16-bit / 24-bit) used by MvViewer, GachaViewer, and StoryViewer.
/// Optionally computes a 60 Hz RMS amplitude envelope for Live2D voice lip-sync.
/// </summary>
public static class WavLoader
{
    public static AudioClip LoadClip(string wavPath, string clipName = null)
    {
        return LoadClip(wavPath, clipName, computeRmsEnvelope60Hz: false, out _);
    }

    public static AudioClip LoadClip(
        string wavPath,
        string clipName,
        bool computeRmsEnvelope60Hz,
        out float[] rmsEnvelope60Hz)
    {
        rmsEnvelope60Hz = null;
        if (string.IsNullOrEmpty(wavPath) || !File.Exists(wavPath))
            return null;

        try
        {
            byte[] data = File.ReadAllBytes(wavPath);
            if (data.Length < 44 || data[0] != 'R' || data[1] != 'I' || data[2] != 'F' || data[3] != 'F')
                return null;

            int channels = 1;
            int sampleRate = 44100;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                string chunkId = System.Text.Encoding.ASCII.GetString(data, pos, 4);
                int chunkSize = BitConverter.ToInt32(data, pos + 4);
                pos += 8;
                if (chunkId == "fmt " && pos + 16 <= data.Length)
                {
                    channels = BitConverter.ToInt16(data, pos + 2);
                    sampleRate = BitConverter.ToInt32(data, pos + 4);
                    bitsPerSample = BitConverter.ToInt16(data, pos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = Math.Min(chunkSize, data.Length - pos);
                    break;
                }
                pos += chunkSize + (chunkSize & 1);
            }

            if (dataOffset < 0 || dataSize <= 0 || channels <= 0 || sampleRate <= 0)
                return null;

            int bytesPerSample = Math.Max(1, bitsPerSample / 8);
            int totalSamples = dataSize / bytesPerSample;
            int frameCount = totalSamples / channels;
            if (frameCount <= 0) return null;

            float[] samples = new float[totalSamples];
            if (bitsPerSample == 16)
            {
                for (int i = 0; i < totalSamples; i++)
                    samples[i] = BitConverter.ToInt16(data, dataOffset + i * 2) / 32768f;
            }
            else if (bitsPerSample == 24)
            {
                for (int i = 0; i < totalSamples; i++)
                {
                    int o = dataOffset + i * 3;
                    int v = data[o] | (data[o + 1] << 8) | (data[o + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    samples[i] = v / 8388608f;
                }
            }
            else
            {
                return null;
            }

            if (computeRmsEnvelope60Hz)
            {
                int bucketFrames = Math.Max(1, sampleRate / 60);
                int buckets = Math.Max(1, (frameCount + bucketFrames - 1) / bucketFrames);
                float[] env = new float[buckets];
                for (int b = 0; b < buckets; b++)
                {
                    int fStart = b * bucketFrames;
                    int fEnd = Math.Min(frameCount, fStart + bucketFrames);
                    double sumSq = 0.0;
                    int count = 0;
                    for (int f = fStart; f < fEnd; f++)
                    {
                        float s = samples[f * channels];
                        sumSq += s * s;
                        count++;
                    }
                    env[b] = count > 0 ? (float)Math.Sqrt(sumSq / count) : 0f;
                }
                rmsEnvelope60Hz = env;
            }

            string name = !string.IsNullOrEmpty(clipName) ? clipName : Path.GetFileNameWithoutExtension(wavPath);
            AudioClip clip = AudioClip.Create(name, frameCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[WavLoader] Failed to load WAV ({wavPath}): {ex.Message}");
            return null;
        }
    }
}
