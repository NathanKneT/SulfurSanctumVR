using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;

namespace SulfurVR.VR
{
    // Puts the headset pose on the camera the game renders with.
    //
    // Player camera (in game): placed every frame from the crouch root (so crouching still lowers the view) plus the
    // head offset, ignoring the camera root's head-bob, landing dips, recoil and shake. Only the body yaw of the
    // game's camera controller is kept; its pitch is locked to 0, so the head alone looks up and down. The pose does not
    // stay on the camera for the whole frame: the game's camera shake (EZCameraShake's CameraShaker.Update) puts the
    // camera back on the body every Update, and the head goes back on it in LateUpdate and right before rendering. Code
    // that needs the head during the game's update reads HeadWorldPosition/HeadWorldRotation, or calls
    // RefreshPlayerPose first (the hand rig does, before the game aims). The anchor's place on the ground is the play
    // space kept by BodyFollow (the body follows the real head without moving the view).
    //
    // Any other camera (menu background, cinematics): the head pose is applied just before rendering and undone
    // right after, so the game's own camera animation is untouched.
    [DefaultExecutionOrder(10000)]
    internal sealed class HeadRig : MonoBehaviour
    {
        public static HeadRig Instance { get; private set; }

        // Head pose relative to the calibration pose (recenter), in the body's yaw frame.
        public static Vector3 HeadOffset { get; private set; }
        public static Quaternion HeadRotation { get; private set; } = Quaternion.identity;
        public static bool HasPose { get; private set; }
        private Vector3 standLocal; // the standing eye point, in the player's own frame

        // Test hooks: the null headset never moves. TestPos is added to the head offset (dev command "headpos").
        public static float TestYaw, TestPitch;
        public static Vector3 TestPos;

        private bool calibrated;
        private Vector3 calPos;
        private Quaternion calYawInv = Quaternion.identity;

        private Player player;
        private Transform crouchRoot;
        private Vector3 restCameraLocal;   // the camera's standing position in the crouch root's frame

        private Camera applied;            // a non-player camera posed for this frame's render
        private Vector3 savedLocalPos;
        private Quaternion savedLocalRot;

        private readonly List<InputDevice> devices = new List<InputDevice>();
        private InputDevice head;
        private bool loggedHead;

        private void Awake()
        {
            Instance = this;
            Application.onBeforeRender += BeforeRender;
            RenderPipelineManager.endContextRendering += RestorePose;
            RenderPipelineManager.beginCameraRendering += Probe;
            Dev.DevCommands.Register("headinfo", a => { probeLeft = 3; return $"target {TargetCamera()?.name}, pose {HasPose}, head {HeadRotation.eulerAngles}"; });
            Dev.DevCommands.Register("recenter", a => { Recenter(); return "recentered"; });
            Dev.DevCommands.Register("turn", a => { Turn(float.Parse(a[0])); return "turned"; });
            Dev.DevCommands.Register("heldhide", ComfortPatches.HeldHideCommand);
            Dev.DevCommands.Register("headfake", a =>
            {
                TestYaw = a.Length > 0 ? float.Parse(a[0]) : 0f;
                TestPitch = a.Length > 1 ? float.Parse(a[1]) : 0f;
                return $"fake head yaw {TestYaw} pitch {TestPitch}";
            });
        }

        private void OnDestroy()
        {
            Application.onBeforeRender -= BeforeRender;
            RenderPipelineManager.endContextRendering -= RestorePose;
            RenderPipelineManager.beginCameraRendering -= Probe;
        }

        public void Recenter() => calibrated = false;

        // Turns the body (snap or smooth turning): the game's camera controller holds the body yaw.
        public static void Turn(float degrees)
        {
            var cc = Instance?.player != null ? Instance.player.playerCamController : null;
            if (cc == null) return;
            cc.SetRotationAngles(0f, cc.GetCurrentYAngle() + degrees);
        }

        private void Update()
        {
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (p != null && p != player) Attach(p);
        }

