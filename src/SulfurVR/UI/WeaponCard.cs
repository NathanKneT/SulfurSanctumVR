using System.Collections.Generic;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Weapons;
using PerfectRandom.Sulfur.Gameplay;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The weapon card: beside the weapon hand, the held gun's ammo as the flat HUD shows it at the bottom right: the
    // game's own counter (the revolver's cylinder, a drum, the column of bullets) in the level's HUD colour, and the
    // reserve (the ammo's icon and number) beside it, at a size read at a glance; it pulses while the gun reloads. Only
    // with a gun in hand, and nothing else (second layout, 2 December: "less on it, nothing twice"): the weapon's rank is
    // on the rosary, over the medallion of the weapon in hand; the coins are with the health on the bracer.
    // Headset feedback (2 December): the count "slides into the gun's model, I can't see how many bullets I have". The
    // old counter was a 5 cm canvas fixed in the gun's own frame (40 % of the way from the wrist to the muzzle, 4 cm
    // aside, 3.5 cm up), depth-tested against the gun and turned with it: a wide gun (the revolver's cylinder, a rifle's
    // receiver), the game's reload and recoil animations moving the muzzle, or a rolled wrist put it inside the model;
    // its digits were about 5 mm (0.7 degree), the reserve's smaller still in a column of bullets.
    //
    // Placed from the eye, not from the gun: beside the hand, on the side toward the body's middle (left of a right
    // hand, right of a left one), level with it when nothing is there, else a little above or below. Every 0.1 s it
    // looks from the eye at what the card would overlap: a spot where a part of the gun or a hand is nearer than the
    // card is never taken; one where the card would cover the gun (and the game's ammo some guns show on the model), the
    // bracer's plate or the free hand costs more, as much as it covers, and so does one over where the gun points (a
    // gun raised to the eye) or at the edge of the lenses (never where the eyes look: the card is read by looking at
    // it); then the spot nearest the hand.
    // It holds its spot until another is clearly better, and glides there. It faces the eyes and stays upright with the
    // head (never tilted with the gun), at a fixed size to the eye (digits about 1 degree), a few centimetres nearer
    // than the hand. It is a card in the scene, depth-tested (headset test, 2 December: drawn over everything, it
    // showed over a hand passing in front of it): a hand or the gun in front hides it while it moves off, and it hides
    // what is behind it, the floating panel included (an invisible backing writes depth just behind it: HudDepth). Near
    // a wall it comes in front of it, nearer and smaller (the same size to the eye), down to 22 cm.
    //
    // Why it is there (lore): it is the rosary's plaque. The rosary is where the priest's weapons live, and its teal
    // plaque with the gold edge already tells a weapon's rounds when its medallion is pointed at; for the weapon in hand
    // it stays out beside the hand.
    internal sealed class WeaponCard
    {
        // Canvas units: a hundredth of a degree as seen from the eye.
        private const float DegPerUnit = 0.01f;
        private const float Pad = 40f, Edge = 10f, Between = 40f;
        /// <summary>The largest the game's counter (its bullets and frame) is drawn on the card (units).</summary>
        public static readonly Vector2 CounterArea = new Vector2(640f, 520f);
        // The reserve: digits about 1.1 degrees tall (cap height 0.72 of the font size), the ammo's icon beside them.
        private const float ReserveFont = 150f, IconSize = 120f, IconGap = 20f;
        // The spots tried: the side of the hand toward the body's middle, phi degrees below level (negative: above), the
        // card's near edge gap degrees from the middle of the hand.
        private static readonly float[] Phis = { 0f, 20f, -20f, 40f, -40f, 60f, -60f, 75f, -75f, 90f, -90f };
        private static readonly float[] Gaps = { 3f, 5f, 7f, 9f, 11f, 13f, 15f, 17f, 19f, 22f, 25f, 28f };

        private static readonly Color Teal = new Color(0.07f, 0.17f, 0.18f, 0.92f);
        private static readonly Color Gold = new Color(0.98f, 0.66f, 0.25f, 1f);

        private readonly GameObject go;
        private readonly RectTransform root, border, back, ammo, reserveRow;
        private readonly CanvasGroup group, ammoGroup;
        private readonly TextMeshProUGUI reserveText;
        private readonly Image reserveIcon;

        /// <summary>The drawn size of each of the game's counters on the card (BodyHud fits them).</summary>
        public readonly Dictionary<RectTransform, Vector2> Fitted = new Dictionary<RectTransform, Vector2>();
        public RectTransform Ammo => ammo;

        // Content
        private Vector2 size = new Vector2(600f, 300f);
        private bool hasAmmo, hasReserve, reloading, filled, frozen, side;
        private RectTransform counter;
        private AmmoCounter counterAc;
        private bool laidOut, layoutReserve;
        private Vector2 layoutA;
        private string layoutText;
        private TMP_FontAsset layoutFont;

        // Placement
        private int phiIndex = -1, gapIndex = -1;
        private Vector2 offset;                     // degrees: along the inner side, up
        private bool placedOnce;
        private float nextSolve;
        private int smoothedFrame = -1;
        private string lastWhy = "";

        public bool Shown => go.activeSelf;
        private bool SpotHeld => frozen || TestHold;
        private readonly DepthBacking depth;
        private readonly WallPull wall = new WallPull();
        private readonly Vector3[] wallPts = new Vector3[5];
        /// <summary>Nearest a wall brings the card (metres from the eye).</summary>
        private const float WallNear = 0.22f;

        /// <summary>Test hook (huddepth hold): the spot kept, the card no longer dodges what comes in front of it.</summary>
        internal static bool TestHold;
        public RectTransform Root => root;
        public float Alpha => group.alpha;
        public DepthBacking Depth => depth;
        public WallPull Wall => wall;
        public string HiddenWhy { get; private set; } = "not placed yet";

        public WeaponCard(int layer)
        {
            go = new GameObject("SulfurVR Weapon Card", typeof(RectTransform)) { layer = layer };
            Object.DontDestroyOnLoad(go);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 12; // over the loot lines (11) where they meet (LootFeed: the drawing order)
            group = go.AddComponent<CanvasGroup>();
            group.interactable = false; group.blocksRaycasts = false;
            root = (RectTransform)go.transform;
            root.sizeDelta = size;
            border = Plaque("Border", root, Gold);
            back = Plaque("Back", root, Teal);
            depth = DepthBacking.Add(root, border, 12, HudDepth.CardBack);
            ammo = Child("Ammo", root);
            ammoGroup = ammo.gameObject.AddComponent<CanvasGroup>();
            ammoGroup.interactable = false; ammoGroup.blocksRaycasts = false;
            reserveRow = Child("Reserve", root);
            reserveIcon = Child("Icon", reserveRow).gameObject.AddComponent<Image>();
            reserveIcon.raycastTarget = false;
            reserveIcon.preserveAspect = true;
            reserveText = Text("Count", reserveRow, ReserveFont, TextAlignmentOptions.MidlineLeft);
            go.SetActive(false);
        }

        private static RectTransform Child(string name, RectTransform parent)
        {
            var c = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
            var rt = (RectTransform)c.transform;
            rt.SetParent(parent, false);
            return rt;
        }

        private RectTransform Plaque(string name, RectTransform parent, Color c)
        {
            var rt = Child(name, parent);
            var img = rt.gameObject.AddComponent<Image>();
            img.color = c;
            img.raycastTarget = false;
            return rt;
        }

        private TextMeshProUGUI Text(string name, RectTransform parent, float fontSize, TextAlignmentOptions align)
        {
            var rt = Child(name, parent);
            var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
            t.fontSize = fontSize;
            t.alignment = align;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.overflowMode = TextOverflowModes.Overflow;
            t.raycastTarget = false;
            t.color = Gold;
            return t;
        }

        public void Hide(string why)
        {
            HiddenWhy = why;
            if (go.activeSelf) go.SetActive(false);
            placedOnce = false;
            wall.Reset();
        }

        // ---- What it shows (each frame, from BodyHud)

        /// <summary>Fills the card; false (and hidden) without a gun in hand.</summary>
        public bool Refresh(PlayerHUD hud, float alpha, bool freeze)
        {
            Holdable held = Hands.HandRig.Held;
            var weapon = held as Weapon;

            // A quick melee swaps the gun for the knife for a moment (the game's HUD keeps its counter meanwhile): the
            // card keeps what it showed and where, so it neither shrinks nor moves away and back with each swing.
            frozen = freeze && filled && go.activeSelf;
            if (frozen) { group.alpha = alpha; return true; }

            // The game's counter of the held gun: it shows the active one and hides the others itself.
            counter = null;
            for (int i = 0; i < ammo.childCount; i++)
            {
                var c = ammo.GetChild(i);
                if (c.gameObject.activeSelf) { counter = (RectTransform)c; break; }
            }
            hasAmmo = counter != null && weapon != null && !weapon.IsMelee && !(weapon is ThrowableWeapon) && Fitted.ContainsKey(counter);
            if (!hasAmmo) { filled = false; Hide("no gun in hand"); return false; }
            if (!go.activeSelf) go.SetActive(true);
            group.alpha = alpha;
            filled = true;

            TMP_FontAsset font = BodyHud.GameFont;
            if (font != null && reserveText.font != font) reserveText.font = font;

            reloading = weapon.isReloading;
            ammoGroup.alpha = reloading ? 0.55f + 0.45f * (0.5f + 0.5f * Mathf.Cos(Time.unscaledTime * Mathf.PI * 2f * 1.6f)) : 1f;

            // The reserve, from the game's own counter (its text and icon are off there, drawn here at a readable size).
            if (counterAc == null || counterAc.transform != counter) counterAc = counter.GetComponent<AmmoCounter>();
            var item = weapon.inventoryItem;
            hasReserve = counterAc != null && counterAc.storageText != null && item != null && item.UsesResource != 0
                         && !string.IsNullOrEmpty(counterAc.storageText.text);
            if (reserveRow.gameObject.activeSelf != hasReserve) reserveRow.gameObject.SetActive(hasReserve);
            if (hasReserve)
            {
                string s = counterAc.storageText.text;
                if (!string.Equals(reserveText.text, s)) reserveText.text = s;
                reserveText.color = counterAc.storageText.color;
                var icon = counterAc.ammoTypeIcon;
                if (icon != null)
                {
                    if (reserveIcon.sprite != icon.sprite) reserveIcon.sprite = icon.sprite;
                    reserveIcon.color = icon.color;
                }
                reserveIcon.enabled = reserveIcon.sprite != null;
            }

            Layout();
            return true;
        }

        // The counter, and the reserve beside it as on the flat HUD: at its foot on the left for a tall column of
        // bullets, under it for a wide one (a drum, a cylinder).
        private void Layout()
        {
            Vector2 a = Fitted.TryGetValue(counter, out var f) ? f : Vector2.zero;
            string text = hasReserve ? reserveText.text : null;
            if (laidOut && a == layoutA && hasReserve == layoutReserve && string.Equals(text, layoutText) && reserveText.font == layoutFont) return;
            laidOut = true; layoutA = a; layoutReserve = hasReserve; layoutText = text; layoutFont = reserveText.font;

            float textW = 0f;
            if (hasReserve)
            {
                try { textW = reserveText.GetPreferredValues(text).x; } catch { textW = ReserveFont * 0.6f * text.Length; }
            }
            float rowW = hasReserve ? IconSize + IconGap + textW : 0f, rowH = hasReserve ? ReserveFont * 1.2f : 0f;
            side = hasReserve && a.y > a.x * 1.4f;
            float w, h;
            if (side) { w = rowW + Between + a.x; h = Mathf.Max(a.y, rowH); }
            else { w = Mathf.Max(a.x, rowW); h = a.y + (hasReserve ? Between + rowH : 0f); }
            w = Mathf.Max(w, 260f) + 2f * Pad;
            h += 2f * Pad;
            size = new Vector2(w, h);
            root.sizeDelta = size;
            border.sizeDelta = size;
            back.sizeDelta = size - new Vector2(2f * Edge, 2f * Edge);
            ammo.sizeDelta = a;
            float left = -w * 0.5f + Pad, top = h * 0.5f - Pad, bottom = -h * 0.5f + Pad;
            if (side)
            {
                ammo.anchoredPosition = new Vector2(w * 0.5f - Pad - a.x * 0.5f, 0f);
                reserveRow.anchoredPosition = new Vector2(left + rowW * 0.5f, bottom + rowH * 0.5f);
            }
            else
            {
                ammo.anchoredPosition = new Vector2(0f, top - a.y * 0.5f);
                reserveRow.anchoredPosition = new Vector2(0f, bottom + rowH * 0.5f);
            }
            reserveRow.sizeDelta = new Vector2(rowW, rowH);
            var ir = reserveIcon.rectTransform;
            ir.sizeDelta = new Vector2(IconSize, IconSize);
            ir.anchoredPosition = new Vector2(-rowW * 0.5f + IconSize * 0.5f, 0f);
            var tr = reserveText.rectTransform;
            tr.pivot = new Vector2(0f, 0.5f);
            tr.sizeDelta = new Vector2(Mathf.Max(textW, 10f), rowH);
            tr.anchoredPosition = new Vector2(-rowW * 0.5f + IconSize + IconGap, 0f);
        }

        // ---- Where it goes (after the hand rig placed the hands, and again right before rendering)

        private struct Frame
        {
            public Vector3 Eye, Mid, V, Inner, Up, HeadFwd, HeadUp;
            public float Dist;
        }

        private bool MakeFrame(out Frame fr)
        {
            fr = default;
            bool lh = VRConfig.LeftHanded;
            if (!VR.HeadRig.HasPose || !Hands.HandRig.HandFrame(lh, out Vector3 w, out Vector3 f, out Vector3 n, out float L)) return false;
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            Quaternion head = VR.HeadRig.HeadWorldRotation;
            Vector3 mid = w + f * (0.45f * L) - n * (0.1f * L); // the middle of the hand
            Vector3 to = mid - eye;
            float d = to.magnitude;
            if (d < 0.05f) return false;
            Vector3 v = to / d, hu = head * Vector3.up;
            Vector3 r = Vector3.Cross(hu, v);
            if (r.sqrMagnitude < 1e-6f) r = head * Vector3.right;
            r.Normalize();
            fr.Eye = eye; fr.Mid = mid; fr.V = v; fr.Up = Vector3.Cross(v, r); fr.Inner = lh ? r : -r;
            fr.HeadFwd = head * Vector3.forward; fr.HeadUp = hu;
            // Test hook (ammohud look): the eyes on the card's centre. The fake hands follow the head's heading, so a
            // fake head can never look straight at the card; this turns only the gaze the spots are judged by.
            if (TestLook && placedOnce && (root.position - eye).sqrMagnitude > 1e-4f) fr.HeadFwd = (root.position - eye).normalized;
            fr.Dist = Mathf.Clamp(d - 0.03f, 0.28f, 0.7f);
            return true;
        }

        /// <summary>Test hook: the card's spot judged as if the eyes looked straight at it.</summary>
        internal static bool TestLook;

        private Vector2 Target(int pi, int gi)
        {
            float phi = Phis[pi] * Mathf.Deg2Rad;
            float c = Mathf.Abs(Mathf.Cos(phi)), s = Mathf.Abs(Mathf.Sin(phi));
            float theta = Gaps[gi] + c * size.x * DegPerUnit * 0.5f + s * size.y * DegPerUnit * 0.5f;
            return new Vector2(theta * Mathf.Cos(phi), -theta * Mathf.Sin(phi));
        }

        private static void Pose(in Frame fr, Vector2 off, out Vector3 centre, out Vector3 fwd, out Vector3 up)
        {
            Vector3 dir = (fr.V + fr.Inner * Mathf.Tan(off.x * Mathf.Deg2Rad) + fr.Up * Mathf.Tan(off.y * Mathf.Deg2Rad)).normalized;
            centre = fr.Eye + dir * fr.Dist;
            fwd = dir;
            up = Vector3.ProjectOnPlane(fr.HeadUp, fwd);
            if (up.sqrMagnitude < 1e-6f) up = fr.Up;
            up.Normalize();
        }

        public void Place()
        {
            if (!go.activeSelf) return;
            if (!MakeFrame(out Frame fr)) { HiddenWhy = "no hand or head pose"; group.alpha = 0f; return; }
            // The spot is kept during a quick melee (the gun put away, the knife swinging through, for a moment); it
            // still follows the hand. (The recoil's lift is taken out of what the gun hides: Gather.)
            if (!placedOnce || (!SpotHeld && Time.unscaledTime >= nextSolve))
            {
                nextSolve = Time.unscaledTime + 0.1f;
                // Judged where the card is drawn: nearer when a wall pulled it in, so a hand between the pulled card
                // and the wall is behind it (the card hides it), not in front of it.
                Frame pulled = fr;
                pulled.Dist *= wall.Ratio;
                Solve(pulled);
            }
            Vector2 target = Target(phiIndex, gapIndex);
            if (!placedOnce) { offset = target; placedOnce = true; }
            else if (smoothedFrame != Time.frameCount)
            {
                smoothedFrame = Time.frameCount;
                offset = Vector2.Lerp(offset, target, 1f - Mathf.Exp(-Time.unscaledDeltaTime / 0.09f));
            }
            Pose(fr, offset, out Vector3 c, out Vector3 fwd, out Vector3 up);
            // A wall between the eye and where the card would be (its corners and middle): nearer, as much smaller.
            float unit = fr.Dist * Mathf.Tan(DegPerUnit * Mathf.Deg2Rad);
            Vector3 hx = Vector3.Cross(up, fwd) * (size.x * 0.5f * unit), hy = up * (size.y * 0.5f * unit);
            wallPts[0] = c; wallPts[1] = c - hx - hy; wallPts[2] = c + hx - hy; wallPts[3] = c - hx + hy; wallPts[4] = c + hx + hy;
            float k = wall.Update(fr.Eye, wallPts, 5, WallNear / fr.Dist);
            root.SetPositionAndRotation(fr.Eye + (c - fr.Eye) * k, Quaternion.LookRotation(fwd, up));
            root.localScale = Vector3.one * (unit * k);
            HiddenWhy = "";
        }

        // ---- What is between the eye and the card
        //
        // Everything is seen from the eye, flattened onto a plane ahead toward the hand (x toward the body's middle, y
        // up): each part of the gun (or the drawn blade), each hand, the bracer and its plate becomes a convex outline
        // with its nearest distance; the card, for each spot tried, its own outline, half a degree wider all round. What
        // counts is how much of the card each outline overlaps (so a thin barrel or a front sight is never missed between
        // test points), and whether that thing is nearer than the card (it hides that part of the card: the card is
        // depth-tested) or farther (the card hides it).

        private const int KindGun = 0, KindWeaponHand = 1, KindFreeHand = 2, KindBracer = 3;
        private const float MarginDeg = 0.5f;

        private struct Outline { public int Start, Count, Kind, Part; public float Near; public Vector2 Min, Max; public string Name; }

        private sealed class BoneSet { public Bounds[] Boxes; public bool[] Has; public int Count; }

        // A mesh of the held item: a plain mesh by its box in its own frame; a skinned one, when its mesh can be read, by
        // a box per bone (the vertices that bone moves most, in the bone's frame), so it follows the game's animations
        // (the revolver's cylinder swung out to reload); else by its bounds, recomputed each frame while it is held
        // (the game leaves them a fixed box round its rig otherwise).
        private sealed class Part
        {
            public Renderer R; public string Name; public Mesh Mesh;
            public SkinnedMeshRenderer S; public Transform[] Bones; public BoneSet Set;
            public bool HasLast; public Bounds Last;
            public bool Seen; public Bounds World; // where it was this time (for the report)
            public bool Blade;                     // the drawn blade (in the own hand, never lifted by the recoil)
        }

        private readonly List<Part> parts = new List<Part>();
        private readonly List<Outline> outlines = new List<Outline>();
        private readonly List<Vector2> outlinePts = new List<Vector2>();
        private readonly HashSet<SkinnedMeshRenderer> turnedOn = new HashSet<SkinnedMeshRenderer>();
        private static readonly Dictionary<Mesh, BoneSet> BoneSets = new Dictionary<Mesh, BoneSet>();
        private Holdable partsOf;
        private Transform partsBlade;
        private bool partsKnown;
        private int plainParts, boneParts, boneBoxes, liveParts;
        private Vector3 pEye, pV, pX, pY;

        private const float NearClip = 0.05f; // what reaches nearer than this to the eye is cut there
        private static readonly Vector2[] Pts = new Vector2[24];
        private static readonly Vector2[] HullBuf = new Vector2[50];
        private static readonly Vector2[] ClipA = new Vector2[60], ClipB = new Vector2[60];
        private static readonly Vector3[] W = new Vector3[8];
        private static readonly float[] Z = new float[8];
        private static readonly int[] BoxEdges = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7 };
        private static readonly int[] QuadEdges = { 0, 1, 1, 2, 2, 3, 3, 0 };
        private static readonly Vector2[] Quad = new Vector2[4];
        private static readonly Vector3[] Corners = new Vector3[4];

        private Vector2 Flat(Vector3 p, out float z)
        {
            Vector3 q = p - pEye;
            z = Vector3.Dot(q, pV);
            float zz = Mathf.Max(z, 0.02f);
            return new Vector2(Vector3.Dot(q, pX) / zz, Vector3.Dot(q, pY) / zz);
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

        // Pts[0..n) to their convex outline (counter-clockwise); one seen edge-on (no area) hides nothing.
        private void AddOutline(int n, float near, int kind, int part, string name)
        {
            if (n < 3 || near < NearClip - 1e-4f) return;
            for (int i = 1; i < n; i++)
            {
                Vector2 v = Pts[i];
                int j = i - 1;
                while (j >= 0 && (Pts[j].x > v.x || (Pts[j].x == v.x && Pts[j].y > v.y))) { Pts[j + 1] = Pts[j]; j--; }
                Pts[j + 1] = v;
            }
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                while (k >= 2 && Cross(HullBuf[k - 2], HullBuf[k - 1], Pts[i]) <= 0f) k--;
                HullBuf[k++] = Pts[i];
            }
            for (int i = n - 2, t = k + 1; i >= 0; i--)
            {
                while (k >= t && Cross(HullBuf[k - 2], HullBuf[k - 1], Pts[i]) <= 0f) k--;
                HullBuf[k++] = Pts[i];
            }
            k--;
            if (k < 3) return;
            var o = new Outline { Start = outlinePts.Count, Count = k, Kind = kind, Part = part, Near = near, Name = name, Min = HullBuf[0], Max = HullBuf[0] };
            for (int i = 0; i < k; i++)
            {
                outlinePts.Add(HullBuf[i]);
                o.Min = Vector2.Min(o.Min, HullBuf[i]);
                o.Max = Vector2.Max(o.Max, HullBuf[i]);
            }
            outlines.Add(o);
        }

        private void AddBox(Matrix4x4 toWorld, Bounds b, int kind, int part, string name)
        {
            Vector3 mn = b.min, mx = b.max;
            for (int i = 0; i < 8; i++)
            {
                Vector3 w = toWorld.MultiplyPoint3x4(new Vector3((i & 1) == 0 ? mn.x : mx.x, (i & 2) == 0 ? mn.y : mx.y, (i & 4) == 0 ? mn.z : mx.z));
                W[i] = w;
                if (part >= 0)
                {
                    var p = parts[part];
                    if (p.Seen) p.World.Encapsulate(w); else { p.World = new Bounds(w, Vector3.zero); p.Seen = true; }
                }
            }
            AddPoly(8, BoxEdges, kind, part, name);
        }

        // W[0..n) seen from the eye; the part nearer than NearClip (a rifle's stock raised to the eye, the hand close)
        // is cut off there instead of the whole thing being left out.
        private void AddPoly(int n, int[] edges, int kind, int part, string name)
        {
            int k = 0;
            float near = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                Z[i] = Vector3.Dot(W[i] - pEye, pV);
                if (Z[i] < NearClip) continue;
                Pts[k++] = Flat(W[i], out _);
                if (Z[i] < near) near = Z[i];
            }
            if (k == 0) return;
            if (k < n)
            {
                for (int e = 0; e + 1 < edges.Length; e += 2)
                {
                    int a = edges[e], b = edges[e + 1];
                    if ((Z[a] >= NearClip) == (Z[b] >= NearClip)) continue;
                    Pts[k++] = Flat(Vector3.Lerp(W[a], W[b], (NearClip - Z[a]) / (Z[b] - Z[a])), out _);
                }
                near = NearClip;
            }
            AddOutline(k, near, kind, part, name);
        }

        private void AddBall(Vector3 c, float r, int kind, string name)
        {
            Vector2 m = Flat(c, out float z);
            float near = z - r;
            if (near < 0.05f) return;
            float rr = r / near / Mathf.Cos(Mathf.PI / 8f); // an octagon round the circle seen (a little larger)
            for (int i = 0; i < 8; i++)
            {
                float a = i * (Mathf.PI / 4f);
                Pts[i] = m + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * rr;
            }
            AddOutline(8, near, kind, -1, name);
        }

        // The gun as it would be without its recoil's lift (GunRecoil turns the whole gun by Climb about its aim's
        // right; HandRig.PlaceItem then puts the holding glove's wrist back on the player's wrist, or, that glove not
        // whole, the gun's own origin on the controller: the pivot): an automatic's burst or a beam keeps it lifted
        // while the trigger is held, and the lifted barrel would push the card away and back with each burst. The card
        // keeps finding its spot meanwhile (the hand raised to the eye while firing moves it), with the hands, the
        // bracer and the view as they are. The charm's slow pull on the gun (CharmPull) is left to the solve.
        private Matrix4x4 unlift = Matrix4x4.identity, unliftLeft = Matrix4x4.identity;
        private float unliftDeg;
        private bool unliftAtOrigin;
        private bool hasAim;
        private Vector3 aimFar;

        private static bool SideUnlift(Holdable held, float climb, bool atOrigin, Transform wrist, Vector3 up, Vector3 fwd, out Matrix4x4 mat)
        {
            mat = Matrix4x4.identity;
            if (climb <= 0.05f || (!atOrigin && wrist == null)) return false;
            Vector3 axis = Vector3.Cross(up, fwd); // the aim's right, as drawn
            if (axis.sqrMagnitude < 1e-6f) return false;
            Vector3 pivot = atOrigin ? held.transform.position : wrist.position;
            mat = Matrix4x4.Translate(pivot) * Matrix4x4.Rotate(Quaternion.AngleAxis(climb, axis.normalized)) * Matrix4x4.Translate(-pivot);
            return true;
        }

        private void Unlift(Holdable held)
        {
            unlift = unliftLeft = Matrix4x4.identity;
            unliftDeg = 0f;
            if (!(held is Weapon w)) return;
            if (Hands.HandRig.IsDual)
            {
                unliftAtOrigin = false;
                if (SideUnlift(held, Hands.GunRecoil.Climb, false, Hands.HandRig.DualWrist(false),
                    Hands.HandRig.VisibleUpFor(w, WeaponSide.Right), Hands.HandRig.VisibleForwardFor(w, WeaponSide.Right), out unlift))
                    unliftDeg = Hands.GunRecoil.Climb;
                if (SideUnlift(held, Hands.GunRecoil.ClimbLeft, false, Hands.HandRig.DualWrist(true),
                    Hands.HandRig.VisibleUpFor(w, WeaponSide.Left), Hands.HandRig.VisibleForwardFor(w, WeaponSide.Left), out unliftLeft))
                    unliftDeg = Mathf.Max(unliftDeg, Hands.GunRecoil.ClimbLeft);
                return;
            }
            unliftAtOrigin = !Hands.HandRig.GripWhole;
            Transform wrist = unliftAtOrigin ? null : Hands.HandRig.GripWrist;
            if (SideUnlift(held, Hands.GunRecoil.Climb, unliftAtOrigin, wrist, Hands.HandRig.VisibleUp(w), Hands.HandRig.VisibleForward(w), out unlift))
                unliftDeg = Hands.GunRecoil.Climb;
        }

        private void Gather(in Frame fr)
        {
            pEye = fr.Eye; pV = fr.V; pX = fr.Inner; pY = fr.Up;
            outlines.Clear(); outlinePts.Clear();
            Holdable held = Hands.HandRig.Held;
            Transform blade = Hands.HandRig.Blade;
            if (!partsKnown || held != partsOf || blade != partsBlade) FindParts(held, blade);
            Unlift(held);
            // Where the shots go, far out along the barrel as drawn (lifted by the recoil, as the aim dot shows it).
            hasAim = held is Weapon aw && !aw.IsMelee && !(aw is ThrowableWeapon);
            if (hasAim)
            {
                var gun = (Weapon)held;
                Vector3 from = gun.BarrelTransform != null ? Hands.HandRig.FiringBarrelPosition(gun) : gun.transform.position;
                aimFar = from + Hands.HandRig.VisibleForward(gun) * 20f;
            }
            for (int i = 0; i < parts.Count; i++)
            {
                var p = parts[i];
                p.Seen = false;
                var r = p.R;
                if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy || Hands.HandRig.Hidden.Contains(r)) continue;
                Matrix4x4 u = p.Blade ? Matrix4x4.identity : Hands.HandRig.IsDualLeftPart(r) ? unliftLeft : unlift;
                if (p.Mesh != null) { AddBox(u * r.localToWorldMatrix, p.Mesh.bounds, KindGun, i, p.Name); continue; }
                if (p.Set != null)
                {
                    int nb = Mathf.Min(p.Set.Boxes.Length, p.Bones.Length);
                    for (int b = 0; b < nb; b++)
                        if (p.Set.Has[b] && p.Bones[b] != null) AddBox(u * p.Bones[b].localToWorldMatrix, p.Set.Boxes[b], KindGun, i, p.Name);
                    continue;
                }
                // Its bounds follow its bones only while it is updated off screen: turned on while held (the hand rig
                // turns it back off once it has judged the item's meshes). Just turned on: last time's box.
                if (!p.S.updateWhenOffscreen)
                {
                    p.S.updateWhenOffscreen = true;
                    turnedOn.Add(p.S);
                    if (p.HasLast) AddBox(u, p.Last, KindGun, i, p.Name);
                    continue;
                }
                Bounds wb = r.bounds;
                if (wb.size.sqrMagnitude > 1.5f * 1.5f) continue; // a box round a whole rig, not a part
                p.Last = wb; p.HasLast = true;
                AddBox(u, wb, KindGun, i, p.Name);
            }
            AddHand(VRConfig.LeftHanded, KindWeaponHand, "the weapon hand");
            AddHand(!VRConfig.LeftHanded, KindFreeHand, "the free hand");
            AddBracer(!VRConfig.LeftHanded);
        }

        // A hand: four balls from the wrist to the fingers, as wide as a hand.
        private void AddHand(bool left, int kind, string name)
        {
            if (!Hands.HandRig.HandFrame(left, out Vector3 w, out Vector3 f, out Vector3 n, out float L)) return;
            for (int k = 0; k < 4; k++) AddBall(w + f * (k * 0.45f * L) - n * (0.1f * L), 0.42f * L, kind, name);
        }

        // The free arm's bracer (the hands have no forearm): its band behind the wrist and its plate (the health bar).
        private void AddBracer(bool left)
        {
            if (!Hands.WristGear.Visible) return;
            if (Hands.HandRig.HandFrame(left, out Vector3 w, out Vector3 f, out _, out float L))
            {
                AddBall(w - f * (0.24f * L), 0.3f * L, KindBracer, "the bracer");
                AddBall(w - f * (0.5f * L), 0.3f * L, KindBracer, "the bracer");
            }
            RectTransform plate = Hands.WristGear.Plate;
            if (plate == null || !plate.gameObject.activeInHierarchy) return;
            plate.GetWorldCorners(Corners);
            for (int i = 0; i < 4; i++) W[i] = Corners[i];
            AddPoly(4, QuadEdges, KindBracer, -1, "the bracer's plate");
        }

        private void FindParts(Holdable held, Transform blade)
        {
            RestoreOffscreen();
            partsKnown = true; partsOf = held; partsBlade = blade;
            parts.Clear();
            plainParts = boneParts = boneBoxes = liveParts = 0;
            if (held != null) AddParts(held.GetComponentsInChildren<Renderer>(true), false);
            if (blade != null) AddParts(blade.GetComponentsInChildren<Renderer>(true), true); // under the own hand now, not the item
        }

        private void AddParts(Renderer[] found, bool blade)
        {
            foreach (var r in found)
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                string name = r.name;
                if (name.StartsWith("Hand") || name.StartsWith("Arm") || name.StartsWith("Capsule")) continue;
                bool dup = false;
                foreach (var q in parts) if (q.R == r) { dup = true; break; }
                if (dup) continue;
                // A blade that is a bone of the item (HandRig.Blade): the meshes that follow it are not under it.
                var p = new Part { R = r, Name = name, Blade = blade || (partsBlade != null && Hands.BoneBlade.Moves(partsBlade, r)) };
                if (r is SkinnedMeshRenderer s)
                {
                    p.S = s;
                    p.Bones = s.bones;
                    p.Set = BonesOf(s.sharedMesh);
                    if (p.Set != null) { boneParts++; boneBoxes += p.Set.Count; } else liveParts++;
                }
                else
                {
                    var mf = r.GetComponent<MeshFilter>();
                    p.Mesh = mf != null ? mf.sharedMesh : null;
                    if (p.Mesh == null) continue;
                    plainParts++;
                }
                parts.Add(p);
            }
        }

        private static BoneSet BonesOf(Mesh mesh)
        {
            if (mesh == null || !mesh.isReadable) return null;
            if (BoneSets.TryGetValue(mesh, out var set)) return set;
            set = null;
            try
            {
                Matrix4x4[] bind = mesh.bindposes;
                Vector3[] v = mesh.vertices;
                BoneWeight[] bw = mesh.boneWeights;
                if (bind != null && bind.Length > 0 && bw != null && bw.Length == v.Length)
                {
                    set = new BoneSet { Boxes = new Bounds[bind.Length], Has = new bool[bind.Length] };
                    for (int i = 0; i < v.Length; i++)
                    {
                        int b = bw[i].boneIndex0; // the bone that moves it most
                        if (b < 0 || b >= bind.Length) continue;
                        Vector3 p = bind[b].MultiplyPoint3x4(v[i]);
                        if (set.Has[b]) set.Boxes[b].Encapsulate(p);
                        else { set.Boxes[b] = new Bounds(p, Vector3.zero); set.Has[b] = true; set.Count++; }
                    }
                    for (int b = 0; b < bind.Length; b++) if (set.Has[b]) set.Boxes[b].Expand(set.Boxes[b].size.magnitude * 0.05f);
                    if (set.Count == 0) set = null;
                }
            }
            catch { set = null; }
            BoneSets[mesh] = set;
            return set;
        }

        private void RestoreOffscreen()
        {
            foreach (var s in turnedOn) if (s != null) s.updateWhenOffscreen = false;
            turnedOn.Clear();
        }

        // The card's outline for this offset (margin degrees wider all round), its area, its box and its distance.
        private float CardQuad(in Frame fr, Vector2 off, float margin, out Vector2 qmin, out Vector2 qmax, out float cardZ, out Vector3 centre)
        {
            Pose(fr, off, out centre, out Vector3 fwd, out Vector3 up);
            Vector3 right = Vector3.Cross(up, fwd);
            float hw = fr.Dist * Mathf.Tan((size.x * DegPerUnit * 0.5f + margin) * Mathf.Deg2Rad);
            float hh = fr.Dist * Mathf.Tan((size.y * DegPerUnit * 0.5f + margin) * Mathf.Deg2Rad);
            Quad[0] = Flat(centre - right * hw - up * hh, out _);
            Quad[1] = Flat(centre + right * hw - up * hh, out _);
            Quad[2] = Flat(centre + right * hw + up * hh, out _);
            Quad[3] = Flat(centre - right * hw + up * hh, out _);
            cardZ = Vector3.Dot(centre - pEye, pV);
            float area = 0f;
            for (int i = 0; i < 4; i++) area += Quad[i].x * Quad[(i + 1) & 3].y - Quad[(i + 1) & 3].x * Quad[i].y;
            area *= 0.5f;
            if (area < 0f) { var t = Quad[1]; Quad[1] = Quad[3]; Quad[3] = t; area = -area; }
            qmin = Vector2.Min(Vector2.Min(Quad[0], Quad[1]), Vector2.Min(Quad[2], Quad[3]));
            qmax = Vector2.Max(Vector2.Max(Quad[0], Quad[1]), Vector2.Max(Quad[2], Quad[3]));
            return Mathf.Max(area, 1e-9f);
        }

        // How much of the card (Quad) an outline covers: the outline clipped by the card's four edges.
        private float OverlapArea(in Outline o)
        {
            int n = o.Count;
            for (int i = 0; i < n; i++) ClipA[i] = outlinePts[o.Start + i];
            Vector2[] src = ClipA, dst = ClipB;
            for (int e = 0; e < 4 && n > 0; e++)
            {
                Vector2 a = Quad[e], b = Quad[(e + 1) & 3];
                int m = 0;
                for (int i = 0; i < n; i++)
                {
                    Vector2 p = src[i], q = src[(i + 1) % n];
                    float dp = Cross(a, b, p), dq = Cross(a, b, q);
                    if (dp >= 0f) dst[m++] = p;
                    if ((dp >= 0f) != (dq >= 0f)) dst[m++] = p + (q - p) * (dp / (dp - dq));
                }
                var t = src; src = dst; dst = t;
                n = m;
            }
            float area = 0f;
            for (int i = 0; i < n; i++) { Vector2 p = src[i], q = src[(i + 1) % n]; area += p.x * q.y - q.x * p.y; }
            return Mathf.Max(0f, area * 0.5f);
        }

        // Clear: degrees from the card's near edge to the aim point.
        private struct Tally { public float Hidden, Gun, Free, Bracer, View, Clear; }

        private float Cost(in Frame fr, int pi, int gi, out Tally t)
        {
            t = default;
            float area = CardQuad(fr, Target(pi, gi), MarginDeg, out Vector2 qmin, out Vector2 qmax, out float cardZ, out Vector3 centre);
            for (int i = 0; i < outlines.Count; i++)
            {
                var o = outlines[i];
                if (o.Max.x < qmin.x || o.Min.x > qmax.x || o.Max.y < qmin.y || o.Min.y > qmax.y) continue;
                float a = OverlapArea(o) / area;
                if (a <= 1e-4f) continue;
                if (o.Near < cardZ - 0.008f) t.Hidden += a;          // nearer than the card
                else if (o.Kind == KindFreeHand) t.Free += a;
                else if (o.Kind == KindBracer) t.Bracer += a;
                else t.Gun += a;
            }
            float cost = (t.Hidden > 0f ? 100f + 300f * Mathf.Min(t.Hidden, 1f) : 0f)
                         + (t.Gun > 0f ? 5f + 60f * Mathf.Min(t.Gun, 1f) : 0f)
                         + (t.Bracer > 0f ? 5f + 60f * Mathf.Min(t.Bracer, 1f) : 0f)
                         + 20f * Mathf.Min(t.Free, 1f)
                         + (Gaps[gi] - Gaps[0]) * 1.5f + Mathf.Abs(Phis[pi]) * 0.15f;
            float fromGaze = Vector3.Angle(centre - fr.Eye, fr.HeadFwd);
            if (fromGaze > 45f) t.View += (fromGaze - 45f) * 4f; // not at the edge of the lenses
            // Nor over where the gun points, where the targets are (a gun raised to the eye, or aimed off the view): its
            // near edge 10 degrees out from the aim point. Not the middle of the view: the card is read by looking at
            // it, and a card that left the gaze would run from the eyes (and back, the head following it).
            float half = 0.5f * Mathf.Min(size.x, size.y) * DegPerUnit;
            float nearEdge = hasAim ? Vector3.Angle(centre - fr.Eye, aimFar - fr.Eye) - half : float.PositiveInfinity;
            t.Clear = nearEdge;
            if (nearEdge < 10f) t.View += (10f - nearEdge) * 2f;
            return cost + t.View;
        }

        private static bool Clean(in Tally t) => t.Hidden == 0f && t.Gun == 0f && t.Free == 0f && t.Bracer == 0f && t.View == 0f;

        // For a moment after each shot the game's own kick animation jolts the gun's parts (the recoil's lift is taken
        // out in Gather, not that): with the card against the barrel, a kick over a sliver of it would outscore the
        // spot's keep bonus and make it hop with each shot. The spot is kept then, unless something nearer than the card
        // now covers it, or it has come within KickClear degrees of the aim point (the gun raised to the eye while an
        // automatic keeps firing: the card would sit over the target until the burst stops). The aim point does not
        // move with the gun's parts; the search then prefers spots 10 degrees out from it. Where the eyes look plays no
        // part: reading the card mid-burst must not let it go.
        private const float KickHold = 0.3f, KickClear = 6f;
        private static float SinceShot => Time.unscaledTime - Hands.GunRecoil.LastShot;

        private void Solve(in Frame fr)
        {
            Gather(fr);
            if (placedOnce && SinceShot < KickHold)
            {
                Cost(fr, phiIndex, gapIndex, out Tally held);
                if (held.Hidden == 0f && held.Clear >= KickClear) return;
            }
            float best = float.MaxValue;
            int bp = 0, bg = Gaps.Length - 1;
            for (int pi = 0; pi < Phis.Length; pi++)
                for (int gi = 0; gi < Gaps.Length; gi++)
                {
                    float c = Cost(fr, pi, gi, out Tally t);
                    if (pi == phiIndex && gi == gapIndex) c -= 6f; // keep the spot unless another is clearly better
                    if (c < best) { best = c; bp = pi; bg = gi; }
                    // Farther out only costs more, but the spot held now is always scored (with its bonus).
                    if (Clean(t) && (pi != phiIndex || gi >= gapIndex)) break;
                }
            if ((bp != phiIndex || bg != gapIndex) && Dev.TestMode.Active)
            {
                Cost(fr, bp, bg, out Tally t);
                string why = $"{Phis[bp]:0} deg {(Phis[bp] > 0 ? "below" : Phis[bp] < 0 ? "above" : "level")}, gap {Gaps[bg]:0} deg: " +
                             $"{Pct(t.Hidden)} of the card behind something, over {Pct(t.Gun)} gun or weapon hand, {Pct(t.Free)} free hand, {Pct(t.Bracer)} bracer, view cost {t.View:0}";
                if (why != lastWhy) { lastWhy = why; Plugin.Log.LogInfo($"[ammohud] card moves to the inner side {why}."); }
            }
            phiIndex = bp; gapIndex = bg;
        }

        private static string Pct(float f) => $"{Mathf.Min(f, 1f) * 100f:0}%";

        /// <summary>The item's skinned meshes back to the game's setting (the card hidden or gone).</summary>
        public void Release()
        {
            RestoreOffscreen();
            partsKnown = false; partsOf = null; partsBlade = null;
            parts.Clear();
        }

        // ---- Dev command "ammohud"

        public string Report()
        {
            var sb = new StringBuilder();
            Holdable held = Hands.HandRig.Held;
            sb.Append($"card {(go.activeSelf && HiddenWhy == "" ? "shown" : "hidden (" + HiddenWhy + ")")}, alpha {group.alpha:0.00}; held {(held != null ? held.name : "nothing")}, {(VRConfig.LeftHanded ? "left" : "right")} weapon hand{(frozen ? ", quick melee: content and spot kept" : "")}" +
                      $"{(!frozen && SinceShot < KickHold ? $", a shot {SinceShot:0.00} s ago: spot kept unless covered or within {KickClear:0} deg of the aim point" : "")}");
            if (!go.activeSelf || !MakeFrame(out Frame fr)) return sb.ToString();
            Quaternion toHead = Quaternion.Inverse(VR.HeadRig.HeadWorldRotation);
            Vector3 c = root.position;
            float w = size.x * DegPerUnit, h = size.y * DegPerUnit;
            float m = 2f * fr.Dist * Mathf.Tan(DegPerUnit * 0.5f * Mathf.Deg2Rad) * 100f; // cm per unit
            sb.Append($"; hand {toHead * (fr.Mid - fr.Eye):F2}, card centre {toHead * (c - fr.Eye):F2} (head frame: x right, y up, z ahead), {fr.Dist:0.00} m from the eye, " +
                      $"{w:0.0} x {h:0.0} deg ({size.x * m:0.0} x {size.y * m:0.0} cm), {Vector3.Angle(c - fr.Eye, fr.V):0} deg from the hand's middle " +
                      $"({(phiIndex >= 0 ? $"inner side, {Phis[phiIndex]:0} deg {(Phis[phiIndex] > 0 ? "below" : Phis[phiIndex] < 0 ? "above" : "level")}, gap {Gaps[gapIndex]:0} deg" : "?")}), " +
                      $"{Vector3.Angle(c - fr.Eye, fr.HeadFwd):0} deg from the gaze{(TestLook ? " (looked at: ammohud look)" : "")}" +
                      $"{(hasAim ? $", {Vector3.Angle(c - fr.Eye, aimFar - fr.Eye):0} deg from the aim point" : "")}");
            // The game's counter: bullets shown, the reserve and how tall its digits look.
            if (hasAmmo && counter != null)
            {
                var ac = counter.GetComponent<AmmoCounter>();
                int on = 0, all = 0;
                if (ac != null && ac.bullets != null) foreach (var b in ac.bullets) { if (b == null) continue; all++; if (b.enabled) on++; }
                var gun = held as Weapon;
                bool reloadNow = gun != null && gun.isReloading;
                Vector2 a = Fitted.TryGetValue(counter, out var f) ? f : Vector2.zero;
                sb.Append($"; ammo {counter.name}: {on}/{all} bullets shown, counter {a.x * DegPerUnit:0.0} x {a.y * DegPerUnit:0.0} deg, " +
                          (hasReserve ? $"reserve \"{reserveText.text}\" {(side ? "at its foot on the left" : "under it")}, digits {DigitDegrees(reserveText, fr.Eye):0.00} deg tall" : "no reserve") +
                          $", {(reloadNow ? "reloading (pulsing)" : "not reloading")}");
            }
            else sb.Append("; no ammo counter (no gun held)");

            // From the eye: what the card (as drawn, no margin) overlaps, nearer or farther than it.
            Gather(fr);
            Frame pulled = fr;
            pulled.Dist *= wall.Ratio; // where it is drawn (a wall may have pulled it in)
            float area = CardQuad(pulled, offset, 0f, out Vector2 qmin, out Vector2 qmax, out float cardZ, out _);
            var front = new Dictionary<string, float>();
            var behind = new Dictionary<string, float>();
            for (int i = 0; i < outlines.Count; i++)
            {
                var o = outlines[i];
                if (o.Max.x < qmin.x || o.Min.x > qmax.x || o.Max.y < qmin.y || o.Min.y > qmax.y) continue;
                float a = OverlapArea(o) / area;
                if (a <= 1e-4f) continue;
                var into = o.Near < cardZ - 0.008f ? front : behind;
                into.TryGetValue(o.Name, out float sum);
                into[o.Name] = sum + a;
            }
            string Names(Dictionary<string, float> d)
            {
                var l = new List<string>();
                foreach (var kv in d) l.Add($"{kv.Key} {Pct(kv.Value)}");
                return string.Join(", ", l);
            }
            sb.Append(front.Count == 0 ? "; from the eye: not covered by the gun or a hand" : $"; from the eye: COVERED (nearer than the card, it hides it) by {Names(front)} of the card");
            sb.Append(behind.Count > 0 ? $", in front of {Names(behind)} of the card" : ", over nothing of the gun, the hands or the bracer");
            sb.Append($"; depth-tested (a hand or the gun nearer hides it), depth backing {(depth == null ? "MISSING" : depth.On ? "on" : "off")}; wall: {wall.Note}{(TestHold ? "; spot held (huddepth hold)" : "")}");
            // How the held item's meshes are followed, and where each is now (the reload's moving parts).
            sb.Append($"; item meshes: {plainParts} plain, {boneParts} skinned by bone ({boneBoxes} bone boxes), {liveParts} skinned by live bounds{(partsBlade != null ? $", blade {partsBlade.name} in the hand" : "")}" +
                      $"{(unliftDeg > 0f ? $"; the gun seen without its recoil lift ({unliftDeg:0.0} deg, about {(unliftAtOrigin ? "its origin: the holding glove not whole" : "the holding wrist")}), its parts as unlifted" : "")}");
            var seen = new List<string>();
            foreach (var p in parts)
                if (p.Seen)
                {
                    Vector3 rel = toHead * (p.World.center - fr.Mid) * 100f, s = p.World.size * 100f;
                    seen.Add($"{p.Name} ({(p.Mesh != null ? "mesh" : p.Set != null ? "bones" : "live")}) at {rel.x:0},{rel.y:0},{rel.z:0} cm from the hand, {s.x:0}x{s.y:0}x{s.z:0} cm");
                }
            if (seen.Count > 0) sb.Append(": " + string.Join("; ", seen));
            sb.Append($"; {outlines.Count} outlines tested");
            return sb.ToString();
        }

        // How tall a text's digits look from the eye (its cap height: about 0.72 of the font size).
        internal static float DigitDegrees(TMP_Text t, Vector3 eye)
        {
            if (t == null || !t.isActiveAndEnabled) return 0f;
            Vector3 a = t.rectTransform.position;
            Vector3 b = a + t.rectTransform.up * (t.fontSize * 0.72f * t.rectTransform.lossyScale.y);
            return Vector3.Angle(a - eye, b - eye);
        }
    }
}
