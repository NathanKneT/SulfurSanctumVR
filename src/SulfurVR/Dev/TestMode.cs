using System;
using System.IO;
using BepInEx;

namespace SulfurVR.Dev
{
    // Automated test runs (tools/test) set SULFURVR_TEST=1 or drop SULFURVR_TEST.txt next to the plugin.
    // In test mode the dev command file is polled and the dev safety plugin redirects saves to a test folder.
    internal static class TestMode
    {
        // Development installs only: without SulfurVR.DevSafety.dll (never shipped) there is no test mode, so a release
        // never polls the dev command file (no way to give weapons, teleport or change the game from outside).
        public static readonly bool DevInstall =
            File.Exists(Path.Combine(Paths.PluginPath, "SulfurVR", "SulfurVR.DevSafety.dll"));

        public static readonly bool Active = DevInstall &&
            (Environment.GetEnvironmentVariable("SULFURVR_TEST") == "1" ||
             File.Exists(Path.Combine(Paths.PluginPath, "SulfurVR", "SULFURVR_TEST.txt")));
    }
}
