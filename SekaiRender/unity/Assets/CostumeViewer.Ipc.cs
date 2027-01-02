using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using Sekai;
using Sekai.Constants;
using Sekai.Core;
using Sekai.Core.Graphics;
using Sekai.Core.Live;
using Sekai.Core.Rendering;
using Sekai.Live;
using Sekai.Live.Model;
using Sekai.Rendering;
using Sekai.Scripts.Live.Common;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UTJ;
using Debug = UnityEngine.Debug;
using UnityEditor;

public partial class CostumeViewer
{
    // =========================================================================
    // Orbit / Pan / Zoom Camera Controls
    // =========================================================================
    private void ApplyCameraPreset(string preset, bool immediate)
    {
        float h = _currentHeightMeters > 0.5f ? _currentHeightMeters : 1.58f;
        string p = (preset ?? "full").Trim().ToLowerInvariant();
        switch (p)
        {
            case "face":
                _targetYawDeg = 180f;
                _targetPitchDeg = 2f;
                _targetDistance = 0.98f;
                _targetFocus = new Vector3(0f, h * 0.87f, 0f);
                break;
            case "upper":
                _targetYawDeg = 180f;
                _targetPitchDeg = 3f;
                _targetDistance = Mathf.Max(1.65f, h * 1.12f);
                _targetFocus = new Vector3(0f, h * 0.72f, 0f);
                break;
            case "back":
                _targetYawDeg = 0f;
                _targetPitchDeg = 4f;
                _targetDistance = Mathf.Max(3.25f, h * 2.22f);
                _targetFocus = new Vector3(0f, h * 0.51f, 0f);
                break;
            case "reset":
            case "full":
            default:
                _targetYawDeg = 180f;
                _targetPitchDeg = 4f;
                _targetDistance = Mathf.Max(3.25f, h * 2.22f);
                _targetFocus = new Vector3(0f, h * 0.51f, 0f);
                break;
        }

        if (immediate)
        {
            _yawDeg = _targetYawDeg;
            _pitchDeg = _targetPitchDeg;
            _distance = _targetDistance;
            _target = _targetFocus;
            UpdateCameraTransform(1f);
        }
    }

