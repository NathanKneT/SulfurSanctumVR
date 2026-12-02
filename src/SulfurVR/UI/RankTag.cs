using PerfectRandom.Sulfur.Gameplay;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // A weapon's rank as the flat HUD shows it over the selected weapon's slot: "Rank 2" (the game's words, in its
    // language) over the game's own rank bar (how far to the next rank), on a small teal plaque with a gold edge (the
    // rosary's plaques), 5.5 x 2.5 cm, its words about 1 degree tall at arm's reach. The rosary puts it over the
    // medallion of the weapon in hand.
    internal sealed class RankTag
    {
        public const float W = 560f, H = 250f;
        private const float Font = 110f, BarW = 460f, BarThick = 1.6f; // the bar a little thicker than the game's, to be seen

        public readonly RectTransform Root;
        private readonly TextMeshProUGUI label;
        private readonly CanvasGroup group;
        private RectTransform bar;
        private Image fill, barBack;

        public string Text => label.text;
        public float Fill => fill != null ? fill.fillAmount : -1f;
        /// <summary>The copied rank bar is drawn (its fill on, in an active bar).</summary>
        public bool BarShown => bar != null && fill != null && fill.enabled && fill.gameObject.activeInHierarchy;
        public float Alpha { get => group.alpha; set => group.alpha = value; }

        public RankTag(Transform parent, int layer, int sortingOrder)
        {
            var go = new GameObject("Rank", typeof(RectTransform)) { layer = layer };
            Root = (RectTransform)go.transform;
            Root.SetParent(parent, false);
            Root.sizeDelta = new Vector2(W, H);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = sortingOrder;
            group = go.AddComponent<CanvasGroup>();
            group.interactable = false; group.blocksRaycasts = false;
            Box("Border", new Vector2(W, H), new Color(0.98f, 0.66f, 0.25f, 1f));
            Box("Back", new Vector2(W - 16f, H - 16f), new Color(0.07f, 0.17f, 0.18f, 0.96f));
            var lgo = new GameObject("Label", typeof(RectTransform)) { layer = layer };
            var lr = (RectTransform)lgo.transform;
            lr.SetParent(Root, false);
            lr.anchoredPosition = new Vector2(0f, 42f);
            lr.sizeDelta = new Vector2(W - 40f, Font * 1.2f);
            label = lgo.AddComponent<TextMeshProUGUI>();
            label.fontSize = Font;
            label.alignment = TextAlignmentOptions.Center;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            label.raycastTarget = false;
            // Depth written just behind it (HudDepth): what is drawn after it and farther does not paint over it.
            DepthBacking.Add(Root, Root, sortingOrder, HudDepth.PlateBack);
            go.SetActive(false);
        }

        private void Box(string name, Vector2 size, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = Root.gameObject.layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(Root, false);
            rt.sizeDelta = size;
            var img = go.AddComponent<Image>();
            img.color = c;
            img.raycastTarget = false;
        }

        /// <summary>From the game's own slot on its HUD (it fills both weapon slots every frame); false when that slot
        /// has no rank to show.</summary>
        public bool Refresh(WeaponSlot slot)
        {
            if (slot == null || slot.rankText == null || slot.rankProgress == null || string.IsNullOrEmpty(slot.rankText.text)) return false;
            if (bar == null) bar = CopyRankBar(slot, Root, BarW, BarThick, out fill, out barBack);
            if (bar != null) bar.anchoredPosition = new Vector2(0f, -62f);
            TMP_FontAsset font = BodyHud.GameFont;
            if (font != null && label.font != font) label.font = font;
            if (!string.Equals(label.text, slot.rankText.text)) label.text = slot.rankText.text;
            // The colours from the game's slot, never its fade: the slot of a weapon not in hand has its rank hidden
            // by the game's animator (a weapon pointed at on the rosary still shows its rank).
            label.color = Opaque(slot.rankText.color, 1f);
            if (fill != null)
            {
                fill.fillAmount = slot.rankProgress.fillAmount;
                fill.color = Opaque(slot.rankProgress.color, 1f);
                var srcBack = slot.rankProgress.transform.parent != null ? slot.rankProgress.transform.parent.GetComponent<Image>() : null;
                if (barBack != null && srcBack != null) barBack.color = Opaque(srcBack.color, barBack.color.a);
            }
            return true;
        }

        private static Color Opaque(Color c, float a) { c.a = a; return c; }

        /// <summary>How tall the words' capitals look from the eye (degrees).</summary>
        public float CapDegrees(Vector3 eye) => WeaponCard.DigitDegrees(label, eye);

        /// <summary>A copy of the game's rank bar (its frame and fill, without its own text, animator or scripts), width
        /// units wide, thick times its own height, shown whatever state the game's slot animator left the source in
        /// (it switches the bar off on a slot not selected: the copy is made once, maybe from such a slot).</summary>
        public static RectTransform CopyRankBar(WeaponSlot slot, RectTransform parent, float width, float thick, out Image fill, out Image back)
        {
            fill = back = null;
            Transform src = slot.rankProgress.transform.parent;
            if (src == null || !(src is RectTransform srt)) return null;
            Vector2 srcSize = srt.rect.size;
            var copy = Object.Instantiate(src.gameObject, parent, false);
            copy.name = "Bar (the game's rank bar)";
            // The game's animator and scripts gone before the copy is switched on (a copy of a bar the game had off
            // would wake them up).
            foreach (var b in copy.GetComponentsInChildren<Behaviour>(true))
                if (b is Animator || (b is MonoBehaviour && b.GetType().Namespace != null && b.GetType().Namespace.StartsWith("PerfectRandom"))) Object.DestroyImmediate(b);
            copy.SetActive(true);
            foreach (var t in copy.GetComponentsInChildren<TMP_Text>(true)) t.gameObject.SetActive(false);
            foreach (var g in copy.GetComponentsInChildren<CanvasGroup>(true)) g.alpha = 1f;
            SetLayer(copy.transform, parent.gameObject.layer);
            var bar = (RectTransform)copy.transform;
            bar.anchorMin = bar.anchorMax = bar.pivot = new Vector2(0.5f, 0.5f);
            bar.sizeDelta = srcSize;
            bar.localRotation = Quaternion.identity;
            float s = width / Mathf.Max(srcSize.x, 1f);
            bar.localScale = new Vector3(s, s * thick, 1f);
            back = copy.GetComponent<Image>();
            foreach (var img in copy.GetComponentsInChildren<Image>(true))
                if (img != back && img.name == slot.rankProgress.name) fill = img;
            if (fill == null)
                foreach (var img in copy.GetComponentsInChildren<Image>(true))
                    if (img.type == Image.Type.Filled) { fill = img; break; }
            // The fill and the frame on, with all that holds the fill, and not faded out.
            bool wasOff = !src.gameObject.activeInHierarchy;
            if (back != null) { back.enabled = true; if (back.color.a < 0.05f) back.color = Opaque(back.color, 1f); }
            if (fill != null)
            {
                fill.enabled = true;
                for (Transform t = fill.transform; t != null && t != copy.transform; t = t.parent) t.gameObject.SetActive(true);
            }
            Plugin.Log.LogInfo($"The game's rank bar copied ({srcSize.x:0}x{srcSize.y:0}, fill {(fill != null ? fill.name : "none")}{(wasOff ? ", from a slot the game had it off on" : "")}) onto {parent.name}.");
            return bar;
        }

        private static void SetLayer(Transform t, int layer)
        {
            t.gameObject.layer = layer;
            foreach (Transform c in t) SetLayer(c, layer);
        }
    }
}
