using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.UI;
using UnityEngine;

namespace SulfurVR.Dev
{
    // Test-only command channel: tools/test writes lines to BepInEx\config\SulfurVR.devcmd, this polls the file,
    // runs each line and logs "[devcmd] done <line>" (or "[devcmd] failed <line>: reason") so the runner can wait.
    internal sealed class DevCommands : MonoBehaviour
    {
        private static readonly string FilePath = System.IO.Path.Combine(Paths.ConfigPath, "SulfurVR.devcmd");
        private static readonly string TakenPath = FilePath + ".reading";
        private static readonly Dictionary<string, Func<string[], string>> Commands = new Dictionary<string, Func<string[], string>>();
        private float nextPoll;
        private bool takenRan;

        public static void Register(string name, Func<string[], string> run) => Commands[name] = run;

        /// <summary>Runs another command from code (a test command built on one that exists).</summary>
        internal static string Run(string name, params string[] args)
        {
            if (!Commands.TryGetValue(name, out var run)) throw new Exception("no command " + name);
            return run(args);
        }

        /// <summary>Runs a command line from code ("name args", split as the command file is); throws if unknown.</summary>
        internal static string RunLine(string line)
        {
            string[] parts = line.Trim().Split(' ');
            return Run(parts[0], parts.Skip(1).ToArray());
        }

        private void Awake()
        {
            Register("log", a => string.Join(" ", a));
            Register("quit", a => { Application.Quit(); return "quitting"; });
            Register("newgame", a => NewGame(a.Length > 0 ? int.Parse(a[0]) : 0));
            Register("continue", a => { Gm().ContinueFromTransition(); return "continued"; });
            Register("load", a =>
            {
                var menu = FindFirstObjectByType<MenuManager>();
                if (menu == null) throw new Exception("not in the main menu");
                int slot = a.Length > 0 ? int.Parse(a[0]) : 1;
                menu.LaunchGameForSlot(slot, false, null, null);
                return "loading save slot " + slot;
            });
            Register("state", a => Gm() == null ? "no GameManager" :
                $"state {Gm().gameState}, awaitingStartLevel {Gm().awaitingStartLevel}, player {(Gm().PlayerScript != null ? Gm().PlayerScript.transform.position.ToString("F2") + " yaw " + Gm().PlayerScript.cameraControls.eulerAngles.y.ToString("F0") : "none")}, gamepad {UnityEngine.InputSystem.Gamepad.current?.name}");
            Register("dump", a => Dump(a.Length > 0 ? a[0] : "player"));
            // nearhead [radius m]: what is drawn within reach of the eyes (0.25 m by default). Nothing should be there
            // but a hand or a held item brought to the face (throw test: a knife of the item sat over the left eye).
            Register("nearhead", a => NearHead(a.Length > 0 ? float.Parse(a[0], System.Globalization.CultureInfo.InvariantCulture) : 0.25f));
            // The game window cannot be grabbed from outside (Unity 6 flip-model swap chain), so the game saves it.
            Register("shot", a => { ScreenCapture.CaptureScreenshot(string.Join(" ", a)); return "screenshot queued"; });
            Register("skip", a => SkipCinematics());
            Register("hub", a => GoToHub(a.Length > 0 ? a[0] : null));
            Register("give", a =>
            {
                var f = typeof(PerfectRandom.Sulfur.Core.ItemIds).GetField(a[0]);
                if (f == null) throw new Exception("unknown item id " + a[0]);
                var id = (PerfectRandom.Sulfur.Core.ItemId)f.GetValue(null);
                var def = PerfectRandom.Sulfur.Core.AssetAccess.GetAsset(id);
                bool ok = StaticInstance<UIManager>.Instance.PlayerBackpackGrid.AddItem(def);
                return $"{a[0]} added: {ok}";
            });
            Register("equip", a =>
            {
                var slot = (InventorySlot)Enum.Parse(typeof(InventorySlot), a[0], true);
                Gm().EquipmentManager.ChangeWeapon(slot, true, true);
                return "equipping " + slot;
            });
            Register("loadout", a =>
            {
                var dev = StaticInstance<PerfectRandom.Sulfur.Core.DevTools.DevToolsManager>.Instance;
                if (dev == null) throw new Exception("no DevToolsManager");
                dev.EquipLoadout(string.Join(",", a));
                return "loadout " + string.Join(",", a);
            });
            // Stale commands from a killed run.
            try { if (File.Exists(FilePath)) File.Delete(FilePath); if (File.Exists(TakenPath)) File.Delete(TakenPath); }
            catch (Exception e) { Plugin.Log.LogWarning("[devcmd] stale command file not removed: " + e.Message); }
            Plugin.Log.LogInfo("[devcmd] ready, polling " + FilePath);
        }

