using PerfectRandom.Sulfur.Core.Items;
using UnityEngine;
using UnityEngine.Rendering;

namespace SulfurVR.UI
{
    // An inventory item taken out of the panel by hand (InventoryPointer's hand grab). The game has no 3D model for
    // oils, scrolls, attachments or food: its loot on the ground is the same artwork on a flat card. So the item is
    // its inventory artwork on a small card held between the fingers, on the game's dark teal, framed in its gold.
    // - It pops out of the panel, sized by the item's cells (8 cm for one cell, up to 18 cm), times "Hand size".
    // - At a gun that would take it the frame turns green, at one that would not, red.
    // - Let go, it flies home into the panel, or into the gun with a gold flash.
    // Drawn with depth test, so the glove's fingers in front of it hide it as a held card would be hidden.
    [DefaultExecutionOrder(10020)] // after HandRig: the hand is where it is drawn this frame
    internal sealed class HeldCard : MonoBehaviour
    {
        public static HeldCard Instance { get; private set; }

        private static readonly Color Teal = new Color(0.07f, 0.18f, 0.19f, 0.94f);
        private const float FlySeconds = 0.18f, FlashSeconds = 0.45f;

        private Transform card;
        private MeshRenderer art, back;
        private Mesh artMesh;
        private Material artMat;
        private LineRenderer frame, flash;

        private bool held, left, flying, flyFlash;
        private Vector2 size;              // the backing, metres
        private float artLong, shownAt, hiddenAt = -1f, flyAt, flashAt = -1f;
        private Color frameColor;
        private Vector3 handPos, flyFrom, flyTo, flashPos;
        private string itemName;

        private void Awake() => Instance = this;

        public string State => held ? $"card of {itemName} in the {(left ? "left" : "right")} hand, {size.x * 100f:0.0} x {size.y * 100f:0.0} cm"
                             : flying ? "card flying back" : "no card";

        /// <summary>The item leaves the panel in that hand.</summary>
        public void Show(InventoryItem item, bool inLeft)
        {
            if (item == null || !Ready()) return;
            var def = item.itemDefinition;
            Sprite sprite = item.artworkSlot != null && item.artworkSlot.sprite != null ? item.artworkSlot.sprite : def != null ? def.artwork : null;
            Vector2 aspect = SetArt(sprite);
            var cells = item.InventorySize;
            float hand = Mathf.Clamp(VRConfig.HandSize.Value, 50f, 150f) / 100f;
            artLong = Mathf.Clamp(0.06f + 0.022f * Mathf.Max(cells.x, cells.y), 0.08f, 0.18f) * hand;
            size = aspect * artLong * 1.1f + Vector2.one * (0.008f * hand);
            back.transform.localScale = new Vector3(size.x, size.y, 1f);
            art.transform.localScale = new Vector3(artLong, artLong, 1f);
            art.enabled = sprite != null;
            frameColor = InventoryFeedback.Gold;
            itemName = def != null ? def.name : item.name;
            held = true; left = inLeft; flying = false;
            shownAt = Time.unscaledTime;
            if (InventoryPointer.GrabPoint(left, out Vector3 g)) handPos = g;
            card.gameObject.SetActive(true);
            Plugin.Log.LogInfo($"[inv] card of {itemName}: artwork {(sprite != null ? sprite.name : "none (the card alone)")}, " +
                               $"{size.x * 100f:0.0} x {size.y * 100f:0.0} cm, in the {(left ? "left" : "right")} hand.");
        }

        /// <summary>The frame's colour: gold in the hand, green or red at a gun.</summary>
        public void Mark(Color c) => frameColor = c;

        public void Hide()
        {
            if (held) hiddenAt = Time.unscaledTime;
            held = false;
            if (!flying && card != null && card.gameObject.activeSelf) card.gameObject.SetActive(false);
        }

        /// <summary>The card just let go flies there (home in the panel) and is gone.</summary>
        public void FlyTo(Vector3 world) => Fly(world, false);

        /// <summary>The card just let go goes into the gun, with a gold flash.</summary>
        public void Into(Vector3 world) => Fly(world, true);

        private void Fly(Vector3 to, bool withFlash)
        {
            if (card == null || hiddenAt < 0f || Time.unscaledTime - hiddenAt > 0.1f) return; // only a card in the hand a moment ago
            flyFrom = card.position;
            flyTo = to;
            flyAt = Time.unscaledTime;
            flying = true;
            flyFlash = withFlash;
            if (withFlash) frameColor = InventoryFeedback.Good;
            card.gameObject.SetActive(true);
        }

        private void LateUpdate()
        {
            if (card == null) return;
            float now = Time.unscaledTime;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            if (held)
            {
                if (InventoryPointer.GrabPoint(left, out Vector3 g)) handPos = g;
                Vector3 toHead = head - handPos;
                toHead = toHead.sqrMagnitude > 1e-6f ? toHead.normalized : Vector3.back;
                // Between the fingers: a little toward the eyes and above them, so the glove does not swallow it.
                Vector3 pos = handPos + toHead * 0.015f + Vector3.up * (0.3f * size.y);
                float age = now - shownAt;
                Place(pos, age < 0.12f ? Mathf.Lerp(0.6f, 1f, age / 0.12f) : 1f, head);
            }
            else if (flying)
            {
                float t = Mathf.Clamp01((now - flyAt) / FlySeconds);
                float e = t * t * (3f - 2f * t);
                Place(Vector3.Lerp(flyFrom, flyTo, e), Mathf.Lerp(1f, 0.4f, e), head);
                if (t >= 1f)
                {
                    flying = false;
                    card.gameObject.SetActive(false);
                    if (flyFlash) { flashAt = now; flashPos = flyTo; }
                }
            }
            DrawFlash(now, head);
        }

