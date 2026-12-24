using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace SulfurVR
{
    [BepInPlugin(Guid, Name, Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "NathanKneT.SulfurVR";
        public const string Name = "SULFUR: Sanctum VR";
        public const string Version = "0.6.3";
        // The game version this build was tested on. Game updates rename members the mod reads (1.1 broke the rosary and the scopes).
        public const string TestedGameVersion = "1.1.2";

        internal static ManualLogSource Log;
        internal static GameObject Host;

        private void Awake()
        {
            Log = Logger;
            Log.LogInfo($"{Name} {Version} loaded. Unity {Application.unityVersion}, game {Application.version}, " +
                        $"graphics {SystemInfo.graphicsDeviceType}, test mode {Dev.TestMode.Active}.");
            if (Application.version != TestedGameVersion)
                Log.LogWarning($"Game version {Application.version}: this mod was tested on SULFUR {TestedGameVersion}. If something breaks, check for a mod update.");

            VRConfig.Bind(Config);

            // Our own hidden, persistent object: the BepInEx manager object can be destroyed by the game.
            Host = new GameObject("SulfurVR Host") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(Host);
            if (Dev.TestMode.Active) { Host.AddComponent<Dev.DevCommands>(); Host.AddComponent<Dev.SessionReplay>(); Host.AddComponent<Dev.WeaponGallery>(); }

            if (VR.XRBoot.ShouldStart() && VR.XRBoot.Start())
            {
                var harmony = new HarmonyLib.Harmony(Guid);
                VR.ComfortPatches.Apply(harmony);
                try { VR.XRBoot.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Render quality: the render pipeline could not be patched (" + e.GetType().Name + ": " + e.Message + "); it has no effect."); }
                Input.VirtualGamepad.Patch(harmony);
                Input.ButtonIcons.Patch(harmony);
                Input.VRBindings.Patch(harmony);
                UI.ControlHints.Patch(harmony);
                Hands.HandRig.Patch(harmony);
                Hands.TwoHand.Patch(harmony);
                Hands.GunRecoil.Patch(harmony);
                Hands.BarrelAssist.Patch(harmony);
                Hands.WristGear.Patch(harmony);
                Hands.AmuletStow.Patch(harmony);
                Hands.QuickSwap.Patch(harmony);
                Hands.InteractReach.Patch(harmony);
                UI.InventoryPointer.Patch(harmony);
                // The game's render features, looked up by name: a game update that renames one must not stop the
                // patches and components after this line.
                try { UI.VRUI.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("VR UI: the game's render passes could not be patched (" + e.GetType().Name + ": " + e.Message + "); the sky can show as blocks on the UI panel."); }
                Hands.Throwing.Patch(harmony);
                VR.BodyFollow.Patch(harmony);
                VR.EnemyReactions.Patch(harmony);
                Hands.GunWall.Patch(harmony);
                try { Hands.BladeHits.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Melee: the game's melee code could not be patched (" + e.GetType().Name + ": " + e.Message + "); melee hits stay the game's own."); }
                try { Hands.MeleeAnim.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Melee: the game animation mode could not be patched (" + e.GetType().Name + ": " + e.Message + "); its hits may be aimed from the body."); }
                VR.LadderClimb.Patch(harmony);
                VR.SwimSteer.Patch(harmony);
                try { Hands.RosarySlow.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Rosary slow motion: GameManager could not be patched (" + e.GetType().Name + ": " + e.Message + "); time is never slowed."); }
                try { Hands.MowlockHands.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Mowlock: the game's Mowlock code could not be patched (" + e.GetType().Name + ": " + e.Message + "); the Mowlock stays as on a flat screen."); }
                try { Hands.Scopes.Patch(harmony); }
                catch (System.Exception e) { Log.LogWarning("Scopes: SetScopeState could not be patched (" + e.GetType().Name + ": " + e.Message + "); holo glass may stay opaque."); }
                Host.AddComponent<VR.HeadRig>();
                Host.AddComponent<VR.BodyFollow>();
                Host.AddComponent<Input.VirtualGamepad>();
                Host.AddComponent<Input.ButtonIcons>();
                Host.AddComponent<Input.VRBindings>();
                Host.AddComponent<UI.ControlHints>();
                Host.AddComponent<UI.VRUI>();
                Host.AddComponent<VR.Cinema>();
                Host.AddComponent<VR.ViewOverlays>();
                Host.AddComponent<VR.ScreenEffects>();
                Host.AddComponent<UI.VRMenu>();
                Host.AddComponent<UI.InventoryPointer>();
                Host.AddComponent<UI.LaserPointer>();
                Host.AddComponent<Hands.HandRig>();
                Host.AddComponent<Hands.TwoHand>();
                Host.AddComponent<Hands.MowlockHands>();
                Host.AddComponent<Hands.Scopes>();
                Host.AddComponent<Hands.CharmPull>();
                Host.AddComponent<Hands.BarrelAssist>();
                Host.AddComponent<Hands.Throwing>();
                Host.AddComponent<Hands.GunWall>();
                Host.AddComponent<Hands.HandPush>();
                Host.AddComponent<Hands.BladeHits>();
                Host.AddComponent<Hands.WristGear>();
                Host.AddComponent<Hands.Rosary>();
                Host.AddComponent<UI.BodyHud>();
                Host.AddComponent<UI.AimDot>();
                Host.AddComponent<VR.EnemyReactions>(); // after HeadRig: reads the barrel once the hands are placed
                Host.AddComponent<VR.LadderClimb>();
                Host.AddComponent<VR.SwimSteer>();
                Host.AddComponent<VR.CleanFrame>();
                Host.AddComponent<VR.SpectatorView>();
                if (VRConfig.RecordSessions.Value) Host.AddComponent<Dev.SessionRecorder>();
            }
            else
                Log.LogInfo("Playing flat (SteamVR not running, or StartInVR = Never).");
        }
    }
}
