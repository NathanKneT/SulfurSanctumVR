using System;
using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // "VR Options": comfort presets and the VR settings, one page.
    //
    // Opened by a button cloned from the game's own Options button, in the pause menu and in the main menu, so it
    // looks, sounds and navigates like its neighbours. The page is a canvas of the UI camera, so it shows on the panel
    // and the laser and the gamepad (stick up/down to pick a row, left/right to change it) both work.
    // Settings go to BepInEx's config file at once. The Controls page is in VRMenu.Controls.cs.
    internal sealed partial class VRMenu : MonoBehaviour
    {
        public static VRMenu Instance { get; private set; }
        public static bool Open => Instance != null && Instance.root != null && Instance.root.activeSelf;

        private const string ButtonName = "SulfurVR Options";
        private static readonly Color Gold = Hex("FAA940"), Title = Hex("DC9B39"), Ink = Hex("F2E9D8"), Dim = Hex("B9B1A2");
        private static readonly Color Back = new Color(0.106f, 0.165f, 0.180f, 0.97f); // the game's dialogue teal, deeper

        private GameObject root;
        private TMP_FontAsset font;
        private Material fontMat;
        private Sprite buttonSprite;
        private Image.Type buttonType;
        private float buttonPpu = 1f;
        private GameObject hidden;          // the game menu hidden while this page is open
        private GameObject returnTo;        // the button to select again on close
        private GameObject mainOptionsObj, mainVrButton;
        private GameObject pauseOptionsObj, pauseVrButton;
        private bool fromPause, hadMenu;
        private float nextScan;
        private readonly List<Action> refreshers = new List<Action>();
        private readonly List<Button> presetButtons = new List<Button>();
        private Button firstRow;

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("vrmenu", a =>
            {
                if (a.Length > 0 && a[0] == "close") { Close(); return "closed"; }
                if (a.Length > 0 && a[0] == "preset") { VRConfig.ApplyPreset((ComfortPreset)Enum.Parse(typeof(ComfortPreset), a[1], true)); Refresh(); return "preset " + VRConfig.Preset.Value; }
                OpenMenu(null, false);
                return "opened";
            });
            Dev.TestSpot.Register();
            Dev.TestBench.Register();
            Dev.Armory.Register();
            Dev.DevCommands.Register("vrset", a =>
            {
                var f = typeof(VRConfig).GetField(a[0]);
                if (!(f?.GetValue(null) is BepInEx.Configuration.ConfigEntryBase e)) throw new Exception("no setting " + a[0]);
                e.SetSerializedValue(a[1]);
                if (a[0] == "RenderScale") VR.XRBoot.ApplyRenderScale();
                Refresh();
                return $"{a[0]} = {e.BoxedValue}";
            });
        }

        private static Color Hex(string h) { ColorUtility.TryParseHtmlString("#" + h, out var c); return c; }

        private void Update()
        {
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; InjectButtons(); }
            SyncButtonVisibility(mainOptionsObj, mainVrButton);
            SyncButtonVisibility(pauseOptionsObj, pauseVrButton);
            if (!Open) return;
            var gm = StaticInstance<GameManager>.Instance;
            // A level loads: close, and give the game its pause menu back (fourth headset test: after a level change
            // from the test bench the game stayed paused with its pause menu still hidden, and the player was stuck).
            if (gm != null && gm.gameState == GameState.Loading) { Close(true); return; }
            // The game left the pause (or the main menu went away) under us: just go.
            if (fromPause ? gm == null || gm.gameState != GameState.Paused : hadMenu && hidden == null) { Close(false); return; }
            if (Input.SteamVRInput.Jump.Pressed) // Circle / B: back (to the main page from a second one)
            {
                if (shownPage != null) ShowPage(null);
                else Close();
            }
        }

        // ---- The "VR Options" buttons in the game's menus

        private static void SyncButtonVisibility(GameObject source, GameObject clone)
        {
            if (source != null && clone != null && clone.activeSelf != source.activeSelf)
                clone.SetActive(source.activeSelf);
        }

        private void InjectButtons()
        {
            var cm = StaticInstance<CanvasManager>.Instance;
            if (cm != null && cm.pauseMenu != null && cm.pauseMenu.optionsButton != null)
            {
                pauseOptionsObj = cm.pauseMenu.optionsButton;
                pauseVrButton = AddButton(pauseOptionsObj, () => OpenMenu(cm.pauseMenu.gameObject, true));
            }
            var mainOptions = GameObject.Find("UI/Canvas/MainMenu/ButtonsContainer/Options");
            if (mainOptions != null)
            {
                mainOptionsObj = mainOptions;
                mainVrButton = AddButton(mainOptions, () => OpenMenu(mainOptions.transform.parent.parent.gameObject, false));
            }
        }

        private GameObject AddButton(GameObject options, Action open)
        {
            Transform parent = options.transform.parent;
            if (parent == null) return null;
            var existing = parent.Find(ButtonName);
            if (existing != null) return existing.gameObject;
            var clone = Instantiate(options, parent);
            clone.name = ButtonName;
            clone.transform.SetSiblingIndex(options.transform.GetSiblingIndex() + 1);
            // No localisation component may put "Options" back.
            foreach (var c in clone.GetComponentsInChildren<MonoBehaviour>(true))
                if (c != null && c.GetType().Name.IndexOf("Locali", StringComparison.OrdinalIgnoreCase) >= 0) Destroy(c);
            foreach (var t in clone.GetComponentsInChildren<EventTrigger>(true)) t.triggers.Clear();
            var label = clone.GetComponentInChildren<TMP_Text>(true);
            if (label != null) label.text = "VR Options";
            var b = clone.GetComponent<Button>();
            if (b != null) { b.onClick = new Button.ButtonClickedEvent(); b.onClick.AddListener(() => open()); }
            var comps = new List<string>();
            foreach (var c in clone.GetComponents<Component>()) comps.Add(c.GetType().Name);
            Plugin.Log.LogInfo($"VR menu: \"VR Options\" added after {Dev.DevCommands.PathOf(options.transform)} ({string.Join(",", comps)}).");
            TakeStyle(options);
            return clone;
        }

        // The page borrows the game's font and button frame from its Options button.
        private void TakeStyle(GameObject options)
        {
            if (font != null) return;
            var label = options.GetComponentInChildren<TMP_Text>(true);
            if (label != null) { font = label.font; fontMat = label.fontSharedMaterial; }
            foreach (var img in options.GetComponentsInChildren<Image>(true))
                if (img.name == "PanelMain" && img.sprite != null) { buttonSprite = img.sprite; buttonType = img.type; buttonPpu = img.pixelsPerUnitMultiplier; break; }
        }

        // ---- Open / close

        public void OpenMenu(GameObject gameMenu, bool pause)
        {
            if (root == null) Build();
            hidden = gameMenu;
            hadMenu = gameMenu != null;
            fromPause = pause;
            returnTo = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            if (hidden != null) hidden.SetActive(false);
            Refresh();
            ShowPage(null);
            root.SetActive(true);
            if (EventSystem.current != null && firstRow != null) EventSystem.current.SetSelectedGameObject(firstRow.gameObject);
            Plugin.Log.LogInfo("VR menu opened.");
        }

        public void Close(bool showGameMenu = true)
        {
            if (!Open) return;
            root.SetActive(false);
            if (showGameMenu && hidden != null) hidden.SetActive(true);
            if (showGameMenu && returnTo != null && EventSystem.current != null) EventSystem.current.SetSelectedGameObject(returnTo);
            hidden = null;
            Plugin.Log.LogInfo("VR menu closed.");
        }

        private void Refresh() { foreach (var r in refreshers) r(); }

        // ---- The page

        private void Build()
        {
            root = new GameObject("SulfurVR Menu", typeof(RectTransform)) { layer = 5 };
            DontDestroyOnLoad(root);
            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = VRUI.UiCamera;
            canvas.planeDistance = 0.5f;
            canvas.sortingOrder = 30000;
            var scaler = root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            root.AddComponent<GraphicRaycaster>();

            var rt = (RectTransform)root.transform;
            Box(rt, "Border", Vector2.zero, new Vector2(1768f, 948f), Gold);
            var frame = Box(rt, "Frame", Vector2.zero, new Vector2(1760f, 940f), Back);

            Text(frame, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "VR OPTIONS", 58f, Gold, TextAlignmentOptions.Center);
            Text(frame, "Hint", new Vector2(0f, 352f), new Vector2(1500f, 40f),
                "A preset sets turning, vignette, screen effects and cutscenes at once. Everything below can be changed on its own.", 24f, Dim, TextAlignmentOptions.Center);

            // Presets
            Text(frame, "PresetLabel", new Vector2(-620f, 272f), new Vector2(360f, 70f), "Comfort preset", 34f, Gold, TextAlignmentOptions.Left);
            string[] names = { "Comfort", "Standard", "Veteran" };
            for (int i = 0; i < 3; i++)
            {
                var p = (ComfortPreset)i;
                var b = MakeButton(frame, "Preset" + names[i], new Vector2(-200f + i * 300f, 272f), new Vector2(270f, 72f), names[i], 34f,
                    () => { VRConfig.ApplyPreset(p); Refresh(); });
                var fill = Box((RectTransform)b.transform, "Fill", Vector2.zero, new Vector2(258f, 60f), new Color(Gold.r, Gold.g, Gold.b, 0.18f));
                fill.SetAsFirstSibling();
                fill.GetComponent<Image>().raycastTarget = false;
                presetButtons.Add(b);
            }
            var custom = Text(frame, "Custom", new Vector2(700f, 272f), new Vector2(160f, 70f), "", 26f, Dim, TextAlignmentOptions.Center);
            refreshers.Add(() =>
            {
                for (int i = 0; i < presetButtons.Count; i++)
                {
                    bool on = (int)VRConfig.Preset.Value == i;
                    var img = presetButtons[i].targetGraphic as Image;
                    if (img != null) img.color = on ? Gold : new Color(Gold.r, Gold.g, Gold.b, 0.3f);
                    var fill = presetButtons[i].transform.Find("Fill");
                    if (fill != null) fill.gameObject.SetActive(on);
                    var t = presetButtons[i].GetComponentInChildren<TMP_Text>();
                    if (t != null) t.color = on ? Gold : Dim;
                }
                custom.text = VRConfig.Preset.Value == ComfortPreset.Custom ? "(custom)" : "";
            });

            // Two columns of settings
            const float lx = -435f, rx = 435f, top = 175f, step = 74f;
            Text(frame, "HeadLeft", new Vector2(lx, top), new Vector2(800f, 50f), "TURNING AND MOVING", 30f, Title, TextAlignmentOptions.Left);
            Text(frame, "HeadRight", new Vector2(rx, top), new Vector2(800f, 50f), "BODY AND INTERFACE", 30f, Title, TextAlignmentOptions.Left);

            float y = top - step;
            Row(frame, lx, y, "Turning", () => VRConfig.TurnMode.Value == TurnMode.Snap ? "Snap" : "Smooth",
                d => { VRConfig.TurnMode.Value = VRConfig.TurnMode.Value == TurnMode.Snap ? TurnMode.Smooth : TurnMode.Snap; VRConfig.ComfortChanged(); }, true);
            y -= step;
            Row(frame, lx, y, "Snap angle", () => $"{VRConfig.SnapTurnAngle.Value:0.#} degrees",
                d => { VRConfig.SnapTurnAngle.Value = Cycle(VRConfig.SnapTurnAngle.Value, new[] { 22.5f, 30f, 45f, 60f, 90f }, d); });
            y -= step;
            Row(frame, lx, y, "Smooth turn speed", () => $"{VRConfig.SmoothTurnSpeed.Value:0} degrees/s",
                d => { VRConfig.SmoothTurnSpeed.Value = Cycle(VRConfig.SmoothTurnSpeed.Value, new[] { 60f, 90f, 120f, 150f, 180f, 240f, 300f }, d); });
            y -= step;
            Row(frame, lx, y, "Move toward", () => VRConfig.MoveDirection.Value == MoveDirection.Head ? "Where I look" : "Where the hand points",
                d => { VRConfig.MoveDirection.Value = VRConfig.MoveDirection.Value == MoveDirection.Head ? MoveDirection.Controller : MoveDirection.Head; });
            y -= step;
            Row(frame, lx, y, "Comfort vignette", () => VRConfig.Vignette.Value.ToString(),
                d => { VRConfig.Vignette.Value = Step(VRConfig.Vignette.Value, d); VRConfig.ComfortChanged(); });
            y -= step;
            Row(frame, lx, y, "Screen effects", () => VRConfig.ScreenEffects.Value.ToString(),
                d => { VRConfig.ScreenEffects.Value = Step(VRConfig.ScreenEffects.Value, d); VRConfig.ComfortChanged(); });
            y -= step;
            Row(frame, lx, y, "Cutscenes", () => VRConfig.CinemaScreen.Value ? "Cinema screen" : "Inside the scene",
                d => { VRConfig.CinemaScreen.Value = !VRConfig.CinemaScreen.Value; });

            y = top - step;
            Row(frame, rx, y, "Weapon hand", () => VRConfig.DominantHand.Value.ToString(),
                d => { VRConfig.DominantHand.Value = VRConfig.DominantHand.Value == WeaponHand.Right ? WeaponHand.Left : WeaponHand.Right; });
            y -= step;
            Row(frame, rx, y, "Gun angle", () => $"{VRConfig.GripPitch.Value:0} degrees",
                d => { VRConfig.GripPitch.Value = Mathf.Clamp(Mathf.Round(VRConfig.GripPitch.Value) + 2f * d, 0f, 100f); });
            y -= step;
            Row(frame, rx, y, "Vibration", () => VRConfig.Haptics.Value.ToString(),
                d => { VRConfig.Haptics.Value = Step(VRConfig.Haptics.Value, d); });
            y -= step;
            Row(frame, rx, y, "Health and ammo", () => VRConfig.Hud.Value == HudMode.Wrist ? "On the wrist and gun" : "Floating panel",
                d => { VRConfig.Hud.Value = VRConfig.Hud.Value == HudMode.Wrist ? HudMode.Panel : HudMode.Wrist; });
            y -= step;
            Row(frame, rx, y, "World scale", () => $"{VRConfig.WorldScale.Value:0.00}x",
                d => { VRConfig.WorldScale.Value = Mathf.Clamp(Mathf.Round((VRConfig.WorldScale.Value + 0.05f * d) * 20f) / 20f, 0.7f, 1.3f); });
            y -= step;
            Row(frame, rx, y - step, "Render quality", () => $"{VRConfig.RenderScale.Value * 100f:0}%",
                d => { VRConfig.RenderScale.Value = Mathf.Clamp(Mathf.Round((VRConfig.RenderScale.Value + 0.1f * d) * 10f) / 10f, VRConfig.RenderScaleMin, VRConfig.RenderScaleMax); VR.XRBoot.ApplyRenderScale(); });
            Row(frame, rx, y, "Hand size", () => $"{VRConfig.HandSize.Value:0}%",
                d => { VRConfig.HandSize.Value = Mathf.Clamp(VRConfig.HandSize.Value + 5f * d, 70f, 130f); });

            mainPage = frame.gameObject;
            BuildWeapons(rt, frame);
            BuildControls(rt, frame);
            BuildSpectator(rt, frame);
            if (VRConfig.RecordSessions.Value) BuildBench(rt, frame);
            if (Dev.Armory.Available) BuildArmory(rt, frame);

            MakeButton(frame, "Recenter", new Vector2(-220f, -405f), new Vector2(380f, 74f), "Recenter view", 34f,
                () => VR.HeadRig.Instance?.Recenter());
            MakeButton(frame, "Back", new Vector2(220f, -405f), new Vector2(320f, 74f), "Back", 36f, () => Close());
            // Credit: who made the mod and where to find it, on a small plate just under the frame (every page shows it).
            var plate = Box(rt, "Credit", new Vector2(0f, -500f), new Vector2(980f, 46f), Back);
            Text(plate, "Text", Vector2.zero, new Vector2(960f, 46f),
                $"SULFUR: Sanctum VR {Plugin.Version}  ·  by NathanKneT  ·  github.com/NathanKneT/SulfurSanctumVR", 24f, Dim, TextAlignmentOptions.Center);
            root.SetActive(false);
            Plugin.Log.LogInfo($"VR menu built (font {(font != null ? font.name : "TMP default")}, frame sprite {(buttonSprite != null ? buttonSprite.name : "none")}).");
        }

        // Headset testing only (while session recording is on): the test bench, a second page.
        private void BuildBench(RectTransform rt, RectTransform frame)
        {
            var bench = Box(rt, "Bench", Vector2.zero, new Vector2(1760f, 940f), Back);
            Text(bench, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "TEST BENCH", 58f, Gold, TextAlignmentOptions.Center);
            Text(bench, "Hint", new Vector2(0f, 352f), new Vector2(1500f, 40f),
                "Headset testing: everything here acts at once. Shown only while session recording is on.", 24f, Dim, TextAlignmentOptions.Center);
            var status = Text(bench, "Status", new Vector2(0f, -330f), new Vector2(1400f, 50f), "", 30f, Ink, TextAlignmentOptions.Center);
            var actions = new (string label, Func<string> run)[]
            {
                ("Weapons kit", Dev.TestBench.GiveKit),
                ("Melee enemy", () => Dev.TestBench.Spawn("GoblinSpearman")),
                ("Archer enemy", () => Dev.TestBench.Spawn("CorruptedGoblinArcher")),
                ("Kill enemies", Dev.TestBench.KillAll),
                ("Fill amulet", Dev.TestBench.FillAmulet),
                ("Caves, level 1", () => Dev.TestBench.GoTo(WorldEnvironmentIds.Act_01_Caves)),
                ("Church hub", () => Dev.TestBench.GoTo(WorldEnvironmentIds.ChurchHub)),
                ("Save test spot", Dev.TestSpot.Save),
                ("Go to test spot", Dev.TestSpot.Go),
            };
            for (int i = 0; i < actions.Length; i++)
            {
                var act = actions[i];
                float x = -560f + (i % 3) * 560f, y = 230f - (i / 3) * 130f;
                MakeButton(bench, act.label, new Vector2(x, y), new Vector2(500f, 96f), act.label, 36f, () =>
                {
                    try { status.text = act.run(); } catch (Exception e) { status.text = "Failed: " + e.Message; }
                });
            }
            MakeButton(bench, "Back", new Vector2(0f, -405f), new Vector2(320f, 74f), "Back", 36f, () => ShowPage(null));
            bench.gameObject.SetActive(false);
            MakeButton(frame, "Bench", new Vector2(-660f, -405f), new Vector2(300f, 60f), "Test bench", 28f, () =>
            {
                status.text = "";
                ShowPage(bench.gameObject);
            });
            pages.Add(bench.gameObject);
        }

        // Development builds only (SulfurVR.DevSafety.dll loaded, never shipped): the armory, every weapon of the game
        // laid out around the player (Dev/Armory.cs). Its button sits in the main page's top right corner.
        private void BuildArmory(RectTransform rt, RectTransform frame)
        {
            var page = Box(rt, "Armory", Vector2.zero, new Vector2(1760f, 940f), Back);
            Text(page, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "ARMORY", 58f, Gold, TextAlignmentOptions.Center);
            Hint(page, "Hint", new Vector2(0f, 335f), new Vector2(1500f, 80f), Dev.Armory.MenuHint, 24f, Dim, TextAlignmentOptions.Center);
            var status = Text(page, "Status", new Vector2(0f, -250f), new Vector2(1500f, 100f), "", 30f, Ink, TextAlignmentOptions.Center);
            status.textWrappingMode = TextWrappingModes.Normal;
            var actions = Dev.Armory.MenuActions;
            for (int i = 0; i < actions.Length; i++)
            {
                var act = actions[i];
                float x = -560f + (i % 3) * 560f, y = 190f - (i / 3) * 130f;
                MakeButton(page, act.label, new Vector2(x, y), new Vector2(500f, 96f), act.label, 36f, () =>
                {
                    try { status.text = act.run(); } catch (Exception e) { status.text = "Failed: " + e.Message; }
                });
            }
            MakeButton(page, "Back", new Vector2(0f, -405f), new Vector2(320f, 74f), "Back", 36f, () => ShowPage(null));
            page.gameObject.SetActive(false);
            MakeButton(frame, "ArmoryPage", new Vector2(700f, 410f), new Vector2(260f, 56f), "Armory", 28f, () =>
            {
                status.text = Dev.Armory.Status();
                ShowPage(page.gameObject);
            });
            pages.Add(page.gameObject);
        }

        // The guns' settings, a second page (the main page's columns are full). In every build: comfort settings stay
        // a plain menu.
        private void BuildWeapons(RectTransform rt, RectTransform frame)
        {
            var page = Box(rt, "Weapons", Vector2.zero, new Vector2(1760f, 940f), Back);
            Text(page, "Title", new Vector2(0f, 405f), new Vector2(1400f, 80f), "WEAPONS", 58f, Gold, TextAlignmentOptions.Center);
            Text(page, "Hint", new Vector2(0f, 352f), new Vector2(1500f, 40f),
                "How weapons sit in the hands and find their mark. The view never moves with a gun.", 24f, Dim, TextAlignmentOptions.Center);

            // Five lines of rows, each with its sentence under it (140 units a line; the two two-hand rows side by side share
            // one, as do the aim helper and the scope view).
            var first = Row(page, -440f, 300f, "Two-handed hold", () => VRConfig.TwoHandedHold.Value ? "On" : "Off",
                d => { VRConfig.TwoHandedHold.Value = !VRConfig.TwoHandedHold.Value; });
            // Takes effect from the next grab (opening this menu lets go of the gun); the dev command switches it while braced.
            var twoAim = Row(page, 440f, 300f, "Two-hand aim", () => VRConfig.TwoHandAim.Value == TwoHandAimMode.WeaponHand ? "Weapon hand" : "Both hands",
                d => { VRConfig.TwoHandAim.Value = VRConfig.TwoHandAim.Value == TwoHandAimMode.WeaponHand ? TwoHandAimMode.BothHands : TwoHandAimMode.WeaponHand; });
            Hint(page, "TwoHandHint", new Vector2(0f, 228f), new Vector2(1300f, 80f),
                "The free hand's grip on a gun's front holds it (only a rest on pistols; off: the amulet's). On rifles both hands " +
                "aim it, or the weapon hand alone, the front hand resting as with a stock.", 26f, Dim, TextAlignmentOptions.Center);

            var recoil = Row(page, 0f, 160f, "Recoil", () => VRConfig.RecoilStrength.Value <= 0f ? "Off" : $"{VRConfig.RecoilStrength.Value * 100f:0}%",
                d => { VRConfig.RecoilStrength.Value = Cycle(VRConfig.RecoilStrength.Value, new[] { 0f, 0.5f, 1f, 1.5f, 2f }, d); });
            Hint(page, "RecoilHint", new Vector2(0f, 88f), new Vector2(1300f, 80f),
                "How far each shot kicks the gun up in the hand: 100% is a bit gentler than the game's own kick, half of it with both hands on a rifle.",
                26f, Dim, TextAlignmentOptions.Center);

            var assist = Row(page, 0f, 20f, "Aim assist", () => VRConfig.AimAssist.Value <= 0f ? "Off" : $"{VRConfig.AimAssist.Value * 100f:0}%",
                d => { VRConfig.AimAssist.Value = Cycle(VRConfig.AimAssist.Value, new[] { 0f, 0.5f, 1f, 1.5f, 2f }, d); });
            Hint(page, "AimAssistHint", new Vector2(0f, -52f), new Vector2(1300f, 80f),
                "Shots bend a little toward an enemy just off the barrel, more when aiming or with both hands on a rifle. The gun never moves. " +
                "100% is soft; it replaces the game's own aim assist in VR.",
                26f, Dim, TextAlignmentOptions.Center);

            // Side by side as the two-hand rows (the page has no sixth line), one sentence for both.
            var helper = Row(page, -440f, -120f, "Aim helper", () => VRConfig.AimHelp.Value.ToString(),
                d => { VRConfig.AimHelp.Value = Step(VRConfig.AimHelp.Value, d); });
            var view = Row(page, 440f, -120f, "Scope view", () => $"{VRConfig.ScopeViewSize.Value:0} degrees",
                d => { VRConfig.ScopeViewSize.Value = Cycle(VRConfig.ScopeViewSize.Value, new[] { 6f, 8f, 10f, 12f, 14f, 16f, 18f, 20f }, d); });
            Hint(page, "AimHelperHint", new Vector2(0f, -192f), new Vector2(1300f, 80f),
                "Aim helper: a gold dot on what the gun aims at, a faint laser from the barrel, or nothing. Scope view: how big " +
                "a magnified scope's picture looks with the scope at your eye.", 26f, Dim, TextAlignmentOptions.Center);

            var melee = Row(page, 0f, -260f, "Melee", () => VRConfig.MeleeMode.Value == MeleeStyle.GameAnimation ? "Game animations" : "Free swings",
                d => { VRConfig.MeleeMode.Value = Step(VRConfig.MeleeMode.Value, d); });
            Hint(page, "MeleeHint", new Vector2(0f, -332f), new Vector2(1300f, 80f),
                "Free swings: hold the grip and swing the blade yourself, every real swing strikes. Game animations: hold the grip, " +
                "let go to strike with the game's own swing; the blade comes back to the hand.", 26f, Dim, TextAlignmentOptions.Center);

            var back = MakeButton(page, "Back", new Vector2(0f, -412f), new Vector2(320f, 70f), "Back", 36f, () => ShowPage(null));
            // The stick goes down the page in reading order (the automatic navigation skipped one row of each pair).
            Chain(first, twoAim, recoil, assist, helper, view, melee, back);
            page.gameObject.SetActive(false);
            var open = MakeButton(frame, "WeaponsPage", new Vector2(660f, -405f), new Vector2(300f, 60f), "Weapons", 28f, () =>
            {
                ShowPage(page.gameObject);
                if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(first.gameObject);
            });
            pages.Add(page.gameObject);
            weaponsButton = open;
        }

        // Up and down through these, in this order and nowhere else (left and right: a row changes its value).
        private static void Chain(params Selectable[] rows)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                var nav = rows[i].navigation;
                nav.mode = Navigation.Mode.Explicit;
                nav.selectOnUp = i > 0 ? rows[i - 1] : null;
                nav.selectOnDown = i < rows.Length - 1 ? rows[i + 1] : null;
                nav.selectOnLeft = nav.selectOnRight = null;
                rows[i].navigation = nav;
            }
        }

        // A sentence under a row, wrapped on two lines.
        private void Hint(RectTransform parent, string name, Vector2 pos, Vector2 size, string text, float fontSize, Color color, TextAlignmentOptions align)
        {
            var t = Text(parent, name, pos, size, text, fontSize, color, align);
            t.textWrappingMode = TextWrappingModes.Normal;
        }

        private GameObject mainPage, shownPage;
        private Button weaponsButton;
        private readonly List<GameObject> pages = new List<GameObject>();

        // One page at a time: a second page (null: the main one).
        private void ShowPage(GameObject page)
        {
            if (mainPage == null) return;
            GameObject was = shownPage;
            foreach (var p in pages) if (p != null) p.SetActive(p == page);
            mainPage.SetActive(page == null);
            shownPage = page;
            if (page == null && was != null && EventSystem.current != null)
            {
                // Back on the main page: on the button that opened the page (the bench has no row to come back to).
                var b = was.name == "Weapons" ? weaponsButton : was.name == "Spectator" ? spectatorButton : firstRow;
                if (b != null) EventSystem.current.SetSelectedGameObject(b.gameObject);
            }
        }

        private static float Cycle(float value, float[] steps, int d)
        {
            int i = 0;
            for (int k = 0; k < steps.Length; k++) if (Mathf.Abs(steps[k] - value) < Mathf.Abs(steps[i] - value)) i = k;
            return steps[(i + d + steps.Length) % steps.Length];
        }

        private static T Step<T>(T value, int d) where T : Enum
        {
            var all = (T[])Enum.GetValues(typeof(T));
            int i = Array.IndexOf(all, value);
            return all[(i + d + all.Length) % all.Length];
        }

        // A setting: its name, "<" value ">"; the whole row is selectable (stick left/right changes it, a click steps it).
        private RowButton Row(RectTransform parent, float x, float y, string label, Func<string> value, Action<int> change, bool first = false)
        {
            var row = Box(parent, "Row " + label, new Vector2(x, y), new Vector2(820f, 66f), new Color(Gold.r, Gold.g, Gold.b, 1f));
            var rowButton = row.gameObject.AddComponent<RowButton>();
            rowButton.targetGraphic = row.GetComponent<Image>();
            rowButton.colors = Tint(0f, 0.16f, 0.26f);
            rowButton.Change = d => { change(d); Refresh(); };
            rowButton.onClick.AddListener(() => { change(1); Refresh(); });
            var nav = rowButton.navigation; nav.mode = Navigation.Mode.Vertical; rowButton.navigation = nav;
            if (first) firstRow = rowButton;

            Text(row, "Label", new Vector2(-200f, 0f), new Vector2(400f, 60f), label, 32f, Ink, TextAlignmentOptions.Left);
            var v = Text(row, "Value", new Vector2(215f, 0f), new Vector2(300f, 60f), "", 32f, Gold, TextAlignmentOptions.Center);
            Arrow(row, new Vector2(40f, 0f), false, () => { change(-1); Refresh(); });
            Arrow(row, new Vector2(390f, 0f), true, () => { change(1); Refresh(); });
            refreshers.Add(() => v.text = value());
            return rowButton;
        }

        // The game's font has no arrow (nor < > or degree) glyphs: the arrows are drawn.
        private void Arrow(RectTransform row, Vector2 pos, bool right, Action click)
        {
            var b = MakeButton(row, right ? "Next" : "Previous", pos, new Vector2(56f, 56f), "", 36f, click);
            var nav = b.navigation; nav.mode = Navigation.Mode.None; b.navigation = nav; // the gamepad uses the row
            var tri = Box((RectTransform)b.transform, "Triangle", Vector2.zero, new Vector2(22f, 26f), Gold);
            var img = tri.GetComponent<Image>();
            img.sprite = Triangle();
            img.raycastTarget = false;
            if (!right) tri.localScale = new Vector3(-1f, 1f, 1f);
        }

        private static Sprite triangle;
        private static Sprite Triangle()
        {
            if (triangle != null) return triangle;
            const int n = 64;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "SulfurVR Arrow", wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    // Pointing right: inside when |y - mid| < (n - x) / 2, antialiased over a pixel.
                    float fy = Mathf.Abs(y + 0.5f - n * 0.5f), half = (n - (x + 0.5f)) * 0.5f;
                    float a = Mathf.Clamp01(half - fy + 0.5f);
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            triangle = Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f);
            triangle.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return triangle;
        }

        private static ColorBlock Tint(float normal, float highlighted, float pressed)
        {
            var c = ColorBlock.defaultColorBlock;
            c.normalColor = new Color(1f, 1f, 1f, normal);
            c.highlightedColor = new Color(1f, 1f, 1f, highlighted);
            c.selectedColor = new Color(1f, 1f, 1f, highlighted);
            c.pressedColor = new Color(1f, 1f, 1f, pressed);
            c.disabledColor = new Color(1f, 1f, 1f, 0f);
            c.fadeDuration = 0.08f;
            return c;
        }

        private Button MakeButton(RectTransform parent, string name, Vector2 pos, Vector2 size, string label, float fontSize, Action click)
        {
            var box = Box(parent, name, pos, size, new Color(Gold.r, Gold.g, Gold.b, 0.25f));
            var img = box.GetComponent<Image>();
            if (buttonSprite != null) { img.sprite = buttonSprite; img.type = buttonType; img.pixelsPerUnitMultiplier = buttonPpu; }
            var b = box.gameObject.AddComponent<Button>();
            b.targetGraphic = img;
            var cb = ColorBlock.defaultColorBlock;
            cb.highlightedColor = new Color(1.25f, 1.25f, 1.25f, 1f);
            cb.selectedColor = cb.highlightedColor;
            cb.pressedColor = new Color(0.8f, 0.8f, 0.8f, 1f);
            b.colors = cb;
            b.onClick.AddListener(() => click());
            Text(box, "Text", Vector2.zero, size, label, fontSize, Ink, TextAlignmentOptions.Center);
            return b;
        }

        private static RectTransform Box(RectTransform parent, string name, Vector2 pos, Vector2 size, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = 5 };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            var img = go.AddComponent<Image>();
            img.color = color;
            return rt;
        }

        private TMP_Text Text(RectTransform parent, string name, Vector2 pos, Vector2 size, string text, float fontSize, Color color, TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = 5 };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            var t = go.AddComponent<TextMeshProUGUI>();
            if (font != null) { t.font = font; if (fontMat != null) t.fontSharedMaterial = fontMat; }
            t.text = text;
            t.fontSize = fontSize;
            t.color = color;
            t.alignment = align;
            t.raycastTarget = false;
            t.enableWordWrapping = false;
            t.overflowMode = TextOverflowModes.Overflow;
            return t;
        }

        // A row: left/right on the stick or d-pad change its value instead of moving the selection.
        internal sealed class RowButton : Button
        {
            public Action<int> Change;

            public override void OnMove(AxisEventData e)
            {
                if (e.moveDir == UnityEngine.EventSystems.MoveDirection.Left) { Change?.Invoke(-1); return; }
                if (e.moveDir == UnityEngine.EventSystems.MoveDirection.Right) { Change?.Invoke(1); return; }
                base.OnMove(e);
            }
        }
    }
}
