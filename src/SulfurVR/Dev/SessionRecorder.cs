using System;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;
using Valve.VR;

namespace SulfurVR.Dev
{
    // Headset test sessions (setting Dev.RecordSessions; turn it off for releases). Each run of the game in VR writes
    // a folder BepInEx\SulfurVR-sessions\<start time>\ with:
    // - motion.csv: every frame, the head and both controllers in tracking space, the sticks, triggers and buttons,
    //   the game state and the held item, so the session can be replayed on the null headset;
    // - perf.csv: every second, the frame rate, the slowest frame, the GPU time and the compositor's dropped frames;
    // - flags.txt and flag-NN.png: L3 + R3 together (both stick clicks) marks a moment: a screenshot of the game
    //   window (the left eye), the game state and the settings, confirmed by a short buzz in both hands;
    // - LogOutput.log: a copy of BepInEx's log when the game quits (the next launch overwrites it).
    internal sealed class SessionRecorder : MonoBehaviour
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private string dir;
        private StreamWriter motion, perf;
        private float start, nextPerf, nextFlush, lastFlag = -10f;
        private int frames, flags;
        private float worstDt;
        private bool failed;

        private void Start()
        {
            try
            {
                dir = Path.Combine(Paths.BepInExRootPath, "SulfurVR-sessions", DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
                Directory.CreateDirectory(dir);
                motion = new StreamWriter(Path.Combine(dir, "motion.csv"), false, new UTF8Encoding(false), 1 << 16);
                motion.WriteLine("t,dt,state,held,hv,hx,hy,hz,hqx,hqy,hqz,hqw,lv,lx,ly,lz,lqx,lqy,lqz,lqw,rv,rx,ry,rz,rqx,rqy,rqz,rqw,mx,my,tx,ty,fire,aim,buttons,lsk,lc0,lc1,lc2,lc3,lc4,rsk,rc0,rc1,rc2,rc3,rc4,lheld,rheld");
                perf = new StreamWriter(Path.Combine(dir, "perf.csv"), false, new UTF8Encoding(false), 1 << 12);
                perf.WriteLine("t,fps,worst_ms,gpu_ms,dropped_total,mispresented_total,state");
                start = Time.unscaledTime;
                nextPerf = start + 1f;
                Plugin.Log.LogInfo("Session recording to " + dir + " (L3 + R3 marks a moment).");
            }
            catch (Exception e) { Fail(e); }
        }

        private void Fail(Exception e)
        {
            failed = true;
            Plugin.Log.LogWarning("Session recorder stopped: " + e.Message);
            try { motion?.Dispose(); perf?.Dispose(); } catch { }
            motion = perf = null;
        }

        private void Update()
        {
            if (failed || motion == null) return;
            try
            {
                float t = Time.unscaledTime - start, dt = Time.unscaledDeltaTime;
                var gm = StaticInstance<GameManager>.Instance;
                string state = gm != null ? gm.gameState.ToString() : "-";
                var held = Hands.HandRig.Held;

                var sb = new StringBuilder(320);
                sb.Append(F(t)).Append(',').Append(F(dt)).Append(',').Append(state).Append(',').Append(held != null ? held.name.Replace(",", " ") : "-");
                bool hv = VR.OpenVRPoses.Head(out Vector3 hp, out Quaternion hr);
                Pose(sb, hv, hp, hr);
                Pose(sb, SteamVRInput.LeftHand.Valid, SteamVRInput.LeftHand.Position, SteamVRInput.LeftHand.Rotation);
                Pose(sb, SteamVRInput.RightHand.Valid, SteamVRInput.RightHand.Position, SteamVRInput.RightHand.Rotation);
                sb.Append(',').Append(F(SteamVRInput.Move.x)).Append(',').Append(F(SteamVRInput.Move.y))
                  .Append(',').Append(F(SteamVRInput.Turn.x)).Append(',').Append(F(SteamVRInput.Turn.y))
                  .Append(',').Append(F(SteamVRInput.Fire)).Append(',').Append(F(SteamVRInput.Aim))
                  .Append(',').Append(Buttons());
                Curls(sb, SteamVRInput.SkeletalLeft, SteamVRInput.CurlLeft);
                Curls(sb, SteamVRInput.SkeletalRight, SteamVRInput.CurlRight);
                // 1 when the hand kept its last pose this frame (controller lost, or a pose out of reach ignored).
                sb.Append(',').Append(SteamVRInput.LeftHeld ? '1' : '0').Append(',').Append(SteamVRInput.RightHeld ? '1' : '0');
                motion.WriteLine(sb.ToString());
                WatchBounds(t);

                frames++;
                worstDt = Mathf.Max(worstDt, dt);
                if (Time.unscaledTime >= nextPerf) WritePerf(t, state);
                if (Time.unscaledTime >= nextFlush) { nextFlush = Time.unscaledTime + 2f; motion.Flush(); perf.Flush(); }

                // L3 + R3: the second of the two clicks, with the other one still held.
                // (the stick clicks: sprint and crouch since the bindings follow the game's gamepad layout)
                bool both = SteamVRInput.Sprint.Down && SteamVRInput.Crouch.Down && (SteamVRInput.Sprint.Pressed || SteamVRInput.Crouch.Pressed);
                if (both && Time.unscaledTime - lastFlag > 1f) Flag(t, state, gm, held);
            }
            catch (Exception e) { Fail(e); }
        }

        private static string F(float v) => v.ToString("0.####", Inv);

        private static void Pose(StringBuilder sb, bool valid, Vector3 p, Quaternion q)
        {
            sb.Append(',').Append(valid ? '1' : '0');
            sb.Append(',').Append(F(p.x)).Append(',').Append(F(p.y)).Append(',').Append(F(p.z));
            sb.Append(',').Append(F(q.x)).Append(',').Append(F(q.y)).Append(',').Append(F(q.z)).Append(',').Append(F(q.w));
        }

        private static void Curls(StringBuilder sb, bool valid, float[] c)
        {
            sb.Append(',').Append(valid ? '1' : '0');
            for (int i = 0; i < 5; i++) sb.Append(',').Append(F(c[i]));
        }

        // One bit per button held: interact, reload, jump, crouch, inventory, drop, sprint, weaponwheel, menu, recenter,
        // clickleft, clickright, gripleft, gripright (bit 0 first).
        private static int Buttons()
        {
            int b = 0, i = 0;
            foreach (var btn in new[] { SteamVRInput.Interact, SteamVRInput.Reload, SteamVRInput.Jump, SteamVRInput.Crouch, SteamVRInput.Inventory,
                                        SteamVRInput.Drop, SteamVRInput.Sprint, SteamVRInput.Wheel, SteamVRInput.Menu, SteamVRInput.Recenter,
                                        SteamVRInput.ClickLeft, SteamVRInput.ClickRight, SteamVRInput.GripLeft, SteamVRInput.GripRight })
            {
                if (btn.Down) b |= 1 << i;
                i++;
            }
            return b;
        }

        private void WritePerf(float t, string state)
        {
            float fps = frames / Mathf.Max(0.001f, Time.unscaledTime - (nextPerf - 1f));
            string gpu = "", dropped = "", mis = "";
            var comp = OpenVR.Compositor;
            if (comp != null)
            {
                var timing = new Compositor_FrameTiming { m_nSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(Compositor_FrameTiming)) };
                if (comp.GetFrameTiming(ref timing, 0))
                {
                    gpu = F(timing.m_flTotalRenderGpuMs);
                    dropped = timing.m_nNumDroppedFrames.ToString(Inv);
                    mis = timing.m_nNumMisPresented.ToString(Inv);
                }
            }
            perf.WriteLine($"{F(t)},{F(fps)},{F(worstDt * 1000f)},{gpu},{dropped},{mis},{state}");
            frames = 0;
            worstDt = 0f;
            nextPerf = Time.unscaledTime + 1f;
        }

