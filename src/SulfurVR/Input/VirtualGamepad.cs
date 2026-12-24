using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace SulfurVR.Input
{
    // The VR controllers drive the game as a gamepad that only exists inside Unity's Input System: SULFUR binds every
    // gameplay and menu action to generic <Gamepad> controls, so its own bindings, prompts and menu navigation work.
    //
    // Each real button presses the same button of this gamepad (PS VR2 names; Xbox letters on the other controllers):
    // fire R2 (with a throwable: the hand closes on it, and letting go throws it, see Hands.Throwing), aim L2,
    // interact and reload Cross [South], jump Circle [East], inventory Square [West], throw away in
    // the inventory Triangle [North], blade R1 [right shoulder], amulet L1 [left shoulder], pause Options [Start],
    // sprint L3, crouch R3 (or crouch for real). VRBindings moves the game's actions onto these buttons in VR.
    // The weapon hand's stick turns the body (snap or smooth), pushed up opens the weapon rosary and pushed down swaps
    // back to the previous weapon (Hands.QuickSwap); the game's Look stays at zero, so nothing else rotates the view.
    // Menus: Cross confirms, Circle goes back, the triggers only click with the laser.
    internal sealed class VirtualGamepad : MonoBehaviour
    {
        public static Gamepad Pad { get; private set; }
        private static float rumbleLow, rumbleHigh;

        private int fedFrame = -1;
        private Vector2 turnIn;
        private bool dashboard;
        private bool snapArmed = true;
        private bool leftLatched, rightLatched; // triggers held off after a menu until let go
        private static bool dualDownL, dualDownR; // hysteresis state for dual-pistol triggers
        private static bool gripLatchedL, gripLatchedR; // the grips too
        /// <summary>The weapon hand's stick (the turning one), this frame.</summary>
        public static Vector2 WeaponStick { get; private set; }

        // Test hooks (the null headset has no controllers).
        private static float simUntil; private static Vector2 simMove, simTurn; private static float simFire; private static string simButton;
        private static float simAimUntil;

        public static void Patch(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(Gamepad), nameof(Gamepad.SetMotorSpeeds)),
                prefix: new HarmonyMethod(typeof(VirtualGamepad), nameof(CatchRumble)));
        }

        // The game's rumble (GamepadRumble) goes to Gamepad.current, which is this pad: send it to the controllers.
        private static bool CatchRumble(Gamepad __instance, float lowFrequency, float highFrequency)
        {
            if (__instance != Pad) return true;
            rumbleLow = lowFrequency; rumbleHigh = highFrequency;
            return false;
        }

        private void Awake()
        {
            ButtonIcons.Detect();
            // Named as a DualSense with a PS VR2, so the game shows PlayStation button icons (see ButtonIcons).
            Pad = InputSystem.AddDevice<Gamepad>(ButtonIcons.PlayStation ? "SulfurVR DualSense" : "SulfurVR Gamepad");
            InputSystem.onBeforeUpdate += Feed;
            Dev.DevCommands.Register("vrpress", a => { ResetSim(); simButton = a[0]; simUntil = Time.unscaledTime + (a.Length > 1 ? float.Parse(a[1]) : 0.2f); return "pressing " + a[0]; });
            Dev.DevCommands.Register("vrmove", a => { ResetSim(); simMove = new Vector2(float.Parse(a[0]), float.Parse(a[1])); simUntil = Time.unscaledTime + float.Parse(a[2]); return "moving"; });
            Dev.DevCommands.Register("vrfire", a => { ResetSim(); simFire = 1f; simUntil = Time.unscaledTime + float.Parse(a[0]); return "firing"; });
            // vraim <seconds>: the free trigger (the game's aim) held that long, alongside the other test hooks.
            Dev.DevCommands.Register("vraim", a => { simAimUntil = Time.unscaledTime + (a.Length > 0 ? float.Parse(a[0]) : 1f); return "aiming"; });
            Dev.DevCommands.Register("vrstick", a => { ResetSim(); simTurn = new Vector2(float.Parse(a[0]), float.Parse(a[1])); simUntil = Time.unscaledTime + float.Parse(a[2]); return "turning stick " + simTurn; });
            Plugin.Log.LogInfo("Virtual gamepad added for the VR controllers.");
        }

        private static void ResetSim() { simMove = Vector2.zero; simTurn = Vector2.zero; simFire = 0f; simButton = null; }

        /// <summary>Test hook: the fire trigger held for that long (0 lets it go now).</summary>
        internal static void HoldFire(float seconds)
        {
            ResetSim();
            simFire = seconds > 0f ? 1f : 0f;
            simUntil = seconds > 0f ? Time.unscaledTime + seconds : 0f;
        }

        /// <summary>Test hook: the move stick held for that long, with a button or none (0 lets both go now).</summary>
        internal static void HoldMove(Vector2 stick, string button, float seconds)
        {
            ResetSim();
            simMove = seconds > 0f ? stick : Vector2.zero;
            simButton = seconds > 0f ? button : null;
            simUntil = seconds > 0f ? Time.unscaledTime + seconds : 0f;
        }

        /// <summary>Test hook: the heading of the hand holding the move stick, from the body's yaw (null: the real hand).</summary>
        internal static float? TestHandOff;

        private void OnDestroy()
        {
            InputSystem.onBeforeUpdate -= Feed;
            if (Pad != null) InputSystem.RemoveDevice(Pad);
        }

        private static bool UiMode()
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.PlayerScript == null) return true; // main menu
            var s = gm.gameState;
            return s == GameState.Paused || s == GameState.Inventory || s == GameState.Dialog || s == GameState.Loading;
        }

        private void Feed()
        {
            if (fedFrame == Time.frameCount || Pad == null) return; // once per frame (fixed and dynamic updates share it)
            fedFrame = Time.frameCount;
            SteamVRInput.Update();
            // Hooks of other parts: a failure there must never freeze the pad (the game would keep the last buttons).
            try { Dev.SessionReplay.Apply(); } // test runs: a recorded session's hands
            catch (System.Exception e) { HookFailed("replay", e); }
            try { Hands.Throwing.Sample(); }   // the weapon hand's motion, before any game code reads the trigger
            catch (System.Exception e) { HookFailed("throw sampling", e); }

            // SteamVR's menu open: the game pauses once and gets no input (it would act on half the buttons).
            if (SteamVRInput.DashboardOpen)
            {
                if (!dashboard)
                {
                    dashboard = true;
                    var g = StaticInstance<GameManager>.Instance;
                    if (g != null && g.PlayerScript != null && g.gameState == GameState.Running) g.PauseGame(true);
                    Plugin.Log.LogInfo("SteamVR menu open: game paused, input held.");
                }
                InputSystem.QueueStateEvent(Pad, new GamepadState());
                rumbleLow = rumbleHigh = 0f;
                return;
            }
            dashboard = false;

            bool sim = Time.unscaledTime < simUntil;
            // Weapon hand on the left: the sticks and the triggers swap (move on the right stick, fire on the left trigger).
            bool lh = VRConfig.LeftHanded;
            Vector2 moveIn = lh ? SteamVRInput.Turn : SteamVRInput.Move;
            turnIn = lh ? SteamVRInput.Move : SteamVRInput.Turn;
            float rawL = SteamVRInput.Aim, rawR = SteamVRInput.Fire;
            if (sim && simTurn != Vector2.zero) turnIn = simTurn;
            WeaponStick = turnIn;
            Vector2 move = sim && simMove != Vector2.zero ? simMove : moveIn;
            bool ui = UiMode();
            bool menu = UI.VRMenu.Open; // its own Back on B: the game must not see it
            // The Mowlock's cord, pulled by the free hand (Hands.MowlockHands): first, so its grip is not the two-hand hold's.
            try { Hands.MowlockHands.Tick(ui); }
            catch (System.Exception e) { HookFailed("Mowlock cord", e); }
            // Both hands on the gun: taken and let go with the free grip, before the game reads its aim (Hands.TwoHand).
            try { Hands.TwoHand.Tick(ui); }
            catch (System.Exception e) { HookFailed("two-handed hold", e); }
            bool Sim(string name) => sim && simButton == name;
            bool simAmulet = Sim("amulet"), simAmuletPress = simAmulet && !simAmuletWas;
            simAmuletWas = simAmulet;

            // Menus: the triggers are the laser's click, and nothing else. Pulled on the pad too, they were the
            // inventory's "quick jump" (the gamepad frame leapt to another panel at every laser click) and its
            // trigger modifier; no menu of the game needs them. A trigger still down when the menu closes (the laser
            // clicked "Resume" or the last line of a dialogue) stays off until it is let go: else the gun would fire.
            if (ui) { leftLatched = true; rightLatched = true; }
            if (leftLatched && rawL < 0.1f) leftLatched = false;
            if (rightLatched && rawR < 0.1f) rightLatched = false;
            float trigL = leftLatched ? 0f : rawL, trigR = rightLatched ? 0f : rawR;
            bool simAim = Time.unscaledTime < simAimUntil, simFireOn = sim && simFire > 0f;
            float fire, padLeft, padRight;
            if (!ui && Hands.HandRig.IsDual)
            {
                if (simAim) trigL = 1f;
                if (simFireOn) trigR = Mathf.Max(trigR, simFire);
                dualDownL = dualDownL ? trigL > 0.35f : trigL >= 0.5f;
                dualDownR = dualDownR ? trigR > 0.35f : trigR >= 0.5f;
                fire = dualDownL || dualDownR ? 1f : 0f;
                padLeft = 0f; // both triggers fire in dual-pistol mode; never map L2 to ActivateADS
                padRight = fire;
                Hands.HandRig.UpdateDualTriggers(dualDownL, dualDownR);
            }
            else
            {
                dualDownL = dualDownR = false;
                Hands.HandRig.ClearDualTriggers();
                fire = simFireOn ? simFire : (lh ? trigL : trigR);
                float aim = simAim ? 1f : (lh ? trigR : trigL);
                if (Hands.MowlockHands.EatsAim) aim = 0f; // the free trigger holds a cylinder: no aiming
                padLeft = ui ? 0f : aim;
                padRight = ui ? 0f : fire;
            }
            // The grips the same way: one still squeezed when the inventory closes (an item carried by hand, a shut
            // with the hand still closed) must not draw the blade.
            if (ui) { gripLatchedL = true; gripLatchedR = true; }
            if (gripLatchedL && !SteamVRInput.GripLeft.Down) gripLatchedL = false;
            if (gripLatchedR && !SteamVRInput.GripRight.Down) gripLatchedR = false;
            // Whose each grip is (the inventory's hand grab or the game's) is decided when it goes down, so it is
            // asked every frame, in a menu or not.
            bool claimR = UI.InventoryPointer.GripClaimed(false), claimL = UI.InventoryPointer.GripClaimed(true);
            var s = new GamepadState
            {
                leftStick = Redirect(move, lh, !ui), rightStick = Vector2.zero,
                leftTrigger = padLeft, rightTrigger = padRight
            };
            if (ui)
            {
                // Inventory: R1 turns the held item, L1 sends an item to the rosary (UI/InventoryPointer), Triangle
                // throws it away, R3 sorts, Square closes. A grip that went down in or at the panel is the hand
                // grab's until it opens (it takes items there), so the game does not see it as R1 or L1.
                bool gripR = SteamVRInput.GripRight.Down && !claimR;
                bool gripL = SteamVRInput.GripLeft.Down && !claimL;
                // L1 in the amulet's dialogue puts it away: its leave choice ("Never mind."), as a click on it would.
                var freeGrip = lh ? SteamVRInput.GripRight : SteamVRInput.GripLeft;
                if ((freeGrip.Pressed && !(lh ? claimR : claimL) && !menu) || simAmuletPress)
                {
                    try { Hands.AmuletStow.DialogPress(); }
                    catch (System.Exception e) { HookFailed("amulet's leave choice", e); }
                }
                s = s.WithButton(GamepadButton.South, SteamVRInput.Interact.Down || SteamVRInput.Reload.Down || Sim("interact") || Sim("reload"))
                     .WithButton(GamepadButton.East, !menu && (SteamVRInput.Jump.Down || Sim("jump") || Sim("back")))
                     .WithButton(GamepadButton.West, !menu && (SteamVRInput.Inventory.Down || Sim("inventory")))
                     .WithButton(GamepadButton.North, !menu && (SteamVRInput.Drop.Down || Sim("drop")))
                     .WithButton(GamepadButton.RightShoulder, !menu && (gripR || Sim("rotate")))
                     .WithButton(GamepadButton.LeftShoulder, !menu && (gripL || Sim("quickslot")))
                     .WithButton(GamepadButton.RightStick, !menu && SteamVRInput.Crouch.Down)
                     .WithButton(GamepadButton.LeftStick, !menu && SteamVRInput.Sprint.Down)
                     .WithButton(GamepadButton.Start, !menu && (SteamVRInput.Menu.Down || Sim("menu")));
                // The turning stick also navigates menus.
                Vector2 t = turnIn;
                s = s.WithButton(GamepadButton.DpadUp, t.y > 0.6f).WithButton(GamepadButton.DpadDown, t.y < -0.6f)
                     .WithButton(GamepadButton.DpadLeft, t.x < -0.6f).WithButton(GamepadButton.DpadRight, t.x > 0.6f);
            }
            else
            {
                bool swing = SwingStrike(); // a swing's strike, from a charged blade
                s = s.WithButton(GamepadButton.South, SteamVRInput.Reload.Down || SteamVRInput.Interact.Down || Sim("reload") || Sim("interact"))
                     .WithButton(GamepadButton.East, SteamVRInput.Jump.Down || Sim("jump"))
                     .WithButton(GamepadButton.RightStick, SteamVRInput.Crouch.Down || Sim("crouch") || PhysicalCrouchPulse())
                     .WithButton(GamepadButton.West, SteamVRInput.Inventory.Down || Sim("inventory"))
                     .WithButton(GamepadButton.RightShoulder, (MeleeGrip(fire) || Sim("melee")) && !swing)
                     .WithButton(GamepadButton.LeftShoulder, AmuletPress(Sim("amulet")))
                     .WithButton(GamepadButton.LeftStick, SteamVRInput.Sprint.Down || Sim("sprint"))
                     .WithButton(GamepadButton.Start, SteamVRInput.Menu.Down || Sim("menu"));
                bool rosary = Hands.Rosary.Instance != null && Hands.Rosary.Instance.Tick(turnIn, Sim("rosary"));
                // Pushed down: back to the previous weapon (Hands.QuickSwap); held there, it does not turn either.
                bool swap = false;
                if (!rosary)
                {
                    try { swap = Hands.QuickSwap.Tick(turnIn, Sim("swap")); }
                    catch (System.Exception e) { HookFailed("quick swap", e); }
                }
                if (rosary || swap) snapArmed = false;
                else TurnBody();
            }
            InputSystem.QueueStateEvent(Pad, s);

            if (SteamVRInput.Recenter.Pressed) VR.HeadRig.Instance?.Recenter();
            SendRumble();
        }

        // The weapon hand's grip button (R1 on PS VR2): the same hand draws and swings (third headset test). Held
        // through a menu's closing, it counts only once let go.
        private static bool WeaponGrip() => VRConfig.LeftHanded ? SteamVRInput.GripLeft.Down && !gripLatchedL
                                                                 : SteamVRInput.GripRight.Down && !gripLatchedR;

        // The grip draws the blade, except as part of a fist on a throwable: players squeeze to hold a grenade, and the
        // blade would put it away mid-throw. With a throwable in hand the grip alone reaches the game after 0.1 s (a
        // fist's grip often comes a few frames before the trigger); with the trigger (over 0.3) or the hand closed, it
        // is ignored until let go.
        private static bool gripHeldForThrow;
        private static float gripSince = -1f;
        private static bool MeleeGrip(float fire)
        {
            if (!WeaponGrip()) { gripHeldForThrow = false; gripSince = -1f; return false; }
            if (gripSince < 0f) gripSince = Time.unscaledTime;
            bool throwable = Hands.Throwing.HoldsThrowable;
            if (Hands.Throwing.HandClosed || (throwable && fire > 0.3f)) gripHeldForThrow = true;
            return !gripHeldForThrow && (!throwable || Time.unscaledTime - gripSince >= 0.1f);
        }

        private static int hookFailures;
        private static void HookFailed(string what, System.Exception e)
        {
            if (hookFailures++ < 5) Plugin.Log.LogError($"Virtual gamepad: {what} failed: {e}");
        }

        // The free hand's grip (L1 on PS VR2) takes the amulet out of the wrist; pressed again, it goes back and the
        // previous weapon returns (the game's own put-down, Hands.AmuletStow; in its dialogue, its leave choice). Out, it
        // floats in front of the player (Hands.HandRig.AmuletRaised). Near a held gun (its meshes or its front), the grip
        // is the two-handed hold's (Hands.TwoHand), never the amulet. Test runs: the fake free hand's grip press (twohand
        // grip, zone) counts as a real one.
        private float amuletUntil;
        private bool simAmuletWas; // test hook "vrpress amulet": pressed this frame (in a menu)
        private bool AmuletPress(bool sim)
        {
            var b = VRConfig.LeftHanded ? SteamVRInput.GripRight : SteamVRInput.GripLeft;
            bool pressed = b.Pressed || Hands.TwoHand.FakeGripPressed;
            if ((pressed && !Hands.TwoHand.EatsGrip) || (sim && Time.unscaledTime >= amuletUntil + 0.3f))
            {
                var em = StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager;
                if (em != null && em.IsAmuletSelected)
                {
                    Hands.HandRig.AmuletRaised = false;
                    // The game's put-down (Hands.AmuletStow logs what it does). Only in the instant the game has chosen
                    // the amulet without holding it yet is that choice undone, as before (the last weapon again).
                    bool handled;
                    try { handled = Hands.AmuletStow.PutAway(); }
                    catch (System.Exception e) { HookFailed("amulet put-away", e); handled = true; }
                    if (!handled)
                    {
                        em.SelectLastUsedWeapon();
                        Plugin.Log.LogInfo("Amulet put back on the wrist (chosen, not in hand yet: the last weapon again).");
                    }
                }
                else if (Hands.HandRig.AmuletOwned)
                {
                    Hands.HandRig.AmuletRaised = true;
                    amuletUntil = Time.unscaledTime + 0.1f; // the game's "select amulet", now on L1
                    Plugin.Log.LogInfo("Amulet taken out.");
                }
            }
            return Time.unscaledTime < amuletUntil;
        }

        // Melee, arcade style: hold the melee button to draw the blade into the weapon hand; a real swing of the blade
        // (Hands.BladeHits: its tip fast enough, followed in the body's frame) strikes at once if the game's blade is
        // charged: the button is let go for a few frames, which is the game's strike, with a buzz. The hits themselves
        // come from the blade's swing (BladeHits), not from the strike. Held on, the blade comes back for the next
        // swing. Letting go of the button strikes too, as in the game.
        private float strikeUntil;

        private bool SwingStrike()
        {
            if (Time.unscaledTime < strikeUntil) return true;
            if (Hands.BladeHits.TakeStrike())
            {
                strikeUntil = Time.unscaledTime + 0.08f;
                SteamVRInput.Haptic(VRConfig.LeftHanded, 0.06f, 0.8f, 120f);
                return true;
            }
            return false;
        }

        // Physical crouch: the head well below standing height crouches the body, standing up again stands it up. The
        // game's crouch is a toggle, so one press when the wish and the state differ (and the press came from here).
        private bool physicalWish, physicalCrouched;
        /// <summary>The body crouches because of the crouch button (the view then goes down with it).</summary>
        public static bool CrouchFromButton;
        private float pulseUntil, nextPulse;

        private bool PhysicalCrouchPulse()
        {
            if (Time.unscaledTime < pulseUntil) return true;
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (!VRConfig.PhysicalCrouch.Value || p == null || p.movement == null || !VR.HeadRig.HasPose) { physicalWish = false; return false; }
            float y = VR.HeadRig.HeadOffset.y;
            if (!physicalWish && y < -0.35f) physicalWish = true;
            else if (physicalWish && y > -0.25f) physicalWish = false;
            bool crouching = p.movement.isCrouching;
            if (Time.unscaledTime >= nextPulse && ((physicalWish && !crouching) || (!physicalWish && crouching && physicalCrouched)))
            {
                physicalCrouched = physicalWish;
                CrouchFromButton = false;
                pulseUntil = Time.unscaledTime + 0.06f;
                nextPulse = Time.unscaledTime + 0.5f;
                return true;
            }
            if (!crouching) physicalCrouched = false;
            if (SteamVRInput.Crouch.Pressed) CrouchFromButton = !crouching; // R3: the game's own crouch, view lowered
            return false;
        }

        private void TurnBody()
        {
            float x = turnIn.x;
            if (VRConfig.TurnMode.Value == TurnMode.Smooth)
            {
                if (Mathf.Abs(x) > 0.15f) VR.HeadRig.Turn(x * VRConfig.SmoothTurnSpeed.Value * Time.unscaledDeltaTime);
                return;
            }
            if (snapArmed && Mathf.Abs(x) > 0.7f) { snapArmed = false; VR.HeadRig.Turn(Mathf.Sign(x) * VRConfig.SnapTurnAngle.Value); }
            else if (Mathf.Abs(x) < 0.3f) snapArmed = true;
        }

        // The game's low rumble to the free hand, its high rumble to the weapon hand. The player's gun's own shot rumble
        // comes all on the high one unless both hands brace the gun (Hands.GunRecoil): only the hands holding it feel it.
        private static void SendRumble()
        {
            float dt = Mathf.Max(Time.unscaledDeltaTime, 0.011f) * 1.5f;
            bool lh = VRConfig.LeftHanded;
            if (rumbleLow > 0.02f) SteamVRInput.Haptic(!lh, dt, rumbleLow, 80f, false);
            if (rumbleHigh > 0.02f) SteamVRInput.Haptic(lh, dt, rumbleHigh, 160f, false);
            if (SteamVRInput.LogPulses) { TraceRumble(0, rumbleLow, !lh); TraceRumble(1, rumbleHigh, lh); }
            else rumbleSince[0] = rumbleSince[1] = -1f;
        }

        // Test runs ("twohand haptics"): each stretch of the game's rumble on a motor, one line when it ends, with the
        // hand it went to.
        private static readonly float[] rumbleSince = { -1f, -1f }, rumblePeak = new float[2];
        private static void TraceRumble(int motor, float v, bool left)
        {
            float now = Time.unscaledTime;
            if (v > 0.02f)
            {
                if (rumbleSince[motor] < 0f) { rumbleSince[motor] = now; rumblePeak[motor] = 0f; }
                rumblePeak[motor] = Mathf.Max(rumblePeak[motor], v);
                return;
            }
            if (rumbleSince[motor] < 0f) return;
            Plugin.Log.LogInfo($"[haptic] {(left ? "left" : "right")} hand ({(left == VRConfig.LeftHanded ? "weapon" : "free")} hand): the game's rumble, {(motor == 0 ? "low" : "high")} motor, " +
                               $"{now - rumbleSince[motor]:0.00} s, peak {rumblePeak[motor]:0.00}.");
            rumbleSince[motor] = -1f;
        }

        /// <summary>The move stick as last fed to the game (VR.LadderClimb and VR.SwimSteer read it): MoveFrameOk when the heading it
        /// is relative to is known (a head pose and a player), MoveYaw that heading (the head, or the hand holding the
        /// stick), MoveTurned how far Redirect turned it into the game's movement reference (0 when it went in as is:
        /// a menu, a stick at rest).</summary>
        internal static bool MoveFrameOk { get; private set; }
        internal static float MoveYaw { get; private set; }
        internal static float MoveTurned { get; private set; }

        // The game moves the body along its movement reference (the camera or the body); turn the stick so that it
        // moves where the head looks, or where the hand holding the move stick points. Charmed, the walk bends toward
        // the charmer (Hands.CharmPull), as the flat player walks along the camera the charm turns. In a menu ("turn"
        // false) the stick goes in as is; its heading is still kept for the ladder.
        private static Vector2 Redirect(Vector2 stick, bool lh, bool turn)
        {
            MoveFrameOk = false;
            MoveTurned = 0f;
            if (!VR.HeadRig.HasPose) return stick;
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            if (p == null || p.movement == null) return stick;
            Transform reference = p.movement.cameraTransform != null ? p.movement.cameraTransform : p.movement.transform;
            float from = Yaw(reference.rotation);
            float to = Yaw(VR.HeadRig.HeadWorldRotation);
            if (VRConfig.MoveDirection.Value == MoveDirection.Controller)
            {
                var h = lh ? SteamVRInput.RightHand : SteamVRInput.LeftHand;
                if (h.Valid) { VR.HeadRig.TrackingToWorld(h.Position, h.Rotation, out _, out Quaternion r); to = Yaw(r); }
                if (TestHandOff.HasValue) to = Yaw(VR.HeadRig.AnchorYaw) + TestHandOff.Value;
            }
            MoveFrameOk = true;
            MoveYaw = to;
            if (!turn || stick.sqrMagnitude < 1e-4f) return stick;
            MoveTurned = Mathf.DeltaAngle(from, to);
            Vector3 v = Quaternion.Euler(0f, MoveTurned, 0f) * new Vector3(stick.x, 0f, stick.y);
            if (Hands.CharmPull.Grip > 1e-3f)
            {
                float heading = to + Mathf.Atan2(stick.x, stick.y) * Mathf.Rad2Deg;
                float bent = Hands.CharmPull.BendMove(heading, p.transform.position);
                v = Quaternion.Euler(0f, Mathf.DeltaAngle(from, bent), 0f) * new Vector3(0f, 0f, stick.magnitude);
            }
            return new Vector2(v.x, v.z);
        }

        // Heading of a rotation, still right when it looks straight up or down (then its up vector gives the heading).
        private static float Yaw(Quaternion r)
        {
            Vector3 f = r * Vector3.forward;
            Vector3 flat = new Vector3(f.x, 0f, f.z);
            if (flat.sqrMagnitude < 0.04f) { Vector3 u = r * (f.y > 0f ? Vector3.down : Vector3.up); flat = new Vector3(u.x, 0f, u.z); }
            return Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
        }
    }
}