        private static GameManager Gm() => StaticInstance<GameManager>.Instance;

        private static string SkipCinematics()
        {
            int n = 0;
            foreach (var h in FindObjectsByType<PerfectRandom.Sulfur.Core.World.CinematicHandler>(FindObjectsSortMode.None))
            {
                if (!h.hasStarted) continue;
                h.DeactivateCinematic();
                n++;
            }
            return $"{n} cinematic(s) skipped, state now {Gm()?.gameState}";
        }

        private static string GoToHub(string mode)
        {
            var names = Enum.GetNames(typeof(LoadingMode));
            var m = mode == null ? (LoadingMode)Enum.GetValues(typeof(LoadingMode)).GetValue(0) : (LoadingMode)Enum.Parse(typeof(LoadingMode), mode, true);
            Gm().GoToChurchHub(m);
            return $"going to the church hub ({m}; modes: {string.Join("/", names)})";
        }

        private void Update()
        {
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + 0.25f;
            string[] lines = Take();
            if (lines == null) return;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                string[] parts = line.Split(' ');
                try
                {
                    if (!Commands.TryGetValue(parts[0], out var run)) throw new Exception("unknown command");
                    string result = run(parts.Skip(1).ToArray());
                    Plugin.Log.LogInfo($"[devcmd] done {line}: {result}");
                }
                catch (Exception e) { Plugin.Log.LogWarning($"[devcmd] failed {line}: {e.Message}"); }
            }
        }

        /// <summary>The lines written since the last poll, or null. The file is first renamed to a private name: a
        /// rename cannot happen while the runner has it open, and an append after it makes a new file, so each line
        /// is read exactly once (reading then deleting the shared file lost a line appended in between).</summary>
        private string[] Take()
        {
            try
            {
                if (takenRan) { File.Delete(TakenPath); takenRan = false; } // already run, only its delete failed
                if (!File.Exists(TakenPath))
                {
                    if (!File.Exists(FilePath)) return null;
                    File.Move(FilePath, TakenPath);
                }
                string[] lines = File.ReadAllLines(TakenPath);
                try { File.Delete(TakenPath); }
                catch (Exception) { takenRan = true; }
                return lines;
            }
            catch (IOException) { return null; }                  // the runner is appending this instant: next poll
            catch (UnauthorizedAccessException) { return null; }
        }

        private static string NewGame(int slot)
        {
            var menu = FindFirstObjectByType<MenuManager>();
            if (menu == null) throw new Exception("not in the main menu");
            menu.LaunchGameForSlot(slot, true, null, null);
            return $"launching a new game in test slot {slot}";
        }

