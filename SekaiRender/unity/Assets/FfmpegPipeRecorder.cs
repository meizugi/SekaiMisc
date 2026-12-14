using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

/// <summary>
/// Shared offscreen RenderTexture + pipelined AsyncGPUReadback + HW-accelerated FFmpeg pipe recorder
/// used by MvViewer (3DMV), GachaViewer, and StoryViewer.
/// Eliminates per-frame GPU->CPU ReadPixels stalls, avoids 45GB+ GC allocations via buffer pooling,
/// performs vertical flip on the GPU (no FFmpeg CPU vflip), and auto-selects NVENC/AMF/QSV with
/// CRF-matched constant quality (falling back transparently to libx264 on CPU-only systems).
/// </summary>
public sealed class FfmpegPipeRecorder : IDisposable
{
    public RenderTexture RenderTarget { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Fps { get; private set; }
    public bool UsingAsyncReadback => _useAsyncReadback;
    public bool UsingNv12 => _useNv12;
    public string ActiveEncoder => _lastSelectedEncoder;
    public Exception WriteError => _writeError;
    public bool HasError => _writeError != null;

    private const int AsyncRingSize = 6;
    private const int PipeQueueCapacity = 16;

    private struct PendingReadback
    {
        public AsyncGPUReadbackRequest request;
        public int slotIndex;
    }

    private static readonly object _probeLock = new object();
    private static string _cachedProbeExe;
    private static string _cachedEncoderName;
    private static string _lastSelectedEncoder = "libx264";

    private bool _useAsyncReadback;
    private bool _useNv12;
    private Material _nv12Mat;
    private RenderTexture[] _flipRing;
    private int _nextSlot;
    private readonly Queue<PendingReadback> _pending = new Queue<PendingReadback>();
    private ConcurrentBag<byte[]> _bufferPool;
    private int _frameByteLength;

    // Fallback path when AsyncGPUReadback is unavailable or errors out
    private RenderTexture _fallbackFlipRt;
    private Texture2D _readTex;

    private Process _ffmpeg;
    private Stream _ffmpegIn;
    private BlockingCollection<byte[]> _queue;
    private Thread _writerThread;
    private volatile Exception _writeError;
    private volatile bool _writerStopped;
    private bool _disposed;

    private static string GetEncoderOverride()
    {
        return (Environment.GetEnvironmentVariable("SEKAI_VIDEO_ENCODER") ?? "").Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Returns true when the requested encoder mode uses GPU RGBA32 -> NV12 packing (Approach C).
    /// Legacy RGBA32 fallback is used only when SEKAI_VIDEO_ENCODER is explicitly set to legacy_x264 / libx264 / rgba / cpu / software.
    /// </summary>
    public static bool IsNv12ModeRequested()
    {
        string env = GetEncoderOverride();
        if (env == "libx264" || env == "legacy_x264" || env == "rgba" || env == "rgba_x264" || env == "cpu" || env == "software")
            return false;
        return true;
    }

    private static Shader FindNv12Shader()
    {
        Shader sh = Shader.Find("Hidden/SekaiRgbaToNv12");
        if (sh != null && sh.isSupported) return sh;
        sh = Resources.Load<Shader>("SekaiRgbaToNv12");
        return (sh != null && sh.isSupported) ? sh : null;
    }

    /// <summary>
    /// Auto-probes hardware H.264 encoders (NVENC -> AMF -> QSV -> VAAPI) with a ~150ms 1-frame check
    /// and caches the result per process. Falls back cleanly to libx264 if unavailable.
    /// </summary>
    public static string DetectBestEncoder(string ffmpegExe)
    {
        string exe = !string.IsNullOrEmpty(ffmpegExe) ? ffmpegExe : "ffmpeg";
        string envOverride = GetEncoderOverride();
        if (envOverride == "libx264" || envOverride == "legacy_x264" || envOverride == "rgba" || envOverride == "rgba_x264" ||
            envOverride == "nv12_x264" || envOverride == "c_x264" || envOverride == "cpu" || envOverride == "software")
            return "libx264";
        if (envOverride == "nvenc" || envOverride == "h264_nvenc" || envOverride == "nv12_nvenc")
            return "h264_nvenc";
        if (envOverride == "nvenc_basic")
            return "h264_nvenc_basic";
        if (envOverride == "amf" || envOverride == "h264_amf")
            return "h264_amf";
        if (envOverride == "qsv" || envOverride == "h264_qsv")
            return "h264_qsv";
        if (envOverride == "vaapi" || envOverride == "h264_vaapi")
            return "h264_vaapi";

        // Default ("", "nv12_auto", "nv12", "auto"): probe HW encoders and fall back to libx264
        lock (_probeLock)
        {
            if (_cachedEncoderName != null && string.Equals(_cachedProbeExe, exe, StringComparison.OrdinalIgnoreCase))
                return _cachedEncoderName;

            var candidates = new (string name, string vflags)[]
            {
                ("h264_nvenc", "-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq 18 -b:v 0 -spatial-aq 1 -bf 2"),
                ("h264_nvenc_basic", "-c:v h264_nvenc -rc vbr -cq 18 -b:v 0"),
                ("h264_amf", "-c:v h264_amf -rc cqp -qp_i 18 -qp_p 18 -quality quality"),
                ("h264_qsv", "-c:v h264_qsv -global_quality 18 -preset medium"),
                ("h264_vaapi", "-vaapi_device /dev/dri/renderD128 -vf format=nv12,hwupload -c:v h264_vaapi -qp 20"),
            };

            string chosen = "libx264";
            for (int i = 0; i < candidates.Length; i++)
            {
                if (ProbeEncoder(exe, candidates[i].vflags))
                {
                    chosen = candidates[i].name;
                    break;
                }
            }

            _cachedProbeExe = exe;
            _cachedEncoderName = chosen;
            Debug.Log($"[FfmpegPipeRecorder] Selected H.264 encoder: {chosen}");
            return chosen;
        }
    }

    private static bool ProbeEncoder(string ffmpegExe, string videoFlags)
    {
        try
        {
            string args = $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x256:d=0.04:r=25 -frames:v 1 {videoFlags} -pix_fmt yuv420p -f null -";
            var psi = new ProcessStartInfo(ffmpegExe, args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using (var proc = Process.Start(psi))
            {
                if (proc == null) return false;
                if (!proc.WaitForExit(6000))
                {
                    try { proc.Kill(); } catch { }
                    return false;
                }
                return proc.ExitCode == 0;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string BuildVideoCodecFlags(string encoderName, int crf, bool inputIsNv12)
    {
        int q = Mathf.Clamp(crf, 12, 35);
        int nvQ = Mathf.Clamp(q + 4, 15, 38);
        int hwQ = Mathf.Clamp(q + 3, 15, 38);
        string outPix = inputIsNv12 && encoderName.StartsWith("h264_nvenc", StringComparison.Ordinal) ? "nv12" : "yuv420p";
        switch (encoderName)
        {
            case "h264_nvenc":
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq {0} -b:v 0 -spatial-aq 1 -bf 2 -pix_fmt {1}",
                    nvQ, outPix
                );
            case "h264_nvenc_basic":
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-c:v h264_nvenc -rc vbr -cq {0} -b:v 0 -pix_fmt {1}",
                    nvQ, outPix
                );
            case "h264_amf":
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-c:v h264_amf -rc cqp -qp_i {0} -qp_p {0} -quality quality -pix_fmt yuv420p",
                    hwQ
                );
            case "h264_qsv":
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-c:v h264_qsv -global_quality {0} -preset medium -pix_fmt yuv420p",
                    hwQ
                );
            case "h264_vaapi":
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-vaapi_device /dev/dri/renderD128 -vf format=nv12,hwupload -c:v h264_vaapi -qp {0}",
                    hwQ
                );
            default:
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "-c:v libx264 -preset fast -crf {0} -pix_fmt yuv420p",
                    q
                );
        }
    }

