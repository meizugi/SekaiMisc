using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

public partial class MysekaiViewer
{
    // =========================================================================
    // Turntable Orbit / Pan / Zoom Camera Controls
    // =========================================================================
    private void ApplyCameraPreset(string preset, bool immediate)
    {
        string p = (preset ?? "front").Trim().ToLowerInvariant();
        float baseDist = _fixtureActive ? Mathf.Clamp(_fixtureAnchorRadius * 2.75f, 2.65f, 5.4f) : 2.38f;
        float focusY = _fixtureActive ? 0.56f : 0.50f;
        float frontYaw = _fixtureActive ? _fixtureFrontYaw : 180f;

        switch (p)
        {
            case "face":
            case "closeup":
                _targetYawDeg = frontYaw;
                _targetPitchDeg = 5f;
                _targetDistance = 1.05f;
                _targetFocus = new Vector3(0f, 0.62f, 0f);
                break;
            case "side":
                _targetYawDeg = frontYaw - 52f;
                _targetPitchDeg = 12f;
                _targetDistance = baseDist;
                _targetFocus = new Vector3(0f, focusY, 0f);
                break;
            case "back":
                _targetYawDeg = frontYaw + 180f;
                _targetPitchDeg = 10f;
                _targetDistance = baseDist;
                _targetFocus = new Vector3(0f, focusY, 0f);
                break;
            case "reset":
            case "front":
            default:
                _targetYawDeg = _fixtureActive ? frontYaw - 24f : 180f;
                _targetPitchDeg = _fixtureActive ? 16f : 8f;
                _targetDistance = baseDist;
                _targetFocus = new Vector3(0f, focusY, 0f);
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

    private float _fixtureFrontYaw = 180f;

    private void FrameFixtureBounds(Bounds b, float faceYaw, bool immediate = false)
    {
        _fixtureFrontYaw = faceYaw;
        float radius = Mathf.Max(0.65f, b.extents.magnitude);
        _targetYawDeg = faceYaw - 26f;
        _targetPitchDeg = 17f;
        _targetDistance = Mathf.Clamp(radius * 2.95f, 2.75f, 6.0f);
        _targetFocus = new Vector3(b.center.x, Mathf.Clamp(b.center.y + 0.14f, 0.42f, 1.35f), b.center.z);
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
            ApplyCameraPreset("front", immediate: false);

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
                    ApplyCameraPreset("front", immediate: false);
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
            _targetYawDeg += delta.x * 0.44f;
            _targetPitchDeg = Mathf.Clamp(_targetPitchDeg - delta.y * 0.32f, -20f, 65f);
            _autoRotate = false;
        }
        else if (_draggingPan && _cam != null)
        {
            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;
            float panScale = _targetDistance * 0.0014f;
            _targetFocus -= (_cam.transform.right * delta.x + _cam.transform.up * delta.y) * panScale;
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
                float moveSpeed = Mathf.Max(0.85f, _targetDistance * 0.55f);
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
                    moveSpeed *= 2.0f;
                _targetFocus += keyMove.normalized * (moveSpeed * dt);
                _autoRotate = false;
            }
            _targetFocus.y = Mathf.Clamp(_targetFocus.y, -0.10f, 4.5f);
            _targetFocus.x = Mathf.Clamp(_targetFocus.x, -6.0f, 6.0f);
            _targetFocus.z = Mathf.Clamp(_targetFocus.z, -6.0f, 6.0f);
        }

        float scroll = Input.mouseScrollDelta.y;
        if (Mathf.Abs(scroll) > 0.001f)
            _targetDistance = Mathf.Clamp(_targetDistance * Mathf.Pow(0.88f, scroll), 0.35f, 10.0f);

        if (_autoRotate && !_draggingOrbit)
            _targetYawDeg += 26f * dt;
    }

    private void UpdateCameraTransform(float dt)
    {
        if (_cam == null) return;
        float k = Mathf.Min(1f, dt * 11f);
        _yawDeg = Mathf.Lerp(_yawDeg, _targetYawDeg, k);
        _pitchDeg = Mathf.Lerp(_pitchDeg, _targetPitchDeg, k);
        _distance = Mathf.Lerp(_distance, _targetDistance, k);
        _target = Vector3.Lerp(_target, _targetFocus, k);

        Quaternion rot = Quaternion.Euler(_pitchDeg, _yawDeg, 0f);
        _cam.transform.position = _target + rot * new Vector3(0f, 0f, -_distance);
        _cam.transform.LookAt(_target, Vector3.up);
        if (_lightRoot != null)
            _lightRoot.rotation = Quaternion.Euler(0f, _yawDeg - 180f, 0f);
    }