        private void LateUpdate()
        {
            KeepWeaponPassOff();
            if (!XRBoot.Active) return;
            ReadPose();
            if (PlayerCameraActive() && !Cinema.Active)
            {
                PlacePlayerCamera();
                if (HasPose) BodyFollow.Instance?.AfterPlace();
            }
        }

        // The player object is rebuilt on every level: re-apply the camera changes each time.
        private void Attach(Player p)
        {
            player = p;
            Camera cam = p.playerCamera;
            cam.nearClipPlane = 0.03f;
            // The game draws held weapons in a second pass with its own projection, which is wrong in stereo:
            // draw the weapons layer with the main camera instead. Only that layer: the weapon camera's mask also has
            // 21 RESERVED_1 and 27 RESERVED_3, but the game's weapon pass draws only Weapons and Hands (on 21 are the
            // cutscene cameras' blood sprites).
            int weapons = LayerMask.NameToLayer("Weapons");
            if (weapons >= 0) cam.cullingMask |= 1 << weapons;
            if (p.weaponCamera != null) p.weaponCamera.enabled = false;
            KeepWeaponPassOff(attaching: true);

            // Head alone looks up and down.
            var cc = p.playerCamController;
            cc.upperVerticalLimit = 0f;
            cc.lowerVerticalLimit = 0f;
            cc.SetRotationAngles(0f, cc.GetCurrentYAngle());

            crouchRoot = p.cameraRoot != null && p.cameraRoot.parent != null ? p.cameraRoot.parent : p.transform;
            Vector3 standing = p.cameraRoot.position + p.cameraRoot.rotation * (p.cameraControls.localPosition);
            restCameraLocal = crouchRoot.InverseTransformPoint(standing);
            standLocal = p.transform.InverseTransformPoint(standing);
            Plugin.Log.LogInfo($"VR rig attached to the player (eye {restCameraLocal.y:0.00} m above the {crouchRoot.name}, mask {cam.cullingMask:X}).");
        }

        // The game's weapon pass stays off in VR (it draws held items for one eye with its own projection, and if its
        // culling fails it returns with Weapons and Hands left on the camera's mask). The game turns it back on itself
        // at the end of a flashback (FlashbackManager) and when the straitjacket comes off (ToggleStraitjacket): the
        // setter's patch keeps it off and keeps the game's wish apart (ComfortPatches: the held item hidden or shown as
        // flat); this catches a call the patch would miss, every frame, before rendering too.
        private bool loggedWeaponPass;
        private void KeepWeaponPassOff(bool attaching = false)
        {
            var em = player != null ? player.equipmentManager : null;
            if (em == null || em.weaponRenderingDisabled) return;
            ComfortPatches.ForceWeaponPassOff(em);
            if (attaching) return;
            ComfortPatches.GameShowsHeld(em);
            if (loggedWeaponPass) return;
            loggedWeaponPass = true;
            Plugin.Log.LogInfo("The game turned its weapon pass back on past the setter's patch: kept off in VR. (Logged once.)");
        }

        /// <summary>The camera on the head now (the hand rig places the gun from it before the game aims).</summary>
        public void RefreshPlayerPose()
        {
            if (!XRBoot.Active || !PlayerCameraActive() || Cinema.Active) return;
            ReadPose();
            if (HasPose) PlacePlayerCamera();
        }

        private bool PlayerCameraActive() => player != null && player.playerCamera != null && player.playerCamera.isActiveAndEnabled;