        private static string Dump(string what)
        {
            var sb = new StringBuilder();
            switch (what)
            {
                case "player":
                    var p = Gm()?.PlayerScript;
                    if (p == null) throw new Exception("no player");
                    DumpTree(p.transform, sb, 0, 7);
                    break;
                case "weapon":
                    var pl = Gm()?.PlayerScript;
                    if (pl == null) throw new Exception("no player");
                    Transform anchor = pl.weaponsRoot != null ? pl.weaponsRoot : pl.playerCamera.transform;
                    DumpTree(anchor, sb, 0, 14);
                    break;
                case "canvases":
                    foreach (var c in FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None).Where(c => c.isRootCanvas))
                        sb.AppendLine($"canvas {PathOf(c.transform)} mode {c.renderMode} cam {(c.worldCamera ? c.worldCamera.name : "-")} sort {c.sortingOrder} active {c.isActiveAndEnabled}");
                    break;
                case "cameras":
                    foreach (var cam in FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                        sb.AppendLine($"camera {PathOf(cam.transform)} enabled {cam.isActiveAndEnabled} depth {cam.depth} mask {cam.cullingMask:X} fov {cam.fieldOfView:0.0} target {(cam.targetTexture ? cam.targetTexture.name : "-")}");
                    break;
                case "ui":
                    // Active UI graphics of every root canvas: path, type, colour, rect size, text.
                    foreach (var c in FindObjectsByType<Canvas>(FindObjectsSortMode.None).Where(c => c.isRootCanvas))
                        foreach (var g in c.GetComponentsInChildren<UnityEngine.UI.Graphic>(false))
                        {
                            var r = g.rectTransform.rect;
                            string text = g is TMPro.TMP_Text t ? " \"" + t.text.Replace("\n", " ") + "\"" : "";
                            string fill = g is UnityEngine.UI.Image im && im.type == UnityEngine.UI.Image.Type.Filled ? $" fill {im.fillAmount:0.00}" : "";
                            // Where the UI camera draws it (texture pixels), the alpha it really gets (canvas groups
                            // included) and its shader: a shader that ignores that alpha stays visible when hidden.
                            string px = c.worldCamera == UI.VRUI.UiCamera && UI.VRUI.UiCamera != null ? $" px {UI.VRUI.PixelRect(g.rectTransform)}" : "";
                            var mat = g.materialForRendering;
                            sb.AppendLine($"{PathOf(g.transform)} [{g.GetType().Name}] col {ColorUtility.ToHtmlStringRGBA(g.color)} size {r.width:0}x{r.height:0}" +
                                          $" alpha {g.canvasRenderer.GetInheritedAlpha():0.##}{px} shader {(mat != null && mat.shader != null ? mat.shader.name : "-")}{fill}{text}");
                        }
                    break;
                default: throw new Exception("dump player|weapon|canvases|cameras|ui");
            }
            Plugin.Log.LogInfo("[dump " + what + "]\n" + sb);
            return "dumped";
        }

        // Renderers the player's camera draws whose bounds come within the radius of the head. Left out: the hand rig's
        // hidden ones and the player's own body (the game shows them again after each frame, but not to this camera),
        // layers the camera does not draw, shadow-only ones. Bounds over a metre say nothing about where a mesh is (a
        // skinned mesh's box around its whole rig, a level piece): those are only counted.
        private static string NearHead(float radius)
        {
            if (!VR.HeadRig.HasPose) throw new Exception("no head pose");
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Transform held = Hands.HandRig.Held != null ? Hands.HandRig.Held.transform : null;
            var p = Gm()?.PlayerScript;
            Camera cam = p != null ? p.playerCamera : null;
            var body = new HashSet<Renderer>(p != null && p.playerVisuals != null ? p.playerVisuals : new Renderer[0]);
            var near = new List<string>();
            int unsized = 0;
            foreach (var r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || r.forceRenderingOff || r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly) continue;
                if (Hands.HandRig.Hidden.Contains(r) || body.Contains(r) || cam != null && (cam.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                Bounds b = r.bounds;
                float d = Mathf.Sqrt(b.SqrDistance(head));
                if (d > radius) continue;
                if (b.extents.sqrMagnitude > 1f) { unsized++; continue; }
                bool item = held != null && r.transform.IsChildOf(held);
                near.Add($"{PathOf(r.transform)} [{r.GetType().Name}, layer {r.gameObject.layer}{(item ? ", held item" : "")}] {d:0.00} m, {b.size.magnitude:0.00} m across");
            }
            return $"{near.Count} renderer(s) within {radius:0.00} m of the head{(unsized > 0 ? $" ({unsized} with bounds over a metre not counted)" : "")}" +
                   (near.Count > 0 ? ": " + string.Join("; ", near) : "");
        }

        private static void DumpTree(Transform t, StringBuilder sb, int depth, int maxDepth)
        {
            var comps = string.Join(",", t.GetComponents<Component>().Where(c => c != null && !(c is Transform)).Select(c => c.GetType().Name));
            sb.AppendLine($"{new string(' ', depth * 2)}{t.name} [{(t.gameObject.activeSelf ? "on" : "off")}] lp {t.localPosition} le {t.localEulerAngles} layer {t.gameObject.layer} {{{comps}}}");
            if (depth >= maxDepth) return;
            foreach (Transform c in t) DumpTree(c, sb, depth + 1, maxDepth);
        }

        internal static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;
    }
}
