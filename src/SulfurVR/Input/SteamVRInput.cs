using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using UnityEngine;
using Valve.VR;

namespace SulfurVR.Input
{
    // SteamVR Input through IVRInput (actions in bindings/actions.json, installed to StreamingAssets\SteamVR, where the
    // OpenVR XR plugin already registered the manifest). Read once per frame.
    internal static class SteamVRInput
    {
        public struct Button
        {
            public bool Down, Pressed, Released;
        }

        public struct HandPose
        {
            public bool Valid;
            public Vector3 Position;       // tracking space, Unity axes
            public Quaternion Rotation;
            // The device's own velocity and angular velocity in the same pose (m/s, rad/s, tracking space), when the
            // driver gives them: thrown items use them (Hands/Throwing).
            public bool HasVelocity;
            public Vector3 Velocity, AngularVelocity;
        }

        public static bool Ready { get; private set; }
        public static Vector2 Move, Turn;
        public static float Fire, Aim, SqueezeLeft, SqueezeRight;
        public static Button Interact, Reload, Jump, Crouch, Inventory, Drop, Wheel, Sprint, Menu, Recenter, ClickLeft, ClickRight, GripLeft, GripRight;
        public static HandPose LeftHand, RightHand;
        // Finger curls from SteamVR's skeletal summary (thumb, index, middle, ring, little; 0 open, 1 closed), when the
        // controller reports them (PS VR2 Sense, Index, Touch...).
        public static readonly float[] CurlLeft = new float[5], CurlRight = new float[5];
        public static bool SkeletalLeft, SkeletalRight;

        // Where SteamVR puts the player's real hand around the controller (its hand skeleton, with the controller):
        // the wrist and the hand's frame (f to the middle knuckle, n out of the back of the hand), tracking space.
        public struct HandFrame
        {
            public bool Valid;
            public Vector3 Wrist, F, N;
            public float Length;
        }
        public static HandFrame SkelFrameLeft, SkelFrameRight;
        /// <summary>SteamVR's dashboard (the system menu) is open over the game.</summary>
        public static bool DashboardOpen { get; private set; }
        private static HandPose lastLeft, lastRight;
        // The hand skeleton relative to the controller (wrist, f, n in its raw pose frame), smoothed: the skeleton's own
        // knuckles move with the finger sensors, which made the hands shake (second headset test).
        private struct LocalFrame { public bool Valid; public Vector3 Wrist, F, N; public float Length; }
        private static LocalFrame localLeft, localRight;
        private static readonly float[] rawCurlLeft = new float[5], rawCurlRight = new float[5];
        private static readonly VRBoneTransform_t[] boneBuf = new VRBoneTransform_t[31];
        private static bool loggedSkelLeft, loggedSkelRight;

        private static ulong set;
        private static ulong aMove, aTurn, aFire, aAim, aInteract, aReload, aJump, aCrouch, aInventory, aDrop, aWheel, aSprint,
            aMenu, aRecenter, aClickLeft, aClickRight, aPoseLeft, aPoseRight, aHapticLeft, aHapticRight, aSqueezeLeft, aSqueezeRight, aGripLeft, aGripRight;
        public static ulong SkeletonLeft, SkeletonRight;

        private static readonly VRActiveActionSet_t[] sets = new VRActiveActionSet_t[1];
        private static readonly uint DigitalSize = (uint)Marshal.SizeOf<InputDigitalActionData_t>();
        private static readonly uint AnalogSize = (uint)Marshal.SizeOf<InputAnalogActionData_t>();
        private static readonly uint PoseSize = (uint)Marshal.SizeOf<InputPoseActionData_t>();
        private static readonly uint SetSize = (uint)Marshal.SizeOf<VRActiveActionSet_t>();
        private static int failures;

