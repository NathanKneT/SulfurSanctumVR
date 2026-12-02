using UnityEngine;
using Valve.VR;

namespace SulfurVR.VR
{
    // Tracked device poses straight from OpenVR. The XR plugin already initialised OpenVR in this process, so the
    // C# bindings reach the same context without a second init. GetLastPoses returns the poses of the frame being
    // rendered (the plugin's WaitGetPoses), which is what the eyes use.
    internal static class OpenVRPoses
    {
        private static readonly TrackedDevicePose_t[] render = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        private static readonly TrackedDevicePose_t[] game = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        private static int lastFrame = -1;

        public static bool Refresh()
        {
            if (lastFrame == Time.frameCount) return true;
            var comp = OpenVR.Compositor;
            if (comp == null) return false;
            if (comp.GetLastPoses(render, game) != EVRCompositorError.None) return false;
            lastFrame = Time.frameCount;
            return true;
        }

        public static bool Get(uint index, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero; rot = Quaternion.identity;
            if (index >= OpenVR.k_unMaxTrackedDeviceCount || !Refresh()) return false;
            var p = render[index];
            if (!p.bPoseIsValid) return false;
            ToUnity(p.mDeviceToAbsoluteTracking, out pos, out rot);
            return true;
        }

        /// <summary>The device's own velocity (m/s) and angular velocity (rad/s) in that same pose, tracking space, Unity
        /// axes (OpenVR is right-handed: z flips for a velocity, x and y for an angular velocity).</summary>
        public static bool GetVelocity(uint index, out Vector3 velocity, out Vector3 angular)
        {
            velocity = angular = Vector3.zero;
            if (index >= OpenVR.k_unMaxTrackedDeviceCount || !Refresh()) return false;
            var p = render[index];
            if (!p.bPoseIsValid) return false;
            velocity = new Vector3(p.vVelocity.v0, p.vVelocity.v1, -p.vVelocity.v2);
            angular = new Vector3(-p.vAngularVelocity.v0, -p.vAngularVelocity.v1, p.vAngularVelocity.v2);
            return true;
        }

        public static bool Head(out Vector3 pos, out Quaternion rot) => Get(OpenVR.k_unTrackedDeviceIndex_Hmd, out pos, out rot);

        /// <summary>OpenVR (right-handed) pose matrix to Unity (left-handed) position and rotation.</summary>
        public static void ToUnity(HmdMatrix34_t p, out Vector3 pos, out Quaternion rot)
        {
            pos = new Vector3(p.m3, p.m7, -p.m11);
            Vector3 fwd = new Vector3(-p.m2, -p.m6, p.m10);
            Vector3 up = new Vector3(p.m1, p.m5, -p.m9);
            rot = fwd.sqrMagnitude > 0 && up.sqrMagnitude > 0 ? Quaternion.LookRotation(fwd, up) : Quaternion.identity;
        }
    }
}
