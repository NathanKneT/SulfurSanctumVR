using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Audio;
using UnityEngine;

namespace SulfurVR.Hands
{
    // While the rosary is open, time slows (a player's wish on Nexus: "if the game paused while selecting weapons").
    // Lore: the rosary is a prayer, and a prayer holds the moment; the world goes on, slowly and low, the hands and the
    // beads do not (they run on real time).
    //
    // How the game handles time (core.cs): one owner. GameManager keeps its own scale (`timeScale`, eased by
    // SetTimeScale over unscaled time, times the player's Stat_DefaultTimeScale) and writes it to Time.timeScale in its
    // Update every frame while Running, 0 while Paused or Loading. Its slow motions (a hurt by a punishing trap 0.25,
    // death 0.5 over 2 s, 0.33 in a gameplay event, dev keys) all go through SetTimeScale, which also lowers the game
    // world's audio: the mixer's exposed "GameWorldPitch" = its scale (ScaleAudioSources; the interface group, where the
    // rosary's own sounds play, is not touched). The game never changes Time.fixedDeltaTime.
    //
    // So our factor is applied on top of the game's value, never instead of it: a postfix on GameManager.Update
    // multiplies what it has just written (Running only: a pause or a loading screen stays at 0), a prefix on
    // ScaleAudioSources multiplies the pitch it sets. Whatever the game asks while the rosary is open (a hit stop, its
    // death slow motion) wins and is only scaled by ours. Restoring is the game's own value: Time.timeScale = its scale,
    // the pitch = its scale, the physics step = the one found when we started.
    // The physics step is scaled with us (as many physics steps per real second as before: bodies and the player's
    // capsule stay smooth instead of stepping 5 times a second at 0.2x), then restored.
    // Eased in and out over 0.15 s of real time (smoothstep), so neither the opening nor a take jolts.
    internal static class RosarySlow
    {
        private const float Ease = 0.15f;        // seconds of real time, in and out
        private static float p;                  // 0 normal time, 1 the full slow motion (before easing)
        /// <summary>Our share of the time scale this frame (1 = none), multiplied onto the game's.</summary>
        public static float Factor { get; private set; } = 1f;
        private static bool engaged;             // the physics step and the pitch are ours
        private static float baseFixed, wroteFixed, lastPitch = -1f;
        private static float lastBase = -1f;     // the step given back at the last close (-1: never slowed yet)
        private static bool warnedStep;
        private static bool patched;

        public static void Patch(Harmony h)
        {
            var update = AccessTools.Method(typeof(GameManager), "Update");
            var audio = AccessTools.Method(typeof(GameManager), "ScaleAudioSources");
            if (update == null) { Plugin.Log.LogWarning("Rosary slow motion: GameManager.Update not found; time is never slowed."); return; }
            h.Patch(update, postfix: new HarmonyMethod(typeof(RosarySlow), nameof(AfterGameUpdate)));
            if (audio != null) h.Patch(audio, prefix: new HarmonyMethod(typeof(RosarySlow), nameof(ScalePitch)));
            else Plugin.Log.LogWarning("Rosary slow motion: GameManager.ScaleAudioSources not found; a hit stop while the rosary is open sets the pitch alone.");
            patched = true;
        }

        private static float Setting => VRConfig.RosarySlowMotion == null ? 1f : Mathf.Clamp(VRConfig.RosarySlowMotion.Value, 0.05f, 1f);

        /// <summary>Every frame, real time (from Rosary.Update, before its VR check: VR turned off still restores).</summary>
        public static void Tick()
        {
            float setting = Setting;
            bool want = patched && VR.XRBoot.Active && Rosary.Open && setting < 0.999f;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            p = VR.XRBoot.Active ? Mathf.MoveTowards(p, want ? 1f : 0f, dt / Ease) : 0f;
            float s = p * p * (3f - 2f * p);
            Factor = p <= 0f ? 1f : Mathf.Lerp(1f, setting, s);
            Apply();
        }

        private static void Apply()
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (Factor < 1f)
            {
                if (!engaged)
                {
                    // The step in place while not slowed (the game's, or anyone's who changed it meanwhile) is the base,
                    // read once here and never again while ours is applied: reading it back each frame compounded
                    // (Unity's getter does not return exactly what was set), down to its 0.1 ms floor.
                    engaged = true;
                    baseFixed = Time.fixedDeltaTime;
                    Plugin.Log.LogInfo($"[rosary] slow motion in: {Setting:0.##}x over the game's {(gm != null ? gm.TimeScale : 1f):0.##}, physics step {baseFixed * 1000f:0.00} ms.");
                }
                else if (Mathf.Abs(Time.fixedDeltaTime - wroteFixed) > 0.1f * wroteFixed && !warnedStep)
                {
                    warnedStep = true;
                    Plugin.Log.LogWarning($"[rosary] slow motion: the physics step reads {Time.fixedDeltaTime * 1000f:0.000} ms, we set {wroteFixed * 1000f:0.000} ms; kept ours (base {baseFixed * 1000f:0.00} ms).");
                }
                wroteFixed = baseFixed * Factor;
                Time.fixedDeltaTime = wroteFixed;
                if (gm != null)
                {
                    if (gm.gameState == GameState.Running) Time.timeScale = gm.TimeScale * Factor;
                    SetPitch(gm.TimeScale * Factor);
                }
            }
            else if (engaged)
            {
                engaged = false;
                Time.fixedDeltaTime = baseFixed; // exactly the step found before
                lastBase = baseFixed; warnedStep = false;
                if (gm != null)
                {
                    // The game's own values, at once (its Update writes the same next frame).
                    if (gm.gameState == GameState.Running) Time.timeScale = gm.TimeScale;
                    SetPitch(gm.TimeScale);
                }
                lastPitch = -1f;
                Plugin.Log.LogInfo($"[rosary] slow motion out: time back to the game's {(gm != null ? gm.TimeScale : 1f):0.##} " +
                                   $"({(gm != null ? gm.gameState.ToString() : "no game")}), physics step {Time.fixedDeltaTime * 1000f:0.0} ms.");
            }
        }