        private void Flag(float t, string state, GameManager gm, Holdable held)
        {
            lastFlag = Time.unscaledTime;
            flags++;
            string shot = $"flag-{flags:00}.png";
            ScreenCapture.CaptureScreenshot(Path.Combine(dir, shot));
            var p = gm != null ? gm.PlayerScript : null;
            string where = gm != null && gm.currentEnvironment != null ? $"{gm.currentEnvironment.id} level {gm.currentLevelIndex}" : "menu";
            string line = $"#{flags} at {TimeSpan.FromSeconds(t):hh\\:mm\\:ss} ({DateTime.Now:HH:mm:ss}), {state}, {where}, " +
                          $"player {(p != null ? p.transform.position.ToString("F1") : "-")}, held {(held != null ? held.name : "-")}, " +
                          $"head {VR.HeadRig.HeadRotation.eulerAngles:F0}, VR menu {(UI.VRMenu.Open ? "open" : "closed")}, " +
                          $"settings: preset {VRConfig.Preset.Value}, turn {VRConfig.TurnMode.Value} {VRConfig.SnapTurnAngle.Value}/{VRConfig.SmoothTurnSpeed.Value}, " +
                          $"vignette {VRConfig.Vignette.Value}, effects {VRConfig.ScreenEffects.Value}, hand {VRConfig.DominantHand.Value}, " +
                          $"grip {VRConfig.GripPitch.Value}, hud {VRConfig.Hud.Value}, scale {VRConfig.WorldScale.Value}; screenshot {shot}";
            File.AppendAllText(Path.Combine(dir, "flags.txt"), line + System.Environment.NewLine);
            Plugin.Log.LogInfo("[flag] " + line);
            try { Scene(Path.Combine(dir, $"flag-{flags:00}")); }
            catch (Exception e) { Plugin.Log.LogWarning("Flag scene dump failed: " + e.Message); }
            SteamVRInput.Haptic(true, 0.12f, 0.7f, 120f);
            SteamVRInput.Haptic(false, 0.12f, 0.7f, 120f);
        }