    private void HandleMouseAndKeyboardInput(float dt)
    {
        if (Input.GetKeyDown(KeyCode.R))
            ApplyCameraPreset("full", immediate: false);
        if (Input.GetKeyDown(KeyCode.Space))
            _motionPaused = !_motionPaused;

        if (Input.GetMouseButtonDown(0))
        {
            bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            if (shiftHeld)
            {
                _draggingOrbit = true;
                _draggingPan = false;
                _lastMousePos = Input.mousePosition;
            }
            else
            {
                float now = Time.unscaledTime;
                if (now - _lastClickTime < 0.28f)
                    ApplyCameraPreset("full", immediate: false);
                _lastClickTime = now;
                _draggingPan = true;
                _draggingOrbit = false;
                _lastMousePos = Input.mousePosition;
            }
        }
        if (Input.GetMouseButtonUp(0))
        {
            if (!Input.GetMouseButton(2))
                _draggingPan = false;
            if (!Input.GetMouseButton(1))
                _draggingOrbit = false;
        }

        if (Input.GetMouseButtonDown(1))
        {
            _draggingOrbit = true;
            _draggingPan = false;
            _lastMousePos = Input.mousePosition;
        }
        if (Input.GetMouseButtonUp(1))
        {
            if (!Input.GetMouseButton(0))
                _draggingOrbit = false;
        }

        if (Input.GetMouseButtonDown(2))
        {
            _draggingPan = true;
            _draggingOrbit = false;
            _lastMousePos = Input.mousePosition;
        }
        if (Input.GetMouseButtonUp(2))
        {
            if (!Input.GetMouseButton(0))
                _draggingPan = false;
        }

        if (_draggingOrbit)
        {
            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;
            _targetYawDeg += delta.x * 0.42f;
            _targetPitchDeg = Mathf.Clamp(_targetPitchDeg - delta.y * 0.30f, -35f, 55f);
            _autoRotate = false;
        }
        else if (_draggingPan && _cam != null)
        {
            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;
            float panScale = _targetDistance * 0.00145f;
            Vector3 right = _cam.transform.right;
            Vector3 up = _cam.transform.up;
            _targetFocus -= (right * delta.x + up * delta.y) * panScale;
            _autoRotate = false;
        }

        if (_cam != null)
        {
            Vector3 keyMove = Vector3.zero;
            Vector3 right = _cam.transform.right;
            Vector3 fwd = _cam.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude > 0.0001f) fwd.Normalize();
            if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) keyMove += right;
            if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) keyMove -= right;
            if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.UpArrow)) keyMove += Vector3.up;
            if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.DownArrow)) keyMove -= Vector3.up;
            if (Input.GetKey(KeyCode.W)) keyMove += fwd;
            if (Input.GetKey(KeyCode.S)) keyMove -= fwd;
            if (keyMove.sqrMagnitude > 0.0001f)
            {
                float moveSpeed = Mathf.Max(0.75f, _targetDistance * 0.55f);
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
                    moveSpeed *= 2.0f;
                _targetFocus += keyMove.normalized * (moveSpeed * dt);
                _autoRotate = false;
            }
            _targetFocus.y = Mathf.Clamp(_targetFocus.y, -0.20f, _currentHeightMeters + 1.80f);
            _targetFocus.x = Mathf.Clamp(_targetFocus.x, -3.5f, 3.5f);
            _targetFocus.z = Mathf.Clamp(_targetFocus.z, -3.5f, 3.5f);
        }

        float scroll = Input.mouseScrollDelta.y;
        if (Mathf.Abs(scroll) > 0.001f)
        {
            _targetDistance = Mathf.Clamp(_targetDistance * Mathf.Pow(0.88f, scroll), 0.35f, 7.5f);
        }

        if (_autoRotate && !_draggingOrbit)
            _targetYawDeg += 24f * dt;
    }

    private void UpdateCameraTransform(float dt)
    {
        if (_cam == null) return;
        float k = Mathf.Min(1f, dt * 12f);
        _yawDeg = Mathf.Lerp(_yawDeg, _targetYawDeg, k);
        _pitchDeg = Mathf.Lerp(_pitchDeg, _targetPitchDeg, k);
        _distance = Mathf.Lerp(_distance, _targetDistance, k);
        _target = Vector3.Lerp(_target, _targetFocus, k);

        Quaternion rot = Quaternion.Euler(_pitchDeg, _yawDeg, 0f);
        Vector3 pos = _target + rot * new Vector3(0f, 0f, -_distance);
        _cam.transform.position = pos;
        _cam.transform.LookAt(_target, Vector3.up);
        if (_lightRoot != null)
            _lightRoot.rotation = Quaternion.Euler(0f, _yawDeg - 180f, 0f);
    }

    // =========================================================================
    // Crisp HD Snapshot Capture (Opaque or Transparent PNG)
    // =========================================================================
    private void CaptureSnapshotToFile(string outPath, int width, int height, bool transparent)
    {
        if (_cam == null || string.IsNullOrEmpty(outPath)) return;
        int w = Mathf.Clamp(width > 0 ? width : 1920, 256, 3840);
        int h = Mathf.Clamp(height > 0 ? height : 1080, 256, 2160);

        var prevBg = _cam.backgroundColor;
        var prevRt = _cam.targetTexture;
        var prevActive = RenderTexture.active;
        bool prevFloor = _floorDisc != null && _floorDisc.activeSelf;
        bool prevPedestal = _dressroomPedestal != null && _dressroomPedestal.activeSelf;

        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
        rt.Create();
        try
        {
            if (transparent)
            {
                _cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                if (_floorDisc != null) _floorDisc.SetActive(false);
                if (_dressroomPedestal != null) _dressroomPedestal.SetActive(false);
            }
            _cam.targetTexture = rt;
            _cam.Render();

            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, transparent ? TextureFormat.RGBA32 : TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();
            byte[] png = tex.EncodeToPNG();
            Destroy(tex);

            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, png);
        }
        finally
        {
            _cam.targetTexture = prevRt;
            _cam.backgroundColor = prevBg;
            if (_floorDisc != null) _floorDisc.SetActive(prevFloor);
            if (_dressroomPedestal != null) _dressroomPedestal.SetActive(prevPedestal);
            RenderTexture.active = prevActive;
            rt.Release();
            Destroy(rt);
        }
    }

    // =========================================================================
    // Loopback HTTP IPC Server (127.0.0.1 only)
    // =========================================================================
    private void StartIpcServer(int port)
    {
        try
        {
            _ipcToken = _cfg?.ipcToken ?? "";
            _http = new HttpListener();
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
            _httpRunning = true;
            _httpThread = new Thread(IpcListenLoop) { IsBackground = true, Name = "CostumeViewerIPC" };
            _httpThread.Start();
            Debug.Log($"[CostumeViewer] IPC listening on http://127.0.0.1:{port}/");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[CostumeViewer] Failed to start IPC on port {port}: {ex}");
        }
    }

    private void StopIpcServer()
    {
        _httpRunning = false;
        try { _http?.Stop(); } catch { }
        try { _http?.Close(); } catch { }
        _http = null;
    }

    private void IpcListenLoop()
    {
        while (_httpRunning && _http != null && _http.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = _http.GetContext();
            }
            catch
            {
                break;
            }
            HandleHttpRequest(ctx);
        }
    }

    private void HandleHttpRequest(HttpListenerContext ctx)
    {
        if (!SekaiViewerUtils.ValidateIpcToken(ctx.Request, _ipcToken))
        {
            SekaiViewerUtils.WriteJsonResponse(ctx.Response, 403, "{\"ok\":false,\"error\":\"unauthorized\"}");
            return;
        }

        string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
        if (!SekaiViewerUtils.TryReadBoundedBody(ctx.Request, 2 * 1024 * 1024, out string body))
        {
            SekaiViewerUtils.WriteJsonResponse(ctx.Response, 413, "{\"ok\":false,\"error\":\"payload too large\"}");
            return;
        }

        string respJson = "{\"ok\":true}";
        int status = 200;

        try
        {
            if (path == "/health" || path == "")
            {
                respJson = $"{{\"ok\":true,\"ready\":true,\"characterId\":{_currentCharacterId},\"swapping\":{(_isSwapping ? "true" : "false")}}}";
            }
            else if (path == "/load")
            {
                var req = JsonUtility.FromJson<CostumeLoadRequest>(body);
                if (req == null)
                {
                    status = 400;
                    respJson = "{\"ok\":false,\"error\":\"invalid JSON\"}";
                }
                else
                {
                    var done = new ManualResetEventSlim(false);
                    string err = null;
                    _mainQueue.Enqueue(() =>
                    {
                        try { LoadCharacterFromRequest(req); }
                        catch (Exception ex) { err = ex.Message; }
                        finally { done.Set(); }
                    });
                    bool completed = done.Wait(TimeSpan.FromSeconds(15));
                    if (!completed)
                    {
                        status = 504;
                        respJson = "{\"ok\":false,\"error\":\"Unity main thread timed out\"}";
                    }
                    else if (err != null)
                    {
                        status = 500;
                        respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(err)}\"}}";
                    }
                }
            }
            else if (path == "/camera")
            {
                var cmd = JsonUtility.FromJson<CameraCommand>(body);
                if (cmd != null)
                {
                    _mainQueue.Enqueue(() =>
                    {
                        if (!string.IsNullOrEmpty(cmd.preset))
                            ApplyCameraPreset(cmd.preset, immediate: false);
                        if (cmd.autoRotate >= 0)
                            _autoRotate = cmd.autoRotate != 0;
                        if (!string.IsNullOrEmpty(cmd.backdrop))
                            ApplyBackdrop(cmd.backdrop);
                        if (cmd.enableSpringBones >= 0)
                        {
                            _enableSpringBones = cmd.enableSpringBones != 0;
                            if (_enableSpringBones) _springCalmFrames = 2;
                        }
                        if (cmd.motionPaused >= 0)
                            _motionPaused = cmd.motionPaused != 0;
                        if (cmd.playReaction)
                            ReplayReactionMotion();
                    });
                }
            }
            else if (path == "/screenshot")
            {
                var cmd = JsonUtility.FromJson<SnapshotCommand>(body);
                if (cmd == null || !SekaiViewerUtils.IsSafeSnapshotPath(cmd.outputPath))
                {
                    status = 400;
                    respJson = "{\"ok\":false,\"error\":\"invalid or missing .png outputPath\"}";
                }
                else
                {
                    var done = new ManualResetEventSlim(false);
                    string err = null;
                    _mainQueue.Enqueue(() =>
                    {
                        try { CaptureSnapshotToFile(cmd.outputPath, cmd.width, cmd.height, cmd.transparent); }
                        catch (Exception ex) { err = ex.Message; }
                        finally { done.Set(); }
                    });
                    bool completed = done.Wait(TimeSpan.FromSeconds(10));
                    if (!completed)
                    {
                        status = 504;
                        respJson = "{\"ok\":false,\"error\":\"Unity main thread timed out\"}";
                    }
                    else if (err != null)
                    {
                        status = 500;
                        respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(err)}\"}}";
                    }
                    else
                    {
                        respJson = $"{{\"ok\":true,\"outputPath\":\"{EscapeJson(cmd.outputPath)}\"}}";
                    }
                }
            }
            else if (path == "/quit")
            {
                _mainQueue.Enqueue(() => QuitWithCode(0));
            }
            else
            {
                status = 404;
                respJson = "{\"ok\":false,\"error\":\"not found\"}";
            }
        }
        catch (Exception ex)
        {
            status = 500;
            respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}";
        }

        SekaiViewerUtils.WriteJsonResponse(ctx.Response, status, respJson);
    }

    private static string EscapeJson(string s) => SekaiViewerUtils.EscapeJson(s);

    private static void SetLayerRecursive(GameObject go, int layer) => SekaiViewerUtils.SetLayerRecursive(go, layer);

    private static Color ParseHexColor(string hex, Color fallback) => SekaiViewerUtils.ParseHexColor(hex, fallback);

    private static void QuitWithCode(int code)
    {
#if UNITY_EDITOR
        if (Application.isBatchMode) EditorApplication.Exit(code);
        else EditorApplication.isPlaying = false;
#else
        Application.Quit(code);
#endif
    }
}
