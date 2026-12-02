using System.Collections.Generic;
using System.Text;
using PerfectRandom.Sulfur.Gameplay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The game's loot lines ("Cavalier +1 (1)", its own lines with the item's picture, top right of the flat screen)
    // leave the floating panel, where they sat at its far corner and small, for a place of their own: up and right of
    // where the eyes look (the top-left of what the lines draw 15 degrees right, 4 degrees up, 1.1 m away), out of the
    // middle of the view and above the hands, the gun and the weapon card (all held low). They stay at the eyes every
    // frame (walking, strafing, jumping never leave them behind) and turn with the body at once (a stick turn, smooth
    // or snap, carries them); only the real head's heading is followed softly, so a glance aside reaches them; a
    // recentre, a teleport or a new level puts them straight back. They stay
    // upright, at a size read at a glance (capitals about 0.8 degree, the game's 1080p HUD seen from a metre), and each
    // fades out over its last 0.4 s. The game keeps adding, stacking and removing its lines; they are only moved here
    // (BodyHud moves them back for the floating panel setting, and hides them while the rosary is out).
    // In the scene's depth (headset test, 2 December: drawn over everything, they showed over a hand raised in front of
    // them): a hand or the gun in front hides them; each line writes depth just behind what it draws (HudDepth), so the
    // floating panel behind does not paint over it. Near a wall they come in front of it, nearer and smaller (the same
    // size to the eye), down to 40 cm.
    // Drawing order of the canvases: the bracer plate 10, these lines 11, the weapon card 12; the plate and the card
    // write depth behind themselves too, so the nearer of two that meet covers the other. The rosary's halo 10, glow 11,
    // medallions 12, flash and rank 13, plaque 14 only show while the card and these lines are hidden.
    internal sealed class LootFeed
    {
        private const float Dist = 1.1f, RightDeg = 15f, UpDeg = 4f, CapDeg = 0.8f, Fade = 0.4f, Follow = 0.25f;
        // In one frame, a head heading change past SnapDeg (a recentre) or an eye move past SnapMove (a teleport) is
        // not followed softly: the lines are put straight back.
        private const float SnapDeg = 15f, SnapMove = 0.5f;
        // The nearest a wall brings the lines (metres from the eye); how far behind a line its depth is written (units).
        private const float WallNear = 0.4f, BackUnits = 8f;

        private readonly GameObject go;
        private readonly RectTransform root;
        private readonly CanvasGroup group;
        private RectTransform lines;
        private int childCount = -1;
        private readonly List<PickupNotification> notes = new List<PickupNotification>();
        private readonly List<CanvasGroup> fades = new List<CanvasGroup>();
        private float unit = 0.0008f; // metres per canvas unit
        private float capFont;
        private int blockKey;
        private Vector2 blockSize;
        // Degrees, in the body's frame (the stick's turns left out): the heading followed, the head's last frame.
        private float yaw, pitch, lastYaw, lastPitch;
        private Vector3 lastEye;
        private bool placed;
        private int shown;
        // Each line's picture and words in its own frame (measured with the block), and the backing behind it.
        private readonly List<Rect> boxes = new List<Rect>();
        private readonly List<DepthBacking> backs = new List<DepthBacking>();
        private int backsOn;
        private readonly WallPull wall = new WallPull();
        private readonly Vector3[] wallPts = new Vector3[5];

        public RectTransform Root => root;
        public float Alpha => group.alpha;
        public WallPull Wall => wall;
        public int BackingsOn => backsOn;

        /// <summary>The middle of the shown block; false when no line shows.</summary>
        public bool Centre(out Vector3 c)
        {
            c = root.TransformPoint(new Vector3(blockSize.x * 0.5f, -blockSize.y * 0.5f, 0f));
            return go.activeSelf && shown > 0;
        }
        public string HiddenWhy { get; private set; } = "not started";

        public LootFeed(int layer)
        {
            go = new GameObject("SulfurVR Loot Feed", typeof(RectTransform)) { layer = layer };
            Object.DontDestroyOnLoad(go);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 11;
            group = go.AddComponent<CanvasGroup>();
            group.interactable = false; group.blocksRaycasts = false;
            root = (RectTransform)go.transform;
            root.sizeDelta = new Vector2(100f, 100f);
            go.SetActive(false);
        }

        /// <summary>Each frame: gameLines is the game's line holder, already moved under Root (null: none); hidden says
        /// why nothing shows (null: free to show).</summary>
        public void Tick(RectTransform gameLines, float alpha, string hidden)
        {
            if (gameLines != lines) { lines = gameLines; childCount = -1; } // a new level: a new HUD and new lines
            if (lines == null || hidden != null) { Off(hidden ?? "no HUD"); return; }
            if (lines.childCount != childCount) Rescan();
            shown = 0;
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                if (n == null || !n.gameObject.activeSelf) continue;
                shown++;
                if (fades[i] != null) fades[i].alpha = Mathf.Clamp01((n.endTime - Time.time) / Fade);
            }
            if (shown == 0) { Off("no loot line"); return; }
            if (!go.activeSelf) { go.SetActive(true); blockKey = 0; }
            group.alpha = alpha;
            HiddenWhy = "";
            Align();
            Place();
            Back();
        }

        private void Off(string why)
        {
            HiddenWhy = why;
            if (go.activeSelf) go.SetActive(false);
            placed = false;
            wall.Reset();
            backsOn = 0;
        }

        // The game's pool of lines grew (8 made at start, more on demand): each with a fade of its own.
        private void Rescan()
        {
            childCount = lines.childCount;
            notes.Clear(); fades.Clear(); boxes.Clear();
            for (int i = 0; i < childCount; i++)
            {
                var c = lines.GetChild(i);
                var n = c.GetComponent<PickupNotification>();
                if (n == null) continue;
                var cg = c.GetComponent<CanvasGroup>();
                if (cg == null) { cg = c.gameObject.AddComponent<CanvasGroup>(); cg.interactable = false; cg.blocksRaycasts = false; }
                notes.Add(n); fades.Add(cg); boxes.Add(Rect.zero);
                if (capFont <= 0f && n.name != null && n.name.fontSize > 1f) capFont = n.name.fontSize;
            }
            // The size: the name's capitals (0.72 of its font size) CapDeg tall at Dist.
            float font = capFont > 1f ? capFont : 24f;
            unit = Dist * Mathf.Tan(CapDeg * Mathf.Deg2Rad) / (font * 0.72f);
            blockKey = 0;
        }

        // The block of what the shown lines draw (their pictures and words, not their empty room) with its top-left on
        // the anchor: the newest line comes on top, older ones go down and leave from the bottom. Measured again when a
        // line comes, goes or changes length.
        private void Align()
        {
            int key = 17;
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                if (n == null || !n.gameObject.activeSelf) continue;
                key = key * 31 + i + 1;
                key = key * 31 + n.transform.GetSiblingIndex();
                key = key * 31 + (n.name != null && n.name.text != null ? n.name.text.Length : 0);
                key = key * 31 + (n.amount != null && n.amount.text != null ? n.amount.text.Length : 0);
            }
            if (key == blockKey) return;
            blockKey = key;
            LayoutRebuilder.ForceRebuildLayoutImmediate(lines);
            var corners = new Vector3[4];
            bool any = false, anyLine = false;
            Vector2 min = Vector2.zero, max = Vector2.zero, lmin = Vector2.zero, lmax = Vector2.zero;
            Transform nt = null;
            void Add(Vector3 world)
            {
                Vector3 l = lines.InverseTransformPoint(world);
                if (!any) { min = max = l; any = true; }
                else { min = Vector2.Min(min, l); max = Vector2.Max(max, l); }
                Vector3 o = nt.InverseTransformPoint(world); // the same, in the line's own frame (its depth backing)
                if (!anyLine) { lmin = lmax = o; anyLine = true; }
                else { lmin = Vector2.Min(lmin, o); lmax = Vector2.Max(lmax, o); }
            }
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                if (n == null || !n.gameObject.activeSelf) continue;
                nt = n.transform;
                anyLine = false;
                foreach (var g in n.GetComponentsInChildren<Graphic>(false))
                {
                    if (!g.enabled || g is TMP_SubMeshUI) continue;
                    if (g is TMP_Text t)
                    {
                        if (string.IsNullOrEmpty(t.text)) continue;
                        t.ForceMeshUpdate();
                        Bounds tb = t.textBounds;
                        if (tb.size.x < 0.5f) continue;
                        var tr = t.rectTransform;
                        Add(tr.TransformPoint(new Vector3(tb.min.x, tb.min.y, 0f)));
                        Add(tr.TransformPoint(new Vector3(tb.max.x, tb.max.y, 0f)));
                        Add(tr.TransformPoint(new Vector3(tb.min.x, tb.max.y, 0f)));
                        Add(tr.TransformPoint(new Vector3(tb.max.x, tb.min.y, 0f)));
                        continue;
                    }
                    if (g.color.a < 0.05f) continue;
                    Rect r = g.rectTransform.rect;
                    if (r.width < 1f || r.height < 1f) continue;
                    g.rectTransform.GetWorldCorners(corners);
                    foreach (var c in corners) Add(c);
                }
                boxes[i] = anyLine ? Rect.MinMaxRect(lmin.x, lmin.y, lmax.x, lmax.y) : Rect.zero;
            }
            if (!any) return;
            Vector3 lp = lines.localPosition;
            // In the holder's own frame: its position moves the block, not what is measured in it.
            lines.localPosition = new Vector3(-min.x, -max.y, 0f);
            blockSize = max - min;
            if (Dev.TestMode.Active && (lp - lines.localPosition).sqrMagnitude > 1f)
                Plugin.Log.LogInfo($"[ammohud] loot lines: {shown} shown, {blockSize.x * unit * 100f:0.0} x {blockSize.y * unit * 100f:0.0} cm at {Dist:0.0} m.");
        }

        // At the eyes now, along the heading followed (yaw and pitch, never the head's roll), turned with the body.
        private void Place()
        {
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            // The tracked head in the body's frame: the stick's turns are the body's (AnchorYaw), applied as they are.
            Quaternion head = VR.HeadRig.HeadRotation;
            Vector3 fwd = head * Vector3.forward, top = head * Vector3.up;
            // Looking nearly straight down (or up), the level part of the forward shrinks and swings with the slightest
            // turn: the top of the head (ahead when looking down, behind when looking up) takes over from about 70
            // degrees, fully by about 82. Not sooner: the top of the head swings with the head's tilt (a glance down at
            // the wrist's plate, the head tilted, would throw the lines sideways).
            float w = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.94f, 0.99f, Mathf.Abs(fwd.y)));
            Vector3 flat = Vector3.ProjectOnPlane(fwd, Vector3.up) + Vector3.ProjectOnPlane(top, Vector3.up) * (fwd.y < 0f ? w : -w);
            float y = flat.sqrMagnitude > 1e-6f ? Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg : lastYaw;
            float p = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(-fwd.y, -1f, 1f)) * Mathf.Rad2Deg, -80f, 80f);
            bool snap = !placed || Mathf.Abs(Mathf.DeltaAngle(lastYaw, y)) > SnapDeg || Mathf.Abs(p - lastPitch) > SnapDeg
                        || (eye - lastEye).sqrMagnitude > SnapMove * SnapMove;
            lastYaw = y; lastPitch = p; lastEye = eye;
            if (snap) { yaw = y; pitch = p; }
            else
            {
                float k = 1f - Mathf.Exp(-Mathf.Min(Time.unscaledDeltaTime, 0.1f) / Follow);
                yaw += Mathf.DeltaAngle(yaw, y) * k;
                pitch += (p - pitch) * k;
            }
            placed = true;
            Quaternion look = VR.HeadRig.AnchorYaw * Quaternion.Euler(pitch, yaw, 0f);
            Vector3 pos = eye + look * (Quaternion.Euler(-UpDeg, RightDeg, 0f) * Vector3.forward) * Dist;
            Vector3 to = pos - eye;
            Vector3 u = Vector3.ProjectOnPlane(look * Vector3.up, to);
            if (u.sqrMagnitude < 1e-6f) u = Vector3.up;
            Quaternion rot = Quaternion.LookRotation(to, u);
            // A wall between the eye and the block (its corners and middle; it runs right and down from its top-left):
            // nearer, as much smaller.
            Vector3 rx = rot * Vector3.right * (blockSize.x * unit), ry = rot * Vector3.up * (blockSize.y * unit);
            wallPts[0] = pos; wallPts[1] = pos + rx; wallPts[2] = pos - ry; wallPts[3] = pos + rx - ry; wallPts[4] = pos + (rx - ry) * 0.5f;
            float near = wall.Update(eye, wallPts, 5, WallNear / Dist);
            root.SetPositionAndRotation(eye + to * near, rot);
            root.localScale = Vector3.one * (unit * near);
        }

        // Each shown line writes depth just behind its picture and words while more than half opaque: the floating
        // panel (drawn after) does not paint over it; the room between the lines stays see-through to the level.
        private void Back()
        {
            backsOn = 0;
            for (int i = 0; i < notes.Count; i++)
            {
                if (backs.Count <= i)
                {
                    var nb = DepthBacking.Add(root, null, 11, BackUnits);
                    if (nb == null) return; // no depth shader (warned once)
                    backs.Add(nb);
                }
                var n = notes[i];
                Rect r = boxes[i];
                bool on = n != null && n.gameObject.activeSelf && r.width > 0f && r.height > 0f
                          && (fades[i] != null ? fades[i].alpha : 1f) * group.alpha > 0.5f;
                if (on)
                {
                    Vector2 a = root.InverseTransformPoint(n.transform.TransformPoint(new Vector3(r.xMin, r.yMin, 0f)));
                    Vector2 b = root.InverseTransformPoint(n.transform.TransformPoint(new Vector3(r.xMax, r.yMax, 0f)));
                    backs[i].Place(Vector2.Min(a, b), Vector2.Max(a, b), true);
                    backsOn++;
                }
                else backs[i].Place(Vector2.zero, Vector2.zero, false);
            }
            for (int i = notes.Count; i < backs.Count; i++) backs[i].Place(Vector2.zero, Vector2.zero, false);
        }

        /// <summary>Back to the game's panel: the lines fully opaque again.</summary>
        public void Release()
        {
            foreach (var cg in fades) if (cg != null) cg.alpha = 1f;
            foreach (var b in backs) b.Place(Vector2.zero, Vector2.zero, false);
            notes.Clear(); fades.Clear(); boxes.Clear();
            childCount = -1;
            lines = null;
            Off("the HUD is on the floating panel");
        }

        public string Report()
        {
            if (!go.activeSelf) return $"loot lines: none shown ({HiddenWhy})";
            var sb = new StringBuilder();
            sb.Append($"loot lines: {shown} shown");
            for (int i = 0; i < notes.Count; i++)
            {
                var n = notes[i];
                if (n == null || !n.gameObject.activeSelf) continue;
                sb.Append($" \"{(n.name != null ? n.name.text : "?")} {(n.amount != null ? n.amount.text : "")}\" (alpha {(fades[i] != null ? fades[i].alpha : 1f):0.00})");
            }
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            Quaternion toHead = Quaternion.Inverse(VR.HeadRig.HeadWorldRotation);
            Vector3 d = toHead * (root.position - eye);
            float dist = d.magnitude;
            float right = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, upDeg = Mathf.Atan2(d.y, new Vector2(d.x, d.z).magnitude) * Mathf.Rad2Deg;
            float font = capFont > 1f ? capFont : 24f;
            float cap = Mathf.Atan2(font * 0.72f * unit, dist) * Mathf.Rad2Deg;
            float w = Mathf.Atan2(blockSize.x * unit, dist) * Mathf.Rad2Deg, h = Mathf.Atan2(blockSize.y * unit, dist) * Mathf.Rad2Deg;
            sb.Append($"; top-left {right:0} deg right, {upDeg:0} deg up, {dist:0.00} m (heading followed {Mathf.Abs(Mathf.DeltaAngle(yaw, lastYaw)):0} deg behind the head's); " +
                      $"block {w:0.0} x {h:0.0} deg; capitals {cap:0.00} deg; depth-tested (a hand or the gun nearer hides them), " +
                      $"{backsOn} line{(backsOn == 1 ? "" : "s")} writing depth behind {(backsOn == 1 ? "itself" : "themselves")}; wall: {wall.Note}");
            return sb.ToString();
        }
    }
}
