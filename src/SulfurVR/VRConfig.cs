using BepInEx.Configuration;
using UnityEngine;

namespace SulfurVR
{
    internal enum StartMode { Auto, Always, Never }
    internal enum TurnMode { Snap, Smooth }
    internal enum ComfortPreset { Comfort, Standard, Veteran, Custom }
    internal enum VignetteLevel { Off, Light, Medium, Strong }
    internal enum MoveDirection { Head, Controller }
    internal enum EffectsLevel { Full, Reduced, Off }
    internal enum HapticsLevel { Off, Low, Full }
    internal enum WeaponHand { Right, Left }
    internal enum HudMode { Wrist, Panel }
    internal enum AimHelper { Dot, Laser, Off }
    internal enum InteractFrom { FreeHand, WeaponHand, Head }
    internal enum TwoHandAimMode { BothHands, WeaponHand }
    internal enum MeleeStyle { FreeSwing, GameAnimation }

    // BepInEx\config\NathanKneT.SulfurVR.cfg. The in-game VR menu (pause menu and main menu, "VR Options") edits the
    // same entries; BepInEx saves the file on every change.
    internal static class VRConfig
    {
        public static ConfigEntry<StartMode> StartInVR;
        public static ConfigEntry<float> WorldScale;
        public static ConfigEntry<ComfortPreset> Preset;
        public static ConfigEntry<TurnMode> TurnMode;
        public static ConfigEntry<float> SnapTurnAngle, SmoothTurnSpeed;
        public static ConfigEntry<VignetteLevel> Vignette;
        public static ConfigEntry<MoveDirection> MoveDirection;
        public static ConfigEntry<bool> CinemaScreen;
        public static ConfigEntry<EffectsLevel> ScreenEffects;
        public static ConfigEntry<float> RosarySlowMotion;
        public static ConfigEntry<HapticsLevel> Haptics;
        public static ConfigEntry<WeaponHand> DominantHand;
        public static ConfigEntry<InteractFrom> InteractWith;
        public static ConfigEntry<MeleeStyle> MeleeMode;
        public static ConfigEntry<float> GripPitch, HandSize, GripForward, GripUp, GripRight, RenderScale;
        public const float RenderScaleMin = 0.3f, RenderScaleMax = 1.2f; // down to 30 %: a standalone headset (issue #5)
        public static ConfigEntry<int> ConfigVersion;
        public static ConfigEntry<HudMode> Hud;
        public static ConfigEntry<bool> RecordSessions, PhysicalCrouch, ResetHandStrays, KeepGameFrameCap;
        public static ConfigEntry<AimHelper> AimHelp;
        public static ConfigEntry<float> ThrowFullSpeed, ThrowAimAssist;
        public static ConfigEntry<bool> HandPush, TwoHandedHold, MowlockRipCord, Scopes;
        public static ConfigEntry<int> ScopeResolution;
        public static ConfigEntry<float> ScopeViewSize;
        public static ConfigEntry<TwoHandAimMode> TwoHandAim;
        public static ConfigEntry<float> StockSmoothing;
        public static ConfigEntry<float> RecoilStrength, AimAssist;
        public static ConfigEntry<bool> InventoryHandGrab;
        public static ConfigEntry<float> InventoryReach;
        public static ConfigEntry<bool> ControlHints, ControlsShown;
        public static ConfigEntry<bool> QuickSwap;
        public static ConfigEntry<string> HintsShown;
        public static ConfigEntry<bool> SpectatorEnabled, SpectatorHideVignette;
        public static ConfigEntry<string> SpectatorKey, CleanFrameKey;
        public static ConfigEntry<float> SpectatorFov, SpectatorSmoothing, SpectatorTilt;
        public static ConfigEntry<VR.SpectatorFormat> SpectatorFormat;

