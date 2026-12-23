using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using SulfurVR.Hands;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The effects on the player (burning, poisoned, frozen, shocked, wet, oily) on the bracer's plate. The flat game has
    // no icon or list for them: Player.HandleFullscreenEffect covers the screen (embers, bubbles, ice, bolts), blits that
    // VR.ScreenEffects turns off in the headset, so nothing told the player. (The game's StatusEffectList is an empty
    // class, and no status asset has its icon set.)
    // Here: the same six statuses, read from the player's stats. Four of them have a picture in the game, the one its
    // mutated enemies of that element carry (MutationDefinition.bandParticleSprite, in its own tint); wet and oily have
    // none, so the game's own word for them, in its language and HUD font. The charm keeps its tint at the edges of the
    // view (ViewOverlays).
    // They take the plate's middle line, the amulet's charge, while one is on: the medallion's ring shows that charge too.
    // The line pops once when an effect comes, like the coins; its content is made again only when one comes or goes.
    internal sealed class StatusRow
    {
        private const float Size = 96f, Gap = 24f, Width = 560f;

        private sealed class Mark
        {
            public readonly EntityAttributes Id;
            public readonly MutationDefinitions Source; // whose picture (None: the word)
            public readonly string Name;
            public readonly float Test;                 // the test command's amount
            public Image Icon;
            public TMP_Text Word;

            public Mark(EntityAttributes id, MutationDefinitions source, string name, float test) { Id = id; Source = source; Name = name; Test = test; }
        }

        // Test amounts: the player's most for fire and poison (7, about 7 s), frozen under 100 (there the game breaks the
        // ice with 40 damage).
        private readonly Mark[] marks =
        {
            new Mark(EntityAttributes.NegativeEffect_Burning, MutationDefinitions.Mutation_Fire, "Burning", 7f),
            new Mark(EntityAttributes.NegativeEffect_Poisoned, MutationDefinitions.Mutation_Poison, "Poisoned", 7f),
            new Mark(EntityAttributes.NegativeEffect_Frozen, MutationDefinitions.Mutation_Frost, "Frozen", 60f),
            new Mark(EntityAttributes.NegativeEffect_Electrocuted, MutationDefinitions.Mutation_Shock, "Electrocuted", 100f),
            new Mark(EntityAttributes.NegativeEffect_Wet, MutationDefinitions.None, "Wet", 100f),
            new Mark(EntityAttributes.NegativeEffect_Oily, MutationDefinitions.None, "Oily", 100f),
        };

        private readonly RectTransform row;
        private readonly TMP_FontAsset font;
        private int shown;      // a bit per mark
        private float fit = 1f, most = 1f, pop;

        /// <summary>An effect is on the plate now.</summary>
        public bool Shown => shown != 0;

        public StatusRow(RectTransform row, TMP_FontAsset font)
        {
            this.row = row;
            this.font = font;
        }

        /// <summary>Each frame. False: no effect, the line is free for the charge.</summary>
        public bool Tick(Unit unit)
        {
            int now = 0;
            var stats = unit != null && unit.IsAlive ? unit.Stats : null; // the flat game ends its effects at death
            if (stats != null)
                for (int i = 0; i < marks.Length; i++)
                {
                    // Under water the game keeps the player wet and shows it only once out: the charge stays for the swim.
                    if (marks[i].Id == EntityAttributes.NegativeEffect_Wet && unit.isSubmerged) continue;
                    if (stats.GetStatus(marks[i].Id) > 0f) now |= 1 << i;
                }
            if (now != shown)
            {
                if ((now & ~shown) != 0) pop = 1f;
                shown = now;
                Layout();
                row.localScale = Vector3.one * fit;
                if (Dev.TestMode.Active || VRConfig.RecordSessions.Value) Plugin.Log.LogInfo("[status] plate: " + OnPlate());
            }
            if (pop > 0f)
            {
                pop = Mathf.MoveTowards(pop, 0f, Time.unscaledDeltaTime / 0.6f);
                row.localScale = Vector3.one * Mathf.Min(fit * (1f + 0.22f * pop * pop), most);
            }
            return shown != 0;
        }

        public void Hide()
        {
            shown = 0;
            if (row != null) row.gameObject.SetActive(false);
        }

        // The marks that are on, side by side and centred, the whole made smaller if it is wider than the plate.
        private void Layout()
        {
            row.gameObject.SetActive(shown != 0);
            float total = -Gap;
            for (int i = 0; i < marks.Length; i++)
            {
                bool on = (shown & (1 << i)) != 0;
                if (on) { Make(marks[i]); total += WidthOf(marks[i]) + Gap; }
                if (marks[i].Icon != null) marks[i].Icon.gameObject.SetActive(on);
                if (marks[i].Word != null) marks[i].Word.gameObject.SetActive(on);
            }
            if (shown == 0) return;
            most = Width / Mathf.Max(total, 1f);
            fit = Mathf.Min(1f, most);
            float x = -total * 0.5f;
            for (int i = 0; i < marks.Length; i++)
            {
                if ((shown & (1 << i)) == 0) continue;
                float w = WidthOf(marks[i]);
                var rt = marks[i].Icon != null ? marks[i].Icon.rectTransform : marks[i].Word.rectTransform;
                rt.sizeDelta = new Vector2(w, Size);
                rt.anchoredPosition = new Vector2(x + w * 0.5f, 0f);
                x += w + Gap;
            }
        }

        private static float WidthOf(Mark m)
        {
            if (m.Icon != null) return Size;
            // Not measurable yet if it is made while the hand (and so the plate) is hidden.
            try { return Mathf.Max(m.Word.GetPreferredValues(m.Word.text).x, 10f); } catch { return 40f * Mathf.Max(1, m.Word.text.Length); }
        }

        // A mark's picture or word, the first time it shows (the game's assets are loaded by then).
        private void Make(Mark m)
        {
            if (m.Icon != null) return;
            if (m.Word != null) { m.Word.text = Readable(m); return; } // the language may have changed
            Sprite sprite = null;
            Color tint = Color.white;
            if (m.Source != MutationDefinitions.None)
            {
                string why = "it has no picture";
                try { sprite = Picture(m.Source, out tint); }
                catch (Exception e) { why = $"{e.GetType().Name}: {e.Message}"; }
                if (sprite == null) Plugin.Log.LogWarning($"[status] no game picture for {m.Name} ({m.Source}, {why}): its word instead.");
            }
            if (sprite != null)
            {
                m.Icon = BodyHud.Slot(row, m.Name, Vector2.zero, new Vector2(Size, Size)).gameObject.AddComponent<Image>();
                m.Icon.sprite = sprite;
                tint.a = 1f;
                m.Icon.color = tint;
                m.Icon.preserveAspect = true;
                m.Icon.raycastTarget = false;
                return;
            }
            m.Word = BodyHud.Label(row, m.Name, Vector2.zero, new Vector2(300f, Size), font, 68f, TextAlignmentOptions.Center);
            m.Word.text = Readable(m);
        }

        // Kept apart (no inlining): a renamed game member then only fails here, inside the caller's try.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Sprite Picture(MutationDefinitions source, out Color tint)
        {
            var def = source.GetAsset();
            tint = def != null ? def.bandParticleSpriteTint : Color.white;
            return def != null ? def.bandParticleSprite : null;
        }

        // The HUD font has no Cyrillic, Japanese, Korean or Chinese letters: the English word there.
        private static string Readable(Mark m)
        {
            string word = GameWord(m);
            try { return m.Word.font == null || m.Word.font.HasCharacters(word) ? word : m.Name; }
            catch { return m.Name; }
        }

        // The game's word for a status, as its item tooltips have it, in the player's language; through reflection, so the
        // mod needs no reference to the localisation package.
        private static MethodInfo translate;
        private static bool translateTried;
        private static string GameWord(Mark m)
        {
            try
            {
                if (!translateTried)
                {
                    translateTried = true;
                    var type = Type.GetType("I2.Loc.LocalizationManager, I2AsmDef");
                    if (type != null)
                        foreach (var g in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                        {
                            var ps = g.GetParameters();
                            if (g.Name == "GetTranslation" && ps.Length >= 1 && ps[0].ParameterType == typeof(string)) { translate = g; break; }
                        }
                    if (translate == null) Plugin.Log.LogWarning("[status] the game's translations were not found; English words.");
                }
                if (translate == null) return m.Name;
                var pars = translate.GetParameters();
                var args = new object[pars.Length];
                string term = "EntityAttributes/" + m.Id + "_itemDescription";
                args[0] = term;
                for (int i = 1; i < pars.Length; i++) args[i] = pars[i].HasDefaultValue ? pars[i].DefaultValue : null;
                string s = translate.Invoke(null, args) as string;
                return string.IsNullOrEmpty(s) || s == term ? m.Name : s;
            }
            catch { return m.Name; }
        }

        // ---- Test command

        private string OnPlate()
        {
            if (shown == 0) return "no effect";
            var sb = new StringBuilder();
            for (int i = 0; i < marks.Length; i++)
            {
                if ((shown & (1 << i)) == 0) continue;
                var m = marks[i];
                sb.Append(sb.Length > 0 ? ", " : "").Append(m.Name).Append(" (")
                  .Append(m.Icon != null ? "picture " + m.Icon.sprite.name : m.Word != null ? "word \"" + m.Word.text + "\"" : "nothing").Append(')');
            }
            return sb.ToString();
        }

        /// <summary>status: the effects on the player, what the plate shows of them, and the flat screen effects' state.
        /// status on [name ...]: those effects put on the player through the game's stats, as a hit does (Burning and
        /// Poisoned by default; Frozen, Electrocuted, Wet, Oily). They hurt and wear off as in the game. status off: all
        /// six cleared.</summary>
        public string Command(string[] a)
        {
            var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
            if (unit == null || !unit.IsAlive) throw new Exception("no living player");
            string sub = a.Length > 0 ? a[0] : "";
            if (sub == "off")
            {
                foreach (var m in marks) unit.Stats.SetStatus(m.Id, 0f);
                return "effects cleared; " + OnPlayer(unit);
            }
            if (sub == "on")
            {
                string[] names = a.Length > 1 ? new string[a.Length - 1] : new[] { "Burning", "Poisoned" };
                if (a.Length > 1) Array.Copy(a, 1, names, 0, names.Length);
                foreach (string n in names)
                {
                    Mark m = Array.Find(marks, x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
                    if (m == null) throw new Exception("unknown effect " + n + " (Burning, Poisoned, Frozen, Electrocuted, Wet, Oily)");
                    unit.Stats.SetStatus(m.Id, m.Test);
                }
                return "effects put on; " + OnPlayer(unit);
            }
            if (sub != "") throw new Exception("status [on [name ...] | off]");
            var fx = FullscreenEffects.instance;
            string flat = fx == null || fx.burningEffect == null || fx.poisonEffect == null ? "not found"
                : fx.burningEffect.mute && fx.poisonEffect.mute ? "off (VR)" : "on";
            return $"{OnPlayer(unit)}; plate: {OnPlate()}, {(row.gameObject.activeInHierarchy && WristGear.Visible ? "drawn" : "not drawn")}, " +
                   $"alpha {(WristGear.PlateGroup != null ? WristGear.PlateGroup.alpha : 1f).ToString("0.00", CultureInfo.InvariantCulture)}, " +
                   $"scale {fit.ToString("0.00", CultureInfo.InvariantCulture)}; the game's flat screen effects: {flat}";
        }

        private string OnPlayer(Unit unit)
        {
            var sb = new StringBuilder("player: ");
            int n = 0;
            foreach (var m in marks)
            {
                float v = unit.Stats.GetStatus(m.Id);
                if (v > 0f) sb.Append(n++ > 0 ? ", " : "").Append(m.Name).Append(' ').Append(v.ToString("0.0", CultureInfo.InvariantCulture));
            }
            return n > 0 ? sb.ToString() : "player: no effect";
        }
    }
}