    // =========================================================================
    // Crisp PNG Snapshot Capture
    // =========================================================================
    private void CaptureSnapshotToFile(string outPath, int width, int height, bool transparent)
    {
        if (_cam == null || string.IsNullOrEmpty(outPath)) return;
        int w = Mathf.Clamp(width > 0 ? width : 1280, 256, 3840);
        int h = Mathf.Clamp(height > 0 ? height : 720, 256, 2160);

        var prevBg = _cam.backgroundColor;
        var prevRt = _cam.targetTexture;
        var prevActive = RenderTexture.active;
        bool prevFloor = _floorDisc != null && _floorDisc.activeSelf;
        bool prevRoom = _roomFloor != null && _roomFloor.activeSelf;
        bool prevGrass = _grassFloor != null && _grassFloor.activeSelf;

        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) { antiAliasing = 4 };
        rt.Create();
        try
        {
            if (transparent)
            {
                _cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                if (_floorDisc != null) _floorDisc.SetActive(false);
                if (_roomFloor != null) _roomFloor.SetActive(false);
                if (_grassFloor != null) _grassFloor.SetActive(false);
            }
            UpdateSkirtPhysics();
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
            if (_roomFloor != null) _roomFloor.SetActive(prevRoom);
            if (_grassFloor != null) _grassFloor.SetActive(prevGrass);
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
            _httpThread = new Thread(IpcListenLoop) { IsBackground = true, Name = "MysekaiViewerIPC" };
            _httpThread.Start();
            Debug.Log($"[MysekaiViewer] IPC listening on http://127.0.0.1:{port}/");
        }
        catch (Exception ex)
        {
            Debug.LogError($"[MysekaiViewer] Failed to start IPC on port {port}: {ex}");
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
            try { ctx = _http.GetContext(); }
            catch { break; }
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
                respJson = $"{{\"ok\":true,\"ready\":true,\"unitId\":{_currentUnitId},\"fixtureActive\":{(_fixtureActive ? "true" : "false")}}}";
            }
            else if (path == "/load")
            {
                var req = JsonUtility.FromJson<MysekaiConfig>(body);
                if (req == null) { status = 400; respJson = "{\"ok\":false,\"error\":\"invalid JSON\"}"; }
                else RunSyncOnMain(() => LoadChibiFromConfig(req), ref status, ref respJson);
            }
            else if (path == "/motion")
            {
                var cmd = JsonUtility.FromJson<MotionCommand>(body);
                if (cmd != null)
                    RunSyncOnMain(() => PlayMotionFromCommand(cmd), ref status, ref respJson);
            }
            else if (path == "/fixture")
            {
                var cmd = JsonUtility.FromJson<FixtureCommand>(body);
                if (cmd == null) { status = 400; respJson = "{\"ok\":false,\"error\":\"invalid JSON\"}"; }
                else RunSyncOnMain(() => PlayFixtureFromCommand(cmd), ref status, ref respJson);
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
                    });
                }
            }
            else if (path == "/backdrop")
            {
                var cmd = JsonUtility.FromJson<BackdropCommand>(body);
                if (cmd != null)
                    _mainQueue.Enqueue(() => ApplyBackdrop(cmd.backdrop, cmd.texturePath));
            }
            else if (path == "/replay")
            {
                RunSyncOnMain(() => ReplayCurrentAction(), ref status, ref respJson);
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
                    RunSyncOnMain(() => CaptureSnapshotToFile(cmd.outputPath, cmd.width, cmd.height, cmd.transparent), ref status, ref respJson);
                }
            }
            else if (path == "/quit")
            {
                _mainQueue.Enqueue(() => Application.Quit());
            }
            else
            {
                status = 404;
                respJson = "{\"ok\":false,\"error\":\"unknown endpoint\"}";
            }
        }
        catch (Exception ex)
        {
            status = 500;
            respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}";
        }

        SekaiViewerUtils.WriteJsonResponse(ctx.Response, status, respJson);
    }

    private void RunSyncOnMain(Action work, ref int status, ref string respJson)
    {
        var done = new ManualResetEventSlim(false);
        string err = null;
        _mainQueue.Enqueue(() =>
        {
            try { work(); }
            catch (Exception ex) { err = ex.Message; Debug.LogError($"[MysekaiViewer] {ex}"); }
            finally { done.Set(); }
        });
        if (!done.Wait(TimeSpan.FromSeconds(15)))
        {
            status = 504;
            respJson = "{\"ok\":false,\"error\":\"timeout waiting for Unity main thread\"}";
        }
        else if (err != null)
        {
            status = 500;
            respJson = $"{{\"ok\":false,\"error\":\"{EscapeJson(err)}\"}}";
        }
    }

    private static string EscapeJson(string s) => SekaiViewerUtils.EscapeJson(s);
}