        private void Place(Vector3 pos, float scale, Vector3 head)
        {
            Vector3 fwd = pos - head;
            if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
            card.SetPositionAndRotation(pos, Quaternion.LookRotation(fwd, Vector3.up)); // faces the eyes, like the panel
            card.localScale = new Vector3(scale, scale, scale);
            Vector3 r = card.right * (0.5f * size.x * scale), u = card.up * (0.5f * size.y * scale);
            Vector3 c = pos - card.forward * 0.001f;
            frame.SetPosition(0, c - r - u);
            frame.SetPosition(1, c - r + u);
            frame.SetPosition(2, c + r + u);
            frame.SetPosition(3, c + r - u);
            frame.startWidth = frame.endWidth = 0.0018f * scale;
            frame.startColor = frame.endColor = frameColor;
            frame.enabled = true;
        }

        private void DrawFlash(float now, Vector3 head)
        {
            if (flashAt < 0f) { if (flash.enabled) flash.enabled = false; return; }
            float t = (now - flashAt) / FlashSeconds;
            if (t >= 1f) { flashAt = -1f; flash.enabled = false; return; }
            float radius = Mathf.Lerp(0.015f, 0.08f, t);
            Color c = InventoryFeedback.Gold;
            c.a = 1f - t;
            flash.startColor = flash.endColor = c;
            flash.startWidth = flash.endWidth = Mathf.Lerp(0.004f, 0.001f, t);
            Quaternion rot = Quaternion.LookRotation(flashPos - head, Vector3.up);
            Vector3 right = rot * Vector3.right, up = rot * Vector3.up;
            for (int i = 0; i < flash.positionCount; i++)
            {
                float a = i * Mathf.PI * 2f / flash.positionCount;
                flash.SetPosition(i, flashPos + (right * Mathf.Cos(a) + up * Mathf.Sin(a)) * radius);
            }
            flash.enabled = true;
        }

        // The artwork's own mesh (its sprite may sit in an atlas, trimmed), centred, its long side 1.
        private Vector2 SetArt(Sprite s)
        {
            artMesh.Clear();
            if (s == null) return Vector2.one;
            Vector2[] v = s.vertices;
            ushort[] tris = s.triangles;
            if (v == null || v.Length < 3 || tris == null || tris.Length < 3) return Vector2.one;
            Vector2 min = v[0], max = v[0];
            foreach (var p in v) { min = Vector2.Min(min, p); max = Vector2.Max(max, p); }
            Vector2 ext = max - min, mid = (min + max) * 0.5f;
            float longSide = Mathf.Max(ext.x, ext.y, 1e-4f);
            var verts = new Vector3[v.Length];
            var cols = new Color[v.Length];
            for (int i = 0; i < v.Length; i++) { verts[i] = (v[i] - mid) / longSide; cols[i] = Color.white; }
            var t = new int[tris.Length];
            for (int i = 0; i < tris.Length; i++) t[i] = tris[i];
            artMesh.vertices = verts;
            artMesh.uv = s.uv;
            artMesh.colors = cols;
            artMesh.triangles = t;
            artMesh.RecalculateBounds();
            artMat.mainTexture = s.texture;
            return ext / longSide;
        }

        // ---- Built when first needed, on the panel's layer (drawn by the eyes, not the UI camera)

        private bool Ready()
        {
            if (card != null) return true;
            if (VRUI.PanelLayer < 0) return false;
            var go = new GameObject("SulfurVR Held Card") { layer = VRUI.PanelLayer };
            DontDestroyOnLoad(go);
            card = go.transform;
            back = Quad("Backing", 32005, out Material backMat, out _);
            backMat.color = Teal;
            art = Quad("Artwork", 32006, out artMat, out artMesh);
            art.transform.localPosition = new Vector3(0f, 0f, -0.0005f); // toward the eyes, over the backing
            frame = Line("Frame", 32007, 4);
            frame.transform.SetParent(card, false);
            flash = Line("Flash", 32007, 32);
            go.SetActive(false);
            return true;
        }

        private static Material Mat(string name)
        {
            var m = new Material(Shader.Find("UI/Default")) { name = "SulfurVR " + name, renderQueue = 3000 };
            m.SetInt("unity_GUIZTestMode", (int)CompareFunction.LessEqual);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private MeshRenderer Quad(string name, int order, out Material mat, out Mesh mesh)
        {
            var go = new GameObject(name) { layer = VRUI.PanelLayer };
            go.transform.SetParent(card, false);
            mesh = new Mesh { name = "SulfurVR Card " + name };
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) };
            mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) };
            mesh.colors = new[] { Color.white, Color.white, Color.white, Color.white };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateBounds();
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mat = Mat(name);
            mr.sharedMaterial = mat;
            mr.sortingOrder = order; // over the panel (32000) and its laser ring
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return mr;
        }

        private static LineRenderer Line(string name, int order, int points)
        {
            var go = new GameObject("SulfurVR Card " + name) { layer = VRUI.PanelLayer };
            DontDestroyOnLoad(go);
            var lr = go.AddComponent<LineRenderer>();
            lr.material = Mat(name);
            lr.sortingOrder = order;
            lr.useWorldSpace = true;
            lr.loop = true;
            lr.positionCount = points;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.enabled = false;
            return lr;
        }
    }
}