        private void PlacePlayerCamera()
        {
            Transform cam = player.playerCamera.transform;
            // With physical crouching on, the view is the real head only: the game's own crouch, slide and landing
            // height changes are left out (fourth headset test: crouching for real jolted the view down and back up).
            // A crouch from the button lowers the view as in the game.
            bool realHeight = VRConfig.PhysicalCrouch.Value && !Input.VirtualGamepad.CrouchFromButton;
            Vector3 anchor = realHeight ? player.transform.TransformPoint(standLocal) : crouchRoot.TransformPoint(restCameraLocal);
            // Its place on the ground comes from the play space: the body following the head (BodyFollow) never
            // moves the view, only the stick and the game do.
            if (BodyFollow.Instance != null) anchor = BodyFollow.Instance.PlayAnchor(anchor);
            SetAnchor(anchor, Quaternion.Euler(0f, player.cameraControls.eulerAngles.y, 0f));
            cam.position = HeadWorldPosition;
            cam.rotation = HeadWorldRotation;
        }

        // Where the calibrated head sits in the world this frame (the play space: in game it moves with the stick and
        // the game, not with the body following the head), and the body yaw: maps tracking space to the world for the
        // hands and the menu panel.
        public static Vector3 AnchorPosition { get; private set; }
        public static Quaternion AnchorYaw { get; private set; } = Quaternion.identity;
        public static Vector3 HeadWorldPosition { get; private set; }
        public static Quaternion HeadWorldRotation { get; private set; } = Quaternion.identity;
        public static Camera RenderCamera { get; private set; }

        private void SetAnchor(Vector3 pos, Quaternion yaw)
        {
            AnchorPosition = pos;
            AnchorYaw = yaw;
            HeadWorldPosition = pos + yaw * (HeadOffset / Scale);
            HeadWorldRotation = yaw * HeadRotation;
        }

        private static float Scale => Mathf.Max(0.1f, VRConfig.WorldScale.Value);

        /// <summary>A tracked pose (OpenVR tracking space, Unity axes) in the game world.</summary>
        public static void TrackingToWorld(Vector3 p, Quaternion r, out Vector3 wp, out Quaternion wr)
        {
            var self = Instance;
            Quaternion toBody = AnchorYaw * (self != null ? self.calYawInv : Quaternion.identity);
            wp = AnchorPosition + toBody * ((p - (self != null ? self.calPos : Vector3.zero)) / Scale);
            wr = toBody * r;
        }

        private Camera TargetCamera()
        {
            if (Cinema.Active) return Cinema.Theater;
            if (PlayerCameraActive()) return player.playerCamera;
            var gm = StaticInstance<GameManager>.Instance;
            Camera c = gm != null ? gm.currentCamera : null;
            if (c == null || !c.isActiveAndEnabled) c = Camera.main;
            if (c == null || !c.isActiveAndEnabled)
            {
                c = null;
                foreach (var cam in Camera.allCameras)
                {
                    if (cam == SpectatorView.Camera || cam == SpectatorView.ClearCamera) continue;
                    if (cam.targetTexture == null && (c == null || cam.depth > c.depth)) c = cam;
                }
            }
            return c;
        }

        private bool ReadHead(out Vector3 pos, out Quaternion rot)
        {
            if (Dev.SessionReplay.Head(out pos, out rot)) return true; // test runs: a recorded session's head
            // OpenVR first: Unity's XR input devices do not show up with this plugin on Unity 6.
            if (OpenVRPoses.Head(out pos, out rot))
            {
                if (!loggedHead) { loggedHead = true; Plugin.Log.LogInfo("Head pose read from OpenVR."); }
                return true;
            }
            if (!head.isValid)
            {
                InputDevices.GetDevicesWithCharacteristics(InputDeviceCharacteristics.HeadMounted, devices);
                head = devices.Count > 0 ? devices[0] : InputDevices.GetDeviceAtXRNode(XRNode.Head);
                if (head.isValid && !loggedHead)
                {
                    loggedHead = true;
                    Plugin.Log.LogInfo($"Headset device: {head.name} ({head.characteristics}).");
                }
            }
            if (!head.isValid) return false;
            bool ok = (head.TryGetFeatureValue(CommonUsages.centerEyePosition, out pos) && head.TryGetFeatureValue(CommonUsages.centerEyeRotation, out rot))
                   || (head.TryGetFeatureValue(CommonUsages.devicePosition, out pos) && head.TryGetFeatureValue(CommonUsages.deviceRotation, out rot));
            if (!ok) { pos = Vector3.zero; rot = Quaternion.identity; head = default; }
            return ok;
        }

