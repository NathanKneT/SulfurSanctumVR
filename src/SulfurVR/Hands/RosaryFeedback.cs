using System.Collections.Generic;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Audio;
using PerfectRandom.Sulfur.Core.Items;
using SulfurVR.Input;
using UnityEngine;
using UnityEngine.Audio;

namespace SulfurVR.Hands
{
    // What the weapon rosary sounds and feels like, in one place so it can be tuned after a headset test.
    //
    // The model is the amulet landing on the other wrist (the user liked it): a flight, a gold flash and a clack in the
    // controller. Here every step of a choice has its own short cue, never long enough to slow a switch:
    //
    // | Cue          | Sound (the game's own menu sounds)            | Weapon hand vibration                          |
    // |--------------|-----------------------------------------------|------------------------------------------------|
    // | Open         | the sweep of an item laid in the inventory     | three small rising ticks: the beads running out |
    // | Hover weapon | the menus' hover, pitch rising from 1 to 5     | one firm low tick (a weapon weighs)             |
    // | Hover gadget | the same, pitch rising from 1 to 5             | one light high tick                            |
    // | Hover empty  | a quiet low blip                               | a faint dull tick                              |
    // | Back on cross| none                                           | a soft tick                                    |
    // | Take         | the menus' select click (then the game plays   | a clack and, 70 ms later, a low settle: the     |
    // |              | the weapon's own draw sound)                   | weight arriving in the hand                     |
    // | Quick push   | the same click                                 | the same, a little lighter                      |
    // | Cancel       | the menus' back                                | one soft low sigh                               |
    // | Empty/refused| two low blips                                  | two short low buzzes: "no-no"                   |
    //
    // The sounds are SoundBankUI's clips (the game's interface sounds), played at the hand through the game's interface
    // mixer group, so they follow its volume settings and come from where the rosary is. A consumable taken (it has no
    // draw sound) also plays its own "picked up" sound from the inventory. The hover pitch tells the ear which
    // medallion the hand is on without looking.
    internal static class RosaryFeedback
    {
        public enum Cue { Open, HoverWeapon, HoverGadget, HoverEmpty, HoverCross, Take, Quick, Cancel, Denied }

        private struct Pending
        {
            public float At;
            public bool IsSound;
            public UISounds[] Clips;
            public float Seconds, Amp, Freq, Pitch, Volume;
            public Vector3 Pos;
        }

        private static readonly List<Pending> pending = new List<Pending>();
        private static AudioSource[] voices;
        private static int nextVoice;
        private static float lastHoverSound = -1f;
        private static bool listed;

        private static readonly UISounds[] Sweep = { UISounds.UI_sweep, UISounds.UI_InventoryOpen };
        private static readonly UISounds[] HoverClip = { UISounds.UI_Generic_Hover_Over, UISounds.UI_blip };
        private static readonly UISounds[] Blip = { UISounds.UI_blip, UISounds.UI_Generic_Hover_Over };
        private static readonly UISounds[] Click = { UISounds.UI_SelectClick, UISounds.UI_OptionsSelect };
        private static readonly UISounds[] Back = { UISounds.UI_SelectBack, UISounds.UI_PauseMenuClose };

