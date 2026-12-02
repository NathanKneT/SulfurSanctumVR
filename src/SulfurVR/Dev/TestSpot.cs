using System;
using System.Globalization;
using System.IO;
using BepInEx;
using PerfectRandom.Sulfur.Core;
using UnityEngine;

namespace SulfurVR.Dev
{
    // Headset testing: "Save test spot" remembers where the player stands (level, position, heading); after a restart,
    // "Go to test spot" in the same level puts the player back there, so a test does not start over from the intro.
    // In the VR Options page while session recording is on (Dev.RecordSessions), and as the dev command "spot".
    internal static class TestSpot
    {
        private static string FilePath => Path.Combine(Paths.ConfigPath, "SulfurVR.testspot");
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static void Register() => DevCommands.Register("spot", a => a.Length > 0 && a[0] == "save" ? Save() : Go());

        private static string Where(GameManager gm) => gm.currentEnvironment != null ? $"{gm.currentEnvironment.id}:{gm.currentLevelIndex}" : "";

        public static string Save()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var p = gm?.PlayerScript;
            if (p == null || gm.PlayerUnit == null) return "Not in a level";
            Vector3 pos = gm.PlayerUnit.transform.position;
            float yaw = p.cameraControls.eulerAngles.y;
            File.WriteAllText(FilePath, string.Join(";", Where(gm), pos.x.ToString(Inv), pos.y.ToString(Inv), pos.z.ToString(Inv), yaw.ToString(Inv)));
            Plugin.Log.LogInfo($"Test spot saved: {Where(gm)} {pos:F1}, heading {yaw:0}.");
            return "Saved here";
        }

        public static string Go()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var p = gm?.PlayerScript;
            if (p == null || gm.PlayerUnit == null) return "Not in a level";
            if (!File.Exists(FilePath)) return "No spot saved";
            string[] f = File.ReadAllText(FilePath).Split(';');
            if (f.Length < 5) return "No spot saved";
            if (f[0] != Where(gm)) return "Saved in another level";
            var pos = new Vector3(float.Parse(f[1], Inv), float.Parse(f[2], Inv), float.Parse(f[3], Inv));
            TestBench.BackToGame();
            gm.PlayerUnit.TeleportTo(pos);
            p.playerCamController.SetRotationAngles(0f, float.Parse(f[4], Inv));
            Plugin.Log.LogInfo($"Back to the test spot {pos:F1}.");
            return "Back at the spot";
        }
    }
}
