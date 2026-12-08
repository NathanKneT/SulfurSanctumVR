using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using SulfurVR.Hands;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The body HUD in the depth of the scene (headset test, 2 December: "sometimes I put my hands in front and the HUD
    // passes in front of them"). What drew over the hands, and why:
    // - the weapon card and the loot lines were put on top on purpose (their UI shaders' depth test turned off, as the
    //   aim dot's): the card dodged the free hand within a tenth of a second, but while it glided, at a spot of last
    //   resort, or anywhere for the loot lines, a hand or the gun in front was painted over;
    // - the medallion's glow and charge ring (and the rosary's glow, halo and flash) are meshes drawn with the UI shader
    //   outside any canvas: that shader takes its depth test from unity_GUIZTestMode, which a canvas sets just before it
    //   draws; outside one it is whatever the last canvas drawn left, or nothing (no test). So some frames they showed
    //   over the fingers, some not ("sometimes").
    // And what drew over the HUD although farther: UI shaders never write depth, so among the see-through things (the
    // HUD, the floating panel, a held card) the drawing order alone decides who covers whom; the floating panel (order
    // 32000, after the whole body HUD) painted over the card, the plate, the loot lines and the rosary wherever its
    // pictures met them.
    //
    // Now:
    // - all of it is depth-tested: the canvases by the canvas (LessEqual), the overlays' materials set it;
    // - the solid plates (the weapon card, the bracer's plate, the rosary's plaque and rank tag) and each loot line
    //   write depth just behind themselves (DepthBacking: an invisible quad a few millimetres behind: 1.5 to 2.5 mm
    //   for the plates, up to about 4 mm for the card and 4 to 7 mm for the loot lines, as their scale goes), so what is
    //   drawn after them and farther (the floating panel, a held card, another HUD element) is hidden there, as behind a
    //   real card. The hands, the gun and the level are opaque, drawn first: where they are nearer they hide the HUD,
    //   whatever its order. The aim dot, the fades and the view's edge effects stay over everything.
    // - near a wall the card and the loot lines come in front of it (WallPull), nearer and smaller (the same size to
    //   the eye), down to 22 and 40 cm; nearer than that a wall cuts them, as it cuts the hand they go with. A crate, a
    //   pillar or a chest does the same; an enemy does not (it hides them, as anything real in front of them would).
    internal static class HudDepth
    {
        /// <summary>How far behind its plate a backing writes depth, in the canvas's units.</summary>
        public const float CardBack = 30f, PlateBack = 12f;

        // ---- Dev command "huddepth"
        //
        // huddepth: each body HUD element, whether it shows, how far from the eye, its depth test, its backing, how far
        // a wall pulled it in, and whether a hand is between it and the eye.
        // huddepth cover <card|plate|medallion|loot|plaque|rank|rosary1..5> [free|weapon] [gap cm]: a fake hand put on
        // the line from the eye to that element's middle, gap cm nearer than it (negative: behind it); the free hand
        // shows its back to the eye, the weapon hand aims ahead. By default the free hand, the weapon hand for the plate
        // and the medallion (on the free hand's wrist).
        // huddepth cover off: the hands back as they were before the first cover or show: the fake hands at rest
        // (handfake on) if they were fake, else the real controllers again (handfake off).
        // huddepth hold on|off: the weapon card keeps its spot (it no longer dodges a hand in front of it).
        // huddepth show: the free hand 50 cm ahead, its back (and the bracer's plate) toward the eyes, either hand.
        // The poses go through handfake (left x y z pitch yaw roll, rightpos, aim), so "huddepth cover off" or
        // "handfake on" puts them back.
        private static bool? fakeBefore; // the hands were fake before the first cover or show (null: none since)

        public static string Command(string[] a)
        {
            if (a.Length >= 2 && a[0] == "hold")
            {
                WeaponCard.TestHold = a[1] == "on";
                return WeaponCard.TestHold ? "weapon card: spot held (no dodging)" : "weapon card: spot free";
            }
            if (a.Length >= 2 && a[0] == "cover" && a[1] == "off")
            {
                // Outside a test run a hand left fake would jump to its rest pose whenever the headset loses it.
                bool fake = fakeBefore ?? Dev.TestMode.Active;
                fakeBefore = null;
                return Dev.DevCommands.Run("handfake", fake ? "on" : "off");
            }
            if (((a.Length >= 1 && a[0] == "show") || (a.Length >= 2 && a[0] == "cover")) && fakeBefore == null) fakeBefore = HandRig.FakeHands;
            if (a.Length >= 1 && a[0] == "show") return Show();
            if (a.Length >= 2 && a[0] == "cover") return Cover(a[1], a.Length >= 3 ? a[2] : null, a.Length >= 4 ? a[3] : null);
            return Report();
        }

        // ---- What each element is, where, and what hides it

        private struct Element
        {
            public string Name;
            public Transform T;
            public RectTransform Rect;     // its plate (its middle), else T's position
            public bool Shown;
            public float Alpha;
            public int Order;
            public DepthBacking Depth;
            public WallPull Wall;
            public Renderer[] Meshes;      // overlays drawn outside a canvas
        }

        private static List<Element> Elements()
        {
            var l = new List<Element>();
            var hud = BodyHud.Instance;
            var card = hud != null ? hud.Card : null;
            if (card != null)
                l.Add(new Element { Name = "card", T = card.Root, Rect = card.Root, Shown = card.Shown && card.HiddenWhy == "", Alpha = card.Alpha, Order = 12, Depth = card.Depth, Wall = card.Wall });
            var plate = WristGear.Plate;
            if (plate != null)
                l.Add(new Element { Name = "plate", T = plate, Rect = plate, Shown = plate.gameObject.activeInHierarchy && WristGear.Visible, Alpha = WristGear.PlateGroup != null ? WristGear.PlateGroup.alpha : 1f, Order = 10, Depth = hud != null ? hud.PlateDepth : null });
            var gear = GameObject.Find("SulfurVR Wrist Gear");
            var med = gear != null ? gear.transform.Find("Medallion") : null;
            if (med != null)
            {
                var parts = new List<Renderer>();
                foreach (string n in new[] { "Glow", "Ring" })
                {
                    var p = med.Find(n);
                    if (p != null && p.TryGetComponent(out Renderer r)) parts.Add(r);
                }
                l.Add(new Element { Name = "medallion", T = med, Shown = med.gameObject.activeInHierarchy, Alpha = 1f, Order = 20, Meshes = parts.ToArray() });
            }
            var feed = hud != null ? hud.Feed : null;
            if (feed != null)
                l.Add(new Element { Name = "loot", T = feed.Root, Shown = feed.Centre(out _), Alpha = feed.Alpha, Order = 11, Wall = feed.Wall });
            var ros = GameObject.Find("SulfurVR Rosary"); // active only while out
            if (ros == null) l.Add(new Element { Name = "rosary", Shown = false });
            else
            {
                Transform r = ros.transform;
                void Add(string name, string path, int order)
                {
                    var t = r.Find(path);
                    if (t == null) return;
                    var rt = t as RectTransform;
                    var e = new Element { Name = name, T = t, Rect = rt, Shown = t.gameObject.activeInHierarchy, Alpha = AlphaOf(t), Order = order };
                    if (rt != null) e.Depth = rt.GetComponentInChildren<DepthBacking>(true);
                    if (t.TryGetComponent(out MeshRenderer mr)) e.Meshes = new Renderer[] { mr };
                    l.Add(e);
                }
                Add("plaque", "Plaque", 14);
                Add("rank", "Rank", 13);
                for (int i = 1; i <= 5; i++) Add("rosary" + i, $"Medallion {i}/Canvas", 12);
                Add("rosary glow", "Glow", 11);
                Add("rosary halo", "Halo", 10);
                Add("rosary flash", "Flash", 13);
            }
            return l;
        }

        private static bool Find(string name, out Element e, out Vector3 centre)
        {
            foreach (var x in Elements())
                if (x.Name == name)
                {
                    e = x;
                    centre = Centre(x);
                    return true;
                }
            e = default; centre = Vector3.zero;
            return false;
        }

        private static readonly Vector3[] Corners = new Vector3[4];

        private static Vector3 Centre(in Element e)
        {
            if (e.Name == "loot" && BodyHud.Instance != null && BodyHud.Instance.Feed.Centre(out Vector3 lc)) return lc;
            if (e.Rect == null) return e.T.position;
            e.Rect.GetWorldCorners(Corners);
            return (Corners[0] + Corners[2]) * 0.5f;
        }

        /// <summary>A canvas element's alpha: its canvas groups' alphas multiplied, up to its root canvas.</summary>
        internal static float AlphaOf(Transform t)
        {
            float a = 1f;
            for (; t != null; t = t.parent)
            {
                if (t.TryGetComponent(out CanvasGroup g) && g.enabled)
                {
                    a *= g.alpha;
                    if (g.ignoreParentGroups) break;
                }
                if (t.TryGetComponent(out Canvas c) && c.isRootCanvas) break;
            }
            return a;
        }

        // The depth test each graphic is drawn with: the material's own unity_GUIZTestMode, else (0) the canvas's.
        private static string ZTests(in Element e)
        {
            int canvas = 0, lequal = 0, always = 0, other = 0;
            var odd = new List<string>();
            var shaders = new HashSet<string>();
            if (e.Rect != null)
                foreach (var g in e.Rect.GetComponentsInChildren<Graphic>(false))
                {
                    if (!g.enabled) continue;
                    Material m = g.materialForRendering;
                    if (m != null && m.shader != null) shaders.Add(m.shader.name);
                    int z = m != null ? m.GetInt("unity_GUIZTestMode") : 0;
                    if (z == 0) canvas++;
                    else if (z == (int)CompareFunction.LessEqual) lequal++;
                    else if (z == (int)CompareFunction.Always) { always++; if (odd.Count < 3) odd.Add(g.name); }
                    else { other++; if (odd.Count < 3) odd.Add($"{g.name} ({(CompareFunction)z})"); }
                }
            if (e.Meshes != null)
                foreach (var r in e.Meshes)
                {
                    if (r == null || r.sharedMaterial == null) continue;
                    int z = r.sharedMaterial.GetInt("unity_GUIZTestMode");
                    if (z == (int)CompareFunction.LessEqual) lequal++;
                    else if (z == (int)CompareFunction.Always) { always++; odd.Add(r.name); }
                    else { other++; odd.Add($"{r.name} ({(z == 0 ? "UNSET: whatever the last canvas left" : ((CompareFunction)z).ToString())})"); }
                }
            var sb = new StringBuilder("depth test: ");
            var parts = new List<string>();
            if (canvas > 0) parts.Add($"{canvas} by the canvas (LessEqual)");
            if (lequal > 0) parts.Add($"{lequal} LessEqual");
            if (always > 0) parts.Add($"{always} ALWAYS ON TOP");
            if (other > 0) parts.Add($"{other} other");
            sb.Append(parts.Count > 0 ? string.Join(", ", parts) : "nothing drawn");
            if (odd.Count > 0) sb.Append(" [" + string.Join(", ", odd) + "]");
            // A shader of the game's own may set its depth test in its code, whatever the property says.
            if (shaders.Count > 0) sb.Append(" (shaders " + string.Join(", ", shaders) + ")");
            return sb.ToString();
        }

        // A hand between the eye and the element's middle: its middle within half a hand length of that line, nearer.
        private static string Hands(Vector3 eye, Vector3 centre)
        {
            Vector3 d = centre - eye;
            float dist = d.magnitude;
            if (dist < 1e-3f) return "";
            d /= dist;
            var l = new List<string>();
            for (int i = 0; i < 2; i++)
            {
                bool left = i == 0;
                if (!HandRig.HandFrame(left, out Vector3 w, out Vector3 f, out Vector3 n, out float len)) continue;
                Vector3 mid = w + f * (0.45f * len) - n * (0.1f * len);
                float t = Vector3.Dot(mid - eye, d);
                float off = Vector3.Distance(mid, eye + d * t);
                if (off > 0.5f * len) continue;
                bool weapon = left == VRConfig.LeftHanded;
                string who = $"the {(left ? "left" : "right")} ({(weapon ? "weapon" : "free")}) hand";
                l.Add(t < dist - 0.01f ? $"BEHIND {who} ({t:0.00} m, {off * 100f:0.0} cm off the line)"
                                       : $"in front of {who} ({t:0.00} m)");
            }
            return l.Count > 0 ? "; " + string.Join(", ", l) : "; no hand on its line";
        }

        private static string Report()
        {
            var els = Elements();
            if (els.Count == 0) return "huddepth: no body HUD yet";
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            var sb = new StringBuilder();
            foreach (var e in els)
            {
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append(e.Name).Append(": ");
                if (!e.Shown) { sb.Append("not shown"); continue; }
                Vector3 c = Centre(e);
                sb.Append($"shown, alpha {e.Alpha:0.00}, {Vector3.Distance(eye, c):0.00} m from the eye, order {e.Order}; ").Append(ZTests(e));
                if (e.Depth != null) sb.Append($"; depth backing {(e.Depth.On ? $"ON ({e.Depth.Note})" : "off")}");
                else if (e.Name == "loot") sb.Append($"; depth backings {BodyHud.Instance.Feed.BackingsOn} on");
                if (e.Wall != null) sb.Append($"; wall: {e.Wall.Note}");
                sb.Append(Hands(eye, c));
            }
            sb.Append(" | two-hand glint: ").Append(GripGlint.Note);
            return sb.ToString();
        }

        // ---- Test: a fake hand between the eye and an element

        private static string Cover(string target, string handArg, string gapArg)
        {
            if (!VR.HeadRig.HasPose) return "no head pose";
            if (!Find(target, out Element e, out Vector3 centre)) return $"no element {target} (card, plate, medallion, loot, plaque, rank, rosary1..5)";
            if (!e.Shown) return $"{target} is not shown";
            bool weapon = handArg != null ? handArg == "weapon" : target == "plate" || target == "medallion";
            float gap = 0.12f;
            if (gapArg != null) gap = float.Parse(gapArg, CultureInfo.InvariantCulture) / 100f;
            else if (handArg != null && handArg != "free" && handArg != "weapon") gap = float.Parse(handArg, CultureInfo.InvariantCulture) / 100f;
            bool left = weapon == VRConfig.LeftHanded;

            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            Vector3 to = centre - eye;
            float dT = to.magnitude;
            Vector3 dir = to / Mathf.Max(dT, 1e-3f);
            float dh = Mathf.Clamp(gap > 0f ? Mathf.Min(dT - gap, 0.55f) : dT - gap, 0.2f, 0.8f);
            Vector3 mid = eye + dir * dh;
            string r = PutHand(left, weapon, mid, out float miss);
            return $"{target} at {dT:0.00} m: the {(left ? "left" : "right")} ({(weapon ? "weapon" : "free")}) hand's middle {dh:0.00} m along its line " +
                   $"({(dh < dT ? "in front of it" : "BEHIND it")}), {miss * 100f:0.0} cm from where it was sent; {r}";
        }

        private static string Show()
        {
            if (!VR.HeadRig.HasPose) return "no head pose";
            // Right-handed: handfake show (the free left hand 50 cm ahead, the back of the hand, where the bracer's plate
            // is, toward the eyes). Left-handed, the free right hand there too; it only turns by its aim (no roll): its
            // back toward the eyes, fingers out to the right, raised 30 degrees.
            if (!VRConfig.LeftHanded) return Dev.DevCommands.Run("handfake", "show");
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 mid = VR.HeadRig.HeadWorldPosition + yaw * new Vector3(0.02f, 0.02f, 0.5f);
            string r = PutHand(false, false, mid, out float miss);
            return $"the free (right) hand shows its back, 50 cm ahead ({miss * 100f:0.0} cm off); {r}";
        }

        // handfake show and handfake gunside put a hand in a fixed pose over any other; handfake has no way to drop one
        // alone (only "handfake on", which drops them all), so the hand this test moves drops its own.
        private static readonly FieldInfo FakeShowField = typeof(HandRig).GetField("FakeShow", BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly FieldInfo FakeGunSideField = typeof(HandRig).GetField("FakeGunSide", BindingFlags.NonPublic | BindingFlags.Static);

        // The fake controller moved until the middle of that hand is on the point (the hand frame is a fixed offset
        // from the controller: three corrections are plenty). Free hand: its back toward the eye; weapon hand: aiming
        // ahead.
        private static string PutHand(bool left, bool weapon, Vector3 mid, out float miss)
        {
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 b = Quaternion.Inverse(yaw) * (head - mid);
            float g = VRConfig.GripPitch.Value;
            // handfake reads its numbers in the system's culture.
            var cul = CultureInfo.CurrentCulture;
            string F(float v) => v.ToString("0.####", cul);
            // Left: rotation yaw * Euler(pitch, turn, 0), its back (controller -x) toward b. Right: the aim's yaw, its back
            // (controller +x) toward b.
            float turn = weapon ? 0f : Mathf.Atan2(b.z, -b.x) * Mathf.Rad2Deg;
            float aim = weapon ? 0f : Mathf.Atan2(-b.z, b.x) * Mathf.Rad2Deg;
            if (left) FakeShowField?.SetValue(null, false);
            else FakeGunSideField?.SetValue(null, false);
            Vector3 pos = Quaternion.Inverse(yaw) * (mid - head); // the controller, head's yaw frame
            Vector3 rightRest = new Vector3(0.2f, -0.3f, 0.35f);
            if (!left) Dev.DevCommands.Run("handfake", "aim", F(aim), weapon ? "0" : "30");
            miss = float.NaN;
            for (int k = 0; k < 4; k++)
            {
                if (left) Dev.DevCommands.Run("handfake", "left", F(pos.x), F(pos.y), F(pos.z), F(-g), F(turn), "0");
                else Dev.DevCommands.Run("handfake", "rightpos", F(pos.x - rightRest.x), F(pos.y - rightRest.y), F(pos.z - rightRest.z));
                if (!HandRig.HandFrame(left, out Vector3 w, out Vector3 f, out Vector3 n, out float len)) return "no hand frame (fake hands off?)";
                Vector3 got = w + f * (0.45f * len) - n * (0.1f * len);
                Vector3 d = mid - got;
                miss = d.magnitude;
                if (miss < 0.002f || k == 3) break;
                pos += Quaternion.Inverse(yaw) * d;
            }
            return left ? $"handfake left {F(pos.x)} {F(pos.y)} {F(pos.z)} {F(-g)} {F(turn)} 0"
                        : $"handfake rightpos {F(pos.x - rightRest.x)} {F(pos.y - rightRest.y)} {F(pos.z - rightRest.z)}, aim {F(aim)} {(weapon ? "0" : "30")}";
        }
    }

    // An invisible quad just behind a plate that writes depth and leaves the colour as it is: what is drawn after the
    // plate and farther (the floating panel, a held card, another HUD element) is hidden there, as behind a real card.
    // Automatic (Fit set): it covers that rect, and is on while the rect is drawn more than half opaque. Else its owner
    // places it.
    [DefaultExecutionOrder(10070)] // after the HUD set this frame's sizes and alphas (BodyHud 10040, Rosary 10020)
    internal sealed class DepthBacking : MonoBehaviour
    {
        private static Material material;
        private static Mesh quad;
        private static bool warned;

        private MeshRenderer mr;
        private readonly Vector3[] corners = new Vector3[4];
        private Vector2 size;

        /// <summary>The rect it backs, refitted each frame (null: placed by its owner).</summary>
        public RectTransform Fit;
        /// <summary>How far behind the plate it writes depth, in its parent's units.</summary>
        public float Back = 12f;

        public bool On => mr != null && mr.enabled;
        public string Note
        {
            get
            {
                Vector3 s = transform.lossyScale;
                Vector3 p = transform.parent != null ? transform.parent.lossyScale : Vector3.one;
                return $"{Mathf.Abs(s.x) * 100f:0.0} x {Mathf.Abs(s.y) * 100f:0.0} cm, {Back * Mathf.Abs(p.z) * 1000f:0.0} mm behind";
            }
        }

        /// <summary>A backing under parent (a canvas, or a plate in one), drawn with that canvas's order; null if the
        /// depth-only shader is missing (warned once: the HUD then shows as before, the panel may cover it).</summary>
        public static DepthBacking Add(Transform parent, RectTransform fit, int order, float back)
        {
            Material m = Writer();
            if (m == null) return null;
            var go = new GameObject("SulfurVR Depth") { layer = parent.gameObject.layer };
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = Quad();
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = m;
            r.sortingOrder = order;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            r.lightProbeUsage = LightProbeUsage.Off;
            r.reflectionProbeUsage = ReflectionProbeUsage.Off;
            r.enabled = false;
            var b = go.AddComponent<DepthBacking>();
            b.mr = r;
            b.Fit = fit;
            b.Back = back;
            return b;
        }

        private static Material Writer()
        {
            if (material != null || warned) return material;
            var sh = Shader.Find("Hidden/Internal-Colored");
            if (sh == null)
            {
                if (!warned) Plugin.Log.LogWarning("HUD depth: shader Hidden/Internal-Colored not found, the body HUD writes no depth (the floating panel may cover it).");
                warned = true;
                return null;
            }
            material = new Material(sh) { name = "SulfurVR HUD Depth", renderQueue = 3000 };
            material.hideFlags = HideFlags.DontUnloadUnusedAsset;
            material.SetInt("_SrcBlend", (int)BlendMode.Zero); // colour as it was
            material.SetInt("_DstBlend", (int)BlendMode.One);
            material.SetInt("_ZWrite", 1);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            material.SetInt("_Cull", (int)CullMode.Off); // a mirrored plate (left-handed) shows its other face
            material.SetColor("_Color", new Color(0f, 0f, 0f, 0f));
            return material;
        }

        private static Mesh Quad()
        {
            if (quad != null) return quad;
            quad = new Mesh { name = "SulfurVR HUD Depth" };
            quad.vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) };
            quad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            quad.RecalculateBounds();
            quad.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return quad;
        }

        private void LateUpdate()
        {
            if (Fit == null) return;
            bool on = Fit.gameObject.activeInHierarchy && HudDepth.AlphaOf(Fit) > 0.5f;
            if (on)
            {
                Fit.GetWorldCorners(corners);
                Transform p = transform.parent;
                Vector2 min = p.InverseTransformPoint(corners[0]), max = min;
                for (int i = 1; i < 4; i++)
                {
                    Vector2 l = p.InverseTransformPoint(corners[i]);
                    min = Vector2.Min(min, l); max = Vector2.Max(max, l);
                }
                Set(min, max);
            }
            if (mr.enabled != on) mr.enabled = on;
        }

        /// <summary>Placed by its owner: the rect [min, max] in its parent's frame; on or off.</summary>
        public void Place(Vector2 min, Vector2 max, bool on)
        {
            if (on) Set(min, max);
            if (mr.enabled != on) mr.enabled = on;
        }

        private void Set(Vector2 min, Vector2 max)
        {
            Vector2 c = (min + max) * 0.5f, s = max - min;
            transform.localPosition = new Vector3(c.x, c.y, Back);
            if (s != size)
            {
                size = s;
                transform.localScale = new Vector3(Mathf.Max(s.x, 1e-4f), Mathf.Max(s.y, 1e-4f), 1f);
            }
        }
    }

    // Near a wall, a HUD element along the eye's line comes in front of it: a ball as wide as half the distance between
    // the eyes is swept from the middle of the eyes to its corners and middle where it would be (so it covers what
    // either eye sees of it; what the ball already touches at the eye, a plain line instead); the nearest hit (less a
    // margin) sets how much of its distance it keeps. It comes in at
    // once, keeps the nearest spot of the last 0.2 s (no sawtooth at a wall's edge), then goes back out in about a
    // second once the wall is gone.
    // What pulls it in: what stays put, as a wall does - the level, its doodads (crates, pillars, furniture), what
    // breaks and what is used (chests, doors). Never a creature: an enemy in the face hides the HUD as any real thing
    // in front of it would, the HUD does not jump about as enemies walk past. Never the player, his gun or what he holds.
    internal sealed class WallPull
    {
        private const float Margin = 0.02f, Back = 0.25f, Hold = 0.2f;
        /// <summary>The swept ball's radius: half the distance between the eyes.</summary>
        public const float Radius = 0.032f;
        private static readonly RaycastHit[] Hits = new RaycastHit[16];
        private static int mask;
        private static GameManager maskFor;
        private static string maskText = "";
        private int frame = -1;
        private float heldUntil = -1f;
        private Collider hit;

        /// <summary>The share of its distance the element keeps now (1: no wall).</summary>
        public float Ratio { get; private set; } = 1f;
        public float Min { get; private set; } = 1f;
        public string Note => Ratio > 0.999f ? $"no wall in the way (checks {maskText})"
            : $"pulled in to {Ratio * 100f:0}% of its distance by {(hit != null ? $"{hit.name} [{LayerMask.LayerToName(hit.gameObject.layer)}]" : "?")}{(Ratio <= Min + 1e-3f ? " (as near as it comes: the wall cuts it)" : "")}";

        public void Reset() { Ratio = 1f; hit = null; heldUntil = -1f; }

        // The level (GameManager.geometryLayer) and the still things in it, as the game names their layers.
        internal static int Mask(GameManager gm)
        {
            if (gm == maskFor) return mask;
            maskFor = gm;
            int m = gm.geometryLayer.value;
            foreach (string n in new[] { "StaticDoodad", "Breakable", "Interactable" })
            {
                int l = LayerMask.NameToLayer(n);
                if (l >= 0) m |= 1 << l;
            }
            int entities = LayerMask.NameToLayer("Entities"), player = LayerMask.NameToLayer("Player");
            if (entities >= 0) m &= ~(1 << entities);
            if (player >= 0) m &= ~(1 << player);
            m &= ~(1 << 2); // not Ignore Raycast
            if (VRUI.PanelLayer >= 0) m &= ~(1 << VRUI.PanelLayer); // nor the mod's panel
            var names = new List<string>();
            for (int i = 0; i < 32; i++)
                if ((m & (1 << i)) != 0) { string n = LayerMask.LayerToName(i); names.Add(string.IsNullOrEmpty(n) ? i.ToString() : n); }
            maskText = string.Join("/", names);
            mask = m;
            return m;
        }

        internal static bool Own(Collider c, Player p)
        {
            if (p == null) return false;
            Transform t = c.transform;
            if (t.IsChildOf(p.transform) || (p.weaponsRoot != null && t.IsChildOf(p.weaponsRoot)) || c == p.hitboxCollider) return true;
            Unit u = p.playerUnit;
            return u != null && (t.IsChildOf(u.transform) || (c.attachedRigidbody != null && c.attachedRigidbody == u.Rigidbody));
        }

        /// <summary>pts[0..n): the element's corners and middle where it wants to be; minRatio: the nearest it may come.</summary>
        public float Update(Vector3 eye, Vector3[] pts, int n, float minRatio)
        {
            float target = 1f;
            Collider by = null;
            var gm = StaticInstance<GameManager>.Instance;
            if (gm != null)
            {
                int m = Mask(gm);
                Player p = gm.PlayerScript;
                for (int i = 0; i < n; i++)
                {
                    Vector3 d = pts[i] - eye;
                    float len = d.magnitude;
                    if (len < 1e-3f) continue;
                    Vector3 dir = d / len;
                    int k = Physics.SphereCastNonAlloc(eye, Radius, dir, Hits, len + Margin, m, QueryTriggerInteraction.Ignore);
                    bool touching = false;
                    for (int j = 0; j < k; j++)
                    {
                        Collider c = Hits[j].collider;
                        if (c == null || Own(c, p)) continue;
                        // Already touching the ball at the eye (the head leaning on a door frame, peeking round a corner):
                        // a sweep says distance 0 whatever the direction. The line alone tells whether it is in the way.
                        if (Hits[j].distance <= 0f) { touching = true; continue; }
                        float r = (Hits[j].distance - Margin) / len;
                        if (r < target) { target = r; by = c; }
                    }
                    if (!touching) continue;
                    k = Physics.RaycastNonAlloc(eye, dir, Hits, len + Margin, m, QueryTriggerInteraction.Ignore);
                    for (int j = 0; j < k; j++)
                    {
                        Collider c = Hits[j].collider;
                        if (c == null || Hits[j].distance <= 0f || Own(c, p)) continue;
                        float r = (Hits[j].distance - Margin) / len;
                        if (r < target) { target = r; by = c; }
                    }
                }
            }
            Min = Mathf.Clamp01(minRatio);
            target = Mathf.Clamp(target, Min, 1f);
            float now = Time.unscaledTime;
            if (target <= Ratio)
            {
                Ratio = target;
                hit = by;
                heldUntil = now + Hold;
            }
            else if (frame != Time.frameCount && now >= heldUntil)
            {
                Ratio += (target - Ratio) * (1f - Mathf.Exp(-Mathf.Min(Time.unscaledDeltaTime, 0.1f) / Back));
                if (target - Ratio < 0.01f) { Ratio = target; if (target >= 1f) hit = null; }
            }
            frame = Time.frameCount;
            return Ratio;
        }
    }
}
