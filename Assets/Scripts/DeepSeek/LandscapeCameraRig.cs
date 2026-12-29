using UnityEngine;
using UnityEngine.InputSystem;

namespace DeepSeek.Landscape
{
    /// <summary>
    /// Orbit camera for the DeepSeek living-landscape demo. It gently circles the
    /// red sphere by default; any manual movement pauses the orbit so the visible
    /// terrain can be inspected without changing the frustum.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class LandscapeCameraRig : MonoBehaviour
    {
        [Header("References")]
        [SerializeField] private Camera controlledCamera;
        [SerializeField] private FrustumRegeneratingLandscape landscape;

        [Header("Composition")]
        [SerializeField] private Vector3 focusPoint = new Vector3(0f, 1.9f, 0f);
        [SerializeField, Range(12f, 45f)] private float orbitRadius = 25f;
        [SerializeField, Range(5f, 20f)] private float cameraHeight = 10.5f;
        [SerializeField, Range(25f, 85f)] private float fieldOfView = 52f;
        [SerializeField] private float initialYaw = 0f;

        [Header("Orbit")]
        [SerializeField] private bool autoOrbit = true;
        [SerializeField, Range(0.5f, 40f)] private float autoOrbitDegreesPerSecond = 8f;
        [SerializeField, Range(10f, 180f)] private float manualOrbitDegreesPerSecond = 65f;
        [SerializeField, Range(0.02f, 1f)] private float dragDegreesPerPixel = 0.16f;
        [SerializeField, Range(0.005f, 0.15f)] private float dragHeightPerPixel = 0.028f;
        [SerializeField, Range(0.02f, 1f)] private float dragLookDegreesPerPixel = 0.22f;
        [SerializeField, Range(0.5f, 8f)] private float zoomMetersPerNotch = 1.6f;
        [SerializeField, Range(10f, 45f)] private float minRadius = 17f;
        [SerializeField, Range(10f, 45f)] private float maxRadius = 36f;
        [SerializeField, Range(4f, 20f)] private float minHeight = 6.5f;
        [SerializeField, Range(5f, 24f)] private float maxHeight = 17f;

        [Header("Interface")]
        [SerializeField] private bool showHud = true;

        private float _yaw;
        private float _radius;
        private float _height;
        private float _fov;
        private float _lookYaw;
        private float _lookPitch;
        private bool _orbiting;
        private bool _freeLooking;
        private float _lastHudScale = -1f;
        private GUIStyle _panelStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _statsStyle;
        private GUIStyle _noteStyle;
        private GUIStyle _hintStyle;
        private Texture2D _panelTexture;

        public bool AutoOrbit
        {
            get => autoOrbit;
            set => autoOrbit = value;
        }

        public bool ShowHud
        {
            get => showHud;
            set => showHud = value;
        }

        public float Yaw
        {
            get => _yaw;
            set
            {
                _yaw = value;
                ApplyCamera();
            }
        }

        public float OrbitRadius
        {
            get => _radius;
            set
            {
                _radius = Mathf.Clamp(value, minRadius, maxRadius);
                ApplyCamera();
            }
        }

        public float CameraHeight
        {
            get => _height;
            set
            {
                _height = Mathf.Clamp(value, minHeight, maxHeight);
                ApplyCamera();
            }
        }

        /// <summary>Horizontal free-look offset from the focus point, in degrees.</summary>
        public float LookYaw
        {
            get => _lookYaw;
            set
            {
                _lookYaw = Mathf.Repeat(value + 180f, 360f) - 180f;
                ApplyCamera();
            }
        }

        /// <summary>Vertical free-look offset in degrees. Positive values look downward.</summary>
        public float LookPitch
        {
            get => _lookPitch;
            set
            {
                _lookPitch = Mathf.Clamp(value, -65f, 75f);
                ApplyCamera();
            }
        }

        private void OnEnable()
        {
            if (controlledCamera == null)
            {
                controlledCamera = GetComponent<Camera>();
            }

            if (landscape == null)
            {
                landscape = FindAnyObjectByType<FrustumRegeneratingLandscape>();
            }

            _radius = Mathf.Clamp(orbitRadius, minRadius, maxRadius);
            _height = Mathf.Clamp(cameraHeight, minHeight, maxHeight);
            _fov = fieldOfView;
            _yaw = initialYaw;
            _lookYaw = 0f;
            _lookPitch = 0f;
            _orbiting = false;
            _freeLooking = false;
            ApplyCamera();
        }

        private void OnDestroy()
        {
            if (_panelTexture != null)
            {
                Destroy(_panelTexture);
                _panelTexture = null;
            }
        }

        private void Update()
        {
            if (controlledCamera == null)
            {
                return;
            }

            float dt = Time.deltaTime;
            bool manualInput = false;
            Keyboard keyboard = Keyboard.current;
            Mouse mouse = Mouse.current;

            if (keyboard != null)
            {
                if (keyboard.spaceKey.wasPressedThisFrame)
                {
                    autoOrbit = !autoOrbit;
                }

                if (keyboard.hKey.wasPressedThisFrame)
                {
                    showHud = !showHud;
                }

                if (keyboard.rKey.wasPressedThisFrame)
                {
                    ResetView();
                    return;
                }

                float orbitInput = 0f;
                if (keyboard.dKey.isPressed || keyboard.rightArrowKey.isPressed)
                {
                    orbitInput += 1f;
                }

                if (keyboard.aKey.isPressed || keyboard.leftArrowKey.isPressed)
                {
                    orbitInput -= 1f;
                }

                if (Mathf.Abs(orbitInput) > 0.01f)
                {
                    float speed = manualOrbitDegreesPerSecond;
                    if (keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed)
                    {
                        speed *= 2f;
                    }

                    _yaw += orbitInput * speed * dt;
                    manualInput = true;
                }

                float heightInput = 0f;
                if (keyboard.wKey.isPressed || keyboard.upArrowKey.isPressed)
                {
                    heightInput += 1f;
                }

                if (keyboard.sKey.isPressed || keyboard.downArrowKey.isPressed)
                {
                    heightInput -= 1f;
                }

                if (Mathf.Abs(heightInput) > 0.01f)
                {
                    _height = Mathf.Clamp(_height + heightInput * 4.2f * dt, minHeight, maxHeight);
                    manualInput = true;
                }
            }

            if (mouse != null)
            {
                if (mouse.leftButton.wasPressedThisFrame)
                {
                    _orbiting = true;
                }
                else if (!mouse.leftButton.isPressed)
                {
                    _orbiting = false;
                }

                if (_orbiting && mouse.leftButton.isPressed)
                {
                    Vector2 delta = mouse.delta.ReadValue();
                    if (delta.sqrMagnitude > 0.0001f)
                    {
                        _yaw += delta.x * dragDegreesPerPixel;
                        _height = Mathf.Clamp(_height + delta.y * dragHeightPerPixel, minHeight, maxHeight);
                        manualInput = true;
                    }
                }

                if (mouse.rightButton.wasPressedThisFrame)
                {
                    _freeLooking = true;
                }
                else if (!mouse.rightButton.isPressed)
                {
                    _freeLooking = false;
                }

                if (_freeLooking && mouse.rightButton.isPressed)
                {
                    Vector2 delta = mouse.delta.ReadValue();
                    if (delta.sqrMagnitude > 0.0001f)
                    {
                        _lookYaw += delta.x * dragLookDegreesPerPixel;
                        _lookPitch = Mathf.Clamp(_lookPitch - delta.y * dragLookDegreesPerPixel, -65f, 75f);
                        manualInput = true;
                    }
                }

                float scroll = mouse.scroll.ReadValue().y;
                if (Mathf.Abs(scroll) > 0.01f)
                {
                    float notches = Mathf.Sign(scroll) * Mathf.Max(1f, Mathf.Abs(scroll) / 120f);
                    _radius = Mathf.Clamp(_radius - notches * zoomMetersPerNotch, minRadius, maxRadius);
                    manualInput = true;
                }
            }

            if (manualInput)
            {
                autoOrbit = false;
            }
            else if (autoOrbit)
            {
                _yaw += autoOrbitDegreesPerSecond * dt;
            }

            _yaw = Mathf.Repeat(_yaw + 180f, 360f) - 180f;
            ApplyCamera();
        }

        private void ResetView()
        {
            _yaw = initialYaw;
            _radius = Mathf.Clamp(orbitRadius, minRadius, maxRadius);
            _height = Mathf.Clamp(cameraHeight, minHeight, maxHeight);
            _fov = fieldOfView;
            _lookYaw = 0f;
            _lookPitch = 0f;
            autoOrbit = true;
            showHud = true;
            ApplyCamera();
        }

        private void ApplyCamera()
        {
            if (controlledCamera == null)
            {
                return;
            }

            float radians = _yaw * Mathf.Deg2Rad;
            Vector3 position = focusPoint + new Vector3(
                Mathf.Sin(radians) * _radius,
                _height - focusPoint.y,
                -Mathf.Cos(radians) * _radius);

            Quaternion facing = Quaternion.LookRotation(focusPoint - position, Vector3.up);
            Quaternion freeLook = Quaternion.Euler(_lookPitch, _lookYaw, 0f);
            transform.SetPositionAndRotation(position, facing * freeLook);
            controlledCamera.fieldOfView = _fov;
        }

        private void OnGUI()
        {
            if (!Application.isPlaying || !showHud)
            {
                return;
            }

            EnsureHudStyles();
            float scale = Mathf.Clamp(Screen.height / 900f, 0.72f, 1.65f);
            if (!Mathf.Approximately(scale, _lastHudScale))
            {
                _lastHudScale = scale;
                _titleStyle.fontSize = Mathf.RoundToInt(19f * scale);
                _statsStyle.fontSize = Mathf.RoundToInt(13f * scale);
                _noteStyle.fontSize = Mathf.RoundToInt(12f * scale);
                _hintStyle.fontSize = Mathf.RoundToInt(12f * scale);
            }

            float margin = 24f * scale;
            float topWidth = Mathf.Min(Screen.width - margin * 2f, 700f * scale);
            float topHeight = 116f * scale;
            Rect topPanel = new Rect(margin, margin, topWidth, topHeight);
            GUI.Box(topPanel, GUIContent.none, _panelStyle);

            float left = topPanel.x + 22f * scale;
            float textWidth = topWidth - 44f * scale;
            float y = topPanel.y + 15f * scale;
            GUI.Label(new Rect(left, y, textWidth, 28f * scale), "DEEPSEEK  /  LIVING LANDSCAPE", _titleStyle);
            y += 36f * scale;

            int total = landscape != null ? landscape.TotalChunks : 0;
            int visible = landscape != null ? landscape.VisibleChunkCount : 0;
            int reinvented = landscape != null ? landscape.ChunksReinvented : 0;
            int pending = landscape != null ? landscape.PendingRegenerationCount : 0;
            string mode = autoOrbit ? "AUTO ORBIT" : "MANUAL VIEW";
            string stats = $"VISIBLE {visible}/{total}   |   REINVENTED {reinvented}   |   WAITING {pending}   |   {mode}";
            GUI.Label(new Rect(left, y, textWidth, 22f * scale), stats, _statsStyle);
            y += 25f * scale;
            GUI.Label(new Rect(left, y, textWidth, 22f * scale), "Seen ground stays still. Unseen ground is reinvented and blended back in.", _noteStyle);

            float bottomWidth = Mathf.Min(Screen.width - margin * 2f, 920f * scale);
            float bottomHeight = 62f * scale;
            Rect bottomPanel = new Rect(margin, Screen.height - margin - bottomHeight, bottomWidth, bottomHeight);
            GUI.Box(bottomPanel, GUIContent.none, _panelStyle);
            const string primaryHints = "LEFT-DRAG  orbit / tilt    |    RIGHT-DRAG  look around    |    A / D  orbit    |    W / S  height    |    SCROLL  zoom";
            const string secondaryHints = "SPACE  auto-orbit    |    R  reset view    |    H  hide interface";
            GUI.Label(new Rect(bottomPanel.x + 18f * scale, bottomPanel.y + 9f * scale, bottomWidth - 36f * scale, 22f * scale), primaryHints, _hintStyle);
            GUI.Label(new Rect(bottomPanel.x + 18f * scale, bottomPanel.y + 32f * scale, bottomWidth - 36f * scale, 22f * scale), secondaryHints, _hintStyle);
        }

        private void EnsureHudStyles()
        {
            if (_panelStyle != null)
            {
                return;
            }

            _panelTexture = new Texture2D(1, 1, TextureFormat.RGBA32, false)
            {
                name = "LivingLandscapeHudBacking",
                hideFlags = HideFlags.HideAndDontSave
            };
            _panelTexture.SetPixel(0, 0, new Color(0.018f, 0.024f, 0.035f, 0.78f));
            _panelTexture.Apply();

            _panelStyle = new GUIStyle();
            _panelStyle.normal.background = _panelTexture;

            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft
            };
            _titleStyle.normal.textColor = new Color(0.97f, 0.92f, 0.82f, 1f);

            _statsStyle = new GUIStyle(GUI.skin.label)
            {
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft
            };
            _statsStyle.normal.textColor = new Color(1f, 0.46f, 0.36f, 1f);

            _noteStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft
            };
            _noteStyle.normal.textColor = new Color(0.80f, 0.84f, 0.86f, 0.9f);

            _hintStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft
            };
            _hintStyle.normal.textColor = new Color(0.78f, 0.82f, 0.84f, 0.88f);
        }
    }
}
