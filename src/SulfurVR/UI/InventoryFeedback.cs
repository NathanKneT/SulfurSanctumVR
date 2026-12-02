using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.UI;
using SulfurVR.Input;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // What the inventory tells the hands, ears and eyes beyond what the game already does (its pick-up, put-down,
    // rotate and "sweep back" sounds, its slot colours):
    // - haptic patterns: a whisper per cell, a tick per item, a firm pulse to take, a softer one to place, two quick
    //   pulses for the rosary, two heavy ones for "no";
    // - pop-up words on the panel ("3" on the quick slot that got the item, "No room"...), in the game's font;
    // - the "L1 Quick slot" caption over the gadget slots, so the button is never a secret.
    internal sealed class InventoryFeedback : MonoBehaviour
    {
        public static InventoryFeedback Instance { get; private set; }

        public static readonly Color Gold = new Color(0.98f, 0.76f, 0.36f, 1f);
        public static readonly Color Good = new Color(0.55f, 0.95f, 0.5f, 1f);
        public static readonly Color Bad = new Color(1f, 0.42f, 0.35f, 1f);

        private struct Pulse { public float At, Seconds, Amplitude, Frequency; public bool Left; }
        private readonly List<Pulse> pulses = new List<Pulse>();

        private sealed class Pop { public TMP_Text Text; public float Born; public Vector2 Pixel; }
        private readonly List<Pop> pops = new List<Pop>();
        private RectTransform root;
        private TMP_Text caption;
        private TMP_FontAsset font;
        private float invalidSoundAt;

        private void Awake() => Instance = this;

        // ---- Haptics

        public static void Cell(bool left) => SteamVRInput.Haptic(left, 0.005f, 0.1f, 200f);
        public static void Item(bool left) => SteamVRInput.Haptic(left, 0.012f, 0.3f, 170f);
        public static void Take(bool left) => SteamVRInput.Haptic(left, 0.03f, 0.55f, 120f);
        public static void Place(bool left) => SteamVRInput.Haptic(left, 0.025f, 0.45f, 90f);
        public static void Turn(bool left) => SteamVRInput.Haptic(left, 0.015f, 0.35f, 150f);

        public static void Assign(bool left)
        {
            SteamVRInput.Haptic(left, 0.02f, 0.5f, 140f);
            Instance?.Later(0.09f, left, 0.02f, 0.6f, 180f);
        }

        public static void Invalid(bool left)
        {
            SteamVRInput.Haptic(left, 0.04f, 0.75f, 60f);
            Instance?.Later(0.11f, left, 0.04f, 0.75f, 60f);
        }

        // The hand grab: the item leaves the panel in the hand, comes to the gun in the other hand (a light tick in
        // both hands when the gun would take it, a low buzz in the carrying hand when it would not), and goes in.
        public static void Leave(bool left) => SteamVRInput.Haptic(left, 0.02f, 0.35f, 110f);

        public static void Near(bool cardLeft, bool gunLeft, bool ok)
        {
            if (!ok) { SteamVRInput.Haptic(cardLeft, 0.035f, 0.5f, 55f); return; }
            SteamVRInput.Haptic(cardLeft, 0.012f, 0.35f, 190f);
            SteamVRInput.Haptic(gunLeft, 0.012f, 0.35f, 190f);
        }

        public static void Anointed(bool gunLeft)
        {
            SteamVRInput.Haptic(gunLeft, 0.05f, 0.7f, 90f);
            Instance?.Later(0.08f, gunLeft, 0.06f, 0.35f, 140f);
        }

        private void Later(float delay, bool left, float seconds, float amplitude, float frequency) =>
            pulses.Add(new Pulse { At = Time.unscaledTime + delay, Left = left, Seconds = seconds, Amplitude = amplitude, Frequency = frequency });

        // ---- Sounds (the game's own UI clips)

        /// <summary>The game's "back" blip, for a refusal the game does not voice itself.</summary>
        public static void InvalidSound()
        {
            if (Instance == null || Time.unscaledTime < Instance.invalidSoundAt) return;
            Instance.invalidSoundAt = Time.unscaledTime + 0.2f;
            var bank = StaticInstance<SoundBankUI>.Instance;
            if (bank != null) bank.PlayClip(UISounds.UI_SelectBack);
        }

        // ---- Words on the panel

        /// <summary>A short word that pops at a pixel of the UI texture, rises a little and fades.</summary>
        public static void Say(string text, Vector2 pixel, Color color, float size = 34f)
        {
            if (Instance == null || !Instance.Ready()) return;
            var go = new GameObject("Pop", typeof(RectTransform)) { layer = Instance.root.gameObject.layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(Instance.root, false);
            rt.anchorMin = rt.anchorMax = Vector2.zero;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(420f, 80f);
            rt.anchoredPosition = pixel;
            var t = go.AddComponent<TextMeshProUGUI>();
            if (Instance.font != null) t.font = Instance.font;
            t.text = text;
            t.fontSize = size;
            t.color = color;
            t.alignment = TextAlignmentOptions.Center;
            t.raycastTarget = false;
            t.outlineWidth = 0.25f;
            t.outlineColor = new Color32(10, 14, 18, 255);
            Instance.pops.Add(new Pop { Text = t, Born = Time.unscaledTime, Pixel = pixel });
        }

        /// <summary>Shows the "L1 Quick slot" caption at a pixel (its left end), or hides it.</summary>
        public static void Caption(bool show, Vector2 pixel = default)
        {
            if (Instance == null || (show && !Instance.Ready())) return;
            if (Instance.caption == null) return;
            if (Instance.caption.gameObject.activeSelf != show) Instance.caption.gameObject.SetActive(show);
            if (!show) return;
            Instance.caption.text = QuickSlotButton() + " Quick slot";
            ((RectTransform)Instance.caption.transform).anchoredPosition = pixel;
        }

        /// <summary>The L1 icon as the game draws its prompts (its style follows the binding, L1 in VR for the
        /// amulet); the button's name when the style is missing.</summary>
        private static string QuickSlotButton()
        {
            var sheet = TMP_Settings.GetStyleSheet();
            if (sheet != null && sheet.GetStyle("Font/OnFoot/SelectAmulet") != null) return "<style=font/OnFoot/SelectAmulet>";
            return ButtonIcons.PlayStation ? "L1" : "LB";
        }

        // A canvas of our own on the UI camera, above the game's inventory and under the VR menu. Built when the
        // inventory first opens, in the game's font.
        private bool Ready()
        {
            if (root != null) return true;
            if (VRUI.UiCamera == null) return false;
            font = GameFont();
            var go = new GameObject("SulfurVR Inventory Feedback", typeof(RectTransform)) { layer = 5 };
            DontDestroyOnLoad(go);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = VRUI.UiCamera;
            canvas.planeDistance = 1f;
            canvas.sortingOrder = 20000;
            var scaler = go.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            scaler.scaleFactor = 1f;
            root = (RectTransform)go.transform;

            var cgo = new GameObject("Quick slot caption", typeof(RectTransform)) { layer = 5 };
            var crt = (RectTransform)cgo.transform;
            crt.SetParent(root, false);
            crt.anchorMin = crt.anchorMax = Vector2.zero;
            crt.pivot = new Vector2(0f, 0f);
            crt.sizeDelta = new Vector2(360f, 34f);
            caption = cgo.AddComponent<TextMeshProUGUI>();
            if (font != null) caption.font = font;
            caption.fontSize = 22f;
            caption.color = Gold;
            caption.alignment = TextAlignmentOptions.BottomLeft;
            caption.raycastTarget = false;
            cgo.SetActive(false);
            return true;
        }

        private static TMP_FontAsset GameFont()
        {
            var doll = StaticInstance<UIManager>.Instance?.Paperdoll;
            if (doll != null)
                foreach (var t in doll.GetComponentsInChildren<TMP_Text>(true))
                    if (t.font != null) return t.font;
            return TMP_Settings.defaultFontAsset;
        }

        private void Update()
        {
            float now = Time.unscaledTime;
            for (int i = pulses.Count - 1; i >= 0; i--)
            {
                if (now < pulses[i].At) continue;
                var p = pulses[i];
                SteamVRInput.Haptic(p.Left, p.Seconds, p.Amplitude, p.Frequency);
                pulses.RemoveAt(i);
            }
            for (int i = pops.Count - 1; i >= 0; i--)
            {
                var p = pops[i];
                float age = now - p.Born;
                if (p.Text == null || age > 0.9f)
                {
                    if (p.Text != null) Destroy(p.Text.gameObject);
                    pops.RemoveAt(i);
                    continue;
                }
                // A quick swell, a short rise, then the fade.
                float s = age < 0.12f ? Mathf.Lerp(1.35f, 1f, age / 0.12f) : 1f;
                p.Text.rectTransform.localScale = new Vector3(s, s, 1f);
                p.Text.rectTransform.anchoredPosition = p.Pixel + new Vector2(0f, 26f * Mathf.Clamp01(age / 0.5f));
                var c = p.Text.color;
                c.a = age < 0.5f ? 1f : 1f - (age - 0.5f) / 0.4f;
                p.Text.color = c;
            }
        }
    }
}