        /// <summary>Plays a cue at a point (the palm), for medallion slot (0-4) when it has one.</summary>
        public static void Play(Cue cue, Vector3 at, int slot = -1)
        {
            var log = Dev.TestMode.Active ? new StringBuilder() : null;
            float rise = slot >= 0 ? 0.9f + 0.07f * slot : 1f; // medallion 1 lowest, 5 highest
            switch (cue)
            {
                case Cue.Open:
                    Sound(Sweep, at, 1.15f, 0.45f, 0f, log);
                    Buzz(0f, 0.015f, 0.22f, 200f, log);
                    Buzz(0.035f, 0.015f, 0.3f, 210f, log);
                    Buzz(0.07f, 0.015f, 0.38f, 220f, log);
                    break;
                case Cue.HoverWeapon:
                case Cue.HoverGadget:
                    // Sweeping across the arc must not machine-gun: one hover sound per 45 ms at most.
                    if (Time.unscaledTime - lastHoverSound > 0.045f) { lastHoverSound = Time.unscaledTime; Sound(HoverClip, at, rise, 0.55f, 0f, log); }
                    if (cue == Cue.HoverWeapon) Buzz(0f, 0.016f, 0.5f, 180f, log);
                    else Buzz(0f, 0.012f, 0.38f, 250f, log);
                    break;
                case Cue.HoverEmpty:
                    if (Time.unscaledTime - lastHoverSound > 0.045f) { lastHoverSound = Time.unscaledTime; Sound(Blip, at, 0.75f * rise, 0.25f, 0f, log); }
                    Buzz(0f, 0.012f, 0.18f, 110f, log);
                    break;
                case Cue.HoverCross:
                    Buzz(0f, 0.012f, 0.2f, 150f, log);
                    break;
                case Cue.Take:
                    Sound(Click, at, 1f, 0.8f, 0f, log);
                    Buzz(0f, 0.045f, 0.9f, 150f, log);
                    Buzz(0.07f, 0.03f, 0.35f, 80f, log);
                    break;
                case Cue.Quick:
                    Sound(Click, at, 1.05f, 0.7f, 0f, log);
                    Buzz(0f, 0.04f, 0.75f, 150f, log);
                    Buzz(0.06f, 0.025f, 0.3f, 80f, log);
                    break;
                case Cue.Cancel:
                    Sound(Back, at, 1f, 0.5f, 0f, log);
                    Buzz(0f, 0.035f, 0.22f, 90f, log);
                    break;
                case Cue.Denied:
                    Sound(Blip, at, 0.55f, 0.6f, 0f, log);
                    Sound(Blip, at, 0.5f, 0.6f, 0.09f, log);
                    Buzz(0f, 0.025f, 0.55f, 65f, log);
                    Buzz(0.09f, 0.025f, 0.55f, 65f, log);
                    break;
            }
            if (log != null) Plugin.Log.LogInfo($"[rosary] cue {cue}{(slot >= 0 ? " on medallion " + (slot + 1) : "")}:{log}");
        }

        /// <summary>A consumable taken from the rosary: the item's own "picked up" sound (the game gives it no draw sound).</summary>
        public static void ItemSound(InventoryItem item)
        {
            if (item == null || item.itemDefinition == null) return;
            try { item.itemDefinition.PlayInventorySoundUp(); }
            catch (System.Exception e) { Plugin.Log.LogWarning("Rosary: item sound: " + e.Message); return; }
            if (Dev.TestMode.Active) Plugin.Log.LogInfo($"[rosary] item sound: {item.itemDefinition.displayName} (its inventory \"up\" sound).");
        }

        /// <summary>Plays what is due (once per frame).</summary>
        public static void Tick()
        {
            if (pending.Count == 0) return;
            float now = Time.unscaledTime;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                if (pending[i].At > now) continue;
                Fire(pending[i]);
                pending.RemoveAt(i);
            }
        }

        // ---- Haptics: on the weapon hand (the left one for a left weapon hand)

        private static void Buzz(float delay, float seconds, float amp, float freq, StringBuilder log)
        {
            var p = new Pending { At = Time.unscaledTime + delay, Seconds = seconds, Amp = amp, Freq = freq };
            if (delay <= 0f) Fire(p); else pending.Add(p);
            log?.Append($" buzz {(delay > 0f ? $"+{delay * 1000f:0} ms " : "")}{seconds * 1000f:0} ms {amp:0.00} {freq:0} Hz on the {(VRConfig.LeftHanded ? "left" : "right")} hand;");
        }

        // ---- Sounds: the game's interface clips, at the hand

        private static void Sound(UISounds[] prefs, Vector3 at, float pitch, float volume, float delay, StringBuilder log)
        {
            var p = new Pending { At = Time.unscaledTime + delay, IsSound = true, Clips = prefs, Pitch = pitch, Volume = volume, Pos = at };
            if (delay <= 0f) Fire(p, log); else { pending.Add(p); log?.Append($" sound {prefs[0]} +{delay * 1000f:0} ms pitch {pitch:0.00};"); }
        }