        // SteamVR's play-area bounds (the chaperone) are drawn by the compositor, so the flag screenshots never show
        // them: their visibility goes in the log when it changes (headset test, 2026-12-01: a "blue artefact" seen
        // after the PS VR2 see-through view brought the bounds back).
        private bool boundsShown;
        private float nextBounds;
        private void WatchBounds(float t)
        {
            if (Time.unscaledTime < nextBounds) return;
            nextBounds = Time.unscaledTime + 0.5f;
            bool shown = Bounds();
            if (shown == boundsShown) return;
            boundsShown = shown;
            Plugin.Log.LogInfo($"[bounds] {TimeSpan.FromSeconds(t):hh\\:mm\\:ss} SteamVR play-area bounds {(shown ? "shown" : "hidden")}.");
        }

        private static bool Bounds()
        {
            try { return OpenVR.Chaperone != null && OpenVR.Chaperone.AreBoundsVisible(); }
            catch { return false; }
        }

        // With each flag, what the screenshot cannot tell: flag-NN.txt (compositor bounds and dashboard, the cameras,
        // canvases still drawn only on the monitor, renderers close to the eyes and the mod's overlay objects in view)
        // and flag-NN-ui.png (the UI texture shown on the panel).
        private static void Scene(string basePath)
        {
            var sb = new StringBuilder();
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 fwd = VR.HeadRig.HeadWorldRotation * Vector3.forward;
            sb.AppendLine($"bounds visible {Bounds()}, dashboard {SteamVRInput.DashboardOpen}, head {head:F2} forward {fwd:F2}");
            foreach (var cam in Camera.allCameras)
                sb.AppendLine($"camera {DevCommands.PathOf(cam.transform)} depth {cam.depth} mask {cam.cullingMask:X} eye {cam.stereoTargetEye} " +
                              $"target {(cam.targetTexture ? cam.targetTexture.name : "-")} ortho {cam.orthographic} far {cam.farClipPlane:0.#} at {cam.transform.position:F1}");
            foreach (var c in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
                if (c.isRootCanvas && c.renderMode == RenderMode.ScreenSpaceOverlay && c.isActiveAndEnabled)
                    sb.AppendLine($"overlay canvas (monitor only) {DevCommands.PathOf(c.transform)} sort {c.sortingOrder}");
            int panel = UI.VRUI.PanelLayer;
            foreach (var r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                Vector3 to = r.bounds.center - head;
                float d = to.magnitude;
                bool near = d < 0.6f;
                bool overlay = r.gameObject.layer == panel && (d < 0.01f || Vector3.Angle(fwd, to) < 70f);
                if (!near && !overlay) continue;
                sb.AppendLine($"{(near ? "near" : "panel layer")} {DevCommands.PathOf(r.transform)} layer {r.gameObject.layer} " +
                              $"{d:0.00} m, {Vector3.Angle(fwd, to):0} deg off gaze, size {r.bounds.size:F2}, visible {r.isVisible}, " +
                              $"material {(r.sharedMaterial ? r.sharedMaterial.name : "-")}");
            }
            File.WriteAllText(basePath + ".txt", sb.ToString());

            var rt = UI.VRUI.Texture;
            if (rt == null) return;
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply();
            RenderTexture.active = prev;
            File.WriteAllBytes(basePath + "-ui.png", tex.EncodeToPNG());
            Destroy(tex);
        }

        private void OnApplicationQuit()
        {
            try
            {
                motion?.Flush(); perf?.Flush();
                motion?.Dispose(); perf?.Dispose();
                motion = perf = null;
                string log = Path.Combine(Paths.BepInExRootPath, "LogOutput.log");
                if (dir != null && File.Exists(log))
                    using (var src = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var dst = File.Create(Path.Combine(dir, "LogOutput.log")))
                        src.CopyTo(dst);
            }
            catch { }
        }
    }
}