        private void ReadPose()
        {
            bool tracked = ReadHead(out Vector3 pos, out Quaternion rot);
            if (!tracked && TestYaw == 0f && TestPitch == 0f && TestPos == Vector3.zero) { HasPose = false; return; }
            rot = Quaternion.Euler(TestPitch, TestYaw, 0f) * rot;
            bool recentered = false;
            if (!calibrated)
            {
                calPos = pos;
                calYawInv = Quaternion.Inverse(Quaternion.Euler(0f, rot.eulerAngles.y, 0f));
                calibrated = true;
                recentered = true;
            }
            HeadOffset = calYawInv * (pos - calPos) + TestPos;
            HeadRotation = calYawInv * rot;
            HasPose = true;
            if (recentered) BodyFollow.Instance?.Recentered(); // the view goes back onto the body
        }

        // Latest head pose right before rendering (lower latency than LateUpdate).
        private void BeforeRender()
        {
            KeepWeaponPassOff();
            if (!XRBoot.Active) return;
            ReadPose();
            if (!HasPose) return;
            if (PlayerCameraActive() && !Cinema.Active)
            {
                RenderCamera = player.playerCamera;
                PlacePlayerCamera();
                BodyFollow.Instance?.AfterPlace(); // the game's eye, the hitbox and the head-in-a-wall fade
                Hands.HandRig.Instance?.Place(); // the held item hangs under the camera: re-place it after the head moved
                Hands.Scopes.Instance?.Place(); // the scope's camera and lens, or the holo reticle, on the gun as drawn
                UI.BodyHud.Instance?.PlaceCard(); // the weapon card follows the hand and the eye
                UI.VRUI.Instance?.Place();
                ViewOverlays.Instance?.Place();
                return;
            }

            // A camera posed last frame but not drawn (so never put back): put it back before saving its pose again.
            if (applied != null)
            {
                applied.transform.localPosition = savedLocalPos;
                applied.transform.localRotation = savedLocalRot;
                applied = null;
            }

            if (Cinema.Active)
            {
                // The theater: the head moves freely in the room, around a fixed origin.
                RenderCamera = Cinema.Theater;
                SetAnchor(Cinema.Origin, Quaternion.identity);
                Cinema.Theater.transform.SetPositionAndRotation(HeadWorldPosition, HeadWorldRotation);
                UI.VRUI.Instance?.Place();
                ViewOverlays.Instance?.Place();
                return;
            }

            Camera cam = TargetCamera();
            RenderCamera = cam;
            if (cam == null) return;
            Transform t = cam.transform;
            savedLocalPos = t.localPosition;
            savedLocalRot = t.localRotation;
            applied = cam;
            SetAnchor(t.position, Quaternion.Euler(0f, t.eulerAngles.y, 0f));
            t.position = HeadWorldPosition;
            t.rotation = HeadWorldRotation;
            UI.VRUI.Instance?.Place();
            ViewOverlays.Instance?.Place();
        }

        private void RestorePose(ScriptableRenderContext ctx, List<Camera> cameras)
        {
            // Several render contexts can run in a frame: only put the pose back once ours is drawn.
            if (applied == null || !cameras.Contains(applied)) return;
            applied.transform.localPosition = savedLocalPos;
            applied.transform.localRotation = savedLocalRot;
            applied = null;
        }

        // Diagnostics (dev command "headinfo"): the camera as the pipeline starts drawing it.
        private int probeLeft;
        private void Probe(ScriptableRenderContext ctx, Camera cam)
        {
            if (probeLeft <= 0) return;
            probeLeft--;
            Plugin.Log.LogInfo($"[head] render {cam.name}: rot {cam.transform.rotation.eulerAngles} pos {cam.transform.position}, stereo {cam.stereoEnabled}");
        }
    }
}