        public static void Bind(ConfigFile cfg)
        {
            StartInVR = cfg.Bind("General", "StartInVR", StartMode.Auto,
                "Auto: VR when SteamVR is already running, flat otherwise (under Proton on Linux: VR when SteamVR reports a connected headset). " +
                "Always: always VR (starts SteamVR). Never: flat. " +
                "--vr / --novr in Steam's launch options override this.");
            WorldScale = cfg.Bind("General", "WorldScale", 1f,
                "How far your real moves carry in the game: head and hands (1 = as in reality, below 1 = farther, above 1 = less).");

            Preset = cfg.Bind("Comfort", "Preset", ComfortPreset.Standard,
                "Comfort: snap turns, strong vignette, reduced screen effects. Standard: snap turns, light vignette. " +
                "Veteran: smooth turning, no vignette. Custom: anything else (set when one of the settings below is changed). " +
                "Pick it in the game (VR Options): it then sets turning, vignette, screen effects and cutscenes. Changed here alone, it does nothing.");
            TurnMode = cfg.Bind("Comfort", "TurnMode", SulfurVR.TurnMode.Snap, "Right stick turning: Snap (steps) or Smooth.");
            SnapTurnAngle = cfg.Bind("Comfort", "SnapTurnAngle", 45f, "Degrees per snap turn.");
            SmoothTurnSpeed = cfg.Bind("Comfort", "SmoothTurnSpeed", 150f, "Degrees per second for smooth turning.");
            Vignette = cfg.Bind("Comfort", "Vignette", VignetteLevel.Light,
                "Darkens the edges of the view while the stick moves or turns you, or when you fall.");
            MoveDirection = cfg.Bind("Comfort", "MoveDirection", SulfurVR.MoveDirection.Head,
                "The move stick takes you where you look (Head) or where the hand holding that stick points (Controller).");
            CinemaScreen = cfg.Bind("Comfort", "CinemaScreen", true,
                "Cutscenes play on a big curved screen in front of you; off, you see them from inside the cutscene camera.");
            ScreenEffects = cfg.Bind("Comfort", "ScreenEffects", EffectsLevel.Full,
                "Hits and low health at the edges of the view (the game's flat full-screen effects are always off in VR). " +
                "Full: red flash on a hit and red pulse at low health. Reduced: the low-health pulse only. Off: none.");
            RosarySlowMotion = cfg.Bind("Comfort", "RosarySlowMotion", 0.2f,
                new ConfigDescription("While the weapon rosary is open, time runs at this speed (0.2 = five times slower, " +
                                      "1 = off: the game does not slow). Your hands and the rosary stay at full speed.",
                                      new AcceptableValueRange<float>(0.05f, 1f)));

            Haptics = cfg.Bind("Body", "Haptics", HapticsLevel.Full, "Controller vibration strength.");
            PhysicalCrouch = cfg.Bind("Body", "PhysicalCrouch", true, "Crouching for real crouches in the game.");
            AimHelp = cfg.Bind("Body", "AimHelper", AimHelper.Off,
                "Where the gun points: a dot on what it aims at, a laser from the barrel, or nothing (Off, the default).");
            ThrowFullSpeed = cfg.Bind("Body", "ThrowFullSpeed", 5f,
                "Grenades, knives and other throwables are thrown by hand: how fast the hand must move (m/s, at release) " +
                "for the game's full throw (knives and other projectiles, thrown with the wrist: 70% of it). Slower throws " +
                "go shorter (a gentle toss lands a few steps away). Lower it if you play seated or have little room (2.5 to 9).");
            ThrowAimAssist = cfg.Bind("Body", "ThrowAimAssist", 0.25f,
                "How much a throw leans toward where the throwing hand points, when it already points within about 35 " +
                "degrees of the throw (0 = the hand's motion alone, 1 = fully toward the pointing direction). Never " +
                "changes the strength.");
            HandPush = cfg.Bind("Body", "HandPush", true,
                "Your hands push loose props (barrels, crates, bottles...), like your body does when you walk into them.");
            TwoHandedHold = cfg.Bind("Body", "TwoHandedHold", true,
                "Guns can also be held with both hands: put the free hand on the gun's front and hold its grip (L1 on PS VR2; " +
                "a gold glint shows where). On a gun the game holds with two hands (rifles, SMGs, shotguns...) it is steadier " +
                "and it is the game's own aiming (tighter spread, slower walk, half the recoil); on a pistol or a revolver the " +
                "free hand only rests on it, with no effect on the shot. Every gun still works with one hand. Off: the free " +
                "grip near the gun is the amulet's, as everywhere else.");
            MowlockRipCord = cfg.Bind("Body", "MowlockRipCord", true,
                "The Ripox Mowlock's motor starts like a lawnmower: grab the cord handle with the free hand " +
                "(its grip, L1 on PS VR2) and yank it away. A slow pull only sputters. The trigger pressed twice, or 4 " +
                "seconds, starts it anyway. Once it runs, another quick yank revs it: the cylinder whirls up and fires " +
                "faster for a moment. Off: the motor starts by itself when drawn, as on a flat screen, and there is no rev. " +
                "Either way, the free hand on the spinning cylinder slows it, stops it or pushes it.");
            RecoilStrength = cfg.Bind("Body", "RecoilStrength", 1f,
                "How hard guns kick up in the hand when they fire (the view never moves). 1 = 70% of what the game lifts the " +
                "view on a flat screen, 0 = no kick (0 to 2). Both hands on a two-handed gun halve it.");
            AimAssist = cfg.Bind("Body", "AimAssist", 1f,
                "Guns: shots bend a little toward an enemy just off the barrel's line (a few degrees), more while aiming (the " +
                "free trigger, or both hands on a two-handed gun). The gun and the view never move; the aim dot shows the bent " +
                "line. 1 = soft, 0 = off, up to 2. In VR it replaces the game's own aim assist settings.");
            DominantHand = cfg.Bind("Body", "DominantHand", WeaponHand.Right,
                "The hand that holds the weapons. Left also swaps the sticks (move on the right stick, turn on the left).");
            InteractWith = cfg.Bind("Hands", "InteractWith", InteractFrom.FreeHand,
                "What picks things up, opens and talks: point at it with the free hand (FreeHand, the default) or the weapon " +
                "hand (WeaponHand) and press interact; anything right next to that hand works too. With that hand lowered (at the " +
                "side, pointing at the floor), or Head: where you look.");
            GripPitch = cfg.Bind("Hands", "GripPitch", 43f,
                "Angle between the controller's forward axis and the aim, in degrees, 0 to 100 (raise it if guns point too high, or if a stock hits your cheek). " +
                "43 is what a PS VR2 Sense needed in a real session.");
            HandSize = cfg.Bind("Hands", "HandSize", 100f, "Size of the gloved hands and the held items, in percent of a real hand.");
            GripForward = cfg.Bind("Hands", "GripForward", 0f,
                "Only for controllers without SteamVR hand tracking: moves the hand along the controller, in cm.");
            GripUp = cfg.Bind("Hands", "GripUp", 0f, "Same, up and down, in cm.");
            GripRight = cfg.Bind("Hands", "GripOutward", 0f, "Same, outward (away from the other hand), in cm.");
            Scopes = cfg.Bind("Hands", "Scopes", true,
                "Gun sights in VR: a magnified scope shows its zoomed view in the lens when you bring it to your eye, and a " +
                "holographic or reflex sight shows its reticle, where the gun shoots, through its glass. Off: the lenses stay " +
                "as on a flat screen at the hip (dark).");
            MeleeMode = cfg.Bind("Hands", "MeleeMode", MeleeStyle.FreeSwing,
                "Melee blades: FreeSwing (the default): hold the grip to draw the blade, and your own swings of it strike and hit. " +
                "GameAnimation: hold the grip to draw it, let go to strike: the game's own swing plays in front of you, its own " +
                "hits decide, and the blade comes back to your hand after it.");
            ScopeResolution = cfg.Bind("Hands", "ScopeResolution", 512,
                new ConfigDescription("Size in pixels of the picture in a scope's lens (it is drawn only while the scope is " +
                                      "at your eye). 512 stays sharp at any ScopeViewSize on most headsets. " +
                                      "Lower it if aiming through a scope stutters.",
                                      new AcceptableValueRange<int>(256, 1024)));
            ScopeViewSize = cfg.Bind("Hands", "ScopeViewSize", 14f,
                new ConfigDescription("How big a magnified scope's picture looks with the scope at your eye, in degrees across " +
                                      "(4 to 20). The zoom stays the scope's own: a bigger picture shows more around the target, " +
                                      "not closer.",
                                      new AcceptableValueRange<float>(4f, 20f)));
            TwoHandAim = cfg.Bind("Hands", "TwoHandAim", TwoHandAimMode.BothHands,
                "With both hands on a rifle, SMG or shotgun (TwoHandedHold): BothHands (the default) points the gun from the " +
                "weapon hand toward the front hand. WeaponHand (stock style): the weapon hand alone aims it, as with one hand; " +
                "the front hand only rests on the front (it lets go 20 cm away from it). Either way it is the game's aiming " +
                "(tighter spread, slower walk) with half the recoil.");
            StockSmoothing = cfg.Bind("Hands", "StockSmoothing", 0.3f,
                new ConfigDescription("With TwoHandAim WeaponHand: how much the weapon hand's aim is steadied while the front " +
                                      "hand braces the gun (0 = none, exactly the hand; 1 = as much as BothHands smooths). " +
                                      "Slow tremor only: a fast swing always follows at once.",
                                      new AcceptableValueRange<float>(0f, 1f)));
            RenderScale = cfg.Bind("General", "RenderScale", 1f,
                "Rendering resolution, times SteamVR's own (0.3 to 1.2). Lower it if the hands or moving things stutter: the " +
                "headset then had to drop to half its refresh rate (PS VR2 at 120 Hz leaves 8.3 ms a frame).");
            KeepGameFrameCap = cfg.Bind("General", "KeepGameFrameCap", false,
                "Off (default): the headset paces the frames, the game's vsync and frame cap are turned off. On: the game's own "+
                "vsync and frame cap settings apply in VR too. It may help if the game stutters on a standalone or streamed headset; "+
                "on a PC with a monitor, vsync can halve the frame rate.");
            ConfigVersion = cfg.Bind("General", "ConfigVersion", 1, "Internal: lets new versions update old defaults. Do not change.");
            if (ConfigVersion.Value < 2)
            {
                if (Mathf.Approximately(GripPitch.Value, 30f)) GripPitch.Value = 43f; // the old default, too low for PS VR2
                ConfigVersion.Value = 2;
            }
            if (ConfigVersion.Value < 3)
            {
                // No aim helper by default (user, 2 December): the old default Dot, saved in every settings file, goes
                // once; a dot or a laser chosen from then on stays.
                if (AimHelp.Value == AimHelper.Dot) AimHelp.Value = AimHelper.Off;
                ConfigVersion.Value = 3;
            }
            RecordSessions = cfg.Bind("Dev", "RecordSessions", false,
                "Headset test sessions: record head and hand motion, performance, and L3 + R3 marks (screenshot + game state) " +
                "to the BepInEx/SulfurVR-sessions folder. Off for releases.");
            ResetHandStrays = cfg.Bind("Dev", "ResetHandStrays", false,
                "Set to true to forget which meshes of the throwables the hands found away from the hand (hidden) or kept " +
                "with it (BepInEx/config/SulfurVR.handstrays): they are judged again. Goes back to false once done.");
            Hud = cfg.Bind("Interface", "Hud", HudMode.Wrist,
                "Wrist: health, the amulet's charge and the coins on the bracer; the ammo on a card beside the weapon hand; the held weapon's rank on the rosary; loot lines up and right of the view. Panel: the game's HUD on a floating panel.");
            InventoryHandGrab = cfg.Bind("Interface", "InventoryHandGrab", false,
                "Take items in the inventory with your hand: reach into the panel, squeeze the grip on an item, carry it and " +
                "let go where it goes, or take it out of the panel and let go of an oil, a scroll or an attachment on the gun " +
                "in your other hand. The inventory then opens within reach. Off (default): the laser alone, the inventory farther and larger.");
            InventoryReach = cfg.Bind("Interface", "InventoryReach", 0.5f,
                "With InventoryHandGrab: how far in front of the eyes the inventory opens, in metres (0.35 to 1). It looks " +
                "about as big as at 1 m.");
            if (ConfigVersion.Value < 4)
            {
                // Far laser inventory by default: existing configs had InventoryHandGrab on (0.5 m in front of the eyes).
                InventoryHandGrab.Value = false;
                ConfigVersion.Value = 4;
            }
            if (ConfigVersion.Value < 5)
            {
                // Until 0.6.1 the setting did nothing: its old default, saved in every settings file, would now blur the
                // picture of players who never touched it.
                if (Mathf.Approximately(RenderScale.Value, 0.8f)) RenderScale.Value = 1f;
                ConfigVersion.Value = 5;
            }
            // Teaching the VR controls (UI/VRMenu.Controls.cs, UI/ControlHints.cs).
            ControlHints = cfg.Bind("Interface", "ControlHints", true,
                "Button hints in the game's own hint box, once each, the first time something can be done in VR: a throw, " +
                "a two-handed hold, the amulet, the weapon rosary, the blade.");
            ControlsShown = cfg.Bind("Interface", "ControlsShown", false,
                "Internal: the Controls page (VR Options > Controls) opened by itself at the first VR start. Set to false " +
                "to see it again at the next start.");
            HintsShown = cfg.Bind("Interface", "HintsShown", "",
                "Internal: the button hints already shown, comma-separated. Empty it to see them again.");

            QuickSwap = cfg.Bind("Controls", "QuickSwap", true,
                "Turning stick pushed down: back to the previously held weapon (the other of the two weapon slots).");

            // Smooth desktop spectator camera for recording/streaming (VR/SpectatorView.cs, VR/CleanFrame.cs).
            SpectatorEnabled = cfg.Bind("Spectator", "Enabled", false,
                "Smooth, zero-roll desktop spectator camera for OBS recording and streaming (F8 toggles live). Off by default.");
            SpectatorKey = cfg.Bind("Spectator", "ToggleKey", "F8",
                "Keyboard key (Unity Input System Key name) to toggle the spectator view live.");
            SpectatorFormat = cfg.Bind("Spectator", "Format", VR.SpectatorFormat.Landscape,
                "Landscape: 16:9 widescreen. Portrait: 9:16 pillarboxed. PortraitTurned: 9:16 sideways to use full 1920x1080 pixels for Shorts.");
            SpectatorFov = cfg.Bind("Spectator", "Fov", 76f,
                "Vertical field of view in degrees (45 to 100; default 76 ~= 108 deg horizontal in 16:9 so both hands stay in frame).");
            SpectatorSmoothing = cfg.Bind("Spectator", "Smoothing", 0.22f,
                "Head smoothing time in seconds (0 = raw, 0.22 = steady action camera, up to 0.8). Body turns always follow at once.");
            SpectatorTilt = cfg.Bind("Spectator", "Tilt", -5f,
                "Pitch offset in degrees (negative tilts down so guns, rosary and wrist amulet stay cleanly framed; default -5).");
            SpectatorHideVignette = cfg.Bind("Spectator", "HideVignette", true,
                "Hide the comfort vignette in the desktop spectator window while keeping it active inside your headset.");
            CleanFrameKey = cfg.Bind("Filming", "CleanFrameKey", "F2",
                "Keyboard key to toggle clean filming mode (hides aim dot, button hints and loot lines, and the edge rings in the spectator view; keeps hands, rosary and amulet).");
        }