    public static string BuildArgs(
        int width,
        int height,
        int fps,
        int crf,
        string outputMp4,
        string audioWavPath = null,
        double audioStartSec = 0.0,
        bool padAudio = false,
        string ffmpegExe = null,
        bool? useNv12 = null)
    {
        string encoder = DetectBestEncoder(ffmpegExe);
        _lastSelectedEncoder = encoder;
        bool nv12 = useNv12.HasValue
            ? useNv12.Value
            : (IsNv12ModeRequested() && (width % 4 == 0) && (height % 2 == 0) && SystemInfo.supportsAsyncGPUReadback && FindNv12Shader() != null);
        string vcodec = BuildVideoCodecFlags(encoder, crf, nv12);
        string inPixFmt = nv12 ? "nv12" : "rgba";

        // Input frames are already vertically flipped on the GPU (and optionally packed directly to NV12
        // to eliminate FFmpeg CPU libswscale and cut PCIe/pipe bandwidth by 2.67x).
        bool muxAudio = !string.IsNullOrEmpty(audioWavPath) && File.Exists(audioWavPath);
        if (!muxAudio)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt {0} -s {1}x{2} -r {3} -i - {4} -movflags +faststart \"{5}\"",
                inPixFmt, width, height, fps, vcodec, outputMp4
            );
        }
        if (padAudio || audioStartSec > 0.0001)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "-y -f rawvideo -pix_fmt {0} -s {1}x{2} -r {3} -i - -ss {4:F3} -i \"{5}\" -af apad -map 0:v:0 -map 1:a:0 {6} -c:a aac -b:a 192k -movflags +faststart -shortest \"{7}\"",
                inPixFmt, width, height, fps, Math.Max(0.0, audioStartSec), audioWavPath, vcodec, outputMp4
            );
        }
        return string.Format(
            CultureInfo.InvariantCulture,
            "-y -f rawvideo -pix_fmt {0} -s {1}x{2} -r {3} -i - -i \"{4}\" -map 0:v:0 -map 1:a:0 {5} -c:a aac -b:a 192k -movflags +faststart -shortest \"{6}\"",
            inPixFmt, width, height, fps, audioWavPath, vcodec, outputMp4
        );
    }

    public void AllocateTargets(int width, int height, int fps)
    {
        Width = width;
        Height = height;
        Fps = fps;

        RenderTarget = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
        RenderTarget.Create();

        _bufferPool = new ConcurrentBag<byte[]>();
        _useAsyncReadback = SystemInfo.supportsAsyncGPUReadback;

        Shader nv12Shader = (IsNv12ModeRequested() && _useAsyncReadback && (width % 4 == 0) && (height % 2 == 0))
            ? FindNv12Shader()
            : null;
        _useNv12 = nv12Shader != null;

        if (_useNv12)
        {
            _nv12Mat = new Material(nv12Shader) { hideFlags = HideFlags.HideAndDontSave };
            _nv12Mat.SetFloat("_SrcWidth", width);
            _nv12Mat.SetFloat("_SrcHeight", height);
            _nv12Mat.SetFloat("_SrcFlipY", 1f);
            int packedW = width / 4;
            int packedH = height * 3 / 2;
            _frameByteLength = packedW * packedH * 4;

            _flipRing = new RenderTexture[AsyncRingSize];
            for (int i = 0; i < AsyncRingSize; i++)
            {
                _flipRing[i] = new RenderTexture(packedW, packedH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                {
                    antiAliasing = 1,
                    filterMode = FilterMode.Point,
                };
                _flipRing[i].Create();
            }
            _nextSlot = 0;
            _pending.Clear();
        }
        else if (_useAsyncReadback)
        {
            _frameByteLength = width * height * 4;
            _flipRing = new RenderTexture[AsyncRingSize];
            for (int i = 0; i < AsyncRingSize; i++)
            {
                _flipRing[i] = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                _flipRing[i].Create();
            }
            _nextSlot = 0;
            _pending.Clear();
        }
        else
        {
            _frameByteLength = width * height * 4;
            AllocateFallbackTargets();
        }

        Debug.Log($"[FfmpegPipeRecorder] Targets ready ({width}x{height} @ {fps}fps, pixFmt={(_useNv12 ? "nv12" : "rgba")}, asyncReadback={_useAsyncReadback}, ring={(_useAsyncReadback ? AsyncRingSize : 0)}).");
    }

    private void AllocateFallbackTargets()
    {
        if (_fallbackFlipRt == null)
        {
            _fallbackFlipRt = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            _fallbackFlipRt.Create();
        }
        if (_readTex == null)
        {
            _readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        }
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
        _writerStopped = false;
        _queue = new BlockingCollection<byte[]>(PipeQueueCapacity);
        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = threadName,
        };
        _writerThread.Start();
    }

    public bool CaptureRenderTarget()
    {
        if (RenderTarget == null || _writeError != null || _writerStopped)
            return false;

        if (_useAsyncReadback && _flipRing != null)
        {
            // Drain any already-completed readbacks at the head of the FIFO queue first
            if (!DrainCompletedAsync(forceWaitOne: _pending.Count >= AsyncRingSize))
                return false;

            if (_useAsyncReadback)
            {
                int slot = _nextSlot;
                _nextSlot = (_nextSlot + 1) % AsyncRingSize;
                RenderTexture flipRt = _flipRing[slot];
                if (_useNv12 && _nv12Mat != null)
                    Graphics.Blit(RenderTarget, flipRt, _nv12Mat);
                else
                    Graphics.Blit(RenderTarget, flipRt, new Vector2(1f, -1f), new Vector2(0f, 1f));

                var req = AsyncGPUReadback.Request(flipRt, 0, TextureFormat.RGBA32);
                _pending.Enqueue(new PendingReadback { request = req, slotIndex = slot });
                return _writeError == null && !_writerStopped;
            }
        }

        // Synchronous fallback when AsyncGPUReadback is unavailable
        if (_useNv12)
        {
            _writeError = new InvalidOperationException("AsyncGPUReadback failed mid-stream in NV12 mode; cannot switch rawvideo pix_fmt mid-pipe.");
            Debug.LogError("[FfmpegPipeRecorder] " + _writeError.Message);
            return false;
        }
        AllocateFallbackTargets();
        Graphics.Blit(RenderTarget, _fallbackFlipRt, new Vector2(1f, -1f), new Vector2(0f, 1f));

        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = _fallbackFlipRt;
        _readTex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
        RenderTexture.active = prev;

        NativeArray<byte> rawNative = _readTex.GetRawTextureData<byte>();
        return EnqueueNativeFrame(rawNative);
    }

    private bool DrainCompletedAsync(bool forceWaitOne)
    {
        while (_pending.Count > 0)
        {
            var head = _pending.Peek();
            if (!head.request.done)
            {
                if (!forceWaitOne)
                    break;
                head.request.WaitForCompletion();
                forceWaitOne = false;
            }
            _pending.Dequeue();

            if (head.request.hasError)
            {
                Debug.LogWarning("[FfmpegPipeRecorder] AsyncGPUReadback error — falling back to synchronous ReadPixels.");
                _useAsyncReadback = false;
                break;
            }

            NativeArray<byte> data = head.request.GetData<byte>();
            if (!EnqueueNativeFrame(data))
                return false;
        }
        return true;
    }

    private void FlushAllAsyncReadbacks()
    {
        while (_pending.Count > 0)
        {
            var head = _pending.Dequeue();
            try
            {
                if (!head.request.done)
                    head.request.WaitForCompletion();
                if (!head.request.hasError && _writeError == null && !_writerStopped)
                {
                    NativeArray<byte> data = head.request.GetData<byte>();
                    EnqueueNativeFrame(data);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FfmpegPipeRecorder] Async flush warning: {ex.Message}");
            }
        }
    }

    private bool EnqueueNativeFrame(NativeArray<byte> src)
    {
        if (_writeError != null || _writerStopped) return false;
        int len = src.Length;
        if (len <= 0) return false;

        byte[] buf;
        if (_bufferPool == null || !_bufferPool.TryTake(out buf) || buf.Length != len)
            buf = new byte[len];

        src.CopyTo(buf);

        if (_queue != null)
        {
            try
            {
                _queue.Add(buf);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        else if (_ffmpegIn != null)
        {
            _ffmpegIn.Write(buf, 0, len);
            _bufferPool?.Add(buf);
        }
        return _writeError == null && !_writerStopped;
    }

    public int StopAndDispose(string logTag = "FfmpegPipeRecorder")
    {
        if (_disposed) return 0;
        _disposed = true;

        // Guarantee every in-flight GPU readback frame is drained in order before closing stdin!
        if (_pending.Count > 0)
            FlushAllAsyncReadbacks();

        int exitCode = 0;
        if (_queue != null)
        {
            try { _queue.CompleteAdding(); } catch { }
        }
        if (_writerThread != null)
        {
            try { _writerThread.Join(60000); } catch { }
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

        if (_flipRing != null)
        {
            for (int i = 0; i < _flipRing.Length; i++)
            {
                if (_flipRing[i] != null)
                {
                    _flipRing[i].Release();
                    UnityEngine.Object.Destroy(_flipRing[i]);
                }
            }
            _flipRing = null;
        }
        if (_fallbackFlipRt != null)
        {
            _fallbackFlipRt.Release();
            UnityEngine.Object.Destroy(_fallbackFlipRt);
            _fallbackFlipRt = null;
        }
        if (RenderTarget != null)
        {
            RenderTarget.Release();
            UnityEngine.Object.Destroy(RenderTarget);
            RenderTarget = null;
        }
        if (_nv12Mat != null)
        {
            UnityEngine.Object.Destroy(_nv12Mat);
            _nv12Mat = null;
        }
        if (_readTex != null)
        {
            UnityEngine.Object.Destroy(_readTex);
            _readTex = null;
        }
        _bufferPool = null;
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
                if (_bufferPool != null && _bufferPool.Count < PipeQueueCapacity + AsyncRingSize + 4)
                    _bufferPool.Add(frame);
            }
            _ffmpegIn?.Flush();
        }
        catch (Exception ex)
        {
            _writeError = ex;
        }
        finally
        {
            _writerStopped = true;
            try { _queue?.CompleteAdding(); } catch { }
        }
    }
}
