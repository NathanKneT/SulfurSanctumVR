using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SulfurVR.Input
{
    // The game's button prompts ("Press [X] to open your inventory") follow the last device used, and in VR that was
    // often the PC's keyboard or mouse (second headset test). In VR they show the VR controllers' buttons: PlayStation
    // icons with a PS VR2 (the virtual gamepad is named as a DualSense, which the game recognises), Xbox icons with
    // the others (A/B/X/Y like Touch, Index, Pico and Frame). The bindings put every action on the button the game's
    // gamepad layout gives it, so the icon is the button to press.
    internal sealed class ButtonIcons : MonoBehaviour
    {
        public static bool PlayStation { get; private set; }
        private float next;

        /// <summary>Is the headset a PS VR2? (Then its Sense controllers have PlayStation buttons.)</summary>
        public static void Detect()
        {
            try
            {
                var sys = Valve.VR.OpenVR.System;
                if (sys == null) return;
                var sb = new System.Text.StringBuilder(256);
                var err = Valve.VR.ETrackedPropertyError.TrackedProp_Success;
                sys.GetStringTrackedDeviceProperty(0, Valve.VR.ETrackedDeviceProperty.Prop_ManufacturerName_String, sb, 256, ref err);
                string maker = sb.ToString();
                sb.Length = 0;
                sys.GetStringTrackedDeviceProperty(0, Valve.VR.ETrackedDeviceProperty.Prop_ModelNumber_String, sb, 256, ref err);
                string model = sb.ToString();
                PlayStation = maker.IndexOf("Sony", System.StringComparison.OrdinalIgnoreCase) >= 0
                              || model.IndexOf("PlayStation", System.StringComparison.OrdinalIgnoreCase) >= 0
                              || model.IndexOf("PS VR", System.StringComparison.OrdinalIgnoreCase) >= 0;
                Plugin.Log.LogInfo($"Headset {maker} {model}: {(PlayStation ? "PlayStation" : "Xbox")} button icons.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("Headset model unknown: " + e.Message); }
        }

        public static void Patch(Harmony h)
        {
            var m = AccessTools.Method(typeof(InputIconsSwitcher), "HandleDeviceChange");
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(ButtonIcons), nameof(KeepControllerIcons)));
            else Plugin.Log.LogWarning("InputIconsSwitcher.HandleDeviceChange not found: prompts may show keyboard keys.");
        }

        // The keyboard and mouse never take the prompts over in VR.
        private static bool KeepControllerIcons(object obj, InputActionChange change)
        {
            if (!VR.XRBoot.Active || change != InputActionChange.ActionPerformed) return true;
            var device = (obj as InputAction)?.activeControl?.device;
            return !(device is Keyboard || device is Mouse);
        }

        /// <summary>The game's own icon for a button of the virtual pad ("&lt;Gamepad&gt;/rightShoulder"), as its prompts
        /// draw it: from its PlayStation set (playStation) or its Xbox set, found the way the game finds a binding's
        /// icon (the control's readable name in the set's table). Returns the characters to write and the icon font
        /// that has them; null when the game has no icon for that button or its icons are not loaded yet. A text in the
        /// game's font also finds them, through the fallback font the prompts use (the same set in VR).</summary>
        public static string Glyph(string padPath, bool playStation, out TMP_FontAsset font)
        {
            font = null;
            try
            {
                var data = InputIconsSwitcher.Instance != null ? InputIconsSwitcher.Instance.fontCodeMappings : null;
                var map = data == null ? null : playStation ? data.PS5Mappings : data.xboxMappings;
                if (map == null) return null;
                string bind = InputControlPath.ToHumanReadableString(padPath, InputControlPath.HumanReadableStringOptions.OmitDevice).ToLower();
                string code = null;
                foreach (var m in map) if (m.inputBind == bind) { code = m.fontCode; break; }
                string glyph = Decode(code);
                if (string.IsNullOrEmpty(glyph)) return null;
                var assets = StaticInstance<AsyncAssetLoading>.Instance;
                if (assets != null) font = (playStation ? assets.ps5IconSetRef : assets.xBoxIconSetRef)?.Asset as TMP_FontAsset;
                if (font != null && !font.HasCharacter(glyph[0], false, true)) font = null;
                return glyph;
            }
            catch (System.Exception e)
            {
                if (glyphWarnings++ < 3) Plugin.Log.LogWarning($"Button icon for {padPath} not found: {e.Message}");
                return null;
            }
        }

        private static int glyphWarnings;

        // The table's codes are written as the TMP escapes the game puts in its styles ("").
        private static string Decode(string code)
        {
            if (string.IsNullOrEmpty(code)) return null;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < code.Length; i++)
            {
                if (code[i] == '\\' && i + 6 <= code.Length && code[i + 1] == 'u')
                {
                    sb.Append((char)System.Convert.ToInt32(code.Substring(i + 2, 4), 16));
                    i += 5;
                }
                else if (code[i] == '\\' && i + 10 <= code.Length && code[i + 1] == 'U')
                {
                    sb.Append(char.ConvertFromUtf32(System.Convert.ToInt32(code.Substring(i + 2, 8), 16)));
                    i += 9;
                }
                else sb.Append(code[i]);
            }
            return sb.ToString();
        }

        private void Update()
        {
            if (Time.unscaledTime < next) return;
            next = Time.unscaledTime + 1f;
            var assets = StaticInstance<AsyncAssetLoading>.Instance;
            if (assets == null || VirtualGamepad.Pad == null) return;
            var font = (PlayStation ? assets.ps5IconSetRef : assets.xBoxIconSetRef)?.Asset as TMP_FontAsset;
            var sheet = (PlayStation ? assets.playstationIconStyleSheetRef : assets.xboxIconStyleSheetRef)?.Asset as TMP_StyleSheet;
            if (font == null || sheet == null || InputIconsSwitcher.currentIconSet == font) return;
            // What the game does when a controller is used, done for ours.
            InputIconsSwitcher.currentIconSet = font;
            InputIconsSwitcher.currentDevice = VirtualGamepad.Pad;
            InputIconsSwitcher.SetActiveFallbackFontAsset(font, sheet);
            var gm = StaticInstance<GameManager>.Instance;
            if (gm != null && gm.InputActions != null && InputIconsSwitcher.Instance != null)
                InputIconsSwitcher.Instance.RefreshInputIcons(gm.InputActions.asset);
            Plugin.Log.LogInfo($"Button prompts: {(PlayStation ? "PlayStation" : "Xbox")} icons.");
        }
    }
}
