using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace SulfurVR.Patcher
{
    // Mod managers (r2modman, Gale) only install into BepInEx. SULFUR VR also needs Valve's OpenVR XR plugin, its
    // subsystem manifest and the SteamVR bindings inside Sulfur_Data. The package carries them in GameData\Sulfur_Data
    // next to this patcher; they are copied over here, at preload, before Unity looks for XR subsystems.
    // Files are only added or updated, never deleted, and a file already identical is left alone.
    public static class GameDataPatcher
    {
        public static IEnumerable<string> TargetDLLs { get; } = new string[0];

        public static void Patch(AssemblyDefinition assembly) { }

        public static void Initialize()
        {
            var log = Logger.CreateLogSource("SulfurVR.Patcher");
            try
            {
                string here = Path.GetDirectoryName(typeof(GameDataPatcher).Assembly.Location) ?? ".";
                string src = Path.Combine(Path.Combine(here, "GameData"), "Sulfur_Data");
                if (!Directory.Exists(src)) { log.LogWarning("No GameData folder next to the patcher: nothing to copy."); return; }
                string dst = Path.GetDirectoryName(Paths.ManagedPath);
                if (string.IsNullOrEmpty(dst) || !Directory.Exists(dst)) { log.LogError("Sulfur_Data not found: VR files not copied."); return; }

                int copied = 0, same = 0;
                foreach (string file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                {
                    string rel = file.Substring(src.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string target = Path.Combine(dst, rel);
                    try
                    {
                        if (File.Exists(target) && SameContent(file, target)) { same++; continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        File.Copy(file, target, true);
                        copied++;
                        log.LogInfo("Copied " + rel);
                    }
                    catch (Exception e) { log.LogError("Could not copy " + rel + ": " + e.Message); }
                }
                log.LogInfo($"VR files in Sulfur_Data: {copied} copied, {same} already up to date.");
            }
            catch (Exception e) { log.LogError("VR files not copied: " + e); }
        }

        private static bool SameContent(string a, string b)
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            using (var sha = SHA256.Create())
            {
                byte[] ha, hb;
                using (var s = File.OpenRead(a)) ha = sha.ComputeHash(s);
                using (var s = File.OpenRead(b)) hb = sha.ComputeHash(s);
                for (int i = 0; i < ha.Length; i++) if (ha[i] != hb[i]) return false;
                return true;
            }
        }
    }
}
