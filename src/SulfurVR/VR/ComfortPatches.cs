using System.Linq;
using System.Reflection;
using HarmonyLib;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Units;

namespace SulfurVR.VR
{
    // In VR the game must never move the view on its own: no recoil kick, no forced look-at, no screen shake.
    // The held weapon is drawn by the main camera (the weapon camera is off), so it must not be hidden for it.
    internal static class ComfortPatches
    {
        public static void Apply(Harmony h)
        {
            Skip(h, "PerfectRandom.Sulfur.Core.Weapons.CameraRecoil", "LateUpdate");
            Skip(h, "PerfectRandom.Sulfur.Core.Units.Player", "RotateCameraTowardsPosition");
            Skip(h, "PerfectRandom.Sulfur.Core.Units.Player", "RotateCameraFollowTransform");
            Skip(h, "PerfectRandom.Sulfur.Core.Effects.EffectsManager", "ScreenShakeOnce");
            Skip(h, "EZCameraShake.CameraShaker", "ShakeOnce");
            Skip(h, "EZCameraShake.CameraShaker", "StartShake");

            // With a gamepad the game's aim assist pulls the camera toward targets (that would turn the body in VR) and
            // looks for them from the head. In VR it is off; the mod's own, from the barrel, bends the shots instead
            // (Hands.BarrelAssist).
            MethodInfo assist = AccessTools.Method("PerfectRandom.Sulfur.Core.Weapons.AimAssist:LateUpdate");
            if (assist != null) h.Patch(assist, prefix: new HarmonyMethod(typeof(ComfortPatches), nameof(GameAssistOff)));
            else Plugin.Log.LogWarning("AimAssist.LateUpdate not found: aim assist may turn the view.");

            MethodInfo onBegin = AccessTools.Method(typeof(Player), "OnBeginCameraRendering");
            if (onBegin != null) h.Patch(onBegin, postfix: new HarmonyMethod(typeof(ComfortPatches), nameof(ShowHeldWeapon)));
            else Plugin.Log.LogWarning("Player.OnBeginCameraRendering not found: held weapons may be invisible.");

            // The game draws only the rooms seen through doorways from the camera (DistanceLODManager, LateUpdate). At that
            // point the camera is still on the body (level, body yaw): the head goes on it later (HeadRig, order 10000), so
            // rooms the player looks at popped in late (issue #3). The head is placed first.
            MethodInfo rooms = AccessTools.Method("PerfectRandom.Sulfur.Core.DistanceLODManager:UpdateWindowVisibility");
            if (rooms != null) h.Patch(rooms, prefix: new HarmonyMethod(typeof(ComfortPatches), nameof(RoomsFromHead)));
            else Plugin.Log.LogWarning("DistanceLODManager.UpdateWindowVisibility not found: rooms are culled from the body's direction.");

            MethodInfo setter = AccessTools.PropertySetter(typeof(EquipmentManager), nameof(EquipmentManager.weaponRenderingDisabled));
            if (setter != null) h.Patch(setter, prefix: new HarmonyMethod(typeof(ComfortPatches), nameof(WeaponRenderingSet)));
            else Plugin.Log.LogWarning("EquipmentManager.weaponRenderingDisabled setter not found: the held item stays in view in flashbacks and the straitjacket.");
        }

        private static void RoomsFromHead() => HeadRig.Instance?.RefreshPlayerPose();

        private static void Skip(Harmony h, string type, string method)
        {
            var t = AccessTools.TypeByName(type);
            var methods = t == null ? new MethodInfo[0] : AccessTools.GetDeclaredMethods(t).Where(m => m.Name == method).ToArray();
            if (methods.Length == 0) { Plugin.Log.LogWarning($"Comfort patch target {type}.{method} not found."); return; }
            foreach (var m in methods) h.Patch(m, prefix: new HarmonyMethod(typeof(ComfortPatches), nameof(SkipOriginal)));
        }

        private static bool SkipOriginal() => !XRBoot.Active;

        // No scan, no pull, no friction: the look stick's slowdown and the camera's turn stay neutral.
        private static bool GameAssistOff(PerfectRandom.Sulfur.Core.Weapons.AimAssist __instance)
        {
            if (!XRBoot.Active) return true;
            __instance.rotationPullDelta = UnityEngine.Vector2.zero;
            __instance.frictionScalar = UnityEngine.Vector2.one;
            __instance.frictionOffset = UnityEngine.Vector2.zero;
            return false;
        }

