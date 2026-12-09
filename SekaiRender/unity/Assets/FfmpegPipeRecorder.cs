using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// Shared offscreen RenderTexture + async FFmpeg rawvideo stdin pipe recorder used by
/// MvViewer, GachaViewer, and StoryViewer.
/// </summary>
public sealed class FfmpegPipeRecorder : IDisposable
{
    public RenderTexture RenderTarget { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Fps { get; private set; }
    public Exception WriteError => _writeError;
    public bool HasError => _writeError != null;

    private Texture2D _readTex;
    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private BlockingCollection<byte[]> _queue;
    private Thread _writerThread;
    private volatile Exception _writeError;
    private bool _disposed;

    public static string BuildArgs(
        int width,
        int height,
        int fps,
        int crf,
        string outputMp4,
        string audioWavPath = null,
        double audioStartSec = 0.0,
        bool padAudio = false)
    {
        bool muxAudio = !string.IsNullOrEmpty(audioWavPath) && File.Exists(audioWavPath);
        if (!muxAudio)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -vf vflip -c:v libx264 -preset fast -crf {3} -pix_fmt yuv420p -movflags +faststart \"{4}\"",
                width, height, fps, crf, outputMp4
            );
        }
        if (padAudio || audioStartSec > 0.0001)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -ss {3:F3} -i \"{4}\" -vf vflip -af apad -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {5} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{6}\"",
                width, height, fps, Math.Max(0.0, audioStartSec), audioWavPath, crf, outputMp4
            );
        }
        return string.Format(
            CultureInfo.InvariantCulture,
            "-y -f rawvideo -pix_fmt rgb24 -s {0}x{1} -r {2} -i - -i \"{3}\" -vf vflip -map 0:v:0 -map 1:a:0 -c:v libx264 -preset fast -crf {4} -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart -shortest \"{5}\"",
            width, height, fps, audioWavPath, crf, outputMp4
        );
    }

    public void AllocateTargets(int width, int height, int fps)
    {
        Width = width;
        Height = height;
        Fps = fps;
        RenderTarget = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        RenderTarget.Create();
        _readTex = new Texture2D(width, height, TextureFormat.RGB24, false);
    }

    public void StartProcess(string ffmpegExe, string ffmpegArgs, string threadName = "FfmpegPipeWriter")
    {
        string exe = !string.IsNullOrEmpty(ffmpegExe) ? ffmpegExe : "ffmpeg";
        var psi = new ProcessStartInfo(exe, ffmpegArgs)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _ffmpeg = Process.Start(psi);
        _ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data) && e.Data.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                Debug.LogWarning("[ffmpeg] " + e.Data);
        };
        _ffmpeg.BeginErrorReadLine();
        _ffmpegIn = _ffmpeg.StandardInput.BaseStream;
        _writeError = null;
        _queue = new BlockingCollection<byte[]>(8);
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = threadName,
        };
        _writerThread.Start();
    }

    public bool CaptureRenderTarget()
    {
        if (RenderTarget == null || _readTex == null || _writeError != null)
            return false;

        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = RenderTarget;
        _readTex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
        RenderTexture.active = prev;

        byte[] raw = _readTex.GetRawTextureData();
        if (_writeError != null) return false;
        if (_queue != null)
            _queue.Add(raw);
        else if (_ffmpegIn != null)
            _ffmpegIn.Write(raw, 0, raw.Length);
        return true;
    }

    public int StopAndDispose(string logTag = "FfmpegPipeRecorder")
    {
        if (_disposed) return 0;
        _disposed = true;

        int exitCode = 0;
        if (_queue != null)
        {
            try { _queue.CompleteAdding(); } catch { }
        }
        if (_writerThread != null)
        {
            try { _writerThread.Join(30000); } catch { }
            _writerThread = null;
        }
        if (_queue != null)
        {
            try { _queue.Dispose(); } catch { }
            _queue = null;
        }
        if (_writeError != null)
        {
            Debug.LogError($"[{logTag}] FFmpeg pipe write failed: {_writeError.Message}");
            exitCode = 1;
        }
        try { _ffmpegIn?.Flush(); _ffmpegIn?.Close(); } catch { }
        _ffmpegIn = null;

        if (_ffmpeg != null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(60000)) _ffmpeg.Kill();
                if (_ffmpeg.ExitCode != 0) exitCode = _ffmpeg.ExitCode;
            }
            catch
            {
                exitCode = 1;
            }
            try { _ffmpeg.Dispose(); } catch { }
            _ffmpeg = null;
        }
        if (RenderTarget != null)
        {
            RenderTarget.Release();
            UnityEngine.Object.Destroy(RenderTarget);
            RenderTarget = null;
        }
        if (_readTex != null)
        {
            UnityEngine.Object.Destroy(_readTex);
            _readTex = null;
        }
        return exitCode;
    }

    public void Dispose()
    {
        StopAndDispose();
    }

    private void WriterLoop()
    {
        try
        {
            foreach (byte[] frame in _queue.GetConsumingEnumerable())
            {
                if (_ffmpegIn == null) break;
                _ffmpegIn.Write(frame, 0, frame.Length);
            }
            _ffmpegIn?.Flush();
        }
        catch (Exception ex)
        {
            _writeError = ex;
        }
    }
}