        private static void SetPitch(float v)
        {
            if (Mathf.Abs(v - lastPitch) < 0.0005f) return;
            lastPitch = v;
            try
            {
                var mixer = StaticInstance<AudioSettingsManager>.Instance?.gameWorldMixerGroup?.audioMixer;
                if (mixer != null) mixer.SetFloat("GameWorldPitch", v);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning("Rosary slow motion: pitch not set (" + e.Message + ")."); }
        }

        // After the game wrote its scale for this frame: ours on top (Running only; paused and loading stay at 0).
        private static void AfterGameUpdate(GameManager __instance)
        {
            if (Factor < 1f && __instance.gameState == GameState.Running) Time.timeScale = __instance.TimeScale * Factor;
        }

        // The game lowers its world's audio with its own slow motions: a hit stop while the rosary is open keeps ours.
        private static void ScalePitch(ref float scaleVal)
        {
            if (Factor < 1f) { scaleVal *= Factor; lastPitch = scaleVal; }
        }

        /// <summary>rosary slow: the state. rosary slow pause|resume: the game's own pause (no menu), without a button
        /// press (a simulated press would let go of the rosary first). rosary slow game x: the game's own SetTimeScale(x),
        /// as its hit stops do.</summary>
        public static string Command(string[] a)
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (a.Length >= 2 && gm == null) throw new System.Exception("no GameManager");
            if (a.Length >= 2 && a[1] == "pause") { gm.PauseGame(false); return "game paused; " + Info(); }
            if (a.Length >= 2 && a[1] == "resume") { gm.ResumeGame(); return "game resumed; " + Info(); }
            if (a.Length >= 3 && a[1] == "expect") return Expect(a[2]);
            if (a.Length >= 3 && a[1] == "game")
            {
                gm.SetTimeScale(float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture));
                return "game's SetTimeScale(" + a[2] + "); " + Info();
            }
            return Info();
        }

        // rosary slow expect off|held: throws (with cmd! the run stops) unless time is given back (ours 1, the physics step
        // the one found before the last slow motion, within 1%) or held (ours at the setting, the step base x ours, not
        // collapsed).
        private static string Expect(string what)
        {
            float step = Time.fixedDeltaTime;
            if (what == "off")
            {
                if (Factor < 1f || engaged) throw new System.Exception("still slowed: " + Info());
                if (lastBase > 0f && Mathf.Abs(step - lastBase) > 0.01f * lastBase)
                    throw new System.Exception($"physics step {step * 1000f:0.000} ms after close, {lastBase * 1000f:0.000} ms before: " + Info());
                return "OK off; " + Info();
            }
            if (what == "held")
            {
                if (!engaged || p < 1f || Mathf.Abs(Factor - Setting) > 0.001f) throw new System.Exception("not held: " + Info());
                float want = baseFixed * Factor;
                if (Mathf.Abs(step - want) > 0.01f * want || step < 0.0005f)
                    throw new System.Exception($"physics step {step * 1000f:0.000} ms, expected {want * 1000f:0.000} ms: " + Info());
                return "OK held; " + Info();
            }
            throw new System.Exception("rosary slow expect off|held");
        }

        public static string Info()
        {
            var gm = StaticInstance<GameManager>.Instance;
            string phase = Factor >= 1f ? "off" : p >= 1f ? "held" : Rosary.Open ? "easing in" : "easing out";
            float pitch = float.NaN;
            try { StaticInstance<AudioSettingsManager>.Instance?.gameWorldMixerGroup?.audioMixer?.GetFloat("GameWorldPitch", out pitch); } catch { }
            return $"slow motion {phase}: setting {Setting:0.###}x, ours {Factor:0.###}, game's timeScale " +
                   $"{(gm != null ? gm.TimeScale.ToString("0.###") : "-")} ({(gm != null ? gm.gameState.ToString() : "no game")}), " +
                   $"Time.timeScale {Time.timeScale:0.###}, physics step {Time.fixedDeltaTime * 1000f:0.000} ms" +
                   $"{(engaged ? $" (we set {wroteFixed * 1000f:0.000}, base {baseFixed * 1000f:0.000})" : lastBase > 0f ? $" (given back {lastBase * 1000f:0.000})" : "")}, world pitch {pitch:0.###}, rosary {(Rosary.Open ? "open" : "closed")}";
        }
    }
}
