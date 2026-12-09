using UnityEngine;

public partial class VirtualLiveViewer
{
    private Vector3 _camPos = new Vector3(0f, 2.2f, -11.5f);
    private float _camYaw = 0f;
    private float _camPitch = 6f;
    private int _activePreset = 0;
    private bool _camLooking;
    private Vector3 _lastMouse;

    private struct CamPreset
    {
        public Vector3 pos;
        public float yaw;
        public float pitch;
        public float fov;
    }

    // Standard Virtual Live stage presets (performers face -Z toward audience pit at -Z)
    private static readonly CamPreset[] StandardPresets =
    {
        new CamPreset { pos = new Vector3(0f, 2.2f, -11.5f), yaw = 0f, pitch = 5f, fov = 46f },      // [1] Center Pit
        new CamPreset { pos = new Vector3(0f, 1.65f, -6.4f), yaw = 0f, pitch = 4f, fov = 45f },      // [2] Front Row
        new CamPreset { pos = new Vector3(0f, 6.2f, -18.5f), yaw = 0f, pitch = 15f, fov = 50f },     // [3] Balcony
        new CamPreset { pos = new Vector3(0f, 1.55f, -4.1f), yaw = 0f, pitch = 2f, fov = 42f },      // [4] Stage Close-up
        new CamPreset { pos = new Vector3(6.8f, 2.4f, -7.2f), yaw = -42f, pitch = 8f, fov = 46f },   // [5] Side Wing
    };

    // Connect Live arena presets (larger venue scale)
    private static readonly CamPreset[] ConnectPresets =
    {
        new CamPreset { pos = new Vector3(0f, 3.2f, -16.5f), yaw = 0f, pitch = 6f, fov = 50f },      // [1] Center Pit
        new CamPreset { pos = new Vector3(0f, 2.0f, -9.0f), yaw = 0f, pitch = 4f, fov = 46f },       // [2] Front Row
        new CamPreset { pos = new Vector3(0f, 9.5f, -28.0f), yaw = 0f, pitch = 18f, fov = 52f },     // [3] Balcony
        new CamPreset { pos = new Vector3(0f, 1.85f, -4.8f), yaw = 0f, pitch = 3f, fov = 44f },      // [4] Stage Close-up
        new CamPreset { pos = new Vector3(11.5f, 3.6f, -11.0f), yaw = -45f, pitch = 10f, fov = 48f }, // [5] Side Wing
    };

    private void ApplyCameraPreset(int idx)
    {
        bool isConnect = _chapter != null && _chapter.kind == "connect_music";
        var presets = isConnect ? ConnectPresets : StandardPresets;
        idx = Mathf.Clamp(idx, 0, presets.Length - 1);
        var p = presets[idx];
        _activePreset = idx;
        _useDirectorCam = false;
        _camPos = p.pos;
        _camYaw = p.yaw;
        _camPitch = p.pitch;
        if (_freeCam != null)
        {
            _freeCam.fieldOfView = p.fov;
            _freeCam.transform.position = _camPos;
            _freeCam.transform.rotation = Quaternion.Euler(_camPitch, _camYaw, 0f);
        }
        ApplyActiveCamera();
    }

    private void UpdateFreeCamera(float dt)
    {
        if (_freeCam == null || _useDirectorCam) return;

        bool overHud = IsMouseOverHud();
        if (!overHud && (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1)))
        {
            _camLooking = true;
            _lastMouse = Input.mousePosition;
        }
        if (Input.GetMouseButtonUp(0) || Input.GetMouseButtonUp(1))
        {
            if (!Input.GetMouseButton(0) && !Input.GetMouseButton(1))
                _camLooking = false;
        }

        if (_camLooking)
        {
            Vector3 delta = Input.mousePosition - _lastMouse;
            _lastMouse = Input.mousePosition;
            _camYaw += delta.x * 0.22f;
            _camPitch = Mathf.Clamp(_camPitch - delta.y * 0.22f, -85f, 85f);
        }

        Quaternion rot = Quaternion.Euler(_camPitch, _camYaw, 0f);
        Vector3 fwd = rot * Vector3.forward;
        Vector3 right = rot * Vector3.right;

        float speed = (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) ? 14f : 5.0f;
        Vector3 move = Vector3.zero;
        if (Input.GetKey(KeyCode.W)) move += fwd;
        if (Input.GetKey(KeyCode.S)) move -= fwd;
        if (Input.GetKey(KeyCode.D)) move += right;
        if (Input.GetKey(KeyCode.A)) move -= right;
        if (Input.GetKey(KeyCode.E)) move += Vector3.up;
        if (Input.GetKey(KeyCode.Q)) move -= Vector3.up;

        if (move.sqrMagnitude > 1e-6f)
        {
            _camPos += move.normalized * (speed * dt);
            _activePreset = -1;
        }

        if (!overHud)
        {
            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.01f)
            {
                _camPos += fwd * (scroll * 1.15f);
                _activePreset = -1;
            }
        }

        _freeCam.transform.position = _camPos;
        _freeCam.transform.rotation = rot;
    }
}
