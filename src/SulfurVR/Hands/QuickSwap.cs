using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // Quick swap (a player's request on Nexus): the turning stick pushed down, unused until now (left and right turn,
    // up opens the rosary), brings back the previously held weapon, as "quick switch" in shooters. Weapons are the two
    // weapon slots: from one of them the push takes the other; from anything else (a gadget, a consumable, empty hands)
    // it takes the last weapon held, else the first weapon slot that holds one.
    //
    // The previous weapon is followed from the game's own equips (a postfix on EquipmentManager.ChangeWeapon: the rosary,
    // the inventory, the game's scripts), not only from our pushes. The swap itself is the game's ChangeWeapon, the call
    // the rosary makes, so its draw animation and sound and its own refusals (weaponSwitchingPrevented: a car, a shrine)
    // apply. On top of that it is ignored while the game locks the weapon, while the rosary is out, the amulet is in
    // hand or the blade drawn, the hand is closed on a throwable, or the free hand holds the Mowlock's cord or cylinder.
    //
    // A deliberate push: down past 0.75 within a narrow cone (a snap turn's diagonal is not one), once, then nothing
    // until the stick is back near the centre. A snap turn, a menu, the rosary or a blocked moment in between also
    // waits for the centre. While the push is held the stick does not turn. Left-handed, the turning stick is the left
    // one (Input.VirtualGamepad hands it over already swapped). A light tick in the weapon hand on a swap, a dull one
    // when the game refuses.
    internal static class QuickSwap
    {
        private const float Push = 0.75f, Cone = 0.45f, Centre = 0.3f, TurnPush = 0.7f;

        private static InventorySlot lastWeapon = InventorySlot.None, beforeWeapon = InventorySlot.None;
        private static bool armed, holding, simWas;
        private static int tickFrame = -10;
        private static string lastResult = "none yet";
        private static float lastAt = -1f;

        public static void Patch(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(EquipmentManager), nameof(EquipmentManager.ChangeWeapon)),
                prefix: new HarmonyMethod(typeof(QuickSwap), nameof(BeforeChange)),
                postfix: new HarmonyMethod(typeof(QuickSwap), nameof(AfterChange)));
            Dev.DevCommands.Register("swap", a =>
            {
                if (a.Length > 0 && a[0] == "now") { Swap("dev command"); return lastResult + " | " + State(); }
                return State();
            });
        }

        // ---- The game's equips: which weapon was held before the one in hand.

        private static void BeforeChange(EquipmentManager __instance, out InventorySlot __state) => __state = __instance.CurrentInventorySlot;

        private static void AfterChange(EquipmentManager __instance, InventorySlot __state)
        {
            try
            {
                InventorySlot now = __instance.CurrentInventorySlot;
                if (now == __state || !IsWeaponSlot(now) || !(__instance.CurrentHoldable is Weapon)) return;
                if (now != lastWeapon) { beforeWeapon = lastWeapon; lastWeapon = now; }
                if (Dev.TestMode.Active)
                    Plugin.Log.LogInfo($"[swap] the game equipped {now} ({Name(__instance, now)}), from {__state}; previous weapon {beforeWeapon}.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("[swap] equip not followed: " + e.Message); }
        }

        // ---- The stick, from the virtual gamepad's feed (gameplay only: a menu takes the other branch).

        /// <summary>The turning stick this frame, when the rosary does not hold it; true while a swap's push holds it
        /// (no turning then).</summary>
        public static bool Tick(Vector2 stick, bool sim)
        {
            // Not fed last frame (a menu, the inventory, the SteamVR dashboard): a stick already down waits for the centre.
            if (Time.frameCount - tickFrame > 1) { armed = false; holding = false; }
            tickFrame = Time.frameCount;
            bool simPress = sim && !simWas;
            simWas = sim;

            if (stick.magnitude < Centre) { armed = true; holding = false; }
            if (holding && stick.y > -0.5f) holding = false; // rolled off the push (to the side): the turn works again, no re-arm
            if (Mathf.Abs(stick.x) > TurnPush && !holding) armed = false; // a turn's push: not a swap until the centre
            if (Rosary.Out) { armed = false; return false; }
            bool down = stick.y < -Push && Mathf.Abs(stick.x) < Cone;
            if (!(down && armed) && !simPress) return holding;
            armed = false;
            holding = down;
            if (!VRConfig.QuickSwap.Value) { holding = false; return false; } // off: the stick down does nothing, as before
            Swap(simPress ? "vrpress swap" : "stick down");
            return holding;
        }

        // ---- The swap.

        private static void Swap(string how)
        {
            lastAt = Time.unscaledTime;
            var gm = StaticInstance<GameManager>.Instance;
            var em = gm != null && gm.PlayerScript != null ? gm.PlayerScript.equipmentManager : null;
            string why = Blocked(gm, em);
            if (why != null) { if (em != null && em.weaponSwitchingPrevented) Refused(); Done($"{how}: ignored, {why}."); return; }
            InventorySlot from = em.CurrentInventorySlot;
            InventorySlot to = Target(em, out string reason);
            if (to == InventorySlot.None)
            {
                Refused();
                Done($"{how}: no weapon to swap to ({reason}; in hand {from}).");
                return;
            }
            em.ChangeWeapon(to, false, false);
            if (em.CurrentInventorySlot == to)
            {
                SteamVRInput.Haptic(VRConfig.LeftHanded, 0.025f, 0.45f, 180f);
                Done($"{how}: {from} ({Name(em, from)}) -> {to} ({Name(em, to)}), {reason}.");
            }
            else
            {
                Refused();
                Done($"{how}: {to} ({Name(em, to)}) refused by the game ({reason}; in hand {em.CurrentInventorySlot}, switching prevented {em.weaponSwitchingPrevented}).");
            }
        }

        private static void Refused() => SteamVRInput.Haptic(VRConfig.LeftHanded, 0.05f, 0.3f, 70f);

        private static void Done(string what)
        {
            lastResult = what;
            Plugin.Log.LogInfo("[swap] " + what);
        }

        // Why a push does nothing now (null: it can swap). The game's own refusals come after, from ChangeWeapon.
        private static string Blocked(GameManager gm, EquipmentManager em)
        {
            if (gm == null || em == null || gm.PlayerUnit == null) return "no player";
            if (!VR.XRBoot.Active) return "not in VR";
            if (gm.PlayerUnit.UnitState == UnitState.Dead) return "dead";
            if (gm.gameState != GameState.Running) return "game state " + gm.gameState;
            if (VR.Cinema.Active) return "cutscene";
            if (UI.VRMenu.Open) return "VR menu open";
            if (Rosary.Out) return "rosary out";
            if (gm.HasLock(GameManager.PlayerLocks.Weapon)) return "weapons locked by the game";
            if (em.weaponSwitchingPrevented) return "switching prevented (a shrine's flashback)";
            if (em.IsAmuletSelected || HandRig.AmuletRaised) return "amulet in hand";
            if (em.CurrentInventorySlot == InventorySlot.BasicMelee) return "blade drawn";
            if (Throwing.HandClosed) return "hand closed on a throwable";
            if (MowlockHands.Grabbed) return "Mowlock cord or cylinder in hand";
            return null;
        }

        // The weapon to take: the other weapon slot from a weapon; else the last weapon held, the one before it, the
        // first weapon slot with something in it.
        private static InventorySlot Target(EquipmentManager em, out string reason)
        {
            InventorySlot cur = em.CurrentInventorySlot;
            if (IsWeaponSlot(cur))
            {
                InventorySlot other = Other(cur);
                reason = beforeWeapon == other ? "previous weapon" : "other weapon slot";
                if (Has(em, other)) return other;
                reason = "the other weapon slot is empty";
                return InventorySlot.None;
            }
            if (IsWeaponSlot(lastWeapon) && Has(em, lastWeapon)) { reason = "last weapon held"; return lastWeapon; }
            if (IsWeaponSlot(beforeWeapon) && Has(em, beforeWeapon)) { reason = "weapon held before"; return beforeWeapon; }
            reason = "first weapon slot";
            if (Has(em, InventorySlot.Weapon0)) return InventorySlot.Weapon0;
            if (Has(em, InventorySlot.Weapon1)) return InventorySlot.Weapon1;
            reason = "both weapon slots empty";
            return InventorySlot.None;
        }

        private static bool IsWeaponSlot(InventorySlot s) => s == InventorySlot.Weapon0 || s == InventorySlot.Weapon1;
        private static InventorySlot Other(InventorySlot s) => s == InventorySlot.Weapon0 ? InventorySlot.Weapon1 : InventorySlot.Weapon0;

        private static bool Has(EquipmentManager em, InventorySlot s)
        {
            try { return em.GetItemAtSlot(s) != null; } catch { return false; }
        }

        private static string Name(EquipmentManager em, InventorySlot s)
        {
            if (s == InventorySlot.None) return "nothing";
            try { var item = em.GetItemAtSlot(s); return item?.itemDefinition != null ? item.itemDefinition.displayName : "empty"; }
            catch { return "?"; }
        }

        private static string State()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var em = gm != null && gm.PlayerScript != null ? gm.PlayerScript.equipmentManager : null;
            string head = $"quick swap {(VRConfig.QuickSwap.Value ? "on" : "off")}, armed {armed}, push held {holding}";
            if (em == null) return head + "; no player; last swap: " + lastResult;
            InventorySlot cur = em.CurrentInventorySlot;
            InventorySlot prev = IsWeaponSlot(cur) ? (beforeWeapon != cur ? beforeWeapon : InventorySlot.None) : lastWeapon;
            InventorySlot to = Target(em, out string reason);
            string blocked = Blocked(gm, em);
            return $"{head}; in hand {cur} ({Name(em, cur)}); previous weapon {prev} ({Name(em, prev)}); " +
                   $"a push now: {(blocked != null ? "ignored, " + blocked : to == InventorySlot.None ? "nothing, " + reason : $"{to} ({Name(em, to)}), {reason}")}; " +
                   $"last swap{(lastAt >= 0f ? $" {Time.unscaledTime - lastAt:0.0} s ago" : "")}: {lastResult}";
        }
    }
}
