using System;
using System.Globalization;
using System.Reflection;
using PerfectRandom.Sulfur.Core;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace SulfurVR.VR
{
    internal enum SpectatorFormat { Landscape, Portrait, PortraitTurned }

    // Smooth, zero-roll desktop spectator camera for recording and streaming (F8, VR Options > Spectator, [Spectator]).
    //
    // Unlike Unity's default left-eye mirror (narrow cropped FOV, shaky head roll/jitter, comfort vignette baked in),
    // this draws a clean monoscopic URP camera directly to the desktop window at native resolution:
    // - wide configurable FOV (default 76 deg vertical ~= 108 deg horizontal in 16:9) so both hands, dual pistols,
    //   the rosary wheel and the wrist amulet stay clearly in frame;
    // - critically-damped spring smoothing with a 1 Hz feed-forward velocity predictor on head yaw and pitch (in the
    //   body's yaw frame, so stick snap/smooth turns respond at once while head micro-tremor vanishes) and 0 deg roll;
    // - comfort vignette (and optionally edge hit/charm overlays) hidden only during the spectator pass so the player
    //   keeps full VR comfort in the headset while OBS captures a clean frame;
    // - Landscape (16:9), Portrait (9:16), and PortraitTurned (9:16 sideways to use all 1920x1080 pixels for Shorts).
    // Off by default: zero GPU cost when not recording or streaming.
    [DefaultExecutionOrder(10050)]
    internal sealed class SpectatorView : MonoBehaviour
    {
        internal const float TiltMin = -14f, TiltMax = 10f;
        private const string CommandUsage = "spectator [on|off|toggle|fov <deg>|smooth <sec>|tilt <deg>|format landscape|portrait|portraitturned|vignette hide|show]";

        public static SpectatorView Instance { get; private set; }
        public static bool On { get; private set; }
        public static Camera Camera { get; private set; }
        internal static Camera ClearCamera { get; private set; }

        private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo RendererIndexField = typeof(UniversalAdditionalCameraData).GetField("m_RendererIndex", Any);

        private GameObject root;
        private UniversalAdditionalCameraData specData;
        private Camera syncedFrom;

        // Smoothed head direction (degrees) in the anchor's yaw frame, plus feed-forward angular velocity.
        private float yaw, pitch, yawVel, pitchVel;
        private float lastAimYaw, lastAimPitch, rateYaw, ratePitch, rateYaw2, ratePitch2;
        private Vector3 smoothPos;
        private bool settled;
        private bool wasCinema;
        private int steppedFrame = -1;
        private int lastWinW, lastWinH;
        private SpectatorFormat lastFormat;
        private float lastFov = -1f;
        private bool deviceViewWarned;
        private Key cachedKey = Key.None;
        private string cachedKeyName;

        private void Awake()
        {
            Instance = this;
            Application.onBeforeRender += OnBeforeRender;
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
            RenderPipelineManager.endCameraRendering += OnEndCamera;
            Dev.DevCommands.Register("spectator", Command);
        }

        private void Start()
        {
            if (XRBoot.Active && VRConfig.SpectatorEnabled.Value) Switch(true, "config");
        }

        private void OnDestroy()
        {
            Application.onBeforeRender -= OnBeforeRender;
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            RenderPipelineManager.endCameraRendering -= OnEndCamera;
            if (On) Switch(false, "destroy");
            Camera = null;
            ClearCamera = null;
            if (root != null) Destroy(root);
        }

        private void Update()
        {
            if (!XRBoot.Active) return;
            PollHotkey();
        }

        private void OnBeforeRender()
        {
            if (!XRBoot.Active || !On || Camera == null) return;
            SyncSourceCamera();
            if (steppedFrame != Time.frameCount)
            {
                steppedFrame = Time.frameCount;
                Step(Mathf.Clamp(Time.unscaledDeltaTime, 1e-4f, 0.1f));
            }
            ApplyPose();
        }

        private void PollHotkey()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            string name = VRConfig.SpectatorKey.Value;
            if (name != cachedKeyName)
            {
                cachedKeyName = name;
                cachedKey = !string.IsNullOrEmpty(name) && Enum.TryParse(name, true, out Key k) ? k : Key.None;
            }
            if (cachedKey != Key.None && kb[cachedKey].wasPressedThisFrame)
                Switch(!On, "hotkey " + cachedKey);
        }

        public void Switch(bool on, string why)
        {
            if (!XRBoot.Active) on = false;
            if (on == On) return;
            if (on)
            {
                EnsureCameras();
                On = true;
                settled = false;
                steppedFrame = -1;
                lastWinW = lastWinH = 0;
                lastFov = -1f;
                syncedFrom = null;
                Camera.enabled = true;
                SetDeviceView(false);
                SyncSourceCamera();
                UpdateViewport();
                Step(0.016f);
                ApplyPose();
                Plugin.Log.LogInfo($"Spectator view ON ({why}): {VRConfig.SpectatorFormat.Value}, FOV {VRConfig.SpectatorFov.Value:0} deg, smooth {VRConfig.SpectatorSmoothing.Value:0.00} s, tilt {VRConfig.SpectatorTilt.Value:0.#} deg.");
            }
            else
            {
                On = false;
                if (Camera != null) Camera.enabled = false;
                if (ClearCamera != null) ClearCamera.enabled = false;
                SetDeviceView(true);
                Plugin.Log.LogInfo($"Spectator view OFF ({why}): headset mirror restored.");
            }
        }

        private void SetDeviceView(bool show)
        {
            try { XRSettings.showDeviceView = show; }
            catch (Exception e)
            {
                if (!deviceViewWarned)
                {
                    deviceViewWarned = true;
                    Plugin.Log.LogWarning("Spectator view: could not toggle XRSettings.showDeviceView: " + e.Message);
                }
            }
        }

        private void EnsureCameras()
        {
            if (root != null) return;
            root = new GameObject("SulfurVR Spectator Root");
            DontDestroyOnLoad(root);

            var clearGo = new GameObject("SulfurVR Spectator Bars");
            clearGo.transform.SetParent(root.transform, false);
            ClearCamera = clearGo.AddComponent<Camera>();
            ClearCamera.targetTexture = null;
            ClearCamera.targetDisplay = 0;
            ClearCamera.clearFlags = CameraClearFlags.SolidColor;
            ClearCamera.backgroundColor = Color.black;
            ClearCamera.cullingMask = 0;
            ClearCamera.depth = 199f;
            ClearCamera.nearClipPlane = 0.1f;
            ClearCamera.farClipPlane = 1f;
            ClearCamera.allowHDR = false;
            ClearCamera.allowMSAA = false;
            ClearCamera.useOcclusionCulling = false;
            var clearData = clearGo.AddComponent<UniversalAdditionalCameraData>();
            clearData.allowXRRendering = false;
            clearData.renderPostProcessing = false;
            clearData.renderShadows = false;
            XRDevice.DisableAutoXRCameraTracking(ClearCamera, true);
            ClearCamera.enabled = false;

            var camGo = new GameObject("SulfurVR Spectator Camera");
            camGo.transform.SetParent(root.transform, false);
            Camera = camGo.AddComponent<Camera>();
            Camera.targetTexture = null;
            Camera.targetDisplay = 0;
            Camera.depth = 200f;
            Camera.nearClipPlane = 0.03f;
            Camera.farClipPlane = 1000f;
            Camera.useOcclusionCulling = false;
            specData = camGo.AddComponent<UniversalAdditionalCameraData>();
            specData.allowXRRendering = false;
            XRDevice.DisableAutoXRCameraTracking(Camera, true);
            Camera.enabled = false;
        }

        // Mirror the active VR camera's URP pipeline settings, culling mask and sky/background.
        private void SyncSourceCamera()
        {
            if (Camera == null) return;
            Camera src = HeadRig.RenderCamera;
            if (src == null || src == Camera || src == ClearCamera) return;

            Camera.cullingMask = src.cullingMask | (1 << UI.VRUI.PanelLayer);
            Camera.clearFlags = src.clearFlags;
            Camera.backgroundColor = src.backgroundColor;
            Camera.nearClipPlane = 0.03f;
            Camera.farClipPlane = Mathf.Max(src.farClipPlane, 100f);

            if (src == syncedFrom) return;
            syncedFrom = src;
            Camera.allowHDR = src.allowHDR;
            Camera.allowMSAA = src.allowMSAA;

            var srcData = src.GetComponent<UniversalAdditionalCameraData>();
            if (srcData != null && specData != null)
            {
                specData.renderPostProcessing = srcData.renderPostProcessing;
                specData.renderShadows = srcData.renderShadows;
                specData.antialiasing = srcData.antialiasing;
                specData.antialiasingQuality = srcData.antialiasingQuality;
                specData.volumeLayerMask = srcData.volumeLayerMask;
                specData.volumeTrigger = srcData.volumeTrigger;
                if (RendererIndexField != null)
                {
                    try
                    {
                        int idx = (int)RendererIndexField.GetValue(srcData);
                        specData.SetRenderer(idx);
                    }
                    catch (Exception) { }
                }
            }
        }

        private void UpdateViewport()
        {
            if (Camera == null) return;
            int w = Screen.width, h = Screen.height;
            var format = VRConfig.SpectatorFormat.Value;
            float fov = Mathf.Clamp(VRConfig.SpectatorFov.Value, 45f, 100f);
            if (w == lastWinW && h == lastWinH && format == lastFormat && Mathf.Approximately(fov, lastFov)) return;
            lastWinW = w;
            lastWinH = h;
            lastFormat = format;
            lastFov = fov;
            if (w < 16 || h < 16) return;

            bool turned = format == SpectatorFormat.PortraitTurned;
            // Aspect in the camera's own frame: Landscape 16:9, Portrait 9:16, PortraitTurned 16:9 sideways in window.
            float targetAspect = format == SpectatorFormat.Portrait ? 9f / 16f : 16f / 9f;
            float winAspect = (float)w / h;
            Rect rect;
            if (winAspect > targetAspect + 1e-3f)
            {
                float rw = targetAspect / winAspect;
                rect = new Rect((1f - rw) * 0.5f, 0f, rw, 1f);
            }
            else if (winAspect < targetAspect - 1e-3f)
            {
                float rh = winAspect / targetAspect;
                rect = new Rect(0f, (1f - rh) * 0.5f, 1f, rh);
            }
            else
            {
                rect = new Rect(0f, 0f, 1f, 1f);
            }
            Camera.rect = rect;
            Camera.aspect = targetAspect;
            // For Portrait / PortraitTurned, convert the configured 16:9 vertical FOV so the vertical framing matches
            // cleanly: Portrait uses the narrower horizontal span as width, PortraitTurned rotates 90 deg so the
            // camera's vertical axis IS the portrait's narrow horizontal axis.
            if (turned)
            {
                // PortraitTurned: the camera's vertical axis spans the 9/16 narrow width; preserve natural vertical FOV
                // along the tall (16) axis, so camera.fieldOfView (the 9 axis) = 2 * atan(tan(fov/2) * 9/16).
                float halfTall = Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad);
                Camera.fieldOfView = 2f * Mathf.Atan(halfTall * (9f / 16f)) * Mathf.Rad2Deg;
            }
            else
            {
                Camera.fieldOfView = fov;
            }
            if (ClearCamera != null)
                ClearCamera.enabled = rect.width < 0.999f || rect.height < 0.999f;
        }

        private void Step(float dt)
        {
            UpdateViewport();
            if (!HeadRig.HasPose) return;

            bool cinema = Cinema.Active;
            Vector3 targetPos = HeadRig.HeadWorldPosition;
            Quaternion anchorYaw = HeadRig.AnchorYaw;
            Quaternion localHead = Quaternion.Inverse(anchorYaw) * HeadRig.HeadWorldRotation;

            Vector3 fwd = localHead * Vector3.forward;
            Vector3 flat = new Vector3(fwd.x, 0f, fwd.z);
            float aimYaw = flat.sqrMagnitude > 1e-6f ? Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg : lastAimYaw;
            float aimPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(-fwd.y, -1f, 1f)) * Mathf.Rad2Deg - VRConfig.SpectatorTilt.Value, -82f, 82f);

            float fade = ViewOverlays.Instance != null ? ViewOverlays.Instance.GameFade : 0f;
            bool jumped = settled && (targetPos - smoothPos).sqrMagnitude > 0.6f * 0.6f;
            bool restart = !settled || cinema != wasCinema || fade > 0.98f || jumped;
            wasCinema = cinema;

            float smooth = Mathf.Clamp(VRConfig.SpectatorSmoothing.Value, 0f, 0.8f);
            if (restart || smooth < 0.005f)
            {
                yaw = aimYaw;
                pitch = aimPitch;
                yawVel = pitchVel = 0f;
                rateYaw = ratePitch = rateYaw2 = ratePitch2 = 0f;
                smoothPos = targetPos;
                settled = true;
            }
            else
            {
                // 1 Hz double low-pass angular velocity feed-forward (keeps fast head turns responsive, removes tremor).
                float k = 1f - Mathf.Exp(-dt * 2f * Mathf.PI);
                rateYaw += (Mathf.DeltaAngle(lastAimYaw, aimYaw) / dt - rateYaw) * k;
                ratePitch += ((aimPitch - lastAimPitch) / dt - ratePitch) * k;
                rateYaw2 += (rateYaw - rateYaw2) * k;
                ratePitch2 += (ratePitch - ratePitch2) * k;

                float half = 0.5f * smooth;
                SpringAngle(ref yaw, ref yawVel, aimYaw + rateYaw2 * half, half, dt);
                Spring(ref pitch, ref pitchVel, Mathf.Clamp(aimPitch + ratePitch2 * half, -85f, 85f), half, dt);
                yawVel = Mathf.Clamp(yawVel, -720f, 720f);
                pitchVel = Mathf.Clamp(pitchVel, -720f, 720f);

                // Light positional smoothing (25% of rotational smoothing) softens micro-sway without hand parallax lag.
                float posTau = Mathf.Max(0.02f, smooth * 0.25f);
                smoothPos = Vector3.Lerp(smoothPos, targetPos, 1f - Mathf.Exp(-dt / posTau));
            }

            lastAimYaw = aimYaw;
            lastAimPitch = aimPitch;
        }

        private void ApplyPose()
        {
            if (Camera == null || !HeadRig.HasPose || !settled) return;
            // Level horizon (roll = 0), rotating instantaneously with body turns (AnchorYaw) and smoothly with head.
            Quaternion rot = HeadRig.AnchorYaw * Quaternion.Euler(pitch, yaw, 0f);
            if (VRConfig.SpectatorFormat.Value == SpectatorFormat.PortraitTurned)
                rot *= Quaternion.Euler(0f, 0f, 90f);
            Camera.transform.SetPositionAndRotation(smoothPos, rot);
        }

        private static void Spring(ref float x, ref float v, float target, float tau, float dt)
        {
            float w = 2f / Mathf.Max(tau, 1e-3f);
            float dx = x - target;
            float e = Mathf.Exp(-w * dt);
            float vNew = (v + w * dx) * e;
            x = target + (dx + (v + w * dx) * dt) * e;
            v = vNew - w * (dx + (v + w * dx) * dt) * e;
        }

        private static void SpringAngle(ref float x, ref float v, float target, float tau, float dt)
        {
            float diff = Mathf.DeltaAngle(target, x);
            float tmp = target + diff;
            Spring(ref tmp, ref v, target, tau, dt);
            x = Mathf.Repeat(tmp + 180f, 360f) - 180f;
        }

        // Hide comfort vignette / edge rings only for the spectator camera pass, never touching the headset's eyes.
        private void OnBeginCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (!On || cam != Camera) return;
            Hands.HandRig.SpectatorPass(true);
            if (VRConfig.SpectatorHideVignette.Value || CleanFrame.On)
                ViewOverlays.Instance?.SetSpectatorPass(true, CleanFrame.On);
        }

        private void OnEndCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (cam != Camera) return;
            Hands.HandRig.SpectatorPass(false);
            ViewOverlays.Instance?.SetSpectatorPass(false, false);
        }

        private string Command(string[] a)
        {
            if (a.Length == 0)
                return $"spectator {(On ? "on" : "off")}, format {VRConfig.SpectatorFormat.Value}, fov {VRConfig.SpectatorFov.Value:0.#}, " +
                       $"smooth {VRConfig.SpectatorSmoothing.Value:0.00} s, tilt {VRConfig.SpectatorTilt.Value:0.#}, hideVignette {VRConfig.SpectatorHideVignette.Value}, " +
                       $"deviceView {XRSettings.showDeviceView}, cam {(Camera != null && Camera.enabled ? $"{Camera.pixelWidth}x{Camera.pixelHeight}" : "off")}";
            string sub = a[0].ToLowerInvariant();
            switch (sub)
            {
                case "on": Switch(true, "devcmd"); return "spectator on";
                case "off": Switch(false, "devcmd"); return "spectator off";
                case "toggle": Switch(!On, "devcmd"); return "spectator " + (On ? "on" : "off");
                case "fov":
                    VRConfig.SpectatorFov.Value = Mathf.Clamp(ParseFloat(RequireArg(a), "fov"), 45f, 100f);
                    UpdateViewport();
                    return $"spectator fov {VRConfig.SpectatorFov.Value:0.#}";
                case "smooth":
                    VRConfig.SpectatorSmoothing.Value = Mathf.Clamp(ParseFloat(RequireArg(a), "smooth"), 0f, 0.8f);
                    return $"spectator smooth {VRConfig.SpectatorSmoothing.Value:0.00} s";
                case "tilt":
                    VRConfig.SpectatorTilt.Value = Mathf.Clamp(ParseFloat(RequireArg(a), "tilt"), TiltMin, TiltMax);
                    return $"spectator tilt {VRConfig.SpectatorTilt.Value:0.#}";
                case "format":
                    string fmtArg = RequireArg(a);
                    if (!Enum.TryParse(fmtArg, true, out SpectatorFormat fmt) || !Enum.IsDefined(typeof(SpectatorFormat), fmt))
                        throw new Exception(CommandUsage);
                    VRConfig.SpectatorFormat.Value = fmt;
                    UpdateViewport();
                    return $"spectator format {VRConfig.SpectatorFormat.Value}";
                case "vignette":
                    string vigArg = RequireArg(a).ToLowerInvariant();
                    if (vigArg == "hide" || vigArg == "off") VRConfig.SpectatorHideVignette.Value = true;
                    else if (vigArg == "show" || vigArg == "on") VRConfig.SpectatorHideVignette.Value = false;
                    else throw new Exception(CommandUsage);
                    return $"spectator hideVignette {VRConfig.SpectatorHideVignette.Value}";
                default:
                    throw new Exception(CommandUsage);
            }
        }

        private static string RequireArg(string[] a)
        {
            if (a.Length < 2) throw new Exception(CommandUsage);
            return a[1];
        }

        private static float ParseFloat(string s, string name)
        {
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                throw new Exception($"invalid {name} '{s}': {CommandUsage}");
            return value;
        }
    }
}