        private static void ShowHeldWeapon(Player __instance)
        {
            if (!XRBoot.Active || __instance.activeHoldableRenderers == null) return;
            Hands.HandRig.EnforceHidden();
            bool hide = GameHidesHeld(__instance.equipmentManager);
            foreach (var r in __instance.activeHoldableRenderers)
                if (r != null && !Hands.HandRig.Hidden.Contains(r) && (!hide || IsGlove(r))) r.enabled = true;
        }

        private static bool IsGlove(UnityEngine.Renderer r) => r is UnityEngine.SkinnedMeshRenderer && r.name.StartsWith("Hand.");

        // ---- The game's wish to hide the held item
        //
        // The game sets EquipmentManager.weaponRenderingDisabled to hide what the player holds: during a shrine's
        // flashback (FlashbackManager, back to false before it raises the amulet at the end) and while the straitjacket
        // is on (ToggleStraitjacket). Flat, the item and the gloves that come with it are then gone (OnBeginCameraRendering
        // turns them off for the player's camera, and the weapon pass that would draw them is off): no hands at all. In
        // VR the flag itself stays true (HeadRig: the game's pass is wrong in stereo), so the game's wish is kept apart
        // here, from the setter, and ShowHeldWeapon follows it: the item hidden as flat, but the gloves the hand rig
        // shows as the player's hands kept (in VR they are the player's own hands, tracked; the other hand is the mod's
        // own glove, always there). The amulet is not concerned: the hand rig hides its item meshes anyway and shows the
        // mod's own medallion, never during a flashback (HandRig.AmuletSpeaking), raised again at its end.
        private static EquipmentManager wishOf;
        private static bool wishHide, ours;

        /// <summary>The game wants this player's held item hidden (a flashback, the straitjacket).</summary>
        public static bool GameHidesHeld(EquipmentManager em) => wishHide && em != null && ReferenceEquals(em, wishOf);

        /// <summary>The weapon pass turned off by the mod (HeadRig), not a wish of the game.</summary>
        public static void ForceWeaponPassOff(EquipmentManager em)
        {
            ours = true;
            try { em.weaponRenderingDisabled = true; }
            finally { ours = false; }
        }

        /// <summary>HeadRig found the flag turned off by the game behind the setter patch: it wants the item shown.</summary>
        public static void GameShowsHeld(EquipmentManager em) => Wish(em, false);

        private static void WeaponRenderingSet(EquipmentManager __instance, ref bool value)
        {
            if (ours) return;
            Wish(__instance, value);
            if (XRBoot.Active) value = true; // the game's own pass stays off in VR (HeadRig)
        }

        private static void Wish(EquipmentManager em, bool hide)
        {
            bool before = GameHidesHeld(em);
            wishOf = em;
            wishHide = hide;
            if (hide == before) return;
            Plugin.Log.LogInfo(hide ? "[held] The game hides the held item (a shrine's flashback, or the straitjacket): hidden in VR too, the hands stay."
                                    : "[held] The game shows the held item again: shown (its own weapon pass stays off in VR).");
        }

        /// <summary>Dev command "heldhide [on|off]": the game's own call (as a flashback or the straitjacket makes it),
        /// then what the held item shows.</summary>
        public static string HeldHideCommand(string[] a)
        {
            var p = PerfectRandom.Sulfur.Core.StaticInstance<PerfectRandom.Sulfur.Core.GameManager>.Instance?.PlayerScript;
            if (p == null || p.equipmentManager == null) throw new System.Exception("no player");
            if (a.Length > 0) p.equipmentManager.weaponRenderingDisabled = a[0] == "on";
            int items = 0, itemsSeen = 0, gloves = 0, glovesSeen = 0;
            if (p.activeHoldableRenderers != null)
                foreach (var r in p.activeHoldableRenderers)
                {
                    if (r == null || Hands.HandRig.Hidden.Contains(r)) continue;
                    if (IsGlove(r)) { gloves++; if (r.isVisible) glovesSeen++; }
                    else { items++; if (r.isVisible) itemsSeen++; }
                }
            var held = Hands.HandRig.Held;
            return $"held {(held != null ? held.name : "nothing")}: the game {(GameHidesHeld(p.equipmentManager) ? "HIDES it" : "shows it")}, " +
                   $"weaponRenderingDisabled {p.equipmentManager.weaponRenderingDisabled}; drawn by the mod: {items} item mesh(es), {itemsSeen} seen " +
                   $"by a camera last frame; {gloves} glove(s) shown as hands, {glovesSeen} seen";
        }
    }
}