        private static void Fire(Pending p, StringBuilder log = null)
        {
            if (!p.IsSound) { SteamVRInput.Haptic(VRConfig.LeftHanded, p.Seconds, p.Amp, p.Freq); return; }
            ListClipsOnce();
            AudioClip clip = null;
            UISounds used = p.Clips[0];
            foreach (var s in p.Clips)
            {
                clip = Clip(s);
                if (clip != null) { used = s; break; }
            }
            if (clip == null) { log?.Append($" sound {p.Clips[0]}: no clip;"); return; }
            var v = Voice();
            if (v == null) return;
            v.transform.position = p.Pos;
            v.clip = clip;
            v.pitch = p.Pitch;
            v.volume = p.Volume;
            v.Play();
            log?.Append($" sound {used} ({clip.name}) pitch {p.Pitch:0.00} volume {p.Volume:0.00};");
        }

        // SoundBankUI's clips by name (the game picks one at random the same way). Read from its table directly: its
        // own GetRandomSound logs a warning each time a list is empty.
        private static AudioClip Clip(UISounds s)
        {
            var bank = StaticInstance<SoundBankUI>.Instance;
            if (bank == null) return null;
            AudioClip[][] all = bank.flatClipList;
            int i = (int)s;
            if (all == null || i <= 0 || i >= all.Length || all[i] == null || all[i].Length == 0) return null;
            return all[i][Random.Range(0, all[i].Length)];
        }

        private static AudioSource Voice()
        {
            if (voices == null)
            {
                var host = new GameObject("SulfurVR Rosary Sounds");
                Object.DontDestroyOnLoad(host);
                voices = new AudioSource[4];
                for (int i = 0; i < voices.Length; i++)
                {
                    var go = new GameObject("Voice " + i);
                    go.transform.SetParent(host.transform, false);
                    var s = go.AddComponent<AudioSource>();
                    s.playOnAwake = false;
                    s.spatialBlend = 0.85f;       // from the hand, but never lost when the head turns away
                    s.rolloffMode = AudioRolloffMode.Logarithmic;
                    s.minDistance = 0.5f;          // full volume at arm's length
                    s.maxDistance = 8f;
                    s.dopplerLevel = 0f;
                    s.reverbZoneMix = 0f;
                    voices[i] = s;
                }
            }
            var v = voices[nextVoice];
            nextVoice = (nextVoice + 1) % voices.Length;
            if (v == null) { voices = null; return null; }
            var group = Group();
            if (v.outputAudioMixerGroup != group) v.outputAudioMixerGroup = group;
            return v;
        }

        // The game's interface group (its volume settings, its pause mute): the one of the bank's own source, else the
        // mixer's "Interface" group found by name as the game does (looked up again every few seconds until found).
        private static AudioMixerGroup interfaceGroup;
        private static float nextGroupTry;
        private static AudioMixerGroup Group()
        {
            var bank = StaticInstance<SoundBankUI>.Instance;
            if (bank != null && bank.audioSource != null && bank.audioSource.outputAudioMixerGroup != null) return bank.audioSource.outputAudioMixerGroup;
            if (interfaceGroup == null && Time.unscaledTime >= nextGroupTry)
            {
                nextGroupTry = Time.unscaledTime + 5f;
                try { interfaceGroup = MixerGroup.Interface.GetMixerGroup(); } catch { interfaceGroup = null; }
            }
            return interfaceGroup;
        }

        // Test runs: which of the game's clips exist in this build (the rosary falls back down each cue's list).
        private static void ListClipsOnce()
        {
            if (listed || !Dev.TestMode.Active) return;
            var bank = StaticInstance<SoundBankUI>.Instance;
            if (bank == null) return;
            listed = true;
            var sb = new StringBuilder();
            foreach (var s in new[] { UISounds.UI_sweep, UISounds.UI_InventoryOpen, UISounds.UI_Generic_Hover_Over, UISounds.UI_blip,
                                      UISounds.UI_SelectClick, UISounds.UI_OptionsSelect, UISounds.UI_SelectBack, UISounds.UI_PauseMenuClose })
            {
                AudioClip[][] all = bank.flatClipList;
                int n = all != null && (int)s < all.Length && all[(int)s] != null ? all[(int)s].Length : 0;
                sb.Append($" {s} {n};");
            }
            var group = Group();
            Plugin.Log.LogInfo($"[rosary] the game's interface clips:{sb} mixer group {(group != null ? group.name : "none")}.");
        }
    }
}