        // Comfort presets. Each sets the comfort settings above; changing any of them by hand makes the preset Custom.
        public static void ApplyPreset(ComfortPreset p)
        {
            applying = true;
            switch (p)
            {
                case ComfortPreset.Comfort:
                    TurnMode.Value = SulfurVR.TurnMode.Snap; SnapTurnAngle.Value = 45f;
                    Vignette.Value = VignetteLevel.Strong; ScreenEffects.Value = EffectsLevel.Reduced; CinemaScreen.Value = true;
                    break;
                case ComfortPreset.Standard:
                    TurnMode.Value = SulfurVR.TurnMode.Snap; SnapTurnAngle.Value = 45f;
                    Vignette.Value = VignetteLevel.Light; ScreenEffects.Value = EffectsLevel.Full; CinemaScreen.Value = true;
                    break;
                case ComfortPreset.Veteran:
                    TurnMode.Value = SulfurVR.TurnMode.Smooth; SmoothTurnSpeed.Value = 180f;
                    Vignette.Value = VignetteLevel.Off; ScreenEffects.Value = EffectsLevel.Full; CinemaScreen.Value = true;
                    break;
            }
            Preset.Value = p;
            applying = false;
        }

        private static bool applying;

        /// <summary>Called after a comfort setting changed by hand: the preset becomes Custom unless it still matches.</summary>
        public static void ComfortChanged()
        {
            if (applying) return;
            foreach (ComfortPreset p in new[] { ComfortPreset.Comfort, ComfortPreset.Standard, ComfortPreset.Veteran })
                if (Matches(p)) { Preset.Value = p; return; }
            Preset.Value = ComfortPreset.Custom;
        }

        private static bool Matches(ComfortPreset p)
        {
            switch (p)
            {
                case ComfortPreset.Comfort:
                    return TurnMode.Value == SulfurVR.TurnMode.Snap && Vignette.Value == VignetteLevel.Strong && ScreenEffects.Value == EffectsLevel.Reduced;
                case ComfortPreset.Standard:
                    return TurnMode.Value == SulfurVR.TurnMode.Snap && Vignette.Value == VignetteLevel.Light && ScreenEffects.Value == EffectsLevel.Full;
                case ComfortPreset.Veteran:
                    return TurnMode.Value == SulfurVR.TurnMode.Smooth && Vignette.Value == VignetteLevel.Off && ScreenEffects.Value == EffectsLevel.Full;
            }
            return false;
        }

        public static float HapticsScale => Haptics.Value == HapticsLevel.Off ? 0f : Haptics.Value == HapticsLevel.Low ? 0.4f : 1f;
        public static bool LeftHanded => DominantHand.Value == WeaponHand.Left;
    }
}