        public static void TryInit()
        {
            if (Ready) return;
            var input = OpenVR.Input;
            if (input == null) { Warn("no IVRInput"); return; }

            set = Handle("/actions/main", true);
            if (set == 0)
            {
                // The XR plugin did not register our manifest (older settings file?): register it ourselves.
                string manifest = Path.Combine(Application.streamingAssetsPath, "SteamVR", "actions.json");
                var err = input.SetActionManifestPath(manifest);
                if (err != EVRInputError.None) { Warn("SetActionManifestPath: " + err); return; }
                set = Handle("/actions/main", true);
            }
            aMove = Act("in/move"); aTurn = Act("in/turn"); aFire = Act("in/fire"); aAim = Act("in/aim");
            aInteract = Act("in/interact"); aReload = Act("in/reload"); aJump = Act("in/jump"); aCrouch = Act("in/crouch");
            aInventory = Act("in/inventory"); aDrop = Act("in/drop"); aWheel = Act("in/weaponwheel"); aSprint = Act("in/sprint");
            aMenu = Act("in/menu"); aRecenter = Act("in/recenter"); aClickLeft = Act("in/clickleft"); aClickRight = Act("in/clickright");
            aPoseLeft = Act("in/poseleft"); aPoseRight = Act("in/poseright");
            aSqueezeLeft = Act("in/squeezeleft"); aSqueezeRight = Act("in/squeezeright");
            aGripLeft = Act("in/gripleft"); aGripRight = Act("in/gripright");
            SkeletonLeft = Act("in/skeletonleft"); SkeletonRight = Act("in/skeletonright");
            aHapticLeft = Act("out/hapticleft"); aHapticRight = Act("out/hapticright");
            sets[0].ulActionSet = set;
            Ready = set != 0 && aMove != 0 && aFire != 0;
            Plugin.Log.LogInfo(Ready ? "SteamVR Input ready." : "SteamVR Input: action handles missing.");
        }

        private static ulong Act(string name) => Handle("/actions/main/" + name, false);

        private static ulong Handle(string name, bool isSet)
        {
            ulong h = 0;
            var err = isSet ? OpenVR.Input.GetActionSetHandle(name, ref h) : OpenVR.Input.GetActionHandle(name, ref h);
            if (err != EVRInputError.None) { Warn($"{name}: {err}"); return 0; }
            return h;
        }

        private static void Warn(string msg)
        {
            if (failures++ < 20) Plugin.Log.LogWarning("SteamVR Input: " + msg);
        }

