using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Unity.XR.OpenVR;
using UnityEngine;
using UnityEngine.XR;

namespace SulfurVR.VR
{
    // Starts VR through Unity's XR SDK with Valve's OpenVR XR plugin (the subsystem manifest, the native
    // XRSDKOpenVR.dll and StreamingAssets\SteamVR\OpenVRSettings.asset are installed into Sulfur_Data).
    // No XR Management settings asset is needed: the loader is created and started directly, and the render
    // pipeline finds the running display subsystem through SubsystemManager.
    // Multi-pass rendering: the game's shaders are not built for single-pass instancing.
    internal static class XRBoot
    {
        public static bool Active { get; private set; }
        private static OpenVRLoader loader;

        public static bool ShouldStart()
        {
            var args = Environment.GetCommandLineArgs();
            if (args.Contains("--novr")) return false;
            if (args.Contains("--vr") || Environment.GetEnvironmentVariable("SULFURVR_VR") == "1") return true;
            switch (VRConfig.StartInVR.Value)
            {
                case StartMode.Always: return true;
                case StartMode.Never: return false;
                default:
                    if (Process.GetProcessesByName("vrserver").Length > 0) return true;
                    // Under Proton SteamVR runs natively on Linux, outside Wine's process list (issue #2): ask OpenVR instead.
                    if (UnderWine())
                    {
                        bool hmd = HmdPresent();
                        Plugin.Log.LogInfo($"Wine/Proton: SteamVR's process is not visible from here; OpenVR reports a headset: {hmd}.");
                        return hmd;
                    }
                    return false;
            }
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);

        // Wine (and Proton) export wine_get_version from their ntdll; Windows does not.
        private static bool UnderWine()
        {
            try { IntPtr nt = GetModuleHandle("ntdll.dll"); return nt != IntPtr.Zero && GetProcAddress(nt, "wine_get_version") != IntPtr.Zero; }
            catch { return false; }
        }

        // VR_IsHmdPresent: asks the runtime without starting it.
        private static bool HmdPresent()
        {
            try { return Valve.VR.OpenVR.IsHmdPresent(); }
            catch (Exception e) { Plugin.Log.LogWarning("OpenVR headset check failed: " + e.Message); return false; }
        }

        public static bool Start()
        {
            try
            {
                var settings = OpenVRSettings.GetSettings();
                settings.StereoRenderingMode = OpenVRSettings.StereoRenderingModes.MultiPass;
                settings.InitializationType = OpenVRSettings.InitializationTypes.Scene;

                loader = ScriptableObject.CreateInstance<OpenVRLoader>();
                if (!loader.Initialize()) { Plugin.Log.LogError("OpenVR XR loader failed to initialize: staying flat."); return false; }
                if (!loader.Start()) { Plugin.Log.LogError("OpenVR XR loader failed to start: staying flat."); return false; }

                XRDisplaySubsystem display = loader.displaySubsystem;
                Active = display != null && display.running;
                Plugin.Log.LogInfo($"VR started: display running {display?.running}, eye texture {XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}, " +
                                   $"refresh {(display != null && display.TryGetDisplayRefreshRate(out float hz) ? hz : 0):0} Hz, device {XRSettings.loadedDeviceName}.");
                if (Active)
                {
                    // The headset paces the game: no monitor vsync, no frame cap.
                    if (!VRConfig.KeepGameFrameCap.Value)
                    {
                        QualitySettings.vSyncCount = 0;
                        Application.targetFrameRate = -1;
                    }
                    else Plugin.Log.LogInfo($"KeepGameFrameCap: the game's frame cap {Application.targetFrameRate} / vsync {QualitySettings.vSyncCount} stay.");
                    // In the headset the desktop window often loses focus: keep running and keep reading input.
                    Application.runInBackground = true;
            ApplyRenderScale();
            // Each eye is its own camera in multi-pass, and picks its own level of detail: near a switch distance one
            // eye drew another model than the other. Switch further away (the game runs at a quarter of the GPU budget).
            QualitySettings.lodBias = Mathf.Max(QualitySettings.lodBias, 1f) * 2.5f;
                    UnityEngine.InputSystem.InputSystem.settings.backgroundBehavior = UnityEngine.InputSystem.InputSettings.BackgroundBehavior.IgnoreFocus;
                }
                return Active;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("VR start failed: " + e);
                return false;
            }
        }

        /// <summary>Render quality: the eye textures' size, times SteamVR's and the game's own render scale. Fourth headset test: in the menu the GPU took
        /// 7 to 8.7 ms a frame, at the limit of the PS VR2's 8.3 ms at 120 Hz, and SteamVR dropped to 60 Hz with
        /// reprojection, so the hands (and anything moving) stuttered.</summary>
        public static void ApplyRenderScale()
        {
            renderScale = Mathf.Clamp(VRConfig.RenderScale.Value, VRConfig.RenderScaleMin, VRConfig.RenderScaleMax);
            sizeFrame = Time.frameCount + 60; // the textures are made again a frame or more later
        }

        private static float renderScale = 1f;
        private static int sizeFrame;

        // URP writes the display's scale itself, for each camera, from its own render scale (the game's option):
        // XRSettings.eyeTextureResolutionScale, used until 0.6.1, was overwritten each frame and did nothing.
        public static void Patch(HarmonyLib.Harmony h)
        {
            var m = HarmonyLib.AccessTools.Method(typeof(UnityEngine.Experimental.Rendering.XRSystem), "SetRenderScale");
            if (m != null) h.Patch(m, prefix: new HarmonyLib.HarmonyMethod(typeof(XRBoot), nameof(ScaleEyes)));
            else Plugin.Log.LogWarning("XRSystem.SetRenderScale not found: Render quality has no effect.");
        }

        private static void ScaleEyes(ref float __0)
        {
            if (!Active) return;
            __0 *= renderScale;
            if (sizeFrame == 0 || Time.frameCount < sizeFrame) return;
            sizeFrame = 0;
            Plugin.Log.LogInfo($"Render scale {renderScale:0.00}: eye textures {XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight}.");
        }
    }
}
