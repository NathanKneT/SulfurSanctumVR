using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using PerfectRandom.Sulfur.Core;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // The game's screen-space UI (menus, HUD, inventory, dialogues) is drawn into a texture by a dedicated camera and
    // shown on a panel in the world. Overlay canvases never reach the headset, so each root overlay canvas becomes a
    // "screen space - camera" canvas of that UI camera.
    //
    // Menus, inventory and dialogues: the panel opens in front of the head (1 m, slightly below eye level) and stays
    // put. In play: the HUD panel sits lower and farther, and follows the head's yaw lazily. Interim until the HUD
    // moves to the wrist.
    internal sealed class VRUI : MonoBehaviour
    {
        public static VRUI Instance { get; private set; }
        public static RenderTexture Texture { get; private set; }
        public static Camera UiCamera { get; private set; }
        public static RectTransform Panel { get; private set; }
        public static int PanelLayer { get; private set; } = -1;
        public static bool MenuOpen { get; private set; }

        public const int Width = 1920, Height = 1080;
        /// <summary>The game's canvases are this far in front of the UI camera (so at world z = 0).</summary>
        private const float CanvasDistance = 1f;
        private static int UiLayer = 5;
        private readonly HashSet<Canvas> converted = new HashSet<Canvas>();
        private float nextScan;
        private bool wasMenu;
        private float panelYaw, lastBodyYaw;
        private bool placed;

        private void Awake()
        {
            Instance = this;
            PanelLayer = FreeLayer();
            // (set below, once the camera exists)
            Texture = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { name = "SulfurVR UI", useMipMap = false };
            Texture.Create();

            var camGo = new GameObject("SulfurVR UI Camera");
            DontDestroyOnLoad(camGo);
            UiCamera = camGo.AddComponent<Camera>();
            UiCamera.enabled = true;
            UiCamera.targetTexture = Texture;
            UiCamera.stereoTargetEye = StereoTargetEyeMask.None;
            UiCamera.clearFlags = CameraClearFlags.SolidColor;
            UiCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            // The camera films the canvases the way the flat game puts them on screen: orthographic, one world unit
            // per pixel of the texture, pixel (x, y) at world (x, y, 0). The game's inventory code was written for
            // overlay canvases, where a screen pixel and a world position are the same number: the mouse against grid
            // cells and paperdoll slots, the dragged item, the description box, the gamepad frame. With a perspective
            // camera 5 km under the level, all of those landed far off the panel and no item could be moved.
            UiCamera.orthographic = true;
            UiCamera.orthographicSize = Height * 0.5f;
            UiCamera.transform.SetPositionAndRotation(new Vector3(Width * 0.5f, Height * 0.5f, -CanvasDistance), Quaternion.identity);
            // A thin slice around the canvases (the mod's own menu sits at half the distance), and only the layers
            // the canvases are on: the camera now stands where levels can be, so world layers stay out. Level objects
            // on those layers are kept out of its render too (see "What the UI camera may draw" below).
            UiCamera.nearClipPlane = 0.01f; UiCamera.farClipPlane = CanvasDistance + 1f;
            UiLayer = LayerMask.NameToLayer("UI") >= 0 ? LayerMask.NameToLayer("UI") : 5;
            UiCamera.cullingMask = 1 << UiLayer;
            UiCamera.allowHDR = false;
            UiCamera.allowMSAA = false;
            UiCamera.depth = -50;
            var data = camGo.AddComponent<UniversalAdditionalCameraData>();
            data.renderPostProcessing = false;
            data.renderShadows = false;

            // The panel: a world-space canvas of our own on a free layer (so the UI camera never films it).
            var panelGo = new GameObject("SulfurVR UI Panel");
            DontDestroyOnLoad(panelGo);
            panelGo.layer = PanelLayer;
            var canvas = panelGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 32000;
            Panel = (RectTransform)panelGo.transform;
            Panel.sizeDelta = new Vector2(Width, Height);
            var imgGo = new GameObject("Image");
            imgGo.layer = PanelLayer;
            imgGo.transform.SetParent(Panel, false);
            var raw = imgGo.AddComponent<RawImage>();
            raw.texture = Texture;
            raw.raycastTarget = false;
            var rt = (RectTransform)imgGo.transform;
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;

            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
            RenderPipelineManager.endContextRendering += EndContext;
            SceneManager.sceneLoaded += OnSceneLoaded;
            Dev.DevCommands.Register("uicam", UiCamCommand);
            Dev.DevCommands.Register("menuwall", MenuWallCommand);

            Plugin.Log.LogInfo($"VR UI: {Width}x{Height} texture, panel on layer {PanelLayer}, GPU resident drawer {ResidentDrawer()}.");
        }

        private void OnDestroy()
        {
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.endCameraRendering -= EndCamera;
            RenderPipelineManager.endContextRendering -= EndContext;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            insideUiRender = false;
            RestoreView();
        }

        // Renderers drawn through the GPU resident drawer may not follow a per-camera forceRenderingOff: logged so a
        // test shows which path the game's renderers take (read by name: its enum lives in an assembly not referenced).
        private static string ResidentDrawer()
        {
            try
            {
                var rp = GraphicsSettings.currentRenderPipeline;
                var mode = rp != null ? rp.GetType().GetProperty("gpuResidentDrawerMode")?.GetValue(rp) : null;
                return mode != null ? mode.ToString() : "n/a";
            }
            catch (Exception e) { return "unknown (" + e.GetType().Name + ")"; }
        }

        // The highest unnamed layer: nothing in the game renders or collides on it.
        private static int FreeLayer()
        {
            for (int i = 31; i >= 8; i--) if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) return i;
            return 30;
        }

        private static bool UiMode()
        {
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.PlayerScript == null) return true;
            var s = gm.gameState;
            return s == GameState.Paused || s == GameState.Inventory || s == GameState.Dialog || s == GameState.Loading;
        }

        private void Update()
        {
            if (Time.unscaledTime >= nextScan)
            {
                nextScan = Time.unscaledTime + 0.5f;
                ConvertCanvases();
                // The headset paces the frames: the game's own settings must not cap them or wait for the monitor.
                if (!VRConfig.KeepGameFrameCap.Value && (QualitySettings.vSyncCount != 0 || Application.targetFrameRate != -1))
                {
                    Plugin.Log.LogInfo($"Frame cap {Application.targetFrameRate} / vsync {QualitySettings.vSyncCount} set by the game: lifted for the headset.");
                    QualitySettings.vSyncCount = 0;
                    Application.targetFrameRate = -1;
                }
            }
            MaybeScanView();
        }

        private void ConvertCanvases()
        {
            foreach (var c in FindObjectsByType<Canvas>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (c == null || !c.isRootCanvas || c.renderMode != RenderMode.ScreenSpaceOverlay || converted.Contains(c)) continue;
                c.renderMode = RenderMode.ScreenSpaceCamera;
                c.worldCamera = UiCamera;
                c.planeDistance = CanvasDistance;
                converted.Add(c);
                // The camera only sees the canvases' layers. A canvas on Default (the debug stats one) goes on the UI
                // layer instead: Default is also the world's.
                if (c.gameObject.layer == 0) c.gameObject.layer = UiLayer;
                UiCamera.cullingMask |= 1 << c.gameObject.layer;
                int bars = 0;
                foreach (var img in c.GetComponentsInChildren<Image>(true))
                {
                    // The main menu's letterbox bars: on a floating panel they are just two black strips.
                    if (img.name.StartsWith("BlackBar")) { letterbox.Add(img); bars++; }
                    // Fades to black cover the whole view instead of the panel.
                    else if (img.name == "TransparentBlackFade") VR.ViewOverlays.Instance?.AddGameFade(img);
                }
                Plugin.Log.LogInfo($"VR UI: canvas {c.name} (layer {c.gameObject.layer}, order {c.sortingOrder}) now drawn into the panel" +
                                   (bars > 0 ? $", {bars} letterbox bar(s) hidden." : "."));
            }
            converted.RemoveWhere(c => c == null);
            letterbox.RemoveAll(i => i == null);
            foreach (var img in letterbox) if (img.enabled) img.enabled = false;
            if (++layerScan % 30 == 1) MatchChildLayers();
        }

        private int layerScan;
        private readonly List<Canvas> childCanvases = new List<Canvas>();
        private readonly List<Renderer> childRenderers = new List<Renderer>();
        private readonly HashSet<int> loggedLayers = new HashSet<int>();

        // Nested canvases and mesh or particle renderers under a canvas are culled by their own layer: the camera sees
        // theirs too (every 15 s, for the ones the game adds later). Default goes to the UI layer, as for the roots;
        // any other layer is added and logged once (a world layer would also let level objects into the thin slice).
        private void MatchChildLayers()
        {
            int moved = 0;
            foreach (var root in converted)
            {
                if (root == null) continue;
                root.GetComponentsInChildren(true, childCanvases);
                foreach (var c in childCanvases) moved += MatchLayer(c.gameObject);
                root.GetComponentsInChildren(true, childRenderers);
                foreach (var r in childRenderers) moved += MatchLayer(r.gameObject);
            }
            childCanvases.Clear(); childRenderers.Clear();
            if (moved > 0) Plugin.Log.LogInfo($"VR UI: {moved} nested canvas(es) or renderer(s) under the game's canvases moved from Default to the UI layer.");
        }

        private int MatchLayer(GameObject go)
        {
            int layer = go.layer;
            if (layer == PanelLayer || layer == UiLayer) return 0;
            if (layer == 0) { go.layer = UiLayer; return 1; }
            if (loggedLayers.Add(layer))
                Plugin.Log.LogInfo($"VR UI: {Dev.DevCommands.PathOf(go.transform)} is on layer {layer} ({LayerMask.LayerToName(layer)}): the UI camera sees that layer too.");
            UiCamera.cullingMask |= 1 << layer;
            return 0;
        }

        private readonly List<Image> letterbox = new List<Image>();

        // ---- What the UI camera may draw
        //
        // The camera films a thin box in level space (x 0..1920, y 0..1080, z -0.99..1: pixel = world), and a level
        // can cross it with objects on the canvases' layers. The flat game's screen shows only the UI graphics of its
        // overlay canvases, never a mesh, sprite or particle renderer, even one placed under a canvas. So every
        // renderer on the UI camera's layers near that box is switched off for its render only (forceRenderingOff,
        // set right before and restored right after: the headset's camera still draws it). UI graphics are not
        // renderers and are never touched. (This was first written for the teal stair-step block of the headset test
        // of 2026-12-01 23:08; no renderer was ever found there: that block was the game's sky, drawn by its own
        // render pass, see "The game's own render passes" below.)

        /// <summary>How far around the view box renderers are kept out, for the ones that move (world units).</summary>
        private const float ViewMargin = 100f;
        /// <summary>Once a scan took longer than this (ms) in a level, the periodic rescans become rare there.</summary>
        private const double SlowScanMs = 1.0;
        private const int MaxLoggedLines = 40;
        private readonly List<Renderer> keptOut = new List<Renderer>();
        private readonly List<Renderer> offNow = new List<Renderer>();
        private bool insideUiRender;
        private float nextViewScan, lastViewScan;
        private int quickScans;
        private int scannedMask, scannedState = int.MinValue, scannedIndex = int.MinValue;
        private object scannedEnv;
        private string scanLevel;
        private double lastScanMs, maxScanMs;
        private int lastScanTotal;
        private bool scanFailed;
        private string loggedLevel;
        private readonly HashSet<Renderer> loggedView = new HashSet<Renderer>();
        private int loggedLines;

        private bool SlowScans => maxScanMs > SlowScanMs;
        private float RescanGap => SlowScans ? 25f : 5f;

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            placed = false;
            wasMenu = false;
            wasLoading = false;
            ScanSoon();
        }

        private void ScanSoon() { nextViewScan = 0f; quickScans = 3; }

        // Scanned when the level, a scene or the camera's layers change, and again while the level builds (each second
        // for 3 s, or once 2 s later when scans are slow); once when the game state changes (a load ends). Then, while
        // scans are cheap: each second while loading, else every 5 s (objects that move or appear). Once a scan took
        // over 1 ms in this level: every 25 s only.
        private void MaybeScanView()
        {
            var gm = StaticInstance<GameManager>.Instance;
            int state = gm != null ? (int)gm.gameState : -1;
            object env = gm != null ? gm.currentEnvironment : null;
            int index = gm != null ? gm.currentLevelIndex : -1;
            if (index != scannedIndex || !ReferenceEquals(env, scannedEnv) || UiCamera.cullingMask != scannedMask)
            {
                scannedIndex = index; scannedEnv = env; scannedMask = UiCamera.cullingMask;
                ScanSoon();
            }
            if (state != scannedState) { scannedState = state; nextViewScan = 0f; }
            if (Time.unscaledTime < nextViewScan) return;
            nextViewScan = Time.unscaledTime + 25f; // first: a scan that throws must not run again every frame
            try { ScanView(gm); }
            catch (Exception e)
            {
                if (!scanFailed) Plugin.Log.LogWarning("[uicam] scan failed (next ones not logged): " + e);
                scanFailed = true;
                return;
            }
            bool slow = SlowScans;
            if (slow && quickScans > 1) quickScans = 1;
            float gap = quickScans > 0 ? (slow ? 2f : 1f) : !slow && Loading() ? 1f : RescanGap;
            if (quickScans > 0) quickScans--;
            nextViewScan = Time.unscaledTime + gap;
        }

        private void ScanView(GameManager gm)
        {
            string level = gm != null && gm.currentEnvironment != null ? $"{gm.currentEnvironment.id} level {gm.currentLevelIndex}" : "scene " + SceneManager.GetActiveScene().name;
            if (level != scanLevel) { scanLevel = level; maxScanMs = 0; }
            var watch = System.Diagnostics.Stopwatch.StartNew();
            int mask = UiCamera.cullingMask & ~(1 << PanelLayer);
            Bounds near = ViewBox(ViewMargin);
            keptOut.Clear();
            var all = FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            foreach (var r in all)
                if (r != null && (mask & (1 << r.gameObject.layer)) != 0 && r.bounds.Intersects(near)) keptOut.Add(r);
            watch.Stop();
            lastViewScan = Time.unscaledTime;
            lastScanMs = watch.Elapsed.TotalMilliseconds;
            lastScanTotal = all.Length;
            bool maxRose = lastScanMs > maxScanMs * 1.25 && lastScanMs >= 0.1;
            if (lastScanMs > maxScanMs) maxScanMs = lastScanMs;
            LogView(level, maxRose);
        }

        /// <summary>The UI camera's view in the world, grown by a margin on every side.</summary>
        private static Bounds ViewBox(float margin)
        {
            Vector3 p = UiCamera.transform.position;
            float near = p.z + UiCamera.nearClipPlane, far = p.z + UiCamera.farClipPlane;
            var b = new Bounds(new Vector3(p.x, p.y, (near + far) * 0.5f), new Vector3(Width, Height, far - near));
            b.Expand(margin * 2f);
            return b;
        }

        private void BeginCamera(ScriptableRenderContext context, Camera cam)
        {
            if (cam != UiCamera || UiCamera == null)
            {
                // Another camera: nothing stays off for it (in case the UI camera's end was missed), unless it is
                // rendered from inside the UI camera's own render.
                if (!insideUiRender) RestoreView();
                return;
            }
            RestoreView();
            insideUiRender = true;
            foreach (var r in keptOut) Off(r);
        }

        private void Off(Renderer r)
        {
            if (r == null || r.forceRenderingOff) return; // already off: left as it is
            r.forceRenderingOff = true;
            offNow.Add(r);
        }

        private void EndCamera(ScriptableRenderContext context, Camera cam)
        {
            if (cam != UiCamera) return;
            insideUiRender = false;
            RestoreView();
        }

        private void EndContext(ScriptableRenderContext context, List<Camera> cams)
        {
            insideUiRender = false;
            RestoreView();
        }

        private void RestoreView()
        {
            if (offNow.Count == 0) return;
            foreach (var r in offNow) if (r != null) r.forceRenderingOff = false;
            offNow.Clear();
        }

        // Once per level: each renderer in the UI camera's view that it no longer draws, and the scan time each time
        // it reaches a new high for the level, so a test log tells what crossed the panel and what scanning costs.
        private void LogView(string level, bool maxRose)
        {
            bool newLevel = level != loggedLevel;
            if (newLevel) { loggedLevel = level; loggedView.Clear(); loggedLines = 0; }
            Bounds view = ViewBox(0f);
            var sb = new StringBuilder();
            int inView = 0;
            foreach (var r in keptOut)
            {
                if (r == null || !r.bounds.Intersects(view)) continue;
                inView++;
                Note(sb, r);
            }
            if (newLevel || maxRose || sb.Length > 0)
                Plugin.Log.LogInfo($"[uicam] {level}: {inView} renderer(s) in the UI camera's view kept out of it, {keptOut.Count} on its layers near the view; " +
                                   $"scan of {lastScanTotal} renderers {lastScanMs:0.00} ms (highest in this level {maxScanMs:0.00} ms), rescans every {RescanGap:0} s." + sb);
        }

        private void Note(StringBuilder sb, Renderer r)
        {
            if (!loggedView.Add(r)) return;
            if (++loggedLines > MaxLoggedLines)
            {
                if (loggedLines == MaxLoggedLines + 1) sb.Append("\n  (more, not listed for this level)");
                return;
            }
            sb.Append("\n  ").Append(Describe(r)).Append(": ").Append(Origin(r)).Append(", kept out of the UI camera");
        }

        private static string Describe(Renderer r)
        {
            Bounds b = r.bounds;
            return $"{Dev.DevCommands.PathOf(r.transform)} [{r.GetType().Name}, layer {r.gameObject.layer}{(r.enabled ? "" : ", disabled")}] bounds {b.min:F1}..{b.max:F1}";
        }

        // Where a renderer comes from, for the logs: under which root canvas, or a level object.
        private static string Origin(Renderer r)
        {
            Canvas root = null;
            for (var t = r.transform; t != null; t = t.parent)
                if (t.TryGetComponent(out Canvas c)) root = c;
            if (root == null) return "level object";
            return $"under the canvas {root.name} ({root.renderMode}{(root.worldCamera == UiCamera ? ", UI camera" : "")})";
        }

        // Dev command "uicam": every renderer the UI camera could draw (on its layers, touching its view box) and
        // whether it is excluded, then what this cannot exclude: world-space canvases and terrains on its layers (a
        // terrain is listed wherever it is), and the URP renderer and features the camera runs (a feature can draw
        // what culling never sees).
        private string DescribeView()
        {
            int mask = UiCamera.cullingMask & ~(1 << PanelLayer);
            Bounds view = ViewBox(0f);
            var kept = new HashSet<Renderer>(keptOut);
            var sb = new StringBuilder();
            int seen = 0, drawn = 0;
            foreach (var r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
            {
                if (r == null || (mask & (1 << r.gameObject.layer)) == 0 || !r.bounds.Intersects(view)) continue;
                seen++;
                bool excluded = kept.Contains(r);
                if (!excluded && r.enabled && !r.forceRenderingOff) drawn++;
                sb.Append("\n  ").Append(Describe(r)).Append(r.forceRenderingOff ? " forced off" : "").Append(": ").Append(Origin(r))
                  .Append(excluded ? ", excluded" : ", DRAWN (not scanned yet)");
            }
            foreach (var c in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
            {
                if (!c.isRootCanvas || c.renderMode != RenderMode.WorldSpace || (mask & (1 << c.gameObject.layer)) == 0) continue;
                ((RectTransform)c.transform).GetWorldCorners(corners);
                var b = new Bounds(corners[0], Vector3.zero);
                for (int i = 1; i < 4; i++) b.Encapsulate(corners[i]);
                if (!b.Intersects(view)) continue;
                sb.Append($"\n  {Dev.DevCommands.PathOf(c.transform)} [world-space Canvas, layer {c.gameObject.layer}] bounds {b.min:F1}..{b.max:F1}: drawn (UI graphics, never excluded)");
            }
            var terrain = Type.GetType("UnityEngine.Terrain, UnityEngine.TerrainModule");
            if (terrain != null)
                foreach (var o in FindObjectsByType(terrain, FindObjectsSortMode.None))
                    if (o is Component t && (mask & (1 << t.gameObject.layer)) != 0)
                        sb.Append($"\n  {Dev.DevCommands.PathOf(t.transform)} [Terrain, layer {t.gameObject.layer}] at {t.transform.position:F1}: drawn where it crosses the view (never excluded)");
            return $"UI camera mask {UiCamera.cullingMask:X}, view {view.min:F2}..{view.max:F2}: {seen} renderer(s) on its layers in its view, {drawn} drawn; " +
                   $"{keptOut.Count} near the view excluded; last scan {Time.unscaledTime - lastViewScan:0.0} s ago, {lastScanMs:0.00} ms over {lastScanTotal} renderers " +
                   $"(highest in this level {maxScanMs:0.00} ms), rescans every {RescanGap:0} s; GPU resident drawer {ResidentDrawer()}; {RendererInfo()}" + sb;
        }

        // The UI camera's URP renderer and its features (read by reflection: not public).
        private static string RendererInfo()
        {
            try
            {
                var data = UiCamera.GetComponent<UniversalAdditionalCameraData>();
                if (data == null) return "no URP camera data";
                const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                object index = typeof(UniversalAdditionalCameraData).GetField("m_RendererIndex", any)?.GetValue(data);
                var renderer = data.scriptableRenderer;
                var sb = new StringBuilder($"URP renderer index {index ?? "?"} ({(renderer != null ? renderer.GetType().Name : "none")})");
                if (renderer != null && typeof(ScriptableRenderer).GetProperty("rendererFeatures", any)?.GetValue(renderer) is System.Collections.IList features)
                {
                    sb.Append(features.Count == 0 ? ", no features" : ", features:");
                    foreach (var f in features)
                        sb.Append(f is ScriptableRendererFeature rf ? $" {rf.name} [{rf.GetType().Name}{(rf.isActive ? "" : ", inactive")}]" : " (null)");
                }
                return sb.ToString();
            }
            catch (Exception e) { return "URP renderer unknown (" + e.GetType().Name + ")"; }
        }

        // ---- The game's own render passes
        //
        // The game draws some of the world itself, from features of its URP renderer that run in every camera using
        // that renderer, whatever the camera's culling mask, layers or forceRenderingOff:
        // - SulfurCustomRendering: the sky (the MeshRenderers under the level's Skybox, kept disabled and moved onto
        //   the player every frame, drawn with DrawRenderer), the instanced trees, billboards and tall grass, the blood,
        //   the projectiles, the outlines;
        // - ScopeBlurringRendererFeature: the scope's blurred view, copied over the whole camera image while scoped;
        // - FullscreenEffects: the flat screen's hit, low health, wet... blits (already muted in VR, see ScreenEffects).
        // The UI camera runs the same renderer. Seen from that orthographic camera, the sky's meshes around the player
        // came out as flat stacked blocks in the lower left of the UI texture: teal under the church hub's sky, black
        // in the caves, from the first level load on, loading screens included, a little further when the player moved
        // (headset tests 2026-12-01 21:20 and 23:08, 2026-12-02 18:50: "the blue block"). The flat game films no
        // canvas (they are overlays), so none of these ever reach its UI. For the UI camera these features add no pass.
        //
        // The headset's camera keeps them, except while a loading screen hides the world (HideWorldWhileLoading): that
        // hiding only empties the camera's culling mask, which these passes ignore, so the headset went on drawing the
        // sky, the trees and grass, the blood and the projectiles of the level being loaded around the loading screen.
        // There too they add no pass (the instanced trees and grass still take in the level's new sets as they come,
        // see KeepInstancingFresh). The cinema's camera keeps them all.
        //
        // The classes are looked up by name: a game update that renames one only loses that one's skip (a warning).

        private static readonly string[] GameFeatures =
        {
            "PerfectRandom.Sulfur.Core.SulfurCustomRendering",
            "PerfectRandom.Sulfur.Core.ScopeBlurringRendererFeature",
            "PerfectRandom.Sulfur.Core.FullscreenEffects",
        };

        /// <summary>False only to compare (dev command "uicam gamepasses on"): the game's passes reach the UI camera again.</summary>
        public static bool GamePassesOut = true;
        /// <summary>False only to compare (dev command "uicam loadingpasses on"): the headset draws the game's passes
        /// behind the loading screens again.</summary>
        public static bool LoadingPassesOut = true;
        private static readonly List<string> patchedFeatures = new List<string>();
        private static readonly HashSet<Type> loggedUiSkips = new HashSet<Type>();
        private static readonly HashSet<Type> loggedLoadingSkips = new HashSet<Type>();
        private static Type customRendering;
        private static bool instancingUpdateFailed;

        public static void Patch(HarmonyLib.Harmony h)
        {
            var prefix = new HarmonyLib.HarmonyMethod(typeof(VRUI), nameof(NoGamePass));
            var args = new[] { typeof(ScriptableRenderer), typeof(RenderingData).MakeByRefType() };
            foreach (string full in GameFeatures)
            {
                string shortName = full.Substring(full.LastIndexOf('.') + 1);
                try
                {
                    Type t = HarmonyLib.AccessTools.TypeByName(full);
                    MethodInfo m = t != null ? HarmonyLib.AccessTools.DeclaredMethod(t, "AddRenderPasses", args) : null;
                    if (m == null)
                    {
                        Plugin.Log.LogWarning($"{(t == null ? full + " not found" : shortName + ".AddRenderPasses not found")}: the UI camera and the " +
                                              "loading screens keep that feature's passes (the sky can show as blocks on the UI panel).");
                        continue;
                    }
                    h.Patch(m, prefix: prefix);
                    patchedFeatures.Add(shortName);
                    if (shortName == "SulfurCustomRendering") customRendering = t;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"{shortName} not patched ({e.GetType().Name}: {e.Message}): the UI camera and the loading screens keep its passes.");
                }
            }
        }

        private static bool NoGamePass(ScriptableRendererFeature __instance, ref RenderingData renderingData)
        {
            Camera cam = renderingData.cameraData.camera;
            if (cam == null) return true;
            if (cam == VR.SpectatorView.ClearCamera) return false;
            Type t = __instance != null ? __instance.GetType() : typeof(ScriptableRendererFeature);
            // The scope's camera draws the world (sky, trees, grass, blood, projectiles: SulfurCustomRendering), never
            // the flat scope blur or the flat screen effects.
            if (cam == Hands.Scopes.Camera) return t == customRendering;
            if (GamePassesOut && cam == UiCamera)
            {
                if (loggedUiSkips.Add(t)) Plugin.Log.LogInfo($"[uicam] the game's {t.Name} adds no pass to the UI camera (it draws the world, never UI).");
                return false;
            }
            if (LoadingPassesOut && WorldHiddenCamera != null && (cam == WorldHiddenCamera || cam == VR.SpectatorView.Camera))
            {
                if (cam == WorldHiddenCamera && loggedLoadingSkips.Add(t))
                    Plugin.Log.LogInfo($"[uicam] the game's {t.Name} adds no pass to the headset camera while a loading screen hides the world.");
                if (cam == WorldHiddenCamera && t == customRendering) KeepInstancingFresh(__instance);
                return false;
            }
            return true;
        }

        // The game's pass brings its instanced trees, billboards and tall grass up to date (the sets a new level
        // registers) right before drawing them. Left out while loading, it would do it all on the first frame after the
        // loading screen: so their update still runs then, only the drawing is left out.
        private static void KeepInstancingFresh(ScriptableRendererFeature feature)
        {
            if (instancingUpdateFailed) return;
            try { UpdateInstancing(feature); }
            catch (Exception e)
            {
                instancingUpdateFailed = true;
                Plugin.Log.LogWarning($"[uicam] the instanced trees and grass could not be updated during a loading screen ({e.GetType().Name}: {e.Message}); " +
                                      "they catch up on the first frame after it.");
            }
        }

        // Kept apart (no inlining): a renamed game class then only fails here, inside the caller's try.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void UpdateInstancing(ScriptableRendererFeature feature)
        {
            var pass = (feature as SulfurCustomRendering)?._instancingPass;
            if (pass == null) return;
            pass.treeRendering?.Update();
            pass.billboardRendering?.Update();
            pass.tallGrassRendering?.Update();
        }

        // Dev command "uicam": what the camera could draw (above), plus the game's passes and its sky.
        // "uicam shot <file.png>": the UI texture as it is now, and how much of it is drawn (whole, lower-left corner).
        // "uicam gamepasses on|off": the game's passes in the UI camera again (on, as before this fix) or left out (off).
        // "uicam loadingpasses on|off": the same for the headset's camera behind a loading screen.
        // "uicam layers [n ...]": the headset camera's mask, and layers (by default the weapon camera's: 13 Weapons, which
        // HeadRig puts on the player's camera, 21 and 27): name, drawn by the headset now (and after the loading
        // screen), renderers on it.
        private string UiCamCommand(string[] a)
        {
            string sub = a.Length > 0 ? a[0] : "";
            switch (sub)
            {
                case "": return DescribeView() + "\n  " + GamePassesInfo();
                case "shot": return Shot(a.Length > 1 ? string.Join(" ", a, 1, a.Length - 1) : null);
                case "gamepasses":
                    if (a.Length > 1) GamePassesOut = a[1] != "on";
                    return GamePassesInfo();
                case "loadingpasses":
                    if (a.Length > 1) LoadingPassesOut = a[1] != "on";
                    return GamePassesInfo();
                case "layers": return LayersInfo(a);
                default: throw new Exception("uicam [shot <file.png> | gamepasses on|off | loadingpasses on|off | layers [n ...]]");
            }
        }

        private string LayersInfo(string[] a)
        {
            Camera head = VR.HeadRig.RenderCamera;
            var gm = StaticInstance<GameManager>.Instance;
            var p = gm != null ? gm.PlayerScript : null;
            Camera weapons = p != null ? p.weaponCamera : null;
            var layers = new List<int>();
            for (int i = 1; i < a.Length; i++) layers.Add(int.Parse(a[i]));
            if (layers.Count == 0 && weapons != null)
                for (int l = 0; l < 32; l++) if ((weapons.cullingMask & (1 << l)) != 0) layers.Add(l);
            bool hidden = WorldHiddenCamera != null && WorldHiddenCamera == head;
            var sb = new StringBuilder($"headset camera {(head != null ? $"{head.name} mask {head.cullingMask:X}" : "none")}" +
                                       (hidden ? $", world hidden for loading (mask {hiddenMask:X} after it, {maskBeforeLoading:X} before it)" : "") +
                                       $"; weapon camera {(weapons != null ? $"mask {weapons.cullingMask:X} ({Layers(weapons.cullingMask)}), enabled {weapons.enabled}" : "none")}");
            var renderers = FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (int l in layers)
            {
                int count = 0, on = 0, seen = 0;
                var examples = new StringBuilder();
                foreach (var r in renderers)
                {
                    if (r == null || r.gameObject.layer != l) continue;
                    count++;
                    bool enabled = r.enabled && r.gameObject.activeInHierarchy && !r.forceRenderingOff;
                    if (enabled) on++;
                    if (r.isVisible) seen++;
                    if (count <= 8)
                        examples.Append($"\n      {Dev.DevCommands.PathOf(r.transform)} [{r.GetType().Name}{(enabled ? "" : ", off")}{(r.isVisible ? ", seen by a camera" : "")}]");
                }
                bool drawn = head != null && (head.cullingMask & (1 << l)) != 0;
                sb.Append($"\n    layer {l} ({LayerMask.LayerToName(l)}): drawn by the headset {(drawn ? "yes" : "no")}" +
                          (hidden ? $", after the loading screen {((hiddenMask & (1 << l)) != 0 ? "yes" : "no")}" : "") +
                          $"; {count} renderer(s), {on} on, {seen} seen by a camera last frame{(count > 8 ? " (first 8)" : "")}:{examples}");
            }
            return sb.ToString();
        }

        /// <summary>The layers of a mask, by number and name.</summary>
        private static string Layers(int mask)
        {
            var sb = new StringBuilder();
            for (int l = 0; l < 32; l++)
                if ((mask & (1 << l)) != 0) sb.Append(sb.Length > 0 ? ", " : "").Append(l).Append(' ').Append(LayerMask.LayerToName(l) is string n && n.Length > 0 ? n : "(unnamed)");
            return sb.Length > 0 ? "layers " + sb : "no layer";
        }

        private static string GamePassesInfo()
        {
            Camera hidden = WorldHiddenCamera, head = VR.HeadRig.RenderCamera;
            float fade = VR.ViewOverlays.Instance != null ? VR.ViewOverlays.Instance.GameFade : 0f;
            var sb = new StringBuilder($"game passes in the UI camera: {(GamePassesOut ? "left out" : "DRAWN (as before the fix)")}; " +
                                       $"in the headset camera behind loading screens: {(LoadingPassesOut ? "left out" : "DRAWN (as before the fix)")}; " +
                                       $"patched: {(patchedFeatures.Count > 0 ? string.Join(", ", patchedFeatures) : "none")}; " +
                                       (hidden != null ? $"world hidden from {hidden.name} (mask {hidden.cullingMask:X}) for loading"
                                                       : "world not hidden" + (head != null ? $" (headset camera mask {head.cullingMask:X})" : "")) +
                                       $", game's black fade {fade:0.00}");
            try { AppendSkies(sb); }
            catch (Exception e) { sb.Append("; sky unknown (" + e.GetType().Name + ")"); }
            return sb.ToString();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void AppendSkies(StringBuilder sb)
        {
            var sky = SulfurCustomRendering.instance?._instancingPass?.skyboxRendering;
            AppendSky(sb, "sky", sky?.renderers);
            AppendSky(sb, "sky fading out", sky?.fadingOutRenderers);
        }

        private static void AppendSky(StringBuilder sb, string what, MeshRenderer[] renderers)
        {
            if (renderers == null || renderers.Length == 0) { if (what == "sky") sb.Append("; no sky drawn by the game's pass"); return; }
            sb.Append($"; {what} drawn by the game's own pass in every camera ({renderers.Length} mesh(es)):");
            foreach (var r in renderers)
            {
                if (r == null) continue;
                sb.Append($"\n    {Dev.DevCommands.PathOf(r.transform)} [layer {r.gameObject.layer}{(r.enabled ? "" : ", renderer disabled")}] " +
                          $"bounds {r.bounds.min:F0}..{r.bounds.max:F0}, material {(r.sharedMaterial != null ? r.sharedMaterial.name : "-")}" +
                          $" ({(r.sharedMaterial != null && r.sharedMaterial.shader != null ? r.sharedMaterial.shader.name : "-")})");
            }
        }

        // The UI texture to a PNG, and what is drawn in it: pixels with alpha over 8/255, their bounding box, and the
        // lower-left corner (640 x 600 px, where the sky's blocks were) with the mean colour of what is drawn there.
        private static string Shot(string path)
        {
            if (Texture == null) throw new Exception("no UI texture");
            var prev = RenderTexture.active;
            var tex = new Texture2D(Texture.width, Texture.height, TextureFormat.RGBA32, false);
            try
            {
                RenderTexture.active = Texture;
                tex.ReadPixels(new Rect(0, 0, Texture.width, Texture.height), 0, 0);
                tex.Apply(false);
                RenderTexture.active = prev;
                var px = tex.GetPixels32();
                int w = tex.width, h = tex.height, drawn = 0, corner = 0, cornerArea = 640 * 600;
                int minX = w, minY = h, maxX = -1, maxY = -1;
                long r = 0, g = 0, b = 0;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = px[y * w + x];
                        if (c.a <= 8) continue;
                        drawn++;
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                        if (x < 640 && y < 600) { corner++; r += c.r; g += c.g; b += c.b; }
                    }
                if (!string.IsNullOrEmpty(path)) System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
                var gm = StaticInstance<GameManager>.Instance;
                string where = gm != null && gm.currentEnvironment != null ? $"{gm.currentEnvironment.id} level {gm.currentLevelIndex}, {gm.gameState}" : "scene " + SceneManager.GetActiveScene().name;
                string box = drawn > 0 ? $"x {minX}..{maxX}, y {minY}..{maxY} (from the bottom left)" : "none";
                string mean = corner > 0 ? $", mean colour #{r / corner:X2}{g / corner:X2}{b / corner:X2}" : "";
                string line = $"[uicam] UI texture ({where}, game passes {(GamePassesOut ? "left out" : "drawn")}): {drawn} px drawn " +
                              $"({100.0 * drawn / (w * h):0.0}%), box {box}; lower-left corner {corner} px ({100.0 * corner / cornerArea:0.0}%){mean}" +
                              (string.IsNullOrEmpty(path) ? "" : "; saved to " + path);
                Plugin.Log.LogInfo(line);
                return line;
            }
            finally
            {
                RenderTexture.active = prev;
                Destroy(tex);
            }
        }

        private void LateUpdate() => Place();

        // Called again right before rendering (after the head pose is final).
        public void Place()
        {
            if (!VR.HeadRig.HasPose) return;
            Camera view = VR.HeadRig.RenderCamera;
            if (view != null) view.cullingMask |= 1 << PanelLayer;
            HideWorldWhileLoading(view);

            MenuOpen = UiMode() || VRMenu.Open;
            if (VR.Cinema.Active)
            {
                // Cutscene: the UI (skip prompt, subtitles) on the cinema screen, as flat.
                Panel.SetPositionAndRotation(VR.Cinema.PanelPosition, VR.Cinema.PanelRotation);
                float cs = VR.Cinema.PanelWidth / Width;
                Panel.localScale = new Vector3(cs, cs, cs);
                placed = false; // the next menu or HUD opens where the head looks then
                wasInvPanel = InvPanelMode.None;
                wasLoading = false;
                NoMenuWall();
                return;
            }
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            float headYaw = VR.HeadRig.HeadWorldRotation.eulerAngles.y;
            // The HUD turns with the body: only the head's own turns are followed late (below). Followed late too, a stick
            // turn left the panel up to 30 degrees behind, its health bar out of view (seen without a headset, 23 December).
            float bodyYaw = VR.HeadRig.AnchorYaw.eulerAngles.y;
            if (!MenuOpen) panelYaw += Mathf.DeltaAngle(lastBodyYaw, bodyYaw);
            lastBodyYaw = bodyYaw;
            if (!placed || MenuOpen != wasMenu) { panelYaw = headYaw; placed = true; }
            wasMenu = MenuOpen;

            float distance = 1.0f, drop = 0.12f, width = 1.25f; // menus
            bool loading = Loading();
            // The inventory: within arm's reach when hand grab is on (held still where it opened so reaching in stays
            // steady), or farther and larger in default laser mode so it stays comfortable away from the face.
            InvPanelMode invPanel = InvPanelMode.None;
            if (MenuOpen && !loading)
            {
                if (InventoryPointer.ReachPanel(out float reachDistance))
                {
                    invPanel = InvPanelMode.Reach;
                    if (wasInvPanel != InvPanelMode.Reach || (head - reachHead).sqrMagnitude > 0.36f) reachHead = head;
                    head = reachHead;
                    distance = reachDistance; drop = 0.3f * reachDistance; width = 1.4f * reachDistance;
                }
                else if (InventoryPointer.InventoryOpen)
                {
                    invPanel = InvPanelMode.Far;
                    distance = 1.35f; drop = 0.14f; width = 1.85f;
                }
            }
            if (invPanel != wasInvPanel)
            {
                if (invPanel == InvPanelMode.Reach)
                    Plugin.Log.LogInfo($"[inv] inventory panel within reach: {distance:0.00} m away, {width:0.00} m wide, held still while open.");
                else if (invPanel == InvPanelMode.Far)
                    Plugin.Log.LogInfo($"[inv] inventory panel: {distance:0.00} m away, {width:0.00} m wide (laser).");
                else if (!MenuOpen)
                    Plugin.Log.LogInfo("[inv] panel back to HUD.");
                else if (loading)
                    Plugin.Log.LogInfo("[inv] panel in loading screen.");
                else
                    Plugin.Log.LogInfo("[inv] panel back at its menu place (1 m).");
            }
            wasInvPanel = invPanel;
            if (loading && !wasLoading) panelYaw = headYaw;
            wasLoading = loading;
            if (loading)
            {
                // Loading screens follow the head, so they are always in front (fourth headset test: one had to look
                // left or right for them, the body having turned or moved to a new level meanwhile).
                float off = Mathf.DeltaAngle(panelYaw, headYaw);
                if (Mathf.Abs(off) > 12f) panelYaw += (off - Mathf.Sign(off) * 12f) * Mathf.Min(1f, Time.unscaledDeltaTime * 6f);
            }
            else if (!MenuOpen)
            {
                distance = 1.4f; drop = 0.35f; width = 1.9f;
                // HUD: follows the head's yaw once it drifts more than 30 degrees.
                float off = Mathf.DeltaAngle(panelYaw, headYaw);
                if (Mathf.Abs(off) > 30f) panelYaw += (off - Mathf.Sign(off) * 30f) * Mathf.Min(1f, Time.unscaledDeltaTime * 4f);
            }
            Quaternion yaw = Quaternion.Euler(0f, panelYaw, 0f);
            Vector3 pos = head + yaw * new Vector3(0f, -drop, distance);
            Vector3 toPanel = pos - head;
            float far = toPanel.magnitude;
            if (MenuOpen && !loading)
            {
                float k = MenuWall(head, pos, width, far, invPanel);
                pos = head + toPanel * k;
                width *= k;
            }
            else
            {
                NoMenuWall();
                // HUD: never inside a wall, closer when one is in the way, and smaller, so it looks the same size
                // (fourth headset test: near walls the HUD sank into them and could not be read).
                var gm = StaticInstance<GameManager>.Instance;
                if (gm != null && far > 0.01f && Physics.Raycast(head, toPanel / far, out RaycastHit hit, far, gm.geometryLayer, QueryTriggerInteraction.Ignore))
                {
                    float near = Mathf.Max(0.3f, hit.distance - 0.06f);
                    pos = head + toPanel * (near / far);
                    width *= near / far;
                }
            }
            Panel.position = pos;
            Panel.rotation = Quaternion.LookRotation(pos - head, Vector3.up);
            float s = width / Width;
            Panel.localScale = new Vector3(s, s, s);
        }

        // A menu, the inventory or a dialogue never sinks into a wall or a prop (headset test, 4 December: the pause
        // menu opened facing a wall or the cauldron went through them). The one ray to the panel's middle against the
        // level only missed a wide panel's edges at an angle and every prop. Now the panel's whole face is checked: a
        // grid of points over it (at most 40 cm apart: corners, edges, middle), each swept from the head with the HUD's
        // eye-wide ball (WallPull: the level and its still things, crates, furniture, chests, doors; never a creature,
        // the player, his gun or what he holds). The nearest hit, less a margin, sets the share of its distance the
        // panel keeps; it comes nearer and as much smaller (the same size to the eye), never under MenuNear. It comes
        // in at once (never lags inside), keeps the nearest spot for 0.2 s (no jitter along a wall), and goes back out
        // in about a second. Nothing in the way: placed as before. Logged once per menu opening when it pulls in.
        // What slips between the grid's rays (a post, a thin pillar, a wall's corner): the panel where the sweep put it
        // is then tested as a thin box (same layers, same exclusions) and stepped nearer while it overlaps something,
        // with the same come-in-at-once, hold, ease-out timing on its own.
        private const float MenuNear = 0.3f, MenuGrid = 0.4f, SlabPad = 0.015f, SlabHold = 0.2f, SlabBack = 0.25f;
        private const int SlabSteps = 10;
        private readonly WallPull wall = new WallPull();
        private static readonly Vector3[] wallPts = new Vector3[6 * 4];
        private static readonly Collider[] slabHits = new Collider[16];
        private string wallMode;
        private bool wallLogged;
        private int wallFrame = -1, wallPoints;
        private Vector3 wallHead;
        private float wallFar, wallWidth, wallK = 1f, slabK = 1f, slabHeldUntil = -1f;
        private Collider slabBy;

        private void NoMenuWall()
        {
            if (wallMode == null) return;
            wall.Reset();
            wallMode = null;
            wallK = slabK = 1f;
            slabBy = null;
        }

        private float MenuWall(Vector3 head, Vector3 pos, float width, float far, InvPanelMode invPanel)
        {
            string mode = invPanel == InvPanelMode.Reach ? "inventory (within reach)" : invPanel == InvPanelMode.Far ? "inventory (laser)"
                        : VRMenu.Open ? "VR Options menu" : "menu";
            if (!ReferenceEquals(mode, wallMode))
            {
                wall.Reset();
                wallMode = mode; wallLogged = false; wallFrame = -1;
                wallK = slabK = 1f; slabBy = null; slabHeldUntil = -1f;
            }
            if (far < 0.01f) return 1f;
            // Place runs twice a frame (LateUpdate, then before rendering): the second, from about the same head,
            // keeps the first one's result.
            if (Time.frameCount == wallFrame && (head - wallHead).sqrMagnitude < 1e-4f) return wallK;
            wallFrame = Time.frameCount;
            wallHead = head;
            wallFar = far;
            wallWidth = width;
            float height = width * Height / Width, minK = Mathf.Min(1f, MenuNear / far);
            Quaternion rot = Quaternion.LookRotation(pos - head, Vector3.up);
            Vector3 right = rot * Vector3.right, up = rot * Vector3.up;
            int cols = Mathf.Clamp(Mathf.CeilToInt(width / MenuGrid), 2, 5), rows = Mathf.Clamp(Mathf.CeilToInt(height / MenuGrid), 2, 3);
            int n = 0;
            for (int i = 0; i <= cols; i++)
                for (int j = 0; j <= rows; j++)
                    wallPts[n++] = pos + right * (width * ((float)i / cols - 0.5f)) + up * (height * ((float)j / rows - 0.5f));
            wallPoints = n;
            float k = wall.Update(head, wallPts, n, minK);

            float target = SlabClear(head, pos - head, rot, width, height, k, minK, out Collider by);
            float now = Time.unscaledTime;
            if (target <= slabK)
            {
                slabK = target;
                if (target < 1f) slabBy = by;
                slabHeldUntil = now + SlabHold;
            }
            else if (now >= slabHeldUntil)
            {
                slabK += (target - slabK) * (1f - Mathf.Exp(-Mathf.Min(Time.unscaledDeltaTime, 0.1f) / SlabBack));
                if (target - slabK < 0.01f) { slabK = target; if (target >= 1f) slabBy = null; }
            }
            wallK = Mathf.Min(k, slabK);
            if (wallK < 0.999f && !wallLogged)
            {
                wallLogged = true;
                Plugin.Log.LogInfo("[menuwall] " + WallState());
            }
            return wallK;
        }

        // The panel as a thin box where the sweep put it (share k of its distance): 1 when it touches nothing; else
        // stepped nearer (at most SlabSteps times, never under minK) until it does not, and what it touched.
        private static float SlabClear(Vector3 head, Vector3 to, Quaternion rot, float width, float height, float k, float minK, out Collider by)
        {
            by = null;
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null) return 1f;
            int mask = WallPull.Mask(gm);
            var p = gm.PlayerScript;
            float step = Mathf.Max(0.02f, (k - minK) / SlabSteps);
            for (int s = 0; s <= SlabSteps; s++)
            {
                Vector3 half = new Vector3(width * k * 0.5f + SlabPad, height * k * 0.5f + SlabPad, SlabPad);
                int m = Physics.OverlapBoxNonAlloc(head + to * k, half, slabHits, rot, mask, QueryTriggerInteraction.Ignore);
                Collider touched = null;
                for (int i = 0; i < m && touched == null; i++)
                    if (slabHits[i] != null && !WallPull.Own(slabHits[i], p)) touched = slabHits[i];
                if (touched == null) return s == 0 ? 1f : k;
                by = touched;
                if (k <= minK) break;
                k = Mathf.Max(minK, k - step);
            }
            return minK;
        }

        // Built only for the log line and the dev command.
        private string WallState()
        {
            if (wallMode == null) return "no menu open";
            string why = slabK < wall.Ratio - 1e-4f
                ? $"pulled in to {slabK * 100f:0}% of its distance by {(slabBy != null ? $"{slabBy.name} [{LayerMask.LayerToName(slabBy.gameObject.layer)}]" : "?")} (between the grid's rays, box test)"
                : wall.Note;
            return $"{wallMode}: {wallFar * wallK:0.00} m away ({wallFar:0.00} m wanted), {wallWidth * wallK:0.00} m wide, {wallPoints} points checked; {why}";
        }

        // Dev command "menuwall": where the menu panel is and what pulled it in (or "no menu open").
        private string MenuWallCommand(string[] a) => "[menuwall] " + WallState();

        private enum InvPanelMode { None, Reach, Far }
        private bool wasLoading;
        private InvPanelMode wasInvPanel;
        private Vector3 reachHead;

        private static bool Loading()
        {
            var gm = StaticInstance<GameManager>.Instance;
            return gm != null && gm.gameState == GameState.Loading;
        }

        // While a level loads, the world is not drawn, only the loading screen in the dark: half-built levels and the
        // loading stalls made SteamVR drop to half rate there (fourth headset test). The game's own passes ignore the
        // culling mask: they are left out for that camera meanwhile (NoGamePass).
        //
        // A new level's player camera is hidden before HeadRig takes it over, and HeadRig then puts the Weapons layer
        // on it (it used to put all the weapon camera's layers, 21 and 27 too): the held weapon showed in the dark
        // during the loading screen. Layers put on the hidden camera meanwhile are taken off at once (never drawn
        // during the loading screen) and go into the mask it gets back.
        /// <summary>The headset's camera while a loading screen hides the world from it, else null.</summary>
        public static Camera WorldHiddenCamera { get; private set; }
        private int hiddenMask, maskBeforeLoading;
        private void HideWorldWhileLoading(Camera view)
        {
            bool hide = Loading() && view != null && !VR.Cinema.Active;
            Camera hidden = WorldHiddenCamera;
            if (hidden != null && (!hide || view != hidden))
            {
                hidden.cullingMask = hiddenMask;
                Plugin.Log.LogInfo($"[loadmask] world shown again in {hidden.name}: mask {hiddenMask:X}" +
                                   (hiddenMask != maskBeforeLoading ? $" ({maskBeforeLoading:X} before the loading screen, plus {Layers(hiddenMask & ~maskBeforeLoading)} put on it meanwhile)."
                                                                    : " (as before the loading screen)."));
                WorldHiddenCamera = null;
            }
            if (!hide) return;
            if (WorldHiddenCamera == null)
            {
                WorldHiddenCamera = view;
                hiddenMask = maskBeforeLoading = view.cullingMask;
                view.cullingMask = 1 << PanelLayer;
                Plugin.Log.LogInfo($"[loadmask] world hidden from {view.name} for the loading screen: mask {maskBeforeLoading:X}, now {view.cullingMask:X} (the UI panel only).");
                return;
            }
            int added = view.cullingMask & ~(1 << PanelLayer);
            if (added != 0)
            {
                int fresh = added & ~hiddenMask;
                hiddenMask |= added;
                view.cullingMask = 1 << PanelLayer;
                Plugin.Log.LogInfo($"[loadmask] {view.name} was given {Layers(added)} during the loading screen " +
                                   $"({(fresh != 0 ? Layers(fresh) + " new to its mask" : "all already in its mask")}): not drawn now, kept for after it.");
            }
        }

        /// <summary>A world point on the panel to a pixel of the UI texture (and the UI camera's screen).</summary>
        public static bool WorldToPixel(Vector3 world, out Vector2 pixel)
        {
            Vector3 local = Panel.InverseTransformPoint(world);
            pixel = new Vector2(local.x + Width * 0.5f, local.y + Height * 0.5f);
            return pixel.x >= 0 && pixel.y >= 0 && pixel.x <= Width && pixel.y <= Height;
        }

        /// <summary>A pixel of the UI texture to its point on the panel in the world.</summary>
        public static Vector3 PixelToWorld(Vector2 pixel) =>
            Panel.TransformPoint(new Vector3(pixel.x - Width * 0.5f, pixel.y - Height * 0.5f, 0f));

        /// <summary>The screen rectangle (UI texture pixels) of a UI element drawn by the UI camera.</summary>
        public static Rect PixelRect(RectTransform rt)
        {
            rt.GetWorldCorners(corners);
            Vector2 min = new Vector2(float.MaxValue, float.MaxValue), max = new Vector2(float.MinValue, float.MinValue);
            for (int i = 0; i < 4; i++)
            {
                Vector2 p = UiCamera.WorldToScreenPoint(corners[i]);
                min = Vector2.Min(min, p); max = Vector2.Max(max, p);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        private static readonly Vector3[] corners = new Vector3[4];
    }
}