        public static void Update()
        {
            ReadDashboard();
            if (!Ready) { TryInit(); if (!Ready) return; }
            var input = OpenVR.Input;
            if (input.UpdateActionState(sets, SetSize) != EVRInputError.None) return;

            Move = Vec2(aMove); Turn = Vec2(aTurn);
            Fire = Vec1(aFire); Aim = Vec1(aAim);
            SqueezeLeft = Vec1(aSqueezeLeft); SqueezeRight = Vec1(aSqueezeRight);
            Interact = Digital(aInteract); Reload = Digital(aReload); Jump = Digital(aJump); Crouch = Digital(aCrouch);
            Inventory = Digital(aInventory); Drop = Digital(aDrop); Wheel = Digital(aWheel); Sprint = Digital(aSprint);
            Menu = Digital(aMenu); Recenter = Digital(aRecenter); ClickLeft = Digital(aClickLeft); ClickRight = Digital(aClickRight);
            GripLeft = Digital(aGripLeft); GripRight = Digital(aGripRight);

            var universe = OpenVR.Compositor != null ? OpenVR.Compositor.GetTrackingSpace() : ETrackingUniverseOrigin.TrackingUniverseStanding;
            // A controller without a pose this frame (SteamVR's menu open, tracking lost) keeps its last one, so the
            // hands and the weapon stay where they were instead of snapping to the head.
            // The controllers' raw poses (what the bindings ask for) come from the same pose set as the head, the
            // one the frame is rendered with: read through SteamVR Input they came from another moment, and one frame
            // in twenty repeated the previous pose, so the hands shook against the view (third headset test).
            var left = Reach(Device(ETrackedControllerRole.LeftHand, aPoseLeft, universe), true, ref farLeftSince);
            var right = Reach(Device(ETrackedControllerRole.RightHand, aPoseRight, universe), false, ref farRightSince);
            LeftHeld = !left.Valid; RightHeld = !right.Valid;
            LeftHand = Hold(left, ref lastLeft);
            RightHand = Hold(right, ref lastRight);
            SkeletalLeft = Summary(SkeletonLeft, rawCurlLeft);
            SkeletalRight = Summary(SkeletonRight, rawCurlRight);
            float k = 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 1e-4f) / 0.05f);
            for (int i = 0; i < 5; i++)
            {
                if (SkeletalLeft) CurlLeft[i] += (rawCurlLeft[i] - CurlLeft[i]) * k;
                if (SkeletalRight) CurlRight[i] += (rawCurlRight[i] - CurlRight[i]) * k;
            }
            SkelFrameLeft = Skeleton(SkeletonLeft, true, universe, LeftHand, ref loggedSkelLeft, ref localLeft);
            SkelFrameRight = Skeleton(SkeletonRight, false, universe, RightHand, ref loggedSkelRight, ref localRight);
        }

        private static HandPose Device(ETrackedControllerRole role, ulong action, ETrackingUniverseOrigin universe)
        {
            var sys = OpenVR.System;
            if (sys != null)
            {
                uint index = sys.GetTrackedDeviceIndexForControllerRole(role);
                if (index != OpenVR.k_unTrackedDeviceIndexInvalid && VR.OpenVRPoses.Get(index, out var p, out var r))
                {
                    bool hv = VR.OpenVRPoses.GetVelocity(index, out var v, out var w);
                    return new HandPose { Valid = true, Position = p, Rotation = r, HasVelocity = hv, Velocity = v, AngularVelocity = w };
                }
            }
            return Pose(action, universe);
        }

        // A controller pose farther from the head than any arm reaches is a tracking glitch: when a lost PS VR2 Sense
        // controller is found again the driver can report a "Jump", and for one frame the left hand was 4.3 m away
        // (headset test, 2026-12-01). Such a pose is ignored (the hand keeps its last one) for up to ReachHold; a
        // controller that stays that far for longer really is far (put down, handed over) and is followed again.
        private const float MaxReach = 1.5f, ReachHold = 0.3f;
        private static float farLeftSince = -1f, farRightSince = -1f;
        private static int reachLogs;
        /// <summary>This frame's pose was not fresh (lost or ignored): the hand keeps its last one.</summary>
        public static bool LeftHeld, RightHeld;

        private static HandPose Reach(HandPose now, bool left, ref float farSince)
        {
            if (!now.Valid || !VR.OpenVRPoses.Head(out var head, out _) || (now.Position - head).sqrMagnitude <= MaxReach * MaxReach)
            {
                farSince = -1f;
                return now;
            }
            if (farSince < 0f)
            {
                farSince = Time.unscaledTime;
                if (reachLogs++ < 20)
                    Plugin.Log.LogInfo($"[track] {(left ? "left" : "right")} controller {Vector3.Distance(now.Position, head):0.0} m from the head: ignored as a tracking glitch for up to {ReachHold:0.0} s.");
            }
            if (Time.unscaledTime - farSince >= ReachHold) return now;
            now.Valid = false;
            return now;
        }

        private static HandPose Hold(HandPose now, ref HandPose last)
        {
            if (now.Valid) { last = now; return now; }
            last.HasVelocity = false; // held still where it was lost
            return last;
        }

        private static void ReadDashboard()
        {
            try { DashboardOpen = OpenVR.Overlay != null && OpenVR.Overlay.IsDashboardVisible(); }
            catch { DashboardOpen = false; }
        }

        // Bones of SteamVR's hand skeleton: 1 wrist, 7 index knuckle, 12 middle knuckle, 22 little knuckle.
        private static HandFrame Skeleton(ulong action, bool left, ETrackingUniverseOrigin universe, HandPose raw, ref bool logged, ref LocalFrame local)
        {
            HandFrame fresh = SkeletonNow(action, left, universe, raw, ref logged);
            if (raw.Valid && fresh.Valid)
            {
                // In the controller's frame (the skeleton's model space: its root is the raw pose), then smoothed.
                Vector3 w = fresh.Wrist, f = fresh.F, n = fresh.N;
                if (!local.Valid) local = new LocalFrame { Valid = true, Wrist = w, F = f, N = n, Length = fresh.Length };
                else
                {
                    float k = 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 1e-4f) / 0.6f);
                    local.Wrist += (w - local.Wrist) * k;
                    local.F = Vector3.Slerp(local.F, f, k).normalized;
                    local.N = Vector3.Slerp(local.N, n, k).normalized;
                    local.Length += (fresh.Length - local.Length) * k;
                }
            }
            if (!local.Valid || !raw.Valid) return default;
            Vector3 lf = local.F, ln = Vector3.ProjectOnPlane(local.N, lf).normalized;
            return new HandFrame
            {
                Valid = true, Wrist = raw.Position + raw.Rotation * local.Wrist,
                F = raw.Rotation * lf, N = raw.Rotation * ln, Length = local.Length
            };
        }

        private static HandFrame SkeletonNow(ulong action, bool left, ETrackingUniverseOrigin universe, HandPose raw, ref bool logged)
        {
            if (action == 0) return default;
            var pd = new InputPoseActionData_t();
            if (OpenVR.Input.GetPoseActionDataForNextFrame(action, universe, ref pd, PoseSize, OpenVR.k_ulInvalidInputValueHandle) != EVRInputError.None
                || !pd.bActive || !pd.pose.bPoseIsValid)
                return default;
            if (OpenVR.Input.GetSkeletalBoneData(action, EVRSkeletalTransformSpace.Model, EVRSkeletalMotionRange.WithController, boneBuf) != EVRInputError.None)
                return default;
            Vector3 P(int i) => new Vector3(boneBuf[i].position.v0, boneBuf[i].position.v1, -boneBuf[i].position.v2);
            Vector3 w = P(1), idx = P(7), mid = P(12), lit = P(22);
            Vector3 f = mid - w;
            float len = f.magnitude;
            if (len < 0.02f || len > 0.3f) return default;
            f /= len;
            Vector3 s = (idx - lit).normalized;
            Vector3 n = (left ? Vector3.Cross(f, s) : Vector3.Cross(s, f)).normalized;
            var frame = new HandFrame { Valid = true, Wrist = w, F = f, N = n, Length = len };
            if (!logged)
            {
                logged = true;
                Plugin.Log.LogInfo($"SteamVR hand skeleton ({(left ? "left" : "right")}), in its model space: wrist {w:F3}, " +
                                   $"to knuckles {f:F2}, back of hand {n:F2}, length {len:0.000} m.");
            }
            return frame;
        }

        private static bool Summary(ulong action, float[] curls)
        {
            if (action == 0) return false;
            var d = new VRSkeletalSummaryData_t();
            if (OpenVR.Input.GetSkeletalSummaryData(action, EVRSummaryType.FromDevice, ref d) != EVRInputError.None) return false;
            curls[0] = d.flFingerCurl0; curls[1] = d.flFingerCurl1; curls[2] = d.flFingerCurl2; curls[3] = d.flFingerCurl3; curls[4] = d.flFingerCurl4;
            return true;
        }

        private static Button Digital(ulong action)
        {
            var d = new InputDigitalActionData_t();
            if (action == 0 || OpenVR.Input.GetDigitalActionData(action, ref d, DigitalSize, OpenVR.k_ulInvalidInputValueHandle) != EVRInputError.None || !d.bActive)
                return default;
            return new Button { Down = d.bState, Pressed = d.bState && d.bChanged, Released = !d.bState && d.bChanged };
        }

        private static float Vec1(ulong action)
        {
            var d = new InputAnalogActionData_t();
            if (action == 0 || OpenVR.Input.GetAnalogActionData(action, ref d, AnalogSize, OpenVR.k_ulInvalidInputValueHandle) != EVRInputError.None || !d.bActive)
                return 0f;
            return d.x;
        }

        private static Vector2 Vec2(ulong action)
        {
            var d = new InputAnalogActionData_t();
            if (action == 0 || OpenVR.Input.GetAnalogActionData(action, ref d, AnalogSize, OpenVR.k_ulInvalidInputValueHandle) != EVRInputError.None || !d.bActive)
                return Vector2.zero;
            return new Vector2(d.x, d.y);
        }

        private static HandPose Pose(ulong action, ETrackingUniverseOrigin universe)
        {
            var d = new InputPoseActionData_t();
            if (action == 0 || OpenVR.Input.GetPoseActionDataForNextFrame(action, universe, ref d, PoseSize, OpenVR.k_ulInvalidInputValueHandle) != EVRInputError.None
                || !d.bActive || !d.pose.bPoseIsValid)
                return default;
            VR.OpenVRPoses.ToUnity(d.pose.mDeviceToAbsoluteTracking, out var p, out var r);
            var v = new Vector3(d.pose.vVelocity.v0, d.pose.vVelocity.v1, -d.pose.vVelocity.v2);
            var w = new Vector3(-d.pose.vAngularVelocity.v0, -d.pose.vAngularVelocity.v1, d.pose.vAngularVelocity.v2);
            return new HandPose { Valid = true, Position = p, Rotation = r, HasVelocity = true, Velocity = v, AngularVelocity = w };
        }

        /// <summary>Test runs ("twohand haptics"): every pulse is logged with its hand and who sent it (the game's rumble,
        /// sent every frame, is logged by VirtualGamepad as one line per stretch instead: log false).</summary>
        internal static bool LogPulses;

        public static void Haptic(bool left, float seconds, float amplitude, float frequency = 160f, bool log = true)
        {
            if (LogPulses && log)
            {
                var m = new System.Diagnostics.StackFrame(1, false).GetMethod();
                Plugin.Log.LogInfo($"[haptic] {(left ? "left" : "right")} hand ({(left == VRConfig.LeftHanded ? "weapon" : "free")} hand): {seconds * 1000f:0} ms, " +
                                   $"{amplitude:0.00} at {frequency:0} Hz, from {(m != null ? m.DeclaringType?.Name + "." + m.Name : "?")}.");
            }
            amplitude *= VRConfig.HapticsScale; // the "Vibration" setting
            if (!Ready || amplitude <= 0f) return;
            OpenVR.Input.TriggerHapticVibrationAction(left ? aHapticLeft : aHapticRight, 0f, seconds, frequency, Mathf.Clamp01(amplitude), OpenVR.k_ulInvalidInputValueHandle);
        }
    }
}
