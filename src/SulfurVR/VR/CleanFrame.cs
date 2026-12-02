using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SulfurVR.VR
{
    // Clean frame toggle for trailer, Short and GIF capture (F2, VR Options > Spectator, dev command `clean`).
    // Hides non-diegetic VR helpers (aim dot/laser, button hints, floating loot lines, edge hit/charm rings) while
    // keeping every diegetic VR prop (gloved hands, weapons, Rosary wheel, speaking wrist Amulet, bracer) and active
    // game menus/inventory/dialogues intact.
    internal sealed class CleanFrame : MonoBehaviour
    {
        public static CleanFrame Instance { get; private set; }
        public static bool On { get; private set; }

        /// <summary>True when clean frame should suppress non-diegetic overlays during active play.</summary>
        public static bool HidingPlayHud => On && !UI.VRUI.MenuOpen && !Cinema.Active;

        private Key cachedKey = Key.None;
        private string cachedKeyName;

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("clean", Command);
        }

        private void OnDestroy() => On = false;

        private void Update()
        {
            if (!XRBoot.Active) return;
            var kb = Keyboard.current;
            if (kb == null) return;
            string name = VRConfig.CleanFrameKey.Value;
            if (name != cachedKeyName)
            {
                cachedKeyName = name;
                cachedKey = !string.IsNullOrEmpty(name) && Enum.TryParse(name, true, out Key k) ? k : Key.None;
            }
            if (cachedKey != Key.None && kb[cachedKey].wasPressedThisFrame)
                Switch(!On, "hotkey " + cachedKey);
        }

        public static void Switch(bool on, string why)
        {
            if (on == On) return;
            On = on;
            Plugin.Log.LogInfo($"Clean frame {(On ? "ON" : "OFF")} ({why}).");
        }

        private static string Command(string[] a)
        {
            if (a.Length == 0) return $"clean {(On ? "on" : "off")}";
            string sub = a[0].ToLowerInvariant();
            if (sub == "on") { Switch(true, "devcmd"); return "clean on"; }
            if (sub == "off") { Switch(false, "devcmd"); return "clean off"; }
            if (sub == "toggle") { Switch(!On, "devcmd"); return "clean " + (On ? "on" : "off"); }
            throw new Exception("clean [on|off|toggle]");
        }
    }
}
