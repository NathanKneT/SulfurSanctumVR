using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.Units;
using UnityEngine;

namespace SulfurVR.Dev
{
    // Headset testing without playing the story: the "Test bench" page of VR Options (shown while session recording
    // is on) calls the game's own developer functions: a kit of every kind of weapon, enemies in front of the player,
    // kill them all, fill the amulet, go to a level. The game's own developer menu needs a keyboard and a free camera.
    internal static class TestBench
    {
        private static readonly string[] Kit =
        {
            "Weapon_Snut38", "Weapon_Dirk", "Weapon_Breacher8", "Weapon_Typhoon", "Weapon_Farsight",
            "Weapon_ThrowingKnives", "Weapon_PineappleGrenade", "Weapon_Katana",
            "Ammo_9mm", "Ammo_9mm", "Ammo_12Ga", "Ammo_556", "Ammo_762", "Ammo_50BMG"
        };

        public static void Register()
        {
            DevCommands.Register("bench", a =>
            {
                switch (a.Length > 0 ? a[0] : "")
                {
                    case "kit": return GiveKit();
                    case "melee": return Spawn("GoblinSpearman");
                    case "archer": return Spawn("CorruptedGoblinArcher");
                    case "kill": return KillAll();
                    case "amulet": return FillAmulet();
                    case "caves": return GoTo(WorldEnvironmentIds.Act_01_Caves);
                    case "hub": return GoTo(WorldEnvironmentIds.ChurchHub);
                    default: throw new Exception("bench kit|melee|archer|kill|amulet|caves|hub");
                }
            });
        }

        private static GameManager Gm() => StaticInstance<GameManager>.Instance;

        public static string GiveKit()
        {
            if (Gm()?.PlayerScript == null) return "Not in a level";
            int ok = 0;
            foreach (string name in Kit)
            {
                var f = typeof(ItemIds).GetField(name);
                if (f == null) continue;
                var def = AssetAccess.GetAsset((ItemId)f.GetValue(null));
                if (def != null && StaticInstance<UIManager>.Instance.PlayerBackpackGrid.AddItem(def)) ok++;
            }
            return ok == Kit.Length ? "Kit in the backpack" : $"{ok} of {Kit.Length} items (backpack full?)";
        }

        public static string Spawn(string unitName)
        {
            var gm = Gm();
            if (gm?.PlayerScript == null) return "Not in a level";
            var f = typeof(UnitIds).GetField(unitName);
            if (f == null) return "Unknown enemy " + unitName;
            var unit = ((UnitId)f.GetValue(null)).GetAsset();
            if (unit == null) return "Enemy not loaded";
            Transform p = gm.PlayerScript.transform;
            Quaternion yaw = Quaternion.Euler(0f, gm.PlayerScript.cameraControls.eulerAngles.y + VR.HeadRig.HeadRotation.eulerAngles.y, 0f);
            Vector3 at = p.position + yaw * new Vector3(0f, 0.5f, 6f);
            _ = unit.SpawnUnitAsync(gm, at, Quaternion.LookRotation(-(yaw * Vector3.forward)));
            Plugin.Log.LogInfo($"Test bench: {unitName} spawned at {at:F1}.");
            return unitName + " in front of you";
        }

        public static string KillAll()
        {
            var um = StaticInstance<UnitManager>.Instance;
            if (um == null) return "Not in a level";
            um.KillAllUnits();
            return "Enemies killed";
        }

        public static string FillAmulet()
        {
            var stats = Gm()?.PlayerUnit?.Stats;
            if (stats == null) return "Not in a level";
            var res = WorldResources.Resource_AmuletCharge.GetAsset();
            int need = (res != null && res.maxAmountStored > 0 ? res.maxAmountStored : 5) - stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge);
            if (need > 0) stats.ModifyWorldResource(WorldResources.Resource_AmuletCharge.GetAsset(), need);
            return "Amulet full";
        }

        /// <summary>Back to the game first: the VR menu closed, the pause lifted (a level change while paused left the
        /// game paused with no menu).</summary>
        public static void BackToGame()
        {
            UI.VRMenu.Instance?.Close(true);
            var gm = Gm();
            if (gm != null && gm.gameState == GameState.Paused) gm.ResumeGame();
        }

        public static string GoTo(WorldEnvironmentIds where)
        {
            var gm = Gm();
            if (gm?.PlayerScript == null) return "Not in a level";
            BackToGame();
            if (where == WorldEnvironmentIds.ChurchHub) gm.GoToChurchHub(LoadingMode.Normal);
            else gm.GoToLevel(where, 0, LoadingMode.Normal);
            return "Going to " + where;
        }
    }
}
