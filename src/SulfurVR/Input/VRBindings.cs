using System;
using System.Collections.Generic;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Gameplay.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace SulfurVR.Input
{
    // Each real button reaches the game as the same button of the virtual gamepad (Cross as Cross, R1 as R1, Options
    // as Options), and in VR some of the game's actions move onto them, through the Input System's binding overrides,
    // so the game's prompts show the very button in hand (fifth headset test: the melee prompt showed Square, a
    // button that did nothing in VR):
    //   melee        Square      -> R1 (the weapon hand's grip: hold, then swing for real)
    //   amulet       d-pad up    -> L1 (the free hand's grip)
    //   inventory    Options     -> Square (open and close)
    //   pause        Create      -> Options (on a PS5, Create takes screenshots)
    //   move item    Square      -> R2, the laser's trigger. Only for the inventory legend's icon: the virtual pad
    //                               never pulls its triggers in menus, the laser takes and places (UI/InventoryPointer)
    //   save & exit  Options     -> Options, the loading screen's "Save and exit" between levels: the game binds it to
    //                               the DualShock's Options and the Xbox pad's View only, which the virtual pad is not
    // and the game's other uses of R1 and L1 (alternative jump, turn around, alternative melee, the inventory's second
    // rotate button: L1 sends an item to the rosary there) are off. Weapons come from the rosary (Hands/Rosary.cs).
    // These overrides are never saved: the game writes its rebinds only when leaving its controls page, and they are
    // taken off around it, so the flat game keeps its own controls.
    internal sealed class VRBindings : MonoBehaviour
    {
        private sealed class Rule
        {
            public string Action, From, To;
            public Rule(string action, string from, string to) { Action = action; From = from; To = to; }
        }

        private static readonly Rule[] Rules =
        {
            new Rule("OnFoot/MeleeFire", "<Gamepad>/buttonWest", "<Gamepad>/rightShoulder"),
            new Rule("OnFoot/AltJump", "<Gamepad>/rightShoulder", ""),
            new Rule("OnFoot/TurnAround", "<Gamepad>/rightShoulder", ""),
            new Rule("OnFoot/MeleeFireAlternative", "<Gamepad>/leftShoulder", ""),
            new Rule("OnFoot/SelectAmulet", "<Gamepad>/dpad/up", "<Gamepad>/leftShoulder"),
            new Rule("OnFoot/OpenInventory", "<Gamepad>/start", "<Gamepad>/buttonWest"),
            new Rule("OnFoot/TogglePause", "<Gamepad>/select", "<Gamepad>/start"),
            new Rule("Inventory/CloseInventory", "<Gamepad>/start", "<Gamepad>/buttonWest"),
            // Options closes the pause menu too, as on a DualSense (the game's own DualShock-only Cancel binding).
            new Rule("UI/Cancel", "<DualShockGamepad>/{Menu}", "<Gamepad>/start"),
            new Rule("Inventory/MoveItem", "<Gamepad>/buttonWest", "<Gamepad>/rightTrigger"),
            new Rule("Inventory/RotateItemAlternative", "<Gamepad>/leftShoulder", ""),
            // The loading screen's "Save and exit" on Options, as on a DualSense (only the Loading and UI maps are on
            // there: no pause to clash with).
            new Rule("Loading/SaveAndExit", "<DualShockGamepad>/start", "<Gamepad>/start"),
        };

        // Every set of the game's actions (it makes several), and what each binding had before ours (a flat-game rebind).
        private static readonly List<WeakReference> sets = new List<WeakReference>();
        private static readonly Dictionary<(InputActionAsset, string, int), string> before = new Dictionary<(InputActionAsset, string, int), string>();
        private static bool stripped;
        private float next;

        public static void Patch(Harmony h)
        {
            var ctor = AccessTools.Constructor(typeof(PlayerInputActions));
            if (ctor != null) h.Patch(ctor, postfix: new HarmonyMethod(typeof(VRBindings), nameof(Created)));
            var rebind = AccessTools.Method(typeof(OptionsScreen), "ShowRebindContent");
            if (rebind != null) h.Patch(rebind, prefix: new HarmonyMethod(typeof(VRBindings), nameof(BeforeRebindPage)),
                                       postfix: new HarmonyMethod(typeof(VRBindings), nameof(AfterRebindPage)));
            else Plugin.Log.LogWarning("OptionsScreen.ShowRebindContent not found: the VR button layout could be saved into the game's controls.");
            // Test runs: the game logs its choice to Unity's log only, which the BepInEx log leaves out.
            var exit = Dev.TestMode.Active ? AccessTools.Method(typeof(GameManager), "SaveAndExitFromTransition") : null;
            if (exit != null) h.Patch(exit, prefix: new HarmonyMethod(typeof(VRBindings), nameof(LogSaveAndExit)));
        }

        private static void LogSaveAndExit(GameManager __instance) =>
            Plugin.Log.LogInfo($"[bindings] loading screen: Save and exit pressed (waiting {__instance.awaitingStartLevel}, " +
                               $"{(__instance.transitionExitAllowed ? "allowed" : "not allowed")}).");

        private static void Created(PlayerInputActions __instance)
        {
            lock (sets) sets.Add(new WeakReference(__instance));
        }

        // The game's controls page shows and saves the bindings: the flat ones there.
        private static void BeforeRebindPage() { stripped = true; ForEach(Strip); }
        private static void AfterRebindPage(bool state) { stripped = state; if (!state) Refresh(); }

        private void Awake()
        {
            Dev.DevCommands.Register("vrbindings", a =>
            {
                var gm = StaticInstance<GameManager>.Instance;
                var asset = gm != null && gm.InputActions != null ? gm.InputActions.asset : null;
                if (asset == null) return "no gameplay actions";
                var sb = new System.Text.StringBuilder();
                foreach (var rule in Rules)
                {
                    var action = asset.FindAction(rule.Action);
                    if (action == null) continue;
                    sb.Append(rule.Action).Append(':');
                    foreach (var b in action.bindings)
                        if (b.path.StartsWith("<Gamepad>") || b.path == rule.From) sb.Append(' ').Append(b.path).Append("->").Append(b.effectivePath);
                    sb.Append("; ");
                }
                // Between levels: is the game waiting on its loading screen, may it save and exit, are its keys on.
                sb.Append($"loading screen: waiting {gm.awaitingStartLevel}, save and exit {(gm.transitionExitAllowed ? "allowed" : "not allowed")}, " +
                          $"Loading keys {(gm.InputActions.Loading.enabled ? "on" : "off")}");
                return $"{sets.Count} action sets; " + sb;
            });
        }

        private void Update()
        {
            if (Time.unscaledTime < next) return;
            next = Time.unscaledTime + 0.5f;
            if (!stripped) Refresh();
        }

        /// <summary>Puts the VR layout on every set of actions that lost it (a new set, or the game reloading its
        /// rebinds), and refreshes the prompts when the gameplay set changed.</summary>
        private static void Refresh()
        {
            var gm = StaticInstance<GameManager>.Instance;
            InputActionAsset gameplay = gm != null && gm.InputActions != null ? gm.InputActions.asset : null;
            bool promptsChanged = false;
            ForEach(asset =>
            {
                int n = Apply(asset);
                if (n > 0 && asset == gameplay) promptsChanged = true;
            });
            if (promptsChanged && InputIconsSwitcher.Instance != null)
            {
                InputIconsSwitcher.Instance.RefreshInputIcons(gameplay);
                Plugin.Log.LogInfo("VR button layout on the game's actions (melee R1, amulet L1, inventory Square, pause Options, loading screen's save and exit Options); prompts refreshed.");
            }
        }

        private static void ForEach(Action<InputActionAsset> f)
        {
            lock (sets)
            {
                sets.RemoveAll(w => !(w.Target is PlayerInputActions));
                foreach (var w in sets)
                {
                    var asset = (w.Target as PlayerInputActions)?.asset;
                    if (asset != null) f(asset);
                }
            }
        }

        private static int Apply(InputActionAsset asset)
        {
            int changed = 0;
            foreach (var rule in Rules)
            {
                var action = asset.FindAction(rule.Action);
                if (action == null) continue;
                var bindings = action.bindings;
                for (int i = 0; i < bindings.Count; i++)
                {
                    if (bindings[i].path != rule.From || bindings[i].overridePath == rule.To) continue;
                    before[(asset, rule.Action, i)] = bindings[i].overridePath;
                    action.ApplyBindingOverride(i, rule.To);
                    changed++;
                }
            }
            return changed;
        }

        private static void Strip(InputActionAsset asset)
        {
            foreach (var rule in Rules)
            {
                var action = asset.FindAction(rule.Action);
                if (action == null) continue;
                var bindings = action.bindings;
                for (int i = 0; i < bindings.Count; i++)
                {
                    if (bindings[i].path != rule.From || bindings[i].overridePath != rule.To) continue;
                    if (before.TryGetValue((asset, rule.Action, i), out string prev) && prev != null) action.ApplyBindingOverride(i, prev);
                    else action.RemoveBindingOverride(i);
                }
            }
        }
    }
}
