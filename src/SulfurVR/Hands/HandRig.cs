using System.Collections.Generic;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Hands like Half-Life: Alyx: the head and two gloved hands, no arms, always there.
    //
    // - The player's own two hands (OwnHands) follow the controllers, fingers from finger tracking.
    // - A held item (weapon, katana, amulet) comes with the game's own gloves, animated for it. The glove that holds it
    //   stays (its sleeve cut) and replaces the own hand on that side; the item's other glove and its arms are hidden.
    // - Everything is at human size: the game's first-person gloves are 1.4 times a real hand (13.6 cm from wrist to
    //   knuckles), its weapons alike; the weapons root is scaled so the gloves are 9.8 cm (times "Hand size").
    // - The wrist goes where SteamVR's hand skeleton puts the player's real wrist around the controller; without one,
    //   a fixed guess from the controller (the knuckles along the aim, the back of the hand outward).
    // - A weapon points along the controller's aim (controller forward lowered by "Gun angle", 43 degrees on PS VR2,
    //   measured on a real session), and shoots along its visible barrel.
    // - A gun is held by the game's right glove, its trigger hand, as in the flat game (GripsLeft). An item the game
    //   holds in the left hand (the katana, the mine) is mirrored into the weapon hand.
    // - A throwable sits in the palm (its glove matched to the player's hand) and is thrown for real (Throwing).
    [DefaultExecutionOrder(10010)]
    internal sealed partial class HandRig : MonoBehaviour
    {
        public static HandRig Instance { get; private set; }
        public static bool FakeHands; // test hook: the null headset has no controllers
        private static Vector3? FakeLeftPos;
        private static bool FakeShow, FakeGunSide;
        private static Vector2 FakeAim;
        private static Vector3 FakeLeftEuler, FakeRightOffset;
        /// <summary>Test hook (Throwing's simulated throws): the fake weapon hand moved by this much (metres, head's yaw
        /// frame) and turned forward by this many degrees (a wrist flick), on top of its other fake pose.</summary>
        internal static Vector3 FakeWeaponMove;
        internal static float FakeWeaponFlick;
        /// <summary>Test hook (TwoHand): the fake free hand held on the gun's front, in the fake weapon hand's frame.</summary>
        internal static Vector3? FakeSupportLocal;
        /// <summary>Test hook (BarrelAssist): the fake weapon hand aims along this world direction.</summary>
        internal static Vector3? FakeAimWorld;

        /// <summary>The weapon hand's own aim, as last placed (before both hands and recoil steer the gun).</summary>
        public static Quaternion HandAim { get; private set; } = Quaternion.identity;
        /// <summary>How far the gun's aim was from the weapon hand's own aim when last placed (degrees).</summary>
        public static float AimOffHand { get; private set; }

        /// <summary>Renderers the rig hides; the game's own show-the-weapon pass must leave them hidden.</summary>
        public static readonly HashSet<Renderer> Hidden = new HashSet<Renderer>();

        private const float HumanHand = 0.098f; // wrist to middle knuckle, metres
        private static float TargetLength => HumanHand * Mathf.Clamp(VRConfig.HandSize.Value, 50f, 150f) / 100f;

        private Holdable cached;
        private Glove itemLeft, itemRight;
        private bool gripLeft, freeHandItem, amuletItem, dualPistols;
        private Quaternion leftBarrelLocal = Quaternion.identity, rightBarrelLocal = Quaternion.identity;
        private readonly List<Transform> leftBones = new List<Transform>();
        private readonly HashSet<Renderer> dualLeftRenderers = new HashSet<Renderer>();
        private readonly List<(SkinnedMeshRenderer R, bool WasOffscreen)> dualOffscreen = new List<(SkinnedMeshRenderer, bool)>();

        /// <summary>The held weapon is a dual-pistol pair (Star & Witness / Hell n Back) held with one pistol in each hand.</summary>
        public static bool IsDual => Instance != null && Instance.cached != null && Instance.dualPistols;
        /// <summary>The active/last firing side for dual pistols.</summary>
        public static WeaponSide DualSide { get; private set; } = WeaponSide.Right;
        private static bool wasDualLeft, wasDualRight, dualLeftDown, dualRightDown, dualSwapPending, dualAllowSameFrame;
        private static int dualPendingFrame = -1, dispatchDepth;
        private static bool savedBarrels;
        private static Quaternion savedBarrelL, savedBarrelR;
        private static WeaponSide dualPendingSide = WeaponSide.Right;
        private Transform blade, amuletPivot;   // the melee weapon's blade; the amulet's hanging point
        private Transform bladeHome;            // where the blade belongs in the item (its glove's wrist)
        private BoneBlade boneBlade;            // the blade is a bone of its item, never moved out of it (FreeSwing; else null)
        private Transform heldBone;             // the held melee weapon's own bone, whatever the mode (BoneBlade; else null)
        private static readonly HashSet<string> NoBlade = new HashSet<string>(); // melee weapons logged as without one
        private bool animMeleeNow;              // this frame's item is placed by PlaceAnimatedMelee
        private Transform meleeTip;             // a melee weapon's MeleeCollider (MeleeAnim's log: how near the eyes the swing comes)
        private Vector3 bladeHomePos, bladeHomeScale;
        private Quaternion bladeHomeRot;
        private float amuletYaw, buzzAt = -1f;
        private float itemScale = 1f;
        private readonly List<Renderer> arms = new List<Renderer>();
        private struct HeldBezierArm { public BezierArm Arm; public LineRenderer Line; public float BaseWidth; public bool Scaled; public bool ArmLike; }
        private readonly List<HeldBezierArm> bezierArms = new List<HeldBezierArm>();
        // The item's other meshes, watched where they are drawn after the item comes (FindStrays), and those found away
        // from the hand, hidden while the item is held. A throwable's are remembered by item and mesh name, so the next
        // stack of the same item hides them at once, also in later sessions ("handstrays clear" forgets them).
        private sealed class Watch
        {
            public Renderer R;
            public string Key;         // StrayKey
            public int Since;          // the last frame it was not drawn
            public int Hits, Seen, Away; // judged frames away in a row; judged frames in all (drawn or not); away in all
            public bool Offscreen;     // the game's own setting, put back when the watch ends
            public bool Ok, InHand, Seed, Done; // Seed: in the hand by touching the palm itself
            public bool ForNow, Home, Logged;   // hidden until judged (HideForNow); seen in the hand group; hiding logged
            public bool OnWrist;       // carried by the holding glove's wrist (as in Bind): in the hand whatever it does
            public Transform[] Bones;  // a skinned mesh's bones; else
            public Mesh Mesh;          // the mesh's own shape
            public Bounds B, Box;      // where it is; the same in the item's frame (MarkSpares)
            public Transform At;       // what moves it, its middle there and how far it reaches (Anchor: a gun's spare parts)
            public Vector3 Mid;
            public float Half;
        }
        private readonly List<Watch> watched = new List<Watch>();
        private readonly List<Renderer> strays = new List<Renderer>();
        private static readonly HashSet<string> StrayNames = new HashSet<string>();
        private static readonly HashSet<string> KeptNames = new HashSet<string>(); // a throwable's meshes once kept: never strays
        // Both lists are kept across sessions in a file next to the mod's config: without it the first stack of each
        // session showed its strays until judged (headset test, 2026-12-01: a kunai popped above the head when taken).
        // Test runs keep their own (fake hands judge differently, and the runner does not restore the config folder).
        // The file is dropped with another version of the judging rules, of the mod or of the game, or when asked
        // (VRConfig.ResetHandStrays, "handstrays clear"): a wrong judgement does not last.
        private static string StrayFile => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, Dev.TestMode.Active ? "SulfurVR.handstrays.test" : "SulfurVR.handstrays");
        private const int StrayFormat = 3; // the judging rules and the keys: raise when they change
        private static string StrayStamp => $"version {StrayFormat} {Plugin.Version} {Application.version}";
        private static bool strayFileRead;
        private readonly List<Renderer> remembered = new List<Renderer>();          // this item's meshes hidden from StrayNames
        private int judgedFrame = -1, calmRun, emptyRun;
        private bool handFound; // something of the item was seen in the palm this time
        private const int StrayFrames = 10, KeepFrames = 90; // judged frames: away this long in a row, at home this long
        private const int CalmFrames = 10, ReleaseFrames = 90; // frames at rest before judging; at rest with an empty palm
        private const float MinSeed = 0.01f; // smaller (a zero-scale helper sphere on the wrist), a mesh proves nothing
        // Metres for a human-size hand (scaled with "Hand size", like the item), except the eyes' zone.
        private const float PalmReach = 0.12f, ChainReach = 0.3f, LinkSize = 0.25f, Touching = 0.03f, StrayReach = 0.2f, NearEyes = 0.15f;
        private OwnHands own;
        private float nextOwnTry, ownLength;

        public static Holdable Held => Instance != null ? Instance.cached : null;
        /// <summary>A melee blade is drawn, in the weapon hand. Not once it is put away: without a gun to go back to, the
        /// game selects nothing and keeps the hidden blade as its current item.</summary>
        public static bool BladeOut => Instance != null && Instance.cached != null && Instance.blade != null && Instance.cached.IsSelected;
        /// <summary>The drawn blade, or null: moved under the own weapon hand, out of its item (the wakizashi), or the
        /// item's own bone, the item placed so that it is in that hand (FreeSwing only: BoneBlade).</summary>
        public static Transform Blade => BladeOut ? Instance.blade : null;
        /// <summary>The drawn blade follows the tracked hand this frame (BladeHits, right after LateUpdate). False for a bone
        /// blade not placed there: the game's animation moves it then, which is no swing. Not checked for the wakizashi.</summary>
        internal static bool BladeInHand => BladeOut && (Instance.boneBlade == null || Instance.boneInHand);
        /// <summary>The amulet floats in front of the player (the game brought it out: it speaks, or it is used).</summary>
        public static bool AmuletOut => Instance != null && Instance.cached != null && Instance.amuletItem && Instance.AmuletSpeaking();

        // The amulet item can stay out long after it spoke (in the intro, until the first item is picked up; the game's
        // own lowering, 2.4 s): the medallion floats while the amulet is in use (its dialogue, a return, a shrine) and
        // goes back as soon as the player or the game is done with it (AmuletStow; headset tests 4 and of December 2nd).
        /// <summary>The player took the amulet out (L1).</summary>
        public static bool AmuletRaised;

        private bool AmuletSpeaking()
        {
            // Never in a shrine's flashback (the game hides the amulet then).
            if (WristGear.InFlashback) return false;
            return !AmuletStow.Stowed;
        }
        public static Transform AmuletPivot => AmuletOut ? Instance.amuletPivot : null;
        /// <summary>The player has the amulet (it is in its slot): only then is it worn on the wrist.</summary>
        public static bool AmuletOwned
        {
            get
            {
                var p = StaticInstance<GameManager>.Instance?.PlayerScript;
                try { return p != null && p.equipmentManager != null && p.equipmentManager.GetItemAtSlot(InventorySlot.Amulet) != null; }
                catch { return false; }
            }
        }
        /// <summary>The item is held by the free hand alone (the amulet): it follows that hand.</summary>
        public static bool HeldInFreeHand => Instance != null && Instance.cached != null && Instance.freeHandItem;
        /// <summary>The glove that holds the current item is whole: PlaceItem puts its wrist on the player's wrist (else
        /// it pins the item's own origin on the controller).</summary>
        public static bool GripWhole
        {
            get
            {
                if (Instance == null || Instance.cached == null || Instance.freeHandItem) return false;
                Glove g = Instance.gripLeft ? Instance.itemLeft : Instance.itemRight;
                return g != null && g.Complete;
            }
        }
        /// <summary>The wrist of the currently firing pistol (active side for dual pistols, else GripWrist).</summary>
        public static Transform FiringWrist => Instance == null || Instance.cached == null || Instance.freeHandItem ? null
            : Instance.dualPistols ? (DualSide == WeaponSide.Left ? Instance.itemLeft?.Wrist : Instance.itemRight?.Wrist)
            : (Instance.gripLeft ? Instance.itemLeft?.Wrist : Instance.itemRight?.Wrist);
        /// <summary>The glove that holds the current weapon (for the gun counter).</summary>
        public static Transform GripWrist => FiringWrist;
        /// <summary>The free hand as seen: the item's glove when it holds the amulet, else the own hand.</summary>
        public static Glove FreeGlove => Instance == null ? null
            : Instance.dualPistols ? (VRConfig.LeftHanded ? Instance.itemRight : Instance.itemLeft)
            : HeldInFreeHand && !Instance.amuletItem ? Instance.itemLeft
            : Instance.otherShown ? Instance.OtherGlove // both hands on the gun: the item's off-hand glove on its front
            : Instance.own == null ? null : (VRConfig.LeftHanded ? Instance.own.Right : Instance.own.Left);

        /// <summary>The active muzzle position (matches DualSide for dual pistols).</summary>
        public static Vector3 FiringBarrelPosition(Weapon w)
        {
            if (IsDual && w == Instance.cached && w is StarAndWitness sw)
            {
                Transform[] overrides = sw.barrelTransformOverrides;
                int port = (int)DualSide;
                if (overrides != null && port >= 0 && port < overrides.Length && overrides[port] != null)
                    return overrides[port].position;
                Transform b = DualSide == WeaponSide.Left ? sw.barrelLeft : sw.barrelRight;
                if (b != null) return b.position;
            }
            return w.BarrelPosition;
        }

        /// <summary>The holding wrist for the given side in dual-pistol mode, or null.</summary>
        public static Transform DualWrist(bool left) => IsDual ? (left ? Instance.itemLeft?.Wrist : Instance.itemRight?.Wrist) : null;

        /// <summary>True if the renderer belongs to the left pistol in dual-pistol mode.</summary>
        public static bool IsDualLeftPart(Renderer r) => IsDual && r != null && Instance.dualLeftRenderers.Contains(r);

        internal static void ClearDualTriggers()
        {
            wasDualLeft = wasDualRight = dualLeftDown = dualRightDown = dualSwapPending = dualAllowSameFrame = false;
            dualPendingFrame = -1;
            dualPendingSide = WeaponSide.Right;
        }

        internal static void UpdateDualTriggers(bool leftDown, bool rightDown)
        {
            bool wasAnyDown = wasDualLeft || wasDualRight;
            bool leftPressed = leftDown && !wasDualLeft;
            bool rightPressed = rightDown && !wasDualRight;
            wasDualLeft = leftDown;
            wasDualRight = rightDown;
            dualLeftDown = leftDown;
            dualRightDown = rightDown;
            if (dualSwapPending && !(dualPendingSide == WeaponSide.Left ? leftDown : rightDown))
                dualSwapPending = false;

            if (leftPressed && !rightPressed)
            {
                DualSide = WeaponSide.Left;
                if (wasAnyDown) { dualSwapPending = true; dualPendingSide = WeaponSide.Left; dualAllowSameFrame = true; }
            }
            else if (rightPressed && !leftPressed)
            {
                DualSide = WeaponSide.Right;
                if (wasAnyDown) { dualSwapPending = true; dualPendingSide = WeaponSide.Right; dualAllowSameFrame = true; }
            }
            else if (leftPressed && rightPressed)
            {
                DualSide = WeaponSide.Right;
                dualSwapPending = true;
                dualPendingSide = WeaponSide.Left;
                dualAllowSameFrame = false;
                dualPendingFrame = Time.frameCount;
            }
            else if (leftDown && !rightDown) DualSide = WeaponSide.Left;
            else if (rightDown && !leftDown) DualSide = WeaponSide.Right;
        }

        private void Awake()
        {
            Instance = this;
            FakeHands = Dev.TestMode.Active;
            Dev.DevCommands.Register("handfake", a =>
            {
                if (a.Length >= 7 && a[0] == "left")
                {
                    // handfake left x y z pitch yaw roll: the fake left controller, in the head's yaw frame.
                    FakeLeftPos = new Vector3(float.Parse(a[1]), float.Parse(a[2]), float.Parse(a[3]));
                    FakeLeftEuler = new Vector3(float.Parse(a[4]), float.Parse(a[5]), float.Parse(a[6]));
                    FakeHands = true;
                    return $"fake left hand at {FakeLeftPos}, {FakeLeftEuler}";
                }
                if (a.Length > 0 && a[0] == "show") { FakeShow = true; FakeHands = true; return "free hand shows its back"; }
                if (a.Length >= 3 && a[0] == "aim")
                {
                    // handfake aim <yaw> <pitch>: the fake right hand aims that far from the head's heading (degrees).
                    FakeAim = new Vector2(float.Parse(a[1]), float.Parse(a[2]));
                    FakeHands = true;
                    return $"fake right hand aims {FakeAim}";
                }
                if (a.Length > 0 && a[0] == "gunside") { FakeGunSide = true; FakeHands = true; return "gun shows its side"; }
                if (a.Length >= 4 && a[0] == "rightpos")
                {
                    // handfake rightpos x y z: the fake right hand moved by that much (metres, head's yaw frame).
                    FakeRightOffset = new Vector3(float.Parse(a[1]), float.Parse(a[2]), float.Parse(a[3]));
                    FakeHands = true;
                    return $"fake right hand moved by {FakeRightOffset}";
                }
                FakeHands = a.Length == 0 || a[0] != "off";
                FakeLeftPos = null; FakeShow = false; FakeGunSide = false; FakeAim = Vector2.zero; FakeRightOffset = Vector3.zero;
                return "fake hands " + FakeHands;
            });
            Dev.DevCommands.Register("handinfo", a => Info());
            Dev.DevCommands.Register("holdcheck", HoldCheckCommand);
            Dev.DevCommands.Register("reload", ReloadCommand);
            // handstrays [clear]: the throwables' meshes remembered as away from the hand (and how many kept with it);
            // clear forgets both lists and deletes their file, as on a fresh install, so the next stacks are judged
            // again (the held one keeps its hidden meshes).
            Dev.DevCommands.Register("handstrays", a =>
            {
                if (a.Length == 0 || a[0] != "clear")
                    return $"{(StrayNames.Count == 0 ? "none remembered" : string.Join(", ", StrayNames))}; {KeptNames.Count} kept with the hand";
                int n = StrayNames.Count + KeptNames.Count;
                StrayNames.Clear();
                KeptNames.Clear();
                System.IO.File.Delete(StrayFile);
                return $"{n} forgotten, file deleted";
            });
            if (!strayFileRead) { strayFileRead = true; LoadStrays(); }
        }

        // The file: its version line (StrayStamp), then one line "stray <key>" or "kept <key>" per mesh (StrayKey); kept
        // wins, as when judging.
        private static void LoadStrays()
        {
            try
            {
                if (VRConfig.ResetHandStrays.Value)
                {
                    System.IO.File.Delete(StrayFile);
                    VRConfig.ResetHandStrays.Value = false;
                    Plugin.Log.LogInfo("[hands] stray meshes forgotten (ResetHandStrays): a new throwable's far meshes are hidden for now until judged.");
                    return;
                }
                if (!System.IO.File.Exists(StrayFile))
                {
                    Plugin.Log.LogInfo("[hands] no stray meshes remembered yet: a new throwable's far meshes are hidden for now until judged.");
                    return;
                }
                string[] lines = System.IO.File.ReadAllLines(StrayFile);
                string stamp = System.Array.Find(lines, l => l.StartsWith("version "));
                if (stamp != StrayStamp)
                {
                    Plugin.Log.LogInfo($"[hands] stray meshes from another version ({stamp ?? "none"}, now {StrayStamp}): forgotten, judged again.");
                    return;
                }
                foreach (string line in lines)
                    if (line.StartsWith("stray ")) StrayNames.Add(line.Substring(6));
                    else if (line.StartsWith("kept ")) KeptNames.Add(line.Substring(5));
                StrayNames.ExceptWith(KeptNames);
                Plugin.Log.LogInfo($"[hands] stray meshes remembered from earlier sessions: {StrayNames.Count} hidden at once, {KeptNames.Count} kept with the hand ({StrayFile}).");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[hands] stray meshes file not read: " + e.Message); }
        }

        private static void SaveStrays()
        {
            var lines = new List<string>
            {
                "# Throwables' meshes judged by the hand rig: stray = hidden at once, kept = always shown. Forgotten with another",
                "# version, with ResetHandStrays in NathanKneT.SulfurVR.cfg, or by deleting this file.",
                StrayStamp
            };
            foreach (string k in StrayNames) lines.Add("stray " + k);
            foreach (string k in KeptNames) lines.Add("kept " + k);
            try
            {
                System.IO.File.WriteAllLines(StrayFile, lines);
                Plugin.Log.LogInfo($"[hands] stray meshes saved: {StrayNames.Count} hidden at once, {KeptNames.Count} kept with the hand.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[hands] stray meshes not saved: " + e.Message); }
        }

        // Shots (fourth headset test: they went left, even out of sight, while the aim dot was right):
        // - the game aims and fires during its own update, when the gun is still where the flat game puts it (stuck to
        //   the camera); the hands are placed later, for rendering. The gun is now placed in the hand first;
        // - its aim assist bent shots toward what the head looked at: the mod's own, from the barrel, instead (BarrelAssist);
        // - it moved the muzzle for the flat game's narrower weapon camera: not in VR.
        public static void Patch(Harmony h)
        {
            var m = AccessTools.Method(typeof(Weapon), "UpdateBarrelAndAim");
            if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(HandRig), nameof(BeforeAimUpdate)), postfix: new HarmonyMethod(typeof(HandRig), nameof(AimFromHand)));
            else Plugin.Log.LogWarning("Weapon.UpdateBarrelAndAim not found: shots will follow the head.");
            var d = AccessTools.Method(typeof(Weapon), "DispatchProjectile");
            if (d != null) h.Patch(d, prefix: new HarmonyMethod(typeof(HandRig), nameof(BeforeDispatch)), postfix: new HarmonyMethod(typeof(HandRig), nameof(LogShot)), finalizer: new HarmonyMethod(typeof(HandRig), nameof(AfterDispatch)));
            var f = AccessTools.Method(typeof(WeaponRendering), "FOVAdjustedMuzzlePosition_DirectionalCorrect");
            if (f != null) h.Patch(f, prefix: new HarmonyMethod(typeof(HandRig), nameof(MuzzleAsIs)));

            var hsu = AccessTools.Method(typeof(Weapon), "HandleShootingUpdate");
            if (hsu != null) h.Patch(hsu, prefix: new HarmonyMethod(typeof(HandRig), nameof(DualHandleShootingUpdate)));
            var psa = AccessTools.Method(typeof(Weapon), "PlayWeaponShootAnimation");
            if (psa != null) h.Patch(psa, prefix: new HarmonyMethod(typeof(HandRig), nameof(DualBeforeShootAnim)));
            var wsh = AccessTools.Method(typeof(Weapon), nameof(Weapon.Shoot), System.Type.EmptyTypes);
            if (wsh != null) h.Patch(wsh, postfix: new HarmonyMethod(typeof(HandRig), nameof(DualAfterShoot)));
            var stf = AccessTools.Method(typeof(StarAndWitness), nameof(StarAndWitness.SetToFireUpdateStatsAndSetBarrel));
            if (stf != null) h.Patch(stf, prefix: new HarmonyMethod(typeof(HandRig), nameof(DualSetToFire)));
            var swh = AccessTools.Method(typeof(StarAndWitness), "HandleShootingUpdate");
            if (swh != null) h.Patch(swh, postfix: new HarmonyMethod(typeof(HandRig), nameof(DualBeamHandleShooting)));

            // Casings (headset test, 2026-12-01 night: they did not come out of the gun) go the same way as the shots:
            // the gun is placed before one is ejected, and the flat game's weapon-camera shift is left out.
            var e = AccessTools.Method(typeof(Weapon), "EjectCasingAt");
            if (e != null) h.Patch(e, prefix: new HarmonyMethod(typeof(HandRig), nameof(EjectFromHand)));
            else Plugin.Log.LogWarning("Weapon.EjectCasingAt not found: casings will leave from the flat game's gun.");
            var c = AccessTools.Method(typeof(WeaponRendering), "FOVAdjustedMuzzlePosition_DistanceCorrect");
            if (c != null) h.Patch(c, prefix: new HarmonyMethod(typeof(HandRig), nameof(MuzzleAsIs)));
            var s = AccessTools.Method(typeof(SulfurCustomRendering), "AddCasingRenderers");
            if (s != null) h.Patch(s, prefix: new HarmonyMethod(typeof(HandRig), nameof(CasingAsIs)));
            // The Termite throws its empty clip out of the same port, from an event of its animation: placed first too.
            var t = AccessTools.Method(typeof(Termite), "TermiteEjectClip");
            if (t != null) h.Patch(t, prefix: new HarmonyMethod(typeof(HandRig), nameof(PlaceBeforeAim)));
        }

        private static void BeforeAimUpdate(Weapon __instance)
        {
            if (VR.XRBoot.Active && IsDual && __instance == Instance.cached && __instance is StarAndWitness sw)
                sw.SetBarrel(DualSide);
            PlaceBeforeAim(__instance);
        }

        private static void DualHandleShootingUpdate(Weapon __instance)
        {
            if (!VR.XRBoot.Active || !IsDual || __instance != Instance.cached) return;
            if (dualSwapPending && __instance.bIsTriggerActive && !__instance.isBeamgun && !__instance.IsFullAutoEnabled
                && (dualAllowSameFrame || Time.frameCount > dualPendingFrame)
                && __instance.bWasTriggerActive && !__instance.bIsOnCooldown && __instance.hitStopTimer <= 0f)
            {
                DualSide = dualPendingSide;
                __instance.bWasTriggerActive = false;
                dualSwapPending = false;
            }
        }

        private static void BeforeDispatch(Weapon __instance)
        {
            PlaceBeforeAim(__instance);
            if (dispatchDepth++ == 0 && VR.XRBoot.Active && IsDual && __instance == Instance.cached && __instance is StarAndWitness sw)
            {
                savedBarrelL = sw.barrelLeft != null ? sw.barrelLeft.localRotation : Quaternion.identity;
                savedBarrelR = sw.barrelRight != null ? sw.barrelRight.localRotation : Quaternion.identity;
                savedBarrels = true;
            }
        }

        private static System.Exception AfterDispatch(Weapon __instance, System.Exception __exception)
        {
            if (dispatchDepth > 0 && --dispatchDepth == 0 && savedBarrels)
            {
                savedBarrels = false;
                if (__instance is StarAndWitness sw)
                {
                    if (sw.barrelLeft != null) sw.barrelLeft.localRotation = savedBarrelL;
                    if (sw.barrelRight != null) sw.barrelRight.localRotation = savedBarrelR;
                }
            }
            return __exception;
        }

        private static void DualBeforeShootAnim(Weapon __instance)
        {
            if (VR.XRBoot.Active && IsDual && __instance == Instance.cached && __instance is StarAndWitness sw)
                sw.SetBarrel(DualSide);
        }

        private static void DualAfterShoot(Weapon __instance)
        {
            if (!VR.XRBoot.Active || !IsDual || __instance != Instance.cached) return;
            if (dualLeftDown && dualRightDown && (__instance.IsFullAutoEnabled || __instance.isBeamgun))
                DualSide = DualSide == WeaponSide.Left ? WeaponSide.Right : WeaponSide.Left;
        }

        private static bool DualSetToFire(StarAndWitness __instance)
        {
            if (!VR.XRBoot.Active || !IsDual || __instance != Instance.cached) return true;
            __instance.SetCurrentAnimationType(WeaponState.Fire);
            __instance.UpdateStats();
            __instance.SetBarrel(DualSide);
            return false;
        }

        private static void DualBeamHandleShooting(StarAndWitness __instance)
        {
            if (VR.XRBoot.Active && IsDual && __instance == Instance.cached && __instance.isBeamgun)
                __instance.SetBarrel(DualSide);
        }

        private static void PlaceBeforeAim(Weapon __instance)
        {
            if (!VR.XRBoot.Active || Instance == null || __instance == null || __instance != Instance.cached) return;
            VR.HeadRig.Instance?.RefreshPlayerPose();
            Instance.Place();
        }

        // Test runs: how far each shot leaves from the barrel's visible axis, and from where; how far from the gun's sight
        // line (where the flat game looks through its sights), and from the weapon hand's own aim (both hands, recoil).
        private static int shotLogs;
        private static void LogShot(Weapon __instance)
        {
            if (!Dev.TestMode.Active || !VR.XRBoot.Active || __instance.owner == null || !__instance.owner.isPlayer || __instance.BarrelTransform == null) return;
            if (shotLogs++ > 400) return;
            Vector3 fwd = VisibleForward(__instance);
            Vector3 dir = __instance.BarrelTransform.forward;
            Vector3 sight = Drawn(__instance.transform, SightLocal(__instance) * Vector3.forward);
            Plugin.Log.LogInfo($"[shot] {__instance.name}: leaves {Vector3.Angle(fwd, dir):0.0} degrees off the barrel's axis, from {Vector3.Distance(__instance.aimPosition, __instance.BarrelPosition) * 100f:0} cm of the muzzle; " +
                               $"barrel axis {fwd:F2}, head forward {VR.HeadRig.HeadWorldRotation * Vector3.forward:F2}; " +
                               $"{Vector3.Angle(sight, dir):0.0} degrees off the sight line (sights {sightBlend:0.00}{(__instance.bIsAimingDownSight ? ", game aiming" : "")}{(raised ? ", raised to the eye" : "")}), " +
                               $"{AimOffHand:0.0} off the hand's aim ({TwoHand.HoldText}, recoil {(IsDual ? GunRecoil.ClimbFor(DualSide) : GunRecoil.Climb):0.0}), spread {__instance.computedSpread:0.00}.");
        }

        private static bool MuzzleAsIs(Vector3 muzzlePos, ref float scaleFactor, ref Vector3 __result)
        {
            if (!VR.XRBoot.Active) return true;
            scaleFactor = 1f;
            __result = muzzlePos;
            return false;
        }

        // A casing is ejected apart from the shot (an event of the fire animation, the revolver's own late update), when
        // the gun is back where the flat game holds it, as the shots were: the gun is placed in the hand first. The
        // casing then flies out of the ejection port as it is drawn.
        // In the left hand the gun is drawn mirrored (the weapons root scaled -x, PlaceItem): the port, on the right of
        // the model, shows on the gun's left, and the casing goes to the player's left, away from the eyes. Unity's
        // rotation of a part under that root already follows the mirror (its forward is the drawn one): mirroring it once
        // more sent left-handed casings to the right, across the face (null-headset run 2026-12-02). The port's forward
        // is now taken from its whole matrix, which is what is drawn whatever Unity does with rotations.
        private static Vector3 casingFrom, casingOut;
        private static string casingPort; // test runs: the last ejection, for the log
        private static bool casingMirrored;
        private static float casingAimOff;

        private static void EjectFromHand(Weapon __instance, Transform ejectTransform, ref Vector3 ejectDirection, Quaternion ejectRotation, Vector3 positionOffset)
        {
            casingPort = null;
            if (!VR.XRBoot.Active || Instance == null || __instance == null || __instance != Instance.cached || ejectTransform == null) return;
            Matrix4x4 flat = ejectTransform.worldToLocalMatrix;
            PlaceBeforeAim(__instance);
            if (ejectDirection.sqrMagnitude == 0f) ejectDirection = Drawn(ejectTransform, Vector3.forward);
            // The revolver works out its fired cases' direction (out of the cylinder) before the call, from the flat
            // pose: it moves with the port into the hand. Its extractor's straight up (given with a rotation) stays up.
            else if (Quaternion.Dot(ejectRotation, ejectRotation) <= 0f)
                ejectDirection = ejectTransform.localToWorldMatrix.MultiplyVector(flat.MultiplyVector(ejectDirection)).normalized;
            if (!Dev.TestMode.Active) return;
            casingFrom = ejectTransform.position + positionOffset;
            casingOut = ejectDirection;
            casingPort = __instance.name + "/" + ejectTransform.name;
            // Also for the log: is the gun drawn mirrored, and how far its drawn forward is from the aim the shots use
            // (0 at the hip since both come from the gun's whole matrix; aimed, the turn onto its sight line).
            casingMirrored = ejectTransform.localToWorldMatrix.determinant < 0f;
            casingAimOff = Vector3.Angle(VisibleForward(__instance), Drawn(__instance.transform, Vector3.forward));
        }

        /// <summary>A transform's local direction as it is drawn (through its whole matrix: scales and mirrors).</summary>
        private static Vector3 Drawn(Transform t, Vector3 local) => t.localToWorldMatrix.MultiplyVector(local).normalized;

        // The game sizes a new casing for its weapon camera's field of view, then brings it back to its own size in its
        // weapon pass, which is off in VR (the main camera draws the weapons): the casing keeps its own size, and stays
        // out of that pass's list, which nothing would ever empty.
        private static bool CasingAsIs(PerfectRandom.Sulfur.Core.Effects.BulletShellDrop shell)
        {
            if (!VR.XRBoot.Active || shell == null) return true;
            shell.transform.localScale = shell.originalScale;
            if (Dev.TestMode.Active && casingPort != null)
            {
                Quaternion toHead = Quaternion.Inverse(VR.HeadRig.HeadWorldRotation);
                Transform wrist = GripWrist;
                Plugin.Log.LogInfo($"[casing] {casingPort}: leaves {Vector3.Distance(shell.transform.position, casingFrom) * 100f:0} cm from the ejection port, " +
                                   $"{(wrist != null ? (Vector3.Distance(casingFrom, wrist.position) * 100f).ToString("0") : "?")} cm from the holding wrist; " +
                                   $"port {toHead * (casingFrom - VR.HeadRig.HeadWorldPosition):F2}, out along {toHead * casingOut:F2} (head frame: x right, y up, z ahead); " +
                                   $"gun drawn {(casingMirrored ? "mirrored" : "as modelled")}, its forward {casingAimOff:0.0} degrees off the aim.");
                casingPort = null;
            }
            return false;
        }

        // ---- Aim and sights
        //
        // A gun points along its own forward, as the flat game holds it at the hip. Aimed (the game's aiming: the free
        // trigger, or both hands bracing a two-handed gun) or raised to the eye, it turns in the hand over 0.15 s so
        // that its sight line takes the aim instead: the line the flat camera looks along through its sights, which is
        // the gun's own axes as the game turns them when it aims (Holdable.weaponOffsetADSRotation, or a sight attachment's override). The
        // shots leave along the aim, from the barrel, so they go where the sights look (whatever the bullet then does:
        // an oil's gravity or speed, a scroll's projectile, is the game's, as in the flat game).
        // Both axes are taken as they are drawn, through the gun's whole matrix: a left-handed gun is drawn mirrored, and
        // Unity's own forward of a part under the mirrored root already is the drawn one (casings, 2026-12-02): taking
        // it into the root and back out of its matrix mirrored it a second time.

        /// <summary>The weapon's forward as it is drawn: where it shoots (its own forward, or its sight line when aimed).</summary>
        public static Vector3 VisibleForward(Weapon w) => VisibleForwardFor(w, DualSide);

        /// <summary>The weapon's forward for a specific dual-pistol side (or its own forward when not dual).</summary>
        public static Vector3 VisibleForwardFor(Weapon w, WeaponSide side) =>
            (IsDual && w == Instance.cached && w is StarAndWitness sw ? DualAimFrame(sw, side) : AimFrame(w)) * Vector3.forward;

        /// <summary>The held item's up as it is drawn, in the same aim frame (the gun counter sits on it).</summary>
        public static Vector3 VisibleUp(Holdable h) => VisibleUpFor(h, DualSide);

        /// <summary>The held item's up for a specific dual-pistol side (or its own up when not dual).</summary>
        public static Vector3 VisibleUpFor(Holdable h, WeaponSide side) =>
            (IsDual && h == Instance.cached && h is StarAndWitness sw ? DualAimFrame(sw, side) : AimFrame(h)) * Vector3.up;

        private static Quaternion DualAimFrame(StarAndWitness sw, WeaponSide side)
        {
            Transform b = side == WeaponSide.Left ? sw.barrelLeft : sw.barrelRight;
            if (b == null) return Quaternion.identity;
            Quaternion rot = b.parent != null
                ? b.parent.rotation * (side == WeaponSide.Left ? Instance.leftBarrelLocal : Instance.rightBarrelLocal)
                : b.rotation;
            return Quaternion.LookRotation(rot * Vector3.forward, rot * Vector3.up);
        }

        private static float sightBlend;
        private static int sightFrame = -1;
        private static bool raised;
        private static Holdable sightItem;

        /// <summary>The gun's sight line in its own space: the turn from its forward to where the flat camera looks when
        /// the game aims it. Only the line: a roll of the aimed pose (a gun the game tilts to bring a sight on its edge
        /// on top) is left to the player's wrist, never forced on the hand. More than MaxSight off the gun's forward is not
        /// a sight line (an odd presentation): left out.</summary>
        internal static Quaternion SightLocal(Holdable h)
        {
            Vector3 f = SightAimed(h) * Vector3.forward;
            return Vector3.Angle(Vector3.forward, f) > MaxSight ? Quaternion.identity : Quaternion.FromToRotation(Vector3.forward, f);
        }

        private const float MaxSight = 25f;

        // The flat camera's axes relative to the gun in the game's aimed pose (Holdable.weaponOffsetADSRotation, or a
        // sight attachment's override).
        private static Quaternion SightAimed(Holdable h)
        {
            Vector3 e = h.overrideWeaponOffsetADSRotation != Vector3.zero ? h.overrideWeaponOffsetADSRotation : h.weaponOffsetADSRotation;
            return Quaternion.Inverse(Quaternion.Euler(e));
        }

        private static Quaternion AimFrame(Holdable h)
        {
            Quaternion l = h == sightItem && sightBlend > 0f ? Quaternion.Slerp(Quaternion.identity, SightLocal(h), sightBlend) : Quaternion.identity;
            return Quaternion.LookRotation(Drawn(h.transform, l * Vector3.forward), Drawn(h.transform, l * Vector3.up));
        }

        // Once a frame (the rig places the gun several times a frame): toward the sight line while the game aims the gun
        // or it is raised to the eye, back to its own forward otherwise.
        private static void UpdateSights(Holdable held)
        {
            if (sightFrame == Time.frameCount) return;
            sightFrame = Time.frameCount;
            if (held != sightItem) { sightItem = held; sightBlend = 0f; raised = false; }
            if (IsDual) { sightBlend = 0f; raised = false; return; }
            var w = held as Weapon;
            raised = w != null && RaisedToEye(w, raised);
            bool aimed = w != null && w.bIsAimingDownSight;
            sightBlend = Mathf.MoveTowards(sightBlend, aimed || raised ? 1f : 0f, Time.unscaledDeltaTime / 0.15f);
        }

        // The gun brought up to the face with an eye behind it: its barrel line passes a few cm from the eyes, the muzzle
        // ahead of them, pointing about where the head looks.
        // Measured on the gun as if it were not turned onto its sight line: that turn pivots about the wrist and moves a
        // long gun's muzzle sideways (a 0.5 m rifle with a 6 deg sight line, 5 cm), enough to step out of the test it
        // just entered, and back in, a few times a second. The aim line (VisibleForward) does not move with it.
        private static bool RaisedToEye(Weapon w, bool was)
        {
            if (IsDual || w.BarrelTransform == null || !VR.HeadRig.HasPose) return false;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 fwd = VisibleForward(w);
            Vector3 muzzle = w.BarrelPosition;
            Transform wrist = GripWrist;
            if (wrist != null && w == sightItem && sightBlend > 0f)
            {
                Quaternion own = Quaternion.LookRotation(Drawn(w.transform, Vector3.forward), Drawn(w.transform, Vector3.up));
                muzzle = wrist.position + AimFrame(w) * Quaternion.Inverse(own) * (muzzle - wrist.position);
            }
            float ahead = Vector3.Dot(muzzle - head, fwd);
            float off = Vector3.Cross(head - muzzle, fwd).magnitude;
            float angle = Vector3.Angle(fwd, VR.HeadRig.HeadWorldRotation * Vector3.forward);
            return was ? ahead > 0f && ahead < 0.9f && off < 0.13f && angle < 30f
                       : ahead > 0.05f && ahead < 0.8f && off < 0.09f && angle < 20f;
        }

        /// <summary>A gun's sight line against its own forward, for the logs (the guns table, "twohand sights").</summary>
        internal static string SightText(Holdable h)
        {
            Quaternion s = SightAimed(h);
            Vector3 f = s * Vector3.forward, u = s * Vector3.up;
            float up = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            float right = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            float roll = Vector3.SignedAngle(Vector3.ProjectOnPlane(Vector3.up, f), u, f);
            float off = Vector3.Angle(Vector3.forward, f);
            Vector3 ads = h.overrideWeaponOffsetADSRotation != Vector3.zero ? h.overrideWeaponOffsetADSRotation : h.weaponOffsetADSRotation;
            Vector3 hipUp = Quaternion.Euler(h.weaponOffsetRotation) * Vector3.up;
            return $"sight line {off:0.0} deg off its forward (up {up:0.0}, right {right:0.0}{(off > MaxSight ? ", too far: not used" : "")}), aimed roll {roll:0.0}, " +
                   $"hip roll {Vector3.SignedAngle(Vector3.up, Vector3.ProjectOnPlane(hipUp, Vector3.forward), Vector3.forward):0.0}; " +
                   $"hip turn {h.weaponOffsetRotation:F1}, aimed turn {ads:F1}";
        }

        /// <summary>The held gun's sights now ("twohand sights"; logged).</summary>
        internal static string SightsInfo()
        {
            if (!(Held is Weapon w)) return "no gun held";
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            Vector3 sight = Drawn(w.transform, SightLocal(w) * Vector3.forward);
            string root = p != null && p.weaponsRoot != null ? $"{Vector3.Angle(Drawn(p.weaponsRoot, Vector3.forward), sight):0.0}" : "?";
            string s = $"[sights] {w.name}: {SightText(w)}; now {(w.bIsAimingDownSight ? "aimed by the game" : "at the hip")}{(raised ? ", raised to the eye" : "")}, sights {sightBlend:0.00}: " +
                       $"the shots go {Vector3.Angle(VisibleForward(w), sight):0.0} deg off the sight line; the weapons root (the flat camera's line) is {root} deg off it.";
            Plugin.Log.LogInfo(s);
            return s;
        }

        internal static string AimInfo() => $"sights {sightBlend:0.00}{(raised ? " raised to the eye" : "")}, aim {AimOffHand:0.0} deg off the hand";

        private static int aimLogs;

        // The game aims at a point straight ahead of the camera; in VR the gun's own axis is the aim, as it is seen
        // (the weapons root may be scaled and mirrored).
        private static void AimFromHand(Weapon __instance)
        {
            if (!VR.XRBoot.Active || __instance.owner == null || !__instance.owner.isPlayer || __instance.BarrelTransform == null) return;
            Vector3 fwd = VisibleForward(__instance);
            __instance.aimPosition = __instance.BarrelPosition + fwd * 0.1f;
            __instance.aimRotation = fwd;
            // Far along the barrel: the barrel is turned toward this point when firing, so from anywhere near the gun
            // the shot leaves parallel to the barrel.
            __instance.aimAtPosition = __instance.BarrelPosition + fwd * 60f;
            __instance.AimAtGeometryPosition = __instance.aimAtPosition;
            if (aimLogs < 3 && Dev.TestMode.Active)
            {
                aimLogs++;
                Plugin.Log.LogInfo($"[hands] {__instance.name} aims from the barrel along {fwd:F2} (head forward {VR.HeadRig.HeadWorldRotation * Vector3.forward:F2}).");
            }
        }

        /// <summary>Called as a camera (the headset's, the spectator's) starts drawing: what the rig hides stays off even if
        /// the game's own per-camera pass turned it on for a camera that is not the player's.</summary>
        internal static void EnforceHidden()
        {
            foreach (var r in Hidden) if (r != null && r.enabled) r.enabled = false;
            var i = Instance;
            if (i == null) return;
            foreach (var b in i.bezierArms) if (b.ArmLike && b.Line != null && b.Line.enabled) b.Line.enabled = false;
        }

        // The spectator's camera only (headset test, 3 December: on the desktop view the flat game's arms showed over the
        // VR hands, a long sleeve across the frame with the katana, and the dual pistols' spare magazines floated in
        // view): while it draws, what the rig hides, the held item's arms ("Arm.*") and its "Fake" magazines
        // while the flat game parks them away from the gun (some guns' only magazine has that name: FakeInPlay) are
        // forced off; given back as it ends, so the headset's eyes draw exactly as before. forceRenderingOff, not
        // enabled: the game turns its renderers on and off itself.
        private static readonly List<Renderer> spectatorOff = new List<Renderer>();
        internal static void SpectatorPass(bool on)
        {
            if (!on)
            {
                foreach (var r in spectatorOff) if (r != null) r.forceRenderingOff = false;
                spectatorOff.Clear();
                return;
            }
            EnforceHidden();
            foreach (var r in Hidden) ForceOff(r);
            var held = Instance != null ? Instance.cached : null;
            if (held == null) return;
            foreach (var r in held.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null) continue;
                string n = r.name;
                if (n.StartsWith("Arm") || n.IndexOf("Fake", System.StringComparison.OrdinalIgnoreCase) >= 0 && !Instance.FakeInPlay(r)) ForceOff(r);
            }
            if (Instance != null)
                foreach (var b in Instance.bezierArms) if (b.ArmLike && b.Line != null) ForceOff(b.Line);
        }
        private static void ForceOff(Renderer r)
        {
            if (r == null || r.forceRenderingOff) return;
            r.forceRenderingOff = true;
            spectatorOff.Add(r);
        }
        private void LateUpdate()
        {
            GunRecoil.Step(); // the recoil moves here only, once a frame (GunRecoil.Step)
            AmuletStow.Tick(); // whether the medallion is still out, before it is placed
            boneInHand = false; // set by Place, unless it cannot (no head pose, hand not tracked)
            Place();
        }

        // Also called right before rendering, after the head pose is final.
        public void Place()
        {
            if (!VR.XRBoot.Active || !VR.HeadRig.HasPose) return;
            if ((own == null || Mathf.Abs(ownLength - TargetLength) > 1e-4f) && Time.unscaledTime >= nextOwnTry) BuildOwn();

            var gm = StaticInstance<GameManager>.Instance;
            Player p = gm != null ? gm.PlayerScript : null;
            bool playing = p != null && p.playerCamera != null && p.playerCamera.isActiveAndEnabled && !VR.Cinema.Active;
            Holdable held = playing && p.equipmentManager != null && p.weaponsRoot != null ? p.equipmentManager.CurrentHoldable : null;
            // MeleeMode switched with a bone blade out: bound again, as when it is drawn (gloves, meshes watched).
            if (held != cached || (heldBone != null && (boneBlade != null) == MeleeAnim.On(held as Weapon))) Bind(held);

            bool lh = VRConfig.LeftHanded;
            bool showLeft = !VR.Cinema.Active, showRight = showLeft;
            gunPlaced = false;
            bool animMelee = animMeleeNow = false; // GameAnimation melee: the item placed whole, its blade left on its glove
            if (held != null)
            {
                bool placed = false; // in the tracked hand this frame
                UpdateSights(held);
                Glove holding = gripLeft ? itemLeft : itemRight;
                animMelee = animMeleeNow = !amuletItem && !freeHandItem && MeleeAnim.On(held as Weapon) && (blade != null || holding != null && holding.Complete);
                if (amuletItem) PlaceFloatingAmulet(p);
                else if (freeHandItem) { placed = PlaceFreeHandItem(p.weaponsRoot, lh); if (lh) showRight = false; else showLeft = false; }
                else if (animMelee)
                {
                    // MeleeMode = GameAnimation: the attack plays on the head (MeleeAnim). A blade moved into the own hand
                    // (FreeSwing) goes back on its glove; at rest it is in the own hand as in FreeSwing (the item's gloves
                    // stay hidden). Without a blade the item's glove holds it, as a gun's.
                    placed = PlaceAnimatedMelee(p.weaponsRoot, held, holding, lh);
                    if (blade == null) { if (lh) showLeft = false; else showRight = false; }
                }
                else if (blade != null) // the blade goes in the own weapon hand, below
                {
                    ScaleRoot(p.weaponsRoot, false);
                    placed = boneBlade != null ? boneInHand = PlaceBoneBlade(p.weaponsRoot, lh) : HandTarget(lh, TargetLength, out _, out _, out _);
                }
                else if (dualPistols)
                {
                    placed = PlaceDual(p.weaponsRoot, held);
                    showLeft = false; showRight = false;
                    gunPlaced = placed;
                }
                else
                {
                    placed = held is ThrowableWeapon ? PlaceInPalm(p.weaponsRoot, held, lh) : PlaceItem(p.weaponsRoot, held, lh);
                    if (lh) showLeft = false; else showRight = false;
                    gunPlaced = placed && held is Weapon && !(held is ThrowableWeapon);
                    if (gunPlaced) SupportPoint(out _, out _); // the two-hand classification looks every frame (TwoHand)
                }
                if (placed || amuletItem) UpdateBezierArms();
                // Both hands on the gun: the item's off-hand glove on its front stands for the free hand (TwoHand).
                if (!dualPistols && ShowOther(held)) { if (lh) showRight = false; else showLeft = false; }
                FindStrays(held, placed);
                TendSpares(held);
                EnforceHidden();
                foreach (var r in Hidden) if (r != null && r.enabled) r.enabled = false;
                if (dualPistols)
                {
                    if (itemLeft?.Renderer != null && !itemLeft.Renderer.enabled) itemLeft.Renderer.enabled = true;
                    if (itemRight?.Renderer != null && !itemRight.Renderer.enabled) itemRight.Renderer.enabled = true;
                }
                else
                {
                    Glove grip = freeHandItem || gripLeft ? itemLeft : itemRight;
                    if (!amuletItem && blade == null && grip?.Renderer != null && !grip.Renderer.enabled) grip.Renderer.enabled = true;
                }
            }

            if (own != null)
            {
                own.SetLayer(playing && itemLayer >= 0 ? itemLayer : UI.VRUI.PanelLayer);
                own.Near(VR.HeadRig.HeadWorldPosition);
                if (showLeft) showLeft = PlaceOwn(true);
                if (showRight) showRight = PlaceOwn(false);
                own.Show(showLeft, showRight);
                if (blade != null && held != null && !animMelee)
                {
                    if (boneBlade == null) PlaceBlade(lh); // else placed with its item, above
                }
                else if (blade != null && bladeHome != null && blade.parent != bladeHome) BladeHome(); // GameAnimation: on its glove
            }
            if (buzzAt >= 0f && Time.unscaledTime >= buzzAt) { buzzAt = -1f; SteamVRInput.Haptic(!lh, 0.07f, 0.55f, 70f); }
            WristGear.Instance?.Place();
            UI.AimDot.Instance?.Place();
            GripGlint.Place(); // where the free hand takes the gun (TwoHand)
        }

        private int itemLayer = -1;

        // ---- Both hands on a gun (TwoHand)

        /// <summary>A gun is held in the weapon hand and was placed there this frame: what both hands can hold.</summary>
        public static bool HoldsGun => Instance != null && Instance.gunPlaced && Instance.cached is Weapon;

        private bool gunPlaced, otherShown;
        private Glove OtherGlove => gripLeft ? itemRight : itemLeft;

        // Does the game hold this gun with two hands? Its off-hand glove seen on the gun's front (more than 3 cm ahead of
        // the holding wrist, within 40 cm of it and 14 cm of the gun's line) for 10 frames in a row, outside a reload, an
        // inspection and the first 0.6 s of each draw (animations that move the glove about; the game reuses a gun's
        // instance, so each draw starts again: Bind). Once seen, it stays so for as long as the gun is held, and the guns
        // found so are remembered by item for the session (known at once next time). Never for a gun the game plans for
        // one hand (OneHandedGun: pistols and revolvers), whatever its glove does. The front point is kept in the gun's
        // own frame: a reload that takes the glove to the magazine does not move it.
        private const float FrontAhead = 0.03f, FrontReach = 0.4f, FrontOff = 0.14f, FrontGrace = 0.6f;
        private const int FrontFrames = 10;
        private static Holdable frontItem;
        private static string frontKey; // the held gun's definition name, read once a draw (FrontByGun's key)
        private static float frontSince;
        private static int frontRun, frontFrame = -1;
        private static bool frontGame, frontVeto;
        private static Vector3 frontLocal; // the game glove's palm on the front, from the holding wrist, in the gun's own frame
        private static readonly Dictionary<string, Vector3> FrontByGun = new Dictionary<string, Vector3>();
        // The last look at the off-hand glove (for the reports), in human-hand metres: ahead of the holding wrist along
        // the gun, off the gun's line, from the wrist; frontLook: 0 none, 1 seen, 2 busy (reload, inspection, draw).
        private static float lookAhead, lookOff, lookDist;
        private static int frontLook;

        private static string GunKey(Holdable h)
        {
            try { if (h is Weapon w && w.weaponDefinition != null) return w.weaponDefinition.name; } catch { }
            return h.name;
        }

        /// <summary>A gun the game plans for one hand (a pistol or a revolver, or a pistol's weight class): never braced,
        /// the free hand on it is a support only.</summary>
        internal static bool OneHandedGun(Holdable h)
        {
            try { return h is Weapon w && OneHandedGun(w.weaponDefinition); }
            catch { return false; }
        }

        /// <summary>The same, from the gun's definition (OneHandedGun).</summary>
        internal static bool OneHandedGun(PerfectRandom.Sulfur.Core.Items.WeaponSO d) =>
            d != null && (d.weaponType == WeaponTypes.Pistol || d.weaponType == WeaponTypes.Revolver || d.weightClass == HoldableWeightClass.Pistol);

        /// <summary>For the logs: a gun's type and weight class, what OneHandedGun goes by.</summary>
        internal static string GunTypeText(PerfectRandom.Sulfur.Core.Items.WeaponSO d) => d == null ? "no definition" : $"{d.weaponType}, weight {d.weightClass}";

        /// <summary>Where the free hand holds the gun: the palm of the item's own off-hand glove on the gun's front when the
        /// game holds the gun with two hands (gameGlove), else a point just ahead of the weapon hand, under the gun.</summary>
        internal static bool SupportPoint(out Vector3 point, out bool gameGlove)
        {
            point = Vector3.zero;
            gameGlove = false;
            var r = Instance;
            if (!GunFrame(out Vector3 wrist, out Quaternion own)) return false;
            if (frontItem != r.cached)
            {
                frontItem = r.cached;
                frontKey = GunKey(r.cached);
                frontSince = Time.unscaledTime;
                frontRun = 0;
                frontLook = 0;
                frontVeto = OneHandedGun(r.cached);
                frontGame = !frontVeto && FrontByGun.TryGetValue(frontKey, out frontLocal);
            }
            Vector3 fwd = own * Vector3.forward, up = own * Vector3.up;
            float s = TargetLength / HumanHand;
            if (frontFrame != Time.frameCount)
            {
                frontFrame = Time.frameCount;
                Glove other = r.OtherGlove;
                bool busy = (r.cached is Weapon w && w.isReloading) || r.cached.IsInspecting || Time.unscaledTime - frontSince < FrontGrace;
                if (other != null && other.Complete && other.Frame(!VRConfig.LeftHanded, out Vector3 f, out _, out Vector3 n, out float L))
                {
                    Vector3 palm = other.Wrist.position + f * (0.5f * L) - n * (0.15f * L);
                    Vector3 rel = palm - wrist;
                    lookAhead = Vector3.Dot(rel, fwd) / s;
                    lookOff = Vector3.ProjectOnPlane(rel, fwd).magnitude / s;
                    lookDist = rel.magnitude / s;
                    frontLook = busy ? 2 : 1;
                    if (busy) { }
                    else if (lookAhead > FrontAhead && lookDist < FrontReach && lookOff < FrontOff)
                    {
                        if (frontRun < FrontFrames) frontRun++;
                        if (!frontVeto && (frontRun >= FrontFrames || frontGame))
                        {
                            frontLocal = Quaternion.Inverse(own) * rel;
                            if (!frontGame)
                            {
                                Plugin.Log.LogInfo($"[twohand] {r.cached.name}: the game holds it with two hands (its off-hand glove on the front, {rel.magnitude * 100f:0} cm ahead of the holding wrist).");
                                boxAt = 0f; // its box again, with what its off-hand glove carries on the front (MeasureBox)
                            }
                            frontGame = true;
                            FrontByGun[frontKey] = frontLocal;
                        }
                    }
                    else frontRun = 0;
                }
                else frontLook = 0;
            }
            if (frontGame)
            {
                point = wrist + own * frontLocal;
                gameGlove = true;
                return true;
            }
            point = wrist + fwd * (0.14f * s) - up * (0.03f * s);
            return true;
        }

        /// <summary>Test runs (twohand classify, holdcheck cycle): how the two-hand classification sees the held gun.
        /// kind: 0 one-handed, 1 braced (the game holds it with two hands), 2 one-handed but its off-hand glove ahead of
        /// the hand just past the limits (to check: a top handle, a long front), 3 kept one-handed by its type (pistol,
        /// revolver), -1 no gun.</summary>
        internal static string FrontReport(out int kind)
        {
            kind = -1;
            var r = Instance;
            if (r == null || !HoldsGun) return "no gun held";
            string type = "?";
            try { type = GunTypeText(((Weapon)r.cached).weaponDefinition); } catch { }
            string look = frontLook == 0 ? "its off-hand glove not seen (none, or not whole)"
                        : $"its off-hand glove {lookAhead * 100f:0} cm ahead of the holding wrist, {lookOff * 100f:0} cm off the gun's line, " +
                          $"{lookDist * 100f:0} cm from it{(frontLook == 2 ? " (busy: reload, inspection or draw)" : "")}, {frontRun} frames in a row";
            bool past = frontLook > 0 && lookAhead > FrontAhead && lookDist < FrontReach + 0.3f && lookOff < FrontOff + 0.15f
                        && (lookDist >= FrontReach || lookOff >= FrontOff);
            string verdict;
            if (frontVeto) { kind = 3; verdict = "one-handed: the game plans one hand for its type, never braced" + (frontRun >= FrontFrames ? " (its glove is on the front all the same)" : ""); }
            else if (frontGame) { kind = 1; verdict = "braced when both hands hold it (the game holds it with two hands)"; }
            else if (past) { kind = 2; verdict = $"one-handed, TO CHECK: its glove is ahead but past the limits ({FrontReach * 100f:0} cm from the wrist, {FrontOff * 100f:0} cm off the line)"; }
            else { kind = 0; verdict = "one-handed (the free hand only rests on it)"; }
            return $"{r.cached.name} ({type}): {look}; {verdict}.";
        }

        /// <summary>The held gun's own frame (its forward and up as drawn, without the turn onto its sight line) at the
        /// holding glove's wrist: the gun's meshes and its front keep their place in it whatever the aim does.</summary>
        internal static bool GunFrame(out Vector3 origin, out Quaternion frame)
        {
            origin = Vector3.zero;
            frame = Quaternion.identity;
            var r = Instance;
            if (r == null || !HoldsGun) return false;
            Glove grip = r.gripLeft ? r.itemLeft : r.itemRight;
            if (grip == null || !grip.Complete) return false;
            origin = grip.Wrist.position;
            frame = Quaternion.LookRotation(Drawn(r.cached.transform, Vector3.forward), Drawn(r.cached.transform, Vector3.up));
            return true;
        }

        private static Holdable boxItem, boxPartsOf;
        private static float boxAt;
        private static bool boxOk;
        private static Bounds box;
        private static int boxPlain, boxBoned, boxLive, boxCarried;

        // A part of the held gun, measured where it is drawn (as WeaponCard measures the gun): a plain mesh by its mesh
        // box; a skinned one, when its mesh can be read, by a box per bone (the vertices each bone moves most, in the
        // bone's frame), so it follows the game's animations (a magazine pulled out, a cylinder swung open); else by its
        // drawn bounds, which follow its bones only while it is updated off screen (turned on while the gun is held,
        // back to the game's setting when it goes: Bind). Its bind pose is not where it is drawn.
        private sealed class BoxPart { public Renderer R; public Mesh Mesh; public SkinnedMeshRenderer S; public Transform[] Bones; public BoneBoxes Set; }
        private sealed class BoneBoxes { public Bounds[] Boxes; public bool[] Has; public int Count; }
        private static readonly List<BoxPart> boxPartList = new List<BoxPart>();
        private static readonly HashSet<SkinnedMeshRenderer> boxOffscreen = new HashSet<SkinnedMeshRenderer>();
        private static readonly Dictionary<Mesh, BoneBoxes> BoneBoxCache = new Dictionary<Mesh, BoneBoxes>();

        /// <summary>The held gun's meshes as a box in its own frame (GunFrame: metres, x right, y up, z ahead, from the
        /// holding wrist), measured where they are drawn, again twice a second (a reload moves the magazine, strays get
        /// hidden).</summary>
        internal static bool GunBox(out Vector3 origin, out Quaternion frame, out Bounds b)
        {
            b = default;
            if (!GunFrame(out origin, out frame)) return false;
            if (Instance.cached != boxItem || Time.unscaledTime >= boxAt)
            {
                boxItem = Instance.cached;
                boxOk = MeasureBox(Instance.cached, origin, frame, out box, out bool waiting);
                boxAt = Time.unscaledTime + (waiting ? 0.05f : 0.5f); // a part just turned on: its bounds next frame
            }
            b = box;
            return boxOk;
        }

        /// <summary>For the logs: how the gun's box was measured.</summary>
        internal static string BoxSources => $"{boxPlain} plain meshes, {boxBoned} skinned by bone, {boxLive} skinned by drawn bounds, {boxCarried} parts left out (on the off-hand glove)";

        private static void FindBoxParts(Holdable held)
        {
            boxPartsOf = held;
            boxPartList.Clear();
            foreach (var r in held.GetComponentsInChildren<Renderer>(true))
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                string name = r.name;
                if (name.StartsWith("Hand") || name.StartsWith("Arm") || name.StartsWith("Capsule")) continue;
                var p = new BoxPart { R = r };
                if (r is SkinnedMeshRenderer s) { p.S = s; p.Bones = s.bones; p.Set = BonesOf(s.sharedMesh); }
                else
                {
                    var mf = r.GetComponent<MeshFilter>();
                    p.Mesh = mf != null ? mf.sharedMesh : null;
                    if (p.Mesh == null) continue;
                }
                boxPartList.Add(p);
            }
        }

        private static BoneBoxes BonesOf(Mesh mesh)
        {
            if (mesh == null || !mesh.isReadable) return null;
            if (BoneBoxCache.TryGetValue(mesh, out var set)) return set;
            set = null;
            try
            {
                Matrix4x4[] bind = mesh.bindposes;
                Vector3[] v = mesh.vertices;
                BoneWeight[] bw = mesh.boneWeights;
                if (bind != null && bind.Length > 0 && bw != null && bw.Length == v.Length)
                {
                    set = new BoneBoxes { Boxes = new Bounds[bind.Length], Has = new bool[bind.Length] };
                    for (int i = 0; i < v.Length; i++)
                    {
                        int b = bw[i].boneIndex0; // the bone that moves it most
                        if (b < 0 || b >= bind.Length) continue;
                        Vector3 p = bind[b].MultiplyPoint3x4(v[i]);
                        if (set.Has[b]) set.Boxes[b].Encapsulate(p);
                        else { set.Boxes[b] = new Bounds(p, Vector3.zero); set.Has[b] = true; set.Count++; }
                    }
                    if (set.Count == 0) set = null;
                }
            }
            catch { set = null; }
            BoneBoxCache[mesh] = set;
            return set;
        }

        private static void RestoreBoxOffscreen()
        {
            foreach (var s in boxOffscreen) if (s != null) s.updateWhenOffscreen = false;
            boxOffscreen.Clear();
        }

        // Every shown part of the gun (not its gloves, arms, helper capsules, nor what the rig hides as away from the
        // hand), its boxes' corners taken into the gun's frame; a part or corner farther than 1.5 m / 1.2 m is no part of
        // it. What the off-hand glove's wrist carries is the gun's only while that glove holds its front (a braced gun:
        // the Typhoon's part on its left wrist, a pump's fore-end) and near the gun's line; otherwise it is left out
        // (Star & Witness's second pistol, on the hidden left glove of a pistol; a magazine held out to the side).
        private const float CarriedOffLine = 0.25f;
        private static bool MeasureBox(Holdable held, Vector3 origin, Quaternion frame, out Bounds b, out bool waiting)
        {
            b = default;
            waiting = false;
            bool any = false;
            Bounds acc = default;
            if (boxPartsOf != held) FindBoxParts(held);
            Quaternion inv = Quaternion.Inverse(frame);
            Glove other = Instance.OtherGlove;
            Transform off = other != null && other.Complete ? other.Wrist : null;
            bool braced = frontItem == held && frontGame && !frontVeto;
            boxPlain = boxBoned = boxLive = boxCarried = 0;
            // A part the off-hand glove carries, its centre here: left out unless that glove braces the gun near its line.
            bool LeaveOut(Vector3 centre)
            {
                if (!braced) return true;
                Vector3 p = inv * (centre - origin);
                return new Vector2(p.x, p.y).magnitude > CarriedOffLine;
            }
            void Add(Matrix4x4 w, Bounds lb)
            {
                for (int i = 0; i < 8; i++)
                {
                    Vector3 c = lb.center + Vector3.Scale(lb.extents, new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                    Vector3 p = inv * (w.MultiplyPoint3x4(c) - origin);
                    if (p.sqrMagnitude > 1.44f) continue;
                    if (!any) { acc = new Bounds(p, Vector3.zero); any = true; }
                    else acc.Encapsulate(p);
                }
            }
            foreach (var part in boxPartList)
            {
                var r = part.R;
                if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy || Hidden.Contains(r)) continue;
                if (part.Mesh != null)
                {
                    if (off != null && r.transform.IsChildOf(off) && LeaveOut(r.localToWorldMatrix.MultiplyPoint3x4(part.Mesh.bounds.center))) { boxCarried++; continue; }
                    Add(r.localToWorldMatrix, part.Mesh.bounds);
                    boxPlain++;
                    continue;
                }
                if (part.Set != null)
                {
                    int nb = Mathf.Min(part.Set.Boxes.Length, part.Bones.Length), used = 0;
                    for (int k = 0; k < nb; k++)
                    {
                        Transform bone = part.Bones[k];
                        if (!part.Set.Has[k] || bone == null) continue;
                        if (off != null && bone.IsChildOf(off) && LeaveOut(bone.localToWorldMatrix.MultiplyPoint3x4(part.Set.Boxes[k].center))) continue;
                        Add(bone.localToWorldMatrix, part.Set.Boxes[k]);
                        used++;
                    }
                    if (used > 0) boxBoned++; else boxCarried++;
                    continue;
                }
                if (!part.S.updateWhenOffscreen)
                {
                    part.S.updateWhenOffscreen = true; // its drawn bounds follow its bones from the next frame
                    boxOffscreen.Add(part.S);
                    waiting = true;
                    continue;
                }
                Bounds wb = r.bounds;
                if (wb.size.sqrMagnitude > 1.5f * 1.5f) continue; // a box round a whole rig, not a part
                Transform anchor = part.S.rootBone != null ? part.S.rootBone : r.transform;
                if (off != null && anchor.IsChildOf(off) && LeaveOut(wb.center)) { boxCarried++; continue; }
                Add(Matrix4x4.identity, wb);
                boxLive++;
            }
            b = acc;
            return any;
        }

        /// <summary>A hand's palm in the world, where its glove would hold something (tracked, or the fake hands).</summary>
        internal static bool Palm(bool left, out Vector3 palm)
        {
            palm = Vector3.zero;
            float len = TargetLength;
            if (!HandTarget(left, len, out Vector3 wrist, out Vector3 f, out Vector3 n)) return false;
            palm = wrist + f * (0.5f * len) - n * (0.15f * len);
            return true;
        }

        /// <summary>Test hook: the fake free hand put so that its palm is on this point, and kept there in the fake weapon
        /// hand's frame (it turns with that hand).</summary>
        internal static void SetFakeSupport(Vector3 point, string what = "on the gun's front")
        {
            bool lh = VRConfig.LeftHanded;
            FakePose(lh, false, out Vector3 wp, out Quaternion wr);
            Quaternion inv = Quaternion.Inverse(wr);
            FakeSupportLocal = inv * (point - wp);
            // The palm sits off the controller by a fixed offset in its frame (the free hand turns with the weapon hand
            // here): one correction puts the palm itself on the point.
            if (Palm(!lh, out Vector3 palm)) FakeSupportLocal -= inv * (palm - point);
            if (what == null) return; // moved every frame by a test (MowlockHands): not logged
            Plugin.Log.LogInfo($"[twohand] fake free hand {what}, its controller {FakeSupportLocal.Value * 100f:F0} cm from the weapon hand's (in its frame).");
        }

        // The item's off-hand glove, hidden while one hand holds the gun, shows while both do: all along when the game
        // holds the gun's front with it, else (the own glove on the front) while the game reloads with it near the gun.
        // It is the game's own animation: its fingers on the front, its hand on the magazine during a reload.
        private bool ShowOther(Holdable held)
        {
            Glove g = OtherGlove;
            bool want = false;
            if (TwoHand.Holding && gunPlaced && g != null && g.Complete && g.Renderer != null)
            {
                float s = TargetLength / HumanHand;
                want = TwoHand.GameGlove || (held is Weapon w && w.isReloading && GripWrist != null
                                             && (g.Wrist.position - GripWrist.position).sqrMagnitude < 0.16f * s * s);
            }
            if (want != otherShown)
            {
                otherShown = want;
                if (want) { g.CutSleeve(); Hidden.Remove(g.Renderer); }
                else if (g?.Renderer != null) Hidden.Add(g.Renderer);
            }
            if (want && !g.Renderer.enabled) g.Renderer.enabled = true;
            return want;
        }

        private static readonly float[] SupportCurls = { 0.45f, 0.55f, 0.65f, 0.7f, 0.75f };

        // The own free glove on the gun's front (a gun the game holds in one hand): the palm on the support point, the
        // fingers forward and around the gun's side, the back of the hand down and out.
        private bool SupportPose(bool left, out Vector3 wrist, out Vector3 f, out Vector3 n)
        {
            wrist = f = n = Vector3.zero;
            if (cached == null || !SupportPoint(out Vector3 p, out _)) return false;
            Quaternion aim = AimFrame(cached);
            Vector3 fwd = aim * Vector3.forward, up = aim * Vector3.up, right = aim * Vector3.right;
            Vector3 inward = left ? right : -right; // toward the gun from the free hand's side
            f = (fwd * 0.8f + inward * 0.6f).normalized;
            n = Vector3.ProjectOnPlane(-up * 0.8f - inward * 0.6f, f).normalized;
            float len = own.Length;
            wrist = p - f * (0.5f * len) + n * (0.15f * len);
            return true;
        }

        private void BuildOwn()
        {
            nextOwnTry = Time.unscaledTime + 2f;
            own = OwnHands.TryBuild(TargetLength);
            if (own != null) ownLength = TargetLength;
        }

        private bool PlaceOwn(bool left)
        {
            if (left != VRConfig.LeftHanded && TwoHand.Holding && gunPlaced && !otherShown && SupportPose(left, out Vector3 sw, out Vector3 sf, out Vector3 sn))
            {
                own.Place(left, sw, sf, sn, SupportCurls);
                return true;
            }
            if (!HandTarget(left, own.Length, out Vector3 wrist, out Vector3 f, out Vector3 n)) return false;
            float[] c = Curls(left);
            if (blade != null && cached != null && left == VRConfig.LeftHanded)
            {
                for (int i = 0; i < 5; i++) fist[i] = Mathf.Max(c[i], i == 0 ? 0.55f : 0.8f);
                c = fist;
            }
            own.Place(left, wrist, f, n, c);
            return true;
        }

        private static readonly float[] fist = new float[5];

        // Finger curls: SteamVR's finger tracking, else the trigger (index) and the grip (the others).
        private static readonly float[] curlBuf = new float[5];
        private static float[] Curls(bool left)
        {
            if (left ? SteamVRInput.SkeletalLeft : SteamVRInput.SkeletalRight) return left ? SteamVRInput.CurlLeft : SteamVRInput.CurlRight;
            float trigger = left ? SteamVRInput.Aim : SteamVRInput.Fire;
            float grip = left ? SteamVRInput.SqueezeLeft : SteamVRInput.SqueezeRight;
            curlBuf[0] = 0.35f + 0.5f * grip;
            curlBuf[1] = 0.15f + 0.85f * trigger;
            curlBuf[2] = curlBuf[3] = curlBuf[4] = 0.2f + 0.8f * grip;
            return curlBuf;
        }

        /// <summary>
        /// Where the player's wrist is, and the hand's frame (f to the knuckles, n out of the back of the hand), in the
        /// world: from SteamVR's hand skeleton, else a guess from the controller (len: the glove's length, for the guess).
        /// </summary>
        /// <summary>The weapon hand's palm in the world, its frame (f toward the fingers, n out of the back) and the
        /// hands' length: the weapon rosary opens and is pointed there.</summary>
        public static bool WeaponPalm(out Vector3 palm, out Vector3 f, out Vector3 n, out float len)
        {
            len = TargetLength;
            palm = Vector3.zero;
            if (!HandTarget(VRConfig.LeftHanded, len, out Vector3 wrist, out f, out n)) return false;
            palm = wrist + f * (0.5f * len) - n * (0.15f * len);
            return true;
        }

        /// <summary>A hand's wrist and frame in the world, where its glove is drawn, and the hands' length (HandPush).</summary>
        internal static bool HandFrame(bool left, out Vector3 wrist, out Vector3 f, out Vector3 n, out float len)
        {
            len = TargetLength;
            return HandTarget(left, len, out wrist, out f, out n);
        }

        private static bool HandTarget(bool left, float len, out Vector3 wrist, out Vector3 f, out Vector3 n)
        {
            wrist = f = n = Vector3.zero;
            var skel = left ? SteamVRInput.SkelFrameLeft : SteamVRInput.SkelFrameRight;
            if (skel.Valid)
            {
                VR.HeadRig.TrackingToWorld(skel.Wrist, Quaternion.LookRotation(skel.N, skel.F), out wrist, out Quaternion r);
                f = r * Vector3.up; n = r * Vector3.forward;
                return true;
            }
            if (!Controller(left, out Vector3 cPos, out Quaternion cRot)) return false;
            f = cRot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f) * Vector3.forward;
            n = cRot * (left ? Vector3.left : Vector3.right);
            Vector3 offset = new Vector3(VRConfig.GripRight.Value * (left ? -0.01f : 0.01f), VRConfig.GripUp.Value * 0.01f, VRConfig.GripForward.Value * 0.01f);
            Vector3 palm = cPos + cRot * offset;
            wrist = palm - f * (0.45f * len) + n * (0.12f * len);
            return true;
        }

        // ---- The held item

        private void Bind(Holdable held)
        {
            foreach (var g in new[] { itemLeft, itemRight }) if (g?.Renderer != null) Hidden.Remove(g.Renderer);
            RestoreDualOffscreen();
            GiveBladeBack();
            MeleeAnim.Gone(); // an attack of the item that goes ends with it
            cached = held;
            meleeTip = held is Weapon mw && mw.IsMelee ? mw.GetComponentInChildren<MeleeCollider>(true)?.transform : null;
            arms.Clear();
            ClearBezierArms();
            StopWatching();
            ForgetSpares();
            RestoreBoxOffscreen();
            frontItem = boxItem = boxPartsOf = null; // each draw is judged again, even of the same instance (the game reuses them)
            foreach (var r in strays) Hidden.Remove(r); // the item that goes is put away by the game; its next time is judged again
            strays.Clear();
            remembered.Clear();
            calmRun = emptyRun = 0;
            handFound = false;
            Hidden.RemoveWhere(r => r == null);
            itemLeft = itemRight = null;
            freeHandItem = gripLeft = amuletItem = otherShown = dualPistols = false;
            leftBones.Clear();
            dualLeftRenderers.Clear();
            leftBarrelLocal = rightBarrelLocal = Quaternion.identity;
            DualSide = WeaponSide.Right;
            ClearDualTriggers();
            GunRecoil.Reset();
            blade = amuletPivot = heldBone = null;
            itemLayer = -1;
            if (held == null) { AmuletRaised = false; AmuletStow.Gone(null); return; }

            SkinnedMeshRenderer hl = null, hr = null;
            foreach (var r in held.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (r.name.StartsWith("Arm.")) { arms.Add(r); Hidden.Add(r); }
                else if (r.name == "Hand.L") hl = r;
                else if (r.name == "Hand.R") hr = r;
            itemLeft = Glove.Find(held.transform, true, hl);
            itemRight = Glove.Find(held.transform, false, hr);
            bool hasL = itemLeft.Complete, hasR = itemRight.Complete;
            var dualSw = held as StarAndWitness;
            dualPistols = dualSw != null && hasL && hasR && dualSw.barrelLeft != null && dualSw.barrelRight != null;
            freeHandItem = !dualPistols && !hasR && hasL;

            // Which glove holds the item (GripsLeft): a gun's trigger hand, else the one whose wrist carries its meshes.
            bool gun = heldGun = IsGun(held);
            bool wantLeft = GripsLeft(held, itemLeft, itemRight, gun, out int onL, out int onR, out bool meshesLeft);
            gripLeft = !dualPistols && wantLeft && !freeHandItem;

            Glove grip = freeHandItem || gripLeft ? itemLeft : itemRight;
            Glove other = grip == itemLeft ? itemRight : itemLeft;
            if (dualPistols)
            {
                if (itemLeft.Renderer != null) { itemLeft.CutSleeve(); itemLayer = itemLeft.Renderer.gameObject.layer; }
                if (itemRight.Renderer != null) { itemRight.CutSleeve(); itemLayer = itemRight.Renderer.gameObject.layer; }
            }
            else
            {
                if (grip.Renderer != null) { grip.CutSleeve(); itemLayer = grip.Renderer.gameObject.layer; }
                if (other.Renderer != null) Hidden.Add(other.Renderer);
            }
            foreach (var r in held.GetComponentsInChildren<MeshRenderer>(true)) if (r.name.StartsWith("Capsule")) Hidden.Add(r);

            // The amulet: brought out to speak or to be used, it floats in front of the player instead of hanging from
            // a glove; the hand that wears it buzzes twice (second headset test: its words came from nowhere).
            amuletItem = held.name.IndexOf("HoldableAmulet", System.StringComparison.OrdinalIgnoreCase) >= 0;
            if (!amuletItem) { AmuletRaised = false; AmuletStow.Gone(held); }
            if (amuletItem)
            {
                // The mod shows its own medallion out in front (WristGear): the item's meshes are hidden.
                foreach (var r in held.GetComponentsInChildren<Renderer>(true)) Hidden.Add(r);
                foreach (var t in held.GetComponentsInChildren<Transform>(true))
                    if (t.name == "AmuletHangingPivot" || (amuletPivot == null && t.name == "AmuletRootBone")) amuletPivot = t;
                amuletYaw = VR.HeadRig.HeadWorldRotation.eulerAngles.y;
                AmuletStow.TakenOut(held);
                bool lhNow = VRConfig.LeftHanded;
                SteamVRInput.Haptic(!lhNow, 0.07f, 0.55f, 70f);
                buzzAt = Time.unscaledTime + 0.18f;
            }

            // A melee weapon: its blade goes in the player's own weapon hand, held like a sword, and the game's swing
            // animation of the arm is left out (the player swings for real; second headset test).
            var weapon = held as Weapon;
            if (weapon != null && weapon.IsMelee && grip.Wrist != null)
                foreach (var r in held.GetComponentsInChildren<MeshRenderer>(true))
                    if (!r.name.StartsWith("Capsule") && r.transform.IsChildOf(grip.Wrist)) { blade = r.transform; break; }
            if (weapon != null && weapon.IsMelee && blade == null && !amuletItem) FindBoneBlade(weapon);
            if (blade != null)
            {
                foreach (var g in new[] { itemLeft, itemRight }) if (g?.Renderer != null) Hidden.Add(g.Renderer);
                if (boneBlade == null)
                {
                    bladeHome = blade.parent;
                    bladeHomePos = blade.localPosition; bladeHomeRot = blade.localRotation; bladeHomeScale = blade.localScale;
                }
            }

            // The item's other meshes are watched where they are drawn (FindStrays). What the hand rig hides itself (arms,
            // gloves, capsules) is left out by name, not by the hidden set: a new stack can come hidden by the throw's
            // empty hand. A skinned mesh's bounds follow its bones only when it is updated off screen too; otherwise
            // they are a fixed box around the whole rig. Not without a whole glove to judge from.
            // The new item's mode now, not the last frame's (the last item's): HoldingWrist judges its strays from it.
            Glove holdingNow = gripLeft ? itemLeft : itemRight;
            animMeleeNow = !amuletItem && !freeHandItem && MeleeAnim.On(held as Weapon) && (blade != null || holdingNow != null && holdingNow.Complete);
            if (!amuletItem && (blade != null || grip.Complete))
                foreach (var r in held.GetComponentsInChildren<Renderer>(true))
                {
                    if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || r.name.StartsWith("Hand") || r.name.StartsWith("Arm") || r.name.StartsWith("Capsule")) continue;
                    if (blade != null && r.transform.IsChildOf(blade)) continue;
                    if (boneBlade != null && BoneBlade.Moves(blade, r))
                    {
                        // The weapon itself: never a stray. Its fixed box is made for the flat view: its real bounds here.
                        KeepOffscreen((SkinnedMeshRenderer)r);
                        continue;
                    }
                    string key = StrayKey(held, r);
                    if (StrayNames.Contains(key)) { strays.Add(r); remembered.Add(r); Hidden.Add(r); continue; }
                    StartWatch(r, key);
                }

            // Human size: the weapons root scaled so the holding glove is a real hand's size.
            Transform root = StaticInstance<GameManager>.Instance.PlayerScript.weaponsRoot;
            // A bone blade by the glove the game holds it with: a rig's two gloves can differ (the nunchaku's right one is
            // 1.7 times its left one).
            Glove sized = grip;
            if (boneBlade != null && (boneBlade.GloveLeft ? itemLeft : itemRight).Complete) sized = boneBlade.GloveLeft ? itemLeft : itemRight;
            float localLen = sized.Complete ? Vector3.Distance(root.InverseTransformPoint(sized.Middle1.position), root.InverseTransformPoint(sized.Wrist.position)) : 0f;
            float parent = root.parent != null ? Mathf.Abs(root.parent.lossyScale.x) : 1f;
            itemScale = localLen > 1e-5f ? TargetLength / (localLen * parent) : 1f;
            CacheBezierArms(held);

            if (dualPistols)
            {
                ScaleRoot(root, false);
                var prefab = WeaponPrefab.Of(dualSw.weaponDefinition);
                var prefabSw = prefab != null ? prefab.GetComponentInChildren<StarAndWitness>(true) : null;
                rightBarrelLocal = prefabSw != null && prefabSw.barrelRight != null ? prefabSw.barrelRight.localRotation : dualSw.barrelRight.localRotation;
                leftBarrelLocal = prefabSw != null && prefabSw.barrelLeft != null ? prefabSw.barrelLeft.localRotation : dualSw.barrelLeft.localRotation;
                CollectLeftBones(held, dualSw);
                dualSw.SetBarrel(WeaponSide.Right);
                Plugin.Log.LogInfo($"Hands on {held.name}: dual pistols (left + right gloves, scale {itemScale:0.00}, barrels at rest as in the {(prefabSw != null ? "prefab" : "gun now")}), " +
                                   $"bound {leftBones.Count} left bone(s) [{string.Join(", ", leftBones.ConvertAll(b => b != null ? b.name : "?"))}].");
                return;
            }
            Plugin.Log.LogInfo($"Hands on {held.name}: {(amuletItem ? "the amulet, floating in front" : blade != null ? $"melee, its {blade.name} in the own weapon hand" : freeHandItem ? "held by the free hand" : gripLeft ? "held by the left glove (mirrored into the weapon hand)" : "held by the right glove")}" +
                               $"{(gun && !freeHandItem ? $" (a gun: its trigger hand{(meshesLeft ? "; the meshes on the wrists alone would have given the left glove, the one on its front" : "")})" : "")}, " +
                               $"meshes on the left wrist {onL}, right wrist {onR}, glove {localLen * parent:0.000} m, scale {itemScale:0.00}" +
                               $"{(strays.Count > 0 ? $", hidden as found away from the hand before: {StrayList()}" : "")}.");
        }

        private void ClearBezierArms()
        {
            foreach (HeldBezierArm b in bezierArms)
                if (b.Scaled && b.Line != null) b.Line.widthMultiplier = b.BaseWidth;
            bezierArms.Clear();
        }

        private void CacheBezierArms(Holdable held)
        {
            float absScale = Mathf.Abs(itemScale);
            foreach (BezierArm arm in held.GetComponentsInChildren<BezierArm>(true))
            {
                if (arm == null) continue;
                LineRenderer lr = arm.lineRenderer;
                bool scaled = lr != null && lr.useWorldSpace;
                float baseWidth = lr != null ? lr.widthMultiplier : 0f;
                if (scaled) lr.widthMultiplier = baseWidth * absScale;
                // The flat game's arm (a tube from the shoulder to the hand): never wanted in VR, the gloves stand for hands.
                bool armLike = blade != null || arm.name.IndexOf("arm", System.StringComparison.OrdinalIgnoreCase) >= 0
                               || (lr != null && lr.name.IndexOf("arm", System.StringComparison.OrdinalIgnoreCase) >= 0);
                Plugin.Log.LogInfo($"[hands] {held.name}: bezier line {arm.name}/{(lr != null ? lr.name : "-")} width {baseWidth:0.000}, {(armLike ? "hidden as an arm" : "kept")}.");
                bezierArms.Add(new HeldBezierArm { Arm = arm, Line = lr, BaseWidth = baseWidth, Scaled = scaled, ArmLike = armLike });
            }
        }

        // World-space LineRenderers (bowstrings, fuses) update at order 0 before HandRig places weaponsRoot in the hand.
        private void UpdateBezierArms()
        {
            foreach (HeldBezierArm b in bezierArms)
            {
                BezierArm arm = b.Arm;
                if (arm != null && arm.isActiveAndEnabled && arm.lineRenderer != null && arm.point1 != null && arm.point2 != null && arm.point3 != null)
                    arm.UpdateArm();
            }
        }

        private void CollectLeftBones(Holdable held, StarAndWitness sw)
        {
            leftBones.Clear();
            var seen = new HashSet<Transform>();
            void AddBone(Transform t)
            {
                if (t != null && seen.Add(t)) leftBones.Add(t);
            }
            AddBone(itemLeft.Wrist);

            Transform rootBone = itemLeft.Upper != null ? itemLeft.Upper.parent : null;
            if (rootBone == null)
                foreach (var t in held.GetComponentsInChildren<Transform>(true))
                    if (t.name == "RootBone") { rootBone = t; break; }
            Transform rig = rootBone != null && rootBone.parent != held.transform ? rootBone.parent : null;

            var allRenderers = held.GetComponentsInChildren<Renderer>(true);
            var skinnedLinks = new List<(SkinnedMeshRenderer s, Transform bone, Vector3 pos)>();
            foreach (var r in allRenderers)
            {
                if (!(r is SkinnedMeshRenderer s) || IsRigBodyName(r.name)) continue;
                if (DominantBoneTransform(s, out Transform bone, out Vector3 pt))
                    skinnedLinks.Add((s, bone, pt));
                else if (s.rootBone != null)
                    skinnedLinks.Add((s, s.rootBone, s.bounds.extents.sqrMagnitude <= 1f ? s.bounds.center : s.rootBone.position));
            }

            var parents = new List<Transform>(2);
            if (rootBone != null) parents.Add(rootBone);
            if (rig != null && rig != rootBone) parents.Add(rig);

            foreach (var parent in parents)
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    Transform c = parent.GetChild(i);
                    if (c == rootBone || c == itemLeft.Wrist || c == itemRight.Wrist) continue;
                    string n = c.name;
                    if (n.StartsWith("UpperArm.") || n.StartsWith("IK") || n.StartsWith("FK") || n.StartsWith("PoleVector")
                        || n.StartsWith("Arm.") || n.StartsWith("Hand.")) continue;
                    if (c.GetComponent<Renderer>() != null && c.childCount == 0) continue; // mesh leaf (e.g. W_SlideFront), not a bone
                    if (sw.barrelRight != null && (sw.barrelRight == c || sw.barrelRight.IsChildOf(c))) continue;

                    if (sw.barrelLeft != null && (sw.barrelLeft == c || sw.barrelLeft.IsChildOf(c)))
                    {
                        AddBone(c);
                        continue;
                    }
                    if (CloserToLeft(c, sw, allRenderers, skinnedLinks))
                        AddBone(c);
                }
            }

            if (itemLeft.Renderer != null) KeepOffscreen(itemLeft.Renderer);
            dualLeftRenderers.Clear();
            foreach (var link in skinnedLinks)
            {
                if (link.bone == null) continue;
                for (int i = 0; i < leftBones.Count; i++)
                    if (link.bone == leftBones[i] || link.bone.IsChildOf(leftBones[i]))
                    {
                        KeepOffscreen(link.s);
                        dualLeftRenderers.Add(link.s);
                        break;
                    }
            }
            foreach (var r in allRenderers)
            {
                if (r == null || IsRigBodyName(r.name) || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                for (int i = 0; i < leftBones.Count; i++)
                    if (r.transform == leftBones[i] || r.transform.IsChildOf(leftBones[i])) { dualLeftRenderers.Add(r); break; }
            }
        }

        private void KeepOffscreen(SkinnedMeshRenderer s)
        {
            if (s == null) return;
            foreach (var e in dualOffscreen) if (e.R == s) return;
            dualOffscreen.Add((s, s.updateWhenOffscreen));
            s.updateWhenOffscreen = true;
        }

        private void RestoreDualOffscreen()
        {
            foreach (var e in dualOffscreen) if (e.R != null) e.R.updateWhenOffscreen = e.WasOffscreen;
            dualOffscreen.Clear();
        }

        private static bool IsRigBodyName(string name) =>
            name.StartsWith("Hand") || name.StartsWith("Arm") || name.StartsWith("Capsule");

        private static float SideDist(Vector3 p, Transform barrel, Transform wrist)
        {
            float d = float.MaxValue;
            if (barrel != null) d = Mathf.Min(d, Vector3.Distance(p, barrel.position));
            if (wrist != null) d = Mathf.Min(d, Vector3.Distance(p, wrist.position));
            return d;
        }

        private bool CloserToLeft(Transform c, StarAndWitness sw, Renderer[] allRenderers, List<(SkinnedMeshRenderer s, Transform bone, Vector3 pos)> skinnedLinks)
        {
            int activeCount = 0, anyCount = 0;
            float activeDiff = 0f, anyDiff = 0f;
            void Sample(Vector3 p, bool active)
            {
                float diff = SideDist(p, sw.barrelLeft, itemLeft.Wrist) - SideDist(p, sw.barrelRight, itemRight.Wrist);
                anyCount++; anyDiff += diff;
                if (active) { activeCount++; activeDiff += diff; }
            }
            foreach (var link in skinnedLinks)
                if (link.bone != null && (link.bone == c || link.bone.IsChildOf(c)))
                    Sample(link.pos, link.s.gameObject.activeInHierarchy && link.s.enabled);
            foreach (var r in allRenderers)
            {
                if (r == null || IsRigBodyName(r.name) || r is SkinnedMeshRenderer) continue;
                if (!r.transform.IsChildOf(c)) continue;
                var mf = r.GetComponent<MeshFilter>();
                Vector3 pt = mf != null && mf.sharedMesh != null ? r.transform.TransformPoint(mf.sharedMesh.bounds.center) : r.transform.position;
                Sample(pt, r.gameObject.activeInHierarchy && r.enabled);
            }
            if (activeCount > 0) return activeDiff < 0f;
            return anyCount > 0 && anyDiff < 0f;
        }

        // A mesh remembered by the item's definition (as Throwing matches stacks), its parent, its name and its place
        // among its siblings (an item can have several helper spheres, one per wrist; the mine has several "Sphere").
        private static string StrayKey(Holdable held, Renderer r)
        {
            string item = held.name;
            try { if (held is Weapon w && w.weaponDefinition != null) item = w.weaponDefinition.name; } catch { }
            return $"{item}/{(r.transform.parent != null ? r.transform.parent.name : "")}/{r.name}:{r.transform.GetSiblingIndex()}";
        }

        private string StrayList() => string.Join(", ", strays.ConvertAll(r => r != null ? r.name : "?"));

        private Watch StartWatch(Renderer r, string key)
        {
            var w = new Watch { R = r, Key = key, Since = Time.frameCount };
            Transform anchor = r.transform;
            if (r is SkinnedMeshRenderer s)
            {
                w.Offscreen = s.updateWhenOffscreen;
                s.updateWhenOffscreen = true;
                w.Bones = s.bones;
                if (s.rootBone != null) anchor = s.rootBone;
            }
            else
            {
                var f = r.GetComponent<MeshFilter>();
                w.Mesh = f != null ? f.sharedMesh : null;
            }
            if (dualPistols)
                w.OnWrist = (itemLeft?.Wrist != null && anchor.IsChildOf(itemLeft.Wrist))
                         || (itemRight?.Wrist != null && anchor.IsChildOf(itemRight.Wrist));
            else
            {
                Transform wrist = HoldingWrist();
                w.OnWrist = wrist != null && anchor.IsChildOf(wrist);
            }
            watched.Add(w);
            return w;
        }

        // Where a mesh is this frame from transforms alone, drawn or not (rendered off, a skinned mesh may not be
        // skinned, and its own bounds then stay where it was last drawn, or are its whole rig's box): a skinned mesh by
        // the box of all its bones, which takes in every bone it may follow (so it is never found far while a part of
        // it is near), any other by its mesh's box. False when there is nothing to tell.
        private static bool Posed(Watch w, out Bounds b)
        {
            b = default;
            bool any = false;
            if (w.Bones != null)
            {
                foreach (var t in w.Bones)
                {
                    if (t == null) continue;
                    if (any) b.Encapsulate(t.position);
                    else { b = new Bounds(t.position, Vector3.zero); any = true; }
                }
                return any;
            }
            if (w.Mesh == null) return false;
            b = BoxIn(w.R.transform.localToWorldMatrix, w.Mesh.bounds);
            return true;
        }

        // Meshes away from the hand. The game animates some of an item's meshes on bones of their own, apart from the
        // hand that holds it (the throwing knives: ThrowingKnife2 in the hand, ThrowingKnife1 and the throw's smear on
        // bones of their own). Once the item is turned and scaled to put its glove in the real hand, such a mesh can
        // land anywhere, even right in front of an eye (throw test: a big grey blade over the left eye only; headset:
        // a stray knife at the top right of the view). So after the item comes, each mesh is judged where it is drawn
        // until it has been at home for a while, and hidden while the item is held if it stays away for several frames
        // in a row:
        // - an item in the palm (a throwable) is what touches the palm, and what touches that (a bottle's rag and its
        //   flame), and so on; anything else floats on its own and goes (the other glove is hidden anyway). Judged only
        //   with the hand open and the item at rest for a few frames (a charge pulls a pin away with the other hand; a
        //   new stack comes mid-animation), and only with something real in the palm (not a helper sphere on the
        //   wrist): then hiding never leaves the hand empty. Remembered for the next stacks and sessions, except a mesh
        //   once kept with the hand (kept wins). If the palm stays empty at rest, the remembered ones are judged again.
        //   Until a mesh is judged for the first time ever, it is hidden for now when it is far (HideForNow);
        // - any other item (a gun, a blade's leftovers) loses only a mesh near the eyes, beyond the hand's reach and
        //   behind it (where the flat game's camera was; a rifle held up beside the face keeps its front sight), away
        //   longer, and for this time only: it depends on how the item is held. Not judged during a reload, whose
        //   animation moves parts about and brings such a mesh to the gun (TendSpares shows it then).
        // Judged once a frame, only with the item in the tracked hand.
        private void FindStrays(Holdable held, bool placed)
        {
            int frame = Time.frameCount;
            Transform hand = HoldingWrist();
            bool inPalm = held is ThrowableWeapon && !freeHandItem && blade == null;
            if (inPalm && hand != null) HideForNow(held, hand.position);
            if ((watched.Count > 0 || remembered.Count > 0 && !handFound) && frame != judgedFrame)
            {
                judgedFrame = frame;
                bool calm = hand != null && placed && (inPalm ? Throwing.HandAtRest : !Reloading(held));
                calmRun = calm ? calmRun + 1 : 0;
                Judge(held, calm ? hand.position : Vector3.zero, inPalm, calm && calmRun >= CalmFrames, frame);
            }
            // Again each frame: the throw's empty hand (Throwing) shows the item's meshes back when the next one is in.
            foreach (var r in strays) if (r != null) Hidden.Add(r);
        }

        // A throwable's mesh never judged before (a fresh install, "handstrays clear", a new item): until it is, it is
        // hidden for now when it is far from the holding wrist or near the eyes, every time the item is placed, from
        // the first frame it is drawn: also with the inventory or another menu open (the item is placed then too, but
        // never judged), and while the draw animation brings the palm item in. Headset test: the first kunai of a
        // session showed its second knife above the head until judged. Not remembered: shown again as soon as it comes
        // near the palm, joins the hand group or is kept, so the palm item never stays hidden; what the holding glove's
        // wrist carries is never hidden.
        // Where it is comes from transforms (Posed), not from its bounds: hidden by rendering it off (the game turns its
        // renderers on and off itself), a skinned mesh may not be skinned, and its bounds then say nothing.
        private void HideForNow(Holdable held, Vector3 wrist)
        {
            float k = TargetLength / HumanHand, palm = PalmReach * k, reach = ChainReach * k;
            Vector3 eyes = VR.HeadRig.HeadWorldPosition;
            List<string> hid = null;
            foreach (var w in watched)
            {
                Renderer r = w.R;
                if (r == null) continue;
                if (w.Done || w.Home || w.OnWrist || KeptNames.Contains(w.Key) || !Posed(w, out Bounds b)) { EndForNow(w); continue; }
                float fromHand = Mathf.Sqrt(b.SqrDistance(wrist)), fromEyes = Mathf.Sqrt(b.SqrDistance(eyes));
                if (fromHand <= palm || fromHand <= reach && fromEyes >= NearEyes) { EndForNow(w); continue; }
                w.ForNow = true;
                if (!r.forceRenderingOff) r.forceRenderingOff = true;
                if (w.Logged) continue;
                w.Logged = true;
                if (hid == null) hid = new List<string>();
                hid.Add($"{r.name} {fromHand:0.00} m from the hand, {fromEyes:0.00} m from the eyes");
            }
            if (hid != null) Plugin.Log.LogInfo($"[hands] {held.name}: hidden for now, never judged: {string.Join("; ", hid)}.");
        }

        // No longer hidden for now: shown (kept, in the hand group, near the palm), or hidden for good as a stray. Its
        // own bounds are trusted again only once it has been drawn a few frames (Judge).
        private static void EndForNow(Watch w)
        {
            if (!w.ForNow) return;
            w.ForNow = false;
            w.Since = Time.frameCount;
            if (w.R != null) w.R.forceRenderingOff = false;
        }

        private void Judge(Holdable held, Vector3 wrist, bool inPalm, bool calm, int frame)
        {
            float k = TargetLength / HumanHand; // the item is scaled with the hands
            foreach (var w in watched)
            {
                // Bounds are current once the mesh has been drawn a few frames (a hidden or new one keeps where it was
                // last drawn, maybe far away); bounds over a metre are still the rig's box, which says nothing. One
                // hidden for now is judged where its transforms put it (Posed), as it was hidden.
                w.Ok = w.InHand = w.Seed = false;
                Renderer r = w.R;
                if (r == null) continue;
                if (!r.enabled || !r.gameObject.activeInHierarchy || Hidden.Contains(r)) { w.Since = frame; continue; }
                if (!calm || frame - w.Since < 3) continue;
                if (w.ForNow) { w.Ok = Posed(w, out w.B); continue; }
                w.B = r.bounds;
                w.Ok = w.B.extents.sqrMagnitude <= 1f;
            }
            if (!calm) return;

            bool anyInHand = false;
            if (inPalm)
            {
                // In the hand: what touches the palm (at any size: a bottle carries its rag), then what touches that, near
                // the hand and through small meshes only beyond the palm.
                float seed = PalmReach * k, reach = ChainReach * k, link = LinkSize * k;
                foreach (var w in watched)
                    if (w.Ok && w.B.SqrDistance(wrist) <= seed * seed)
                    {
                        w.InHand = w.Seed = true;
                        if (w.B.size.sqrMagnitude >= MinSeed * MinSeed) anyInHand = true; // something real in the palm
                    }
                for (bool grew = anyInHand; grew;)
                {
                    grew = false;
                    foreach (var a in watched)
                    {
                        if (!a.Ok || a.InHand || a.B.SqrDistance(wrist) > reach * reach) continue;
                        Bounds near = a.B;
                        near.Expand(2f * Touching * k);
                        foreach (var b in watched)
                            if (b.InHand && (b.Seed || b.B.size.magnitude <= link) && near.Intersects(b.B)) { a.InHand = grew = true; break; }
                    }
                }
                if (!anyInHand)
                {
                    // Nothing real in the palm: the item is still moving, so the frame is not judged. Still empty after a
                    // while at rest: what the hand holds may have been remembered as a stray by mistake.
                    if (++emptyRun >= ReleaseFrames && !handFound && remembered.Count > 0) Release(held);
                    return;
                }
                emptyRun = 0;
                handFound = true;
            }

            Vector3 eyes = VR.HeadRig.HeadWorldPosition;
            Vector3 fwd = held is Weapon wp ? VisibleForward(wp) : held.transform.forward;
            List<string> kept = null;
            bool changed = false; // the remembered lists, saved for the next sessions
            foreach (var w in watched)
            {
                if (w.Done || w.R == null) continue;
                // Not drawn at rest all that time (an inactive part, a box that says nothing): left as it is.
                if (!w.Ok) { if (++w.Seen >= KeepFrames) { w.Done = true; EndForNow(w); } continue; }
                if (w.InHand) { w.Home = true; EndForNow(w); }
                Renderer r = w.R;
                float fromHand = Mathf.Sqrt(w.B.SqrDistance(wrist)), fromEyes = Mathf.Sqrt(w.B.SqrDistance(eyes));
                // A mesh the holding glove's wrist carries is in the hand whatever its box says (the palm knife
                // was once judged away mid-animation at 0.25 m): never a stray. For dual pistols, check against the
                // nearest of the two wrists (and its pistol's forward) so left pistol parts are never hidden as strays.
                Vector3 checkWrist = wrist, checkFwd = fwd;
                float checkDist = fromHand;
                if (dualPistols && !inPalm && itemLeft?.Wrist != null && itemRight?.Wrist != null && held is StarAndWitness sw)
                {
                    float dl = Mathf.Sqrt(w.B.SqrDistance(itemLeft.Wrist.position));
                    float dr = Mathf.Sqrt(w.B.SqrDistance(itemRight.Wrist.position));
                    if (dl < dr)
                    {
                        checkDist = dl;
                        checkWrist = itemLeft.Wrist.position;
                        checkFwd = DualAimFrame(sw, WeaponSide.Left) * Vector3.forward;
                    }
                    else
                    {
                        checkDist = dr;
                        checkWrist = itemRight.Wrist.position;
                        checkFwd = DualAimFrame(sw, WeaponSide.Right) * Vector3.forward;
                    }
                }
                // The Mowlock's cord handle is pulled away from the gun by the free hand (MowlockHands): never a stray.
                bool away = w.OnWrist || MowlockHands.IsHandle(r) ? false
                          : inPalm ? !w.InHand && !KeptNames.Contains(w.Key)
                          : checkDist > StrayReach * k && fromEyes < NearEyes && Vector3.Dot(w.B.center - checkWrist, checkFwd) < 0f;
                w.Hits = away ? w.Hits + 1 : 0;
                if (away) w.Away++;
                w.Seen++;
                if (w.Hits >= (inPalm ? StrayFrames : 3 * StrayFrames))
                {
                    w.Done = true;
                    EndForNow(w); // hidden for good from now on (strays, in the hidden set before it is drawn)
                    strays.Add(r);
                    if (inPalm) changed |= StrayNames.Add(w.Key);
                    else { Anchor(w); sparesMarked = false; } // a gun's spare round or magazine: a reload may show it
                    Plugin.Log.LogInfo($"[hands] {held.name}: {r.name} hidden, {(inPalm ? "not in the hand" : "in front of the eyes")}: drawn {fromHand:0.00} m " +
                                       $"from the hand that holds the item, {fromEyes:0.00} m from the eyes ({r.GetType().Name} at {Dev.DevCommands.PathOf(r.transform)}).");
                }
                // Kept only if it was hardly ever away: one that keeps coming and going stays watched (kept is for good).
                else if (w.Seen >= KeepFrames && w.Hits == 0 && w.Away * 10 <= w.Seen)
                {
                    w.Done = true;
                    EndForNow(w);
                    if (inPalm) { changed |= KeptNames.Add(w.Key); changed |= StrayNames.Remove(w.Key); }
                    if (kept == null) kept = new List<string>();
                    kept.Add($"{r.name} {fromHand:0.00} m");
                }
            }
            if (kept != null) Plugin.Log.LogInfo($"[hands] {held.name}: kept with the hand (distance from its wrist): {string.Join(", ", kept)}.");
            if (changed) SaveStrays();
            if (!watched.TrueForAll(w => w.Done || w.R == null)) return;
            if (heldGun) MarkSpares(held);
            StopWatching();
        }

        // The remembered strays judged anew (the palm stayed empty at rest without them): hidden for now meanwhile, so
        // only the one that belongs in the palm comes back into view.
        private void Release(Holdable held)
        {
            Plugin.Log.LogInfo($"[hands] {held.name}: the palm stays empty at rest, judged again: {string.Join(", ", remembered.ConvertAll(r => r != null ? r.name : "?"))}.");
            foreach (var r in remembered)
            {
                if (r == null) continue;
                strays.Remove(r);
                Hidden.Remove(r);
                string key = StrayKey(held, r);
                StrayNames.Remove(key);
                StartWatch(r, key).ForNow = true;
                r.forceRenderingOff = true;
            }
            remembered.Clear();
            emptyRun = 0;
            SaveStrays();
        }

        // Nothing left to judge, or the item goes: the skinned meshes back to the game's own setting, nothing left
        // hidden for now.
        private void StopWatching()
        {
            foreach (var w in watched)
            {
                EndForNow(w);
                if (w.R is SkinnedMeshRenderer s && s != null) s.updateWhenOffscreen = w.Offscreen;
            }
            watched.Clear();
        }

        /// <summary>The wrist of the hand that holds the item where it is seen: the item's glove, or the own weapon hand
        /// for a drawn blade; null if that glove is not whole.</summary>
        private Transform HoldingWrist()
        {
            // GameAnimation: the item's own glove moves with the item (on the head during the attack), hidden or not.
            Glove g = blade != null && !animMeleeNow ? (own == null ? null : VRConfig.LeftHanded ? own.Left : own.Right)
                    : freeHandItem || gripLeft ? itemLeft : itemRight;
            return g != null && g.Complete ? g.Wrist : null;
        }

        private void ScaleRoot(Transform root, bool mirror)
        {
            Vector3 want = new Vector3(mirror ? -itemScale : itemScale, itemScale, itemScale);
            if (root.localScale != want) root.localScale = want;
        }

        private bool PlaceItem(Transform root, Holdable held, bool lh)
        {
            bool mirror = blade == null && gripLeft != lh;
            ScaleRoot(root, mirror);
            Glove grip = gripLeft ? itemLeft : itemRight;
            if (!Controller(lh, out Vector3 cPos, out Quaternion cRot)) return false;

            // Point the item along the aim: turn the whole root so the item's aim frame as drawn (AimFrame: its forward,
            // or its sight line when aimed) matches it. A gun is steered by both hands when both hold it (TwoHand), drawn
            // toward a charmer (CharmPull) and lifted by its recoil (GunRecoil).
            Quaternion hand = cRot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f);
            Quaternion aim = held is Weapon ? GunRecoil.Lift(CharmPull.Pull(TwoHand.Steer(hand, cPos), cPos)) : hand;
            HandAim = hand;
            AimOffHand = Vector3.Angle(hand * Vector3.forward, aim * Vector3.forward);
            Quaternion turn = aim * Quaternion.Inverse(AimFrame(held));
            root.rotation = turn * root.rotation;

            // The holding glove's wrist on the player's wrist.
            if (grip.Complete && HandTarget(lh, TargetLength, out Vector3 wrist, out _, out _))
                root.position += wrist - grip.Wrist.position;
            else
                root.position += cPos - held.transform.position;
            return true;
        }

        // Places dual pistols (StarAndWitness / HellnBack): right pistol in the right hand by moving weaponsRoot,
        // then left pistol's bones rigidly around Wrist.L into the left hand. Idempotent across LateUpdate and onBeforeRender.
        private bool PlaceDual(Transform root, Holdable held)
        {
            ScaleRoot(root, false);
            var sw = (StarAndWitness)held;
            if (!Controller(false, out Vector3 rcPos, out Quaternion rcRot)) return false;

            Quaternion rHand = rcRot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f);
            Quaternion rAim = GunRecoil.Lift(CharmPull.Pull(rHand, rcPos));
            if (sw.barrelRight != null)
            {
                Quaternion rCur = DualAimFrame(sw, WeaponSide.Right);
                root.rotation = (rAim * Quaternion.Inverse(rCur)) * root.rotation;
            }
            if (itemRight.Complete && HandTarget(false, TargetLength, out Vector3 rWrist, out _, out _))
                root.position += rWrist - itemRight.Wrist.position;
            else
                root.position += rcPos - (sw.barrelRight != null ? sw.barrelRight.position : held.transform.position);

            bool hasLeft = Controller(true, out Vector3 lcPos, out Quaternion lcRot);
            Quaternion lHand = hasLeft ? lcRot * Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f) : rHand;
            Quaternion lAim = hasLeft ? GunRecoil.LiftLeft(CharmPull.Pull(lHand, lcPos)) : rAim;
            if (hasLeft && sw.barrelLeft != null && itemLeft.Complete && leftBones.Count > 0)
            {
                Quaternion lCur = DualAimFrame(sw, WeaponSide.Left);
                Quaternion lTurn = lAim * Quaternion.Inverse(lCur);
                Vector3 pivot = itemLeft.Wrist.position;
                Vector3 lTarget = HandTarget(true, TargetLength, out Vector3 lWrist, out _, out _) ? lWrist : lcPos;
                for (int i = 0; i < leftBones.Count; i++)
                {
                    Transform b = leftBones[i];
                    if (b == null) continue;
                    b.SetPositionAndRotation(lTarget + lTurn * (b.position - pivot), lTurn * b.rotation);
                }
            }

            bool activeLeft = DualSide == WeaponSide.Left && hasLeft;
            HandAim = activeLeft ? lHand : rHand;
            AimOffHand = Vector3.Angle(HandAim * Vector3.forward, (activeLeft ? lAim : rAim) * Vector3.forward);
            return true;
        }

        // A throwable (grenade, knife, dynamite...) is held, not aimed: the item's glove takes the player's hand frame
        // (wrist on the wrist, knuckles and back of the hand matched), so the item sits in the real palm whatever the
        // game's animation does with the arm (its charge pulls the arm back over the shoulder), and is thrown from
        // there (Throwing).
        private bool PlaceInPalm(Transform root, Holdable held, bool lh)
        {
            Glove grip = gripLeft ? itemLeft : itemRight;
            if (grip == null || !grip.Complete) return PlaceItem(root, held, lh);
            ScaleRoot(root, gripLeft != lh);
            if (!HandTarget(lh, TargetLength, out Vector3 wrist, out Vector3 f, out Vector3 n)) return false;
            if (!grip.Frame(lh, out Vector3 cf, out _, out Vector3 cn, out _)) return false;
            Quaternion turn = Quaternion.LookRotation(n, f) * Quaternion.Inverse(Quaternion.LookRotation(cn, cf));
            root.rotation = turn * root.rotation;
            root.position += wrist - grip.Wrist.position;
            return true;
        }

        // The blade in the own weapon hand, like every weapon (the game holds its quick-melee wakizashi in the left
        // hand, but only one item is ever out: the gun is put away meanwhile). Held like a VR sword: the hilt in the
        // palm, the blade out of the thumb side, leaning forward. FreeSwing (default): no canned swing: the player
        // swings, and a real swing of the blade is what hits (BladeHits) and strikes (VirtualGamepad).
        private void PlaceBlade(bool lh)
        {
            bool left = lh;
            Glove g = left ? own.Left : own.Right;
            if (!g.Frame(left, out Vector3 f, out Vector3 s, out Vector3 n, out float L)) return;
            // Carried by the own glove, not the item's animated one, which played the swing in front of the camera
            // (third headset test: strikes went ahead, not where the hand swung). The hits follow this blade's path
            // (BladeHits), not the game's animation window.
            if (blade.parent != g.Wrist) blade.SetParent(g.Wrist, true);
            Vector3 palm = g.Wrist.position + f * (0.5f * L) - n * (0.16f * L);
            Vector3 along = (s * 0.85f + f * 0.5f).normalized;
            Quaternion rot = Quaternion.LookRotation(n, along); // the blade's length is its local Y
            float unit = Mathf.Abs(blade.lossyScale.y);
            blade.SetPositionAndRotation(palm - along * (0.08f * unit), rot);
        }

        // A melee weapon whose blade is on no wrist: its bone, if known. It is the blade only in FreeSwing: in
        // GameAnimation the item's glove holds the weapon.
        private void FindBoneBlade(Weapon w)
        {
            var known = BoneBlade.Of(w.name);
            heldBone = known?.Find(w.transform);
            if (heldBone == null)
            {
                if (NoBlade.Add(w.name))
                    Plugin.Log.LogInfo($"[melee] {w.name}: {(known == null ? "not a melee weapon the mod knows" : "its bone " + known.Bone + " not found")}: " +
                                       "in FreeSwing it is held by the game's glove and its hits stay the game's own.");
                return;
            }
            if (MeleeAnim.On(w)) return;
            boneBlade = known;
            blade = heldBone;
            bladeHome = null;
            freeHandItem = false; // in the weapon hand, whichever glove the game gives it
        }

        // The weapon hand as last tracked, in the body's frame, and which hand it was (PlaceBoneBlade).
        private Vector3 seenWrist, seenF, seenN;
        private bool handSeen, seenLeft;
        private bool boneInHand; // the bone blade was put in the tracked hand this frame (BladeInHand)

        // A bone blade in the own weapon hand, as PlaceBlade holds the wakizashi. The bone stays in its item (the game's
        // animator moves it, the meshes follow a whole skeleton): the item is turned and moved so that the bone lands in
        // the hand, whatever the game's attack animation does with it. From the hand's target, where the own glove is
        // placed right after. A hand no longer tracked keeps its last place on the body: left alone, the item would play
        // the attack ahead of the eyes. False then: BladeHits follows no swing meanwhile.
        private bool PlaceBoneBlade(Transform root, bool lh)
        {
            Quaternion body = VR.HeadRig.AnchorYaw;
            bool tracked = HandTarget(lh, TargetLength, out Vector3 wrist, out Vector3 f, out Vector3 n);
            if (tracked)
            {
                Quaternion inv = Quaternion.Inverse(body);
                seenWrist = inv * (wrist - VR.HeadRig.AnchorPosition); seenF = inv * f; seenN = inv * n;
                handSeen = true;
                seenLeft = lh;
            }
            else if (handSeen && seenLeft == lh) { wrist = VR.HeadRig.AnchorPosition + body * seenWrist; f = body * seenF; n = body * seenN; }
            else return false;
            Vector3 s = Vector3.Cross(n, f) * (lh ? 1f : -1f);
            Vector3 palm = wrist + f * (0.5f * TargetLength) - n * (0.16f * TargetLength);
            Quaternion rot = Quaternion.LookRotation(s * 0.85f + f * 0.5f, f * 0.85f - s * 0.5f)
                           * Quaternion.Inverse(Quaternion.LookRotation(boneBlade.Along, boneBlade.Edge));
            root.rotation = rot * Quaternion.Inverse(blade.rotation) * root.rotation;
            root.position += palm - blade.TransformPoint(boneBlade.Local(boneBlade.Grip));
            return tracked;
        }

        /// <summary>The drawn blade's line when the game gives none: its ends in the blade's local units, how far past the
        /// tip it reaches (m) and its radius. False for a blade that is not in the table (BoneBlade).</summary>
        internal static bool BladeLine(Transform of, out Vector3 root, out Vector3 tip, out float extension, out float radius)
        {
            root = tip = Vector3.zero;
            extension = radius = 0f;
            var b = BladeOut && Instance.blade == of ? Instance.boneBlade : null;
            if (b == null) return false;
            root = b.Local(b.Root);
            tip = b.Local(b.Tip);
            extension = Mathf.Max(0f, b.Reach - Vector3.Distance(of.TransformPoint(b.Local(b.Grip)), of.TransformPoint(tip)));
            radius = b.Radius;
            return true;
        }

        // "MeleeMode = GameAnimation" (MeleeAnim). The whole item is placed, the blade left to its glove and the game's
        // animation (whatever carries it: the wakizashi's mesh on the glove's wrist, the katana's elsewhere): at rest in
        // the player's hand (a blade found on a wrist: drawn exactly as in FreeSwing, the own glove holding it; else the
        // item's glove in the hand, as a held throwable); while the game's attack plays, where the flat game has it, on
        // the eyes facing where the head looks; blended between the two (MeleeAnim.Weight). Never mirrored: the game's
        // overlap scales its box by the item's scale (a negative one misses), and the attack plays as flat (the
        // wakizashi from the game's left hand). The game's colliders move with it: its own hits see the swing as drawn.
        private bool PlaceAnimatedMelee(Transform root, Holdable held, Glove grip, bool lh)
        {
            ScaleRoot(root, false);
            PlaceAnimatedRoot(root);
            Vector3 headPos = root.position;
            Quaternion headRot = root.rotation;
            Transform tip = meleeTip != null ? meleeTip : blade != null ? blade : grip.Wrist;
            MeleeAnim.Step(held as Weapon, tip.position);
            float w = MeleeAnim.Weight;
            if (w >= 1f) return true;
            if (!HandTarget(lh, TargetLength, out Vector3 wrist, out Vector3 f, out Vector3 n)) return true; // no hand: on the head
            if (blade != null)
            {
                // The blade where PlaceBlade draws it in the own hand (from the hand's target: the own glove is placed
                // after the item), the item turned and moved with it.
                Vector3 s = Vector3.Cross(n, f) * (lh ? 1f : -1f);
                Vector3 palm = wrist + f * (0.5f * TargetLength) - n * (0.16f * TargetLength);
                Vector3 along = (s * 0.85f + f * 0.5f).normalized;
                Quaternion rot = Quaternion.LookRotation(n, along);
                root.rotation = rot * Quaternion.Inverse(blade.rotation) * root.rotation;
                root.position += palm - along * (0.08f * Mathf.Abs(blade.lossyScale.y)) - blade.position;
            }
            else
            {
                if (grip == null || !grip.Frame(gripLeft, out Vector3 cf, out _, out Vector3 cn, out _)) return true;
                Quaternion turn = Quaternion.LookRotation(n, f) * Quaternion.Inverse(Quaternion.LookRotation(cn, cf));
                root.rotation = turn * root.rotation;
                root.position += wrist - grip.Wrist.position;
            }
            if (w > 0f) root.SetPositionAndRotation(Vector3.Lerp(root.position, headPos, w), Quaternion.Slerp(root.rotation, headRot, w));
            return true;
        }

        // The item on the eyes (plus MeleeAnim.Offset), facing where the head looks, without its roll: where the flat
        // game has it, on its camera. Absolute: placing it twice a frame changes nothing.
        private void PlaceAnimatedRoot(Transform root)
        {
            Quaternion head = VR.HeadRig.HeadWorldRotation;
            Vector3 fwd = head * Vector3.forward;
            Quaternion want = Mathf.Abs(fwd.y) < 0.98f ? Quaternion.LookRotation(fwd, Vector3.up) : head;
            Transform item = cached.transform;
            root.rotation = want * Quaternion.Inverse(item.rotation) * root.rotation;
            root.position += VR.HeadRig.HeadWorldPosition + want * MeleeAnim.Offset - item.position;
        }

        // The blade back on its item's glove, as it came (the setting switched to GameAnimation with it in the hand).
        private void BladeHome()
        {
            blade.SetParent(bladeHome, false);
            blade.localPosition = bladeHomePos; blade.localRotation = bladeHomeRot; blade.localScale = bladeHomeScale;
        }

        private void GiveBladeBack()
        {
            if (boneBlade != null) { boneBlade = null; blade = null; return; } // it never left its item
            if (blade == null) return;
            if (bladeHome != null) BladeHome();
            else Destroy(blade.gameObject); // its item is gone
            blade = null; bladeHome = null;
        }

        // The amulet out: the game's own presentation (in front of the camera, swinging) kept, but in front of the body
        // rather than glued to the eyes: no pitch or roll, and the heading follows the head lazily.
        private void PlaceFloatingAmulet(Player p)
        {
            Transform root = p.weaponsRoot;
            ScaleRoot(root, false);
            float headYaw = VR.HeadRig.HeadWorldRotation.eulerAngles.y;
            float off = Mathf.DeltaAngle(amuletYaw, headYaw);
            if (Mathf.Abs(off) > 25f) amuletYaw += (off - Mathf.Sign(off) * 25f) * Mathf.Min(1f, Time.unscaledDeltaTime * 4f);
            Quaternion vc = Quaternion.Euler(0f, amuletYaw, 0f);
            // The item faces where the body faces (absolute, so calling this twice a frame changes nothing)...
            Matrix4x4 m = root.localToWorldMatrix;
            Vector3 fwd = m.MultiplyVector(root.InverseTransformDirection(cached.transform.forward)).normalized;
            Vector3 up = m.MultiplyVector(root.InverseTransformDirection(cached.transform.up)).normalized;
            Quaternion turn = Quaternion.LookRotation(vc * Vector3.forward, Vector3.up) * Quaternion.Inverse(Quaternion.LookRotation(fwd, up));
            root.rotation = turn * root.rotation;
            // ...and the amulet hangs 40 cm ahead, a little below the eyes, still swinging with the game's animation.
            Vector3 pivot = amuletPivot != null ? amuletPivot.position : cached.transform.position;
            root.position += VR.HeadRig.HeadWorldPosition + vc * new Vector3(0f, -0.14f, 0.4f) - pivot;
        }

        // The amulet in the free hand: the whole item turns and moves so its glove matches the player's hand.
        private bool PlaceFreeHandItem(Transform root, bool lh)
        {
            bool mirror = lh; // the game holds it in the left hand
            ScaleRoot(root, mirror);
            if (!HandTarget(!lh, TargetLength, out Vector3 wrist, out Vector3 f, out Vector3 n)) return false;
            if (!itemLeft.Frame(!lh, out Vector3 cf, out _, out Vector3 cn, out _)) return false;
            Quaternion turn = Quaternion.LookRotation(n, f) * Quaternion.Inverse(Quaternion.LookRotation(cn, cf));
            root.rotation = turn * root.rotation;
            root.position += wrist - itemLeft.Wrist.position;
            return true;
        }

        // ---- Controllers

        /// <summary>A controller's pose in the world (or the fake one in test runs).</summary>
        internal static bool ControllerPose(bool left, out Vector3 pos, out Quaternion rot) => Controller(left, out pos, out rot);

        private static bool Controller(bool left, out Vector3 pos, out Quaternion rot)
        {
            var h = left ? SteamVRInput.LeftHand : SteamVRInput.RightHand;
            if (h.Valid)
            {
                VR.HeadRig.TrackingToWorld(h.Position, h.Rotation, out pos, out rot);
                return true;
            }
            if (FakeHands)
            {
                FakePose(left, true, out pos, out rot);
                return true;
            }
            pos = Vector3.zero; rot = Quaternion.identity;
            return false;
        }

        // Test pose: hands in front of the chest, aiming ahead, moved by the test hooks above. tremor: with the fake hand
        // tremor (TwoHand), else steady (the free hand held on the gun's front follows the steady weapon hand).
        private static void FakePose(bool left, bool tremor, out Vector3 pos, out Quaternion rot)
        {
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            pos = VR.HeadRig.HeadWorldPosition + yaw * (new Vector3(left ? -0.2f : 0.2f, -0.3f, 0.35f) + (left ? Vector3.zero : FakeRightOffset));
            rot = yaw * Quaternion.Euler(-VRConfig.GripPitch.Value, 0f, 0f);
            if (!left) rot = yaw * Quaternion.Euler(-FakeAim.y, FakeAim.x, 0f) * Quaternion.Euler(-VRConfig.GripPitch.Value, 0f, 0f);
            if (left && FakeLeftPos.HasValue)
            {
                pos = VR.HeadRig.HeadWorldPosition + yaw * FakeLeftPos.Value;
                rot = yaw * Quaternion.Euler(FakeLeftEuler);
            }
            if (left && FakeShow)
            {
                // The free hand 50 cm ahead, its back toward the eyes, fingers up and to the right; with the guessed
                // hand frame, the controller pose that gives it.
                pos = VR.HeadRig.HeadWorldPosition + yaw * new Vector3(-0.02f, 0.02f, 0.5f);
                Vector3 nDes = (VR.HeadRig.HeadWorldPosition - pos).normalized;
                Vector3 fDes = Vector3.ProjectOnPlane(yaw * new Vector3(0.6f, 1f, 0f), nDes).normalized;
                Vector3 fLocal = Quaternion.Euler(VRConfig.GripPitch.Value, 0f, 0f) * Vector3.forward;
                rot = Quaternion.LookRotation(nDes, fDes) * Quaternion.Inverse(Quaternion.LookRotation(Vector3.left, fLocal));
            }
            if (!left && FakeGunSide)
            {
                // Aiming to the left, in front of the chest: the gun's left side faces the eyes.
                pos = VR.HeadRig.HeadWorldPosition + yaw * new Vector3(0.12f, -0.2f, 0.32f);
                rot = yaw * Quaternion.Euler(-VRConfig.GripPitch.Value, -90f, 0f);
            }
            if (left == VRConfig.LeftHanded && FakeAimWorld.HasValue && FakeAimWorld.Value.sqrMagnitude > 1e-6f)
                rot = Quaternion.LookRotation(FakeAimWorld.Value, Vector3.up) * Quaternion.Euler(-VRConfig.GripPitch.Value, 0f, 0f);
            if (left == VRConfig.LeftHanded)
            {
                pos += yaw * FakeWeaponMove;
                rot = yaw * Quaternion.Euler(FakeWeaponFlick, 0f, 0f) * Quaternion.Inverse(yaw) * rot;
            }
            else if (FakeSupportLocal.HasValue)
            {
                // Both hands on the gun: the free hand stays on its front wherever the weapon hand goes.
                FakePose(!left, false, out Vector3 wp, out Quaternion wr);
                pos = wp + wr * FakeSupportLocal.Value;
                rot = wr;
            }
            if (tremor && TwoHand.FakeTremor > 0f) Tremor(left, yaw, ref pos, ref rot);
        }

        // Test hook: hand tremor, smooth noise of about 8 Hz, its own for each hand: both hands move by up to 1.5 mm a
        // degree, the weapon hand also turns by up to the given degrees (a wrist shakes in angle; two hands far apart on
        // a gun turn it only by their small moves).
        private static void Tremor(bool left, Quaternion yaw, ref Vector3 pos, ref Quaternion rot)
        {
            float a = TwoHand.FakeTremor, t = Time.unscaledTime * 8f, s = left ? 17.3f : 3.1f;
            float x = (Mathf.PerlinNoise(t, s) - 0.5f) * 2f, y = (Mathf.PerlinNoise(s, t) - 0.5f) * 2f, z = (Mathf.PerlinNoise(t + 5.7f, s + 2.3f) - 0.5f) * 2f;
            pos += yaw * new Vector3(x, y, z) * (0.0015f * a);
            if (left == VRConfig.LeftHanded) rot = rot * Quaternion.Euler(y * a, x * a, z * a * 0.5f);
        }

        private string Info()
        {
            string ownInfo = own == null ? "no own hands" : $"own hands {own.Length:0.000} m";
            if (cached == null) return $"nothing held; {ownInfo}";
            return $"held {cached.name} ({(dualPistols ? "dual pistols, left + right gloves" : freeHandItem ? "free hand" : gripLeft ? "left glove, mirrored" : "right glove")}, scale {itemScale:0.00}), " +
                   $"gun fwd {cached.transform.forward:F2}, head {VR.HeadRig.HeadWorldPosition:F2}; {ownInfo}" +
                   $"; {watched.FindAll(w => !w.Done).Count} mesh(es) still watched, hidden away from the hand: {(strays.Count > 0 ? StrayList() : "none")}" +
                   $", hidden for now: {string.Join(", ", watched.FindAll(w => w.ForNow).ConvertAll(w => w.R != null ? w.R.name : "?"))}";
        }
    }
}
