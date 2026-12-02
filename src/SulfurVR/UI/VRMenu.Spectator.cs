using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // "Spectator": smooth desktop camera settings for recording and streaming (VR/SpectatorView.cs, VR/CleanFrame.cs).
    internal sealed partial class VRMenu
    {
        private Button spectatorButton;

        private void BuildSpectator(RectTransform rt, RectTransform frame)
        {
            var page = Box(rt, "Spectator", Vector2.zero, new Vector2(1760f, 940f), Back);
            Text(page, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "SPECTATOR VIEW", 58f, Gold, TextAlignmentOptions.Center);
            Text(page, "Hint", new Vector2(0f, 352f), new Vector2(1500f, 40f),
                "Smooth, level desktop camera for recording and streaming. Press F8 to toggle live, F2 for clean frame.", 24f, Dim, TextAlignmentOptions.Center);

            const float step = 84f;
            float y = 248f;
            var first = Row(page, 0f, y, "Spectator view", () => VR.SpectatorView.On ? "On" : "Off", d =>
            {
                bool next = !VR.SpectatorView.On;
                VRConfig.SpectatorEnabled.Value = next;
                VR.SpectatorView.Instance?.Switch(next, "menu");
            });
            y -= step;
            Row(page, 0f, y, "Format", () => FormatLabel(VRConfig.SpectatorFormat.Value), d =>
            {
                VRConfig.SpectatorFormat.Value = Step(VRConfig.SpectatorFormat.Value, d);
            });
            y -= step;
            Row(page, 0f, y, "Field of view", () => $"{VRConfig.SpectatorFov.Value:0} degrees", d =>
            {
                VRConfig.SpectatorFov.Value = Cycle(VRConfig.SpectatorFov.Value, new[] { 60f, 68f, 76f, 82f, 88f, 95f }, d);
            });
            y -= step;
            Row(page, 0f, y, "Smoothing", () => SmoothLabel(VRConfig.SpectatorSmoothing.Value), d =>
            {
                VRConfig.SpectatorSmoothing.Value = Cycle(VRConfig.SpectatorSmoothing.Value, new[] { 0f, 0.12f, 0.22f, 0.35f, 0.5f }, d);
            });
            y -= step;
            Row(page, 0f, y, "Camera tilt", () => $"{VRConfig.SpectatorTilt.Value:+0;-0;0} degrees", d =>
            {
                VRConfig.SpectatorTilt.Value = Mathf.Clamp(Mathf.Round(VRConfig.SpectatorTilt.Value) + 2f * d, VR.SpectatorView.TiltMin, VR.SpectatorView.TiltMax);
            });
            y -= step;
            Row(page, 0f, y, "Hide vignette in capture", () => VRConfig.SpectatorHideVignette.Value ? "On" : "Off", d =>
            {
                VRConfig.SpectatorHideVignette.Value = !VRConfig.SpectatorHideVignette.Value;
            });
            y -= step;
            Row(page, 0f, y, "Clean frame (F2)", () => VR.CleanFrame.On ? "On" : "Off", d =>
            {
                VR.CleanFrame.Switch(!VR.CleanFrame.On, "menu");
            });

            Hint(page, "FootHint", new Vector2(0f, -330f), new Vector2(1460f, 60f),
                "Off by default (zero GPU cost). Portrait turned fills a 1080p window sideways for crisp 1080x1920 Shorts: rotate 90 deg in OBS.",
                23f, Dim, TextAlignmentOptions.Center);

            MakeButton(page, "Back", new Vector2(0f, -405f), new Vector2(320f, 74f), "Back", 36f, () => ShowPage(null));
            page.gameObject.SetActive(false);

            // Top right beside Armory (or alone in release builds); clear of the centered "VR OPTIONS" title.
            float x = Dev.Armory.Available ? 430f : 680f;
            float w = Dev.Armory.Available ? 240f : 300f;
            spectatorButton = MakeButton(frame, "SpectatorPage", new Vector2(x, 405f), new Vector2(w, 56f), "Spectator", 28f, () =>
            {
                ShowPage(page.gameObject);
                if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(first.gameObject);
            });
            pages.Add(page.gameObject);
        }

        private static string FormatLabel(VR.SpectatorFormat f)
        {
            switch (f)
            {
                case VR.SpectatorFormat.Portrait: return "Portrait 9:16";
                case VR.SpectatorFormat.PortraitTurned: return "Portrait turned";
                default: return "Landscape 16:9";
            }
        }

        private static string SmoothLabel(float s)
        {
            if (s <= 0.01f) return "Off";
            if (s <= 0.15f) return "Low";
            if (s <= 0.26f) return "Medium";
            if (s <= 0.4f) return "High";
            return "Cinema";
        }
    }
}
