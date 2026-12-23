using System.Collections.Generic;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using UnityEngine;
using UnityEngine.UI;

namespace SulfurVR.VR
{
    // What covers the whole view, head-locked, in front of the eyes:
    // - the game's fades to black (level changes, death): flat, they cover the screen; on the panel they would only
    //   darken a floating rectangle. Their alpha is read from the game's fade images and drawn over the whole view,
    //   under the panel (the loading screen shows over the black, as flat). The same black covers a head pushed into
    //   a wall (BodyFollow);
    // - the comfort vignette: darkens the edges while the stick moves or turns the body, or while falling, the moments
    //   when the eyes see motion the body does not feel. Head motion never counts;
    // - the hit flash and low-health pulse (UpdateHurt), and the charm's tint (UpdateCharm), at the edges.
    //
    // Both are rings or quads 10 m ahead (each eye then sees them centred on its own line of sight), drawn over the
    // scene whatever is closer (depth test off).
    [DefaultExecutionOrder(10020)]
    internal sealed class ViewOverlays : MonoBehaviour
    {
        public static ViewOverlays Instance { get; private set; }
        private const float Distance = 10f;

        private Transform fade, ring, hurt, charm;
        private MeshRenderer ringMr, hurtMr, charmMr;
        private Material fadeMat, ringMat, hurtMat, charmMat;
        private float lastHealth = -1f, hitFlash, hurtAlpha, charmAlpha;
        private readonly List<Graphic> gameFades = new List<Graphic>();
        private float fadeAlpha, vignette, forcedUntil;

        /// <summary>The game's own fade to black (0 clear, 1 black), drawn over the whole view under the UI panel.</summary>
        public float GameFade => fadeAlpha;

        private void Awake()
        {
            Instance = this;
            int layer = UI.VRUI.PanelLayer;
            fadeMat = Overlay("SulfurVR Fade");
            fade = Part("SulfurVR Fade", Quad(60f), fadeMat, layer, 31990);
            ringMat = Overlay("SulfurVR Vignette");
            ring = Part("SulfurVR Vignette", Ring(), ringMat, layer, 32005, out ringMr);
            hurtMat = Overlay("SulfurVR Hurt");
            hurt = Part("SulfurVR Hurt", Ring(), hurtMat, layer, 32004, out hurtMr);
            charmMat = Overlay("SulfurVR Charm");
            charm = Part("SulfurVR Charm", Ring(), charmMat, layer, 32003, out charmMr);
            Dev.DevCommands.Register("vignette", a =>
            {
                forcedUntil = Time.unscaledTime + (a.Length > 0 ? float.Parse(a[0]) : 3f);
                if (a.Length > 1) VRConfig.Vignette.Value = (VignetteLevel)System.Enum.Parse(typeof(VignetteLevel), a[1], true);
                return $"vignette forced, level {VRConfig.Vignette.Value}";
            });
        }

        private static Material Overlay(string name)
        {
            var m = new Material(Shader.Find("UI/Default")) { name = name, color = new Color(0f, 0f, 0f, 0f), renderQueue = 3000 };
            m.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private static Transform Part(string name, Mesh mesh, Material mat, int layer, int order) =>
            Part(name, mesh, mat, layer, order, out _);

        private static Transform Part(string name, Mesh mesh, Material mat, int layer, int order, out MeshRenderer mr)
        {
            var go = new GameObject(name) { layer = layer };
            DontDestroyOnLoad(go);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = order; // the fade under the UI panel (32000), the vignette over it
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            go.SetActive(false);
            return go.transform;
        }

        /// <summary>Temporarily hides comfort/edge overlays during the desktop spectator camera pass only.</summary>
        public void SetSpectatorPass(bool hideVignette, bool hideEffects)
        {
            if (ringMr != null) ringMr.forceRenderingOff = hideVignette;
            if (hurtMr != null) hurtMr.forceRenderingOff = hideEffects;
            if (charmMr != null) charmMr.forceRenderingOff = hideEffects;
        }

        /// <summary>The game's fade images, found when their canvas is moved to the panel. They stop drawing there.</summary>
        public void AddGameFade(Graphic g)
        {
            if (g == null || gameFades.Contains(g)) return;
            gameFades.Add(g);
            Plugin.Log.LogInfo($"View fade follows {Dev.DevCommands.PathOf(g.transform)}.");
        }

        private void LateUpdate()
        {
            // The game's fade: its colour alpha, its renderer's alpha and its canvas groups'.
            float a = 0f;
            gameFades.RemoveAll(g => g == null);
            foreach (var g in gameFades)
            {
                var cr = g.canvasRenderer;
                if (!cr.cull) cr.cull = true; // not on the panel: over the whole view instead
                if (!g.isActiveAndEnabled) continue;
                a = Mathf.Max(a, g.color.a * cr.GetAlpha() * cr.GetInheritedAlpha());
            }
            fadeAlpha = a;
            UpdateVignette();
            UpdateHurt();
            UpdateCharm();
        }

        // Charmed (Hands.CharmPull): the edges of the view take the charm's colour, softly breathing, as strong as the
        // pull's grip and the game's own charm effect (its status). Nothing moves. "Screen effects": Full, Reduced
        // (dimmer), Off (none).
        private void UpdateCharm()
        {
            var level = VRConfig.ScreenEffects.Value;
            float t = XRBoot.Active && level != EffectsLevel.Off ? Hands.CharmPull.Tint : 0f;
            float breathe = 0.8f + 0.2f * Mathf.Sin(Time.unscaledTime * Mathf.PI * 2f * 0.6f);
            charmAlpha = t * 0.3f * breathe * (level == EffectsLevel.Reduced ? 0.6f : 1f);
        }

        // Hit and low health, in place of the game's flat full-screen effects (ScreenEffects): the edges of the view
        // flash red on a hit (with a buzz in both hands) and pulse red at low health. Setting "Screen effects": Full,
        // Reduced (the low-health pulse only, dimmer) or Off. The buzz stays: "Vibration" is its setting.
        private void UpdateHurt()
        {
            var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
            var level = VRConfig.ScreenEffects.Value;
            float dt = Time.unscaledDeltaTime;
            float low = 0f;
            if (unit != null && XRBoot.Active)
            {
                float h = unit.normalizedHealth;
                if (lastHealth >= 0f && h < lastHealth - 0.004f)
                {
                    if (level == EffectsLevel.Full) hitFlash = Mathf.Min(1f, hitFlash + 0.45f + (lastHealth - h) * 4f);
                    Input.SteamVRInput.Haptic(true, 0.08f, 0.6f, 70f);
                    Input.SteamVRInput.Haptic(false, 0.08f, 0.6f, 70f);
                }
                lastHealth = h;
                if (h <= 0.25f && unit.UnitState != UnitState.Dead && level != EffectsLevel.Off)
                {
                    float bpm = Mathf.Lerp(150f, 85f, h / 0.25f);
                    float beat = Mathf.Pow(0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * Mathf.PI * 2f * bpm / 60f), 3f);
                    low = (0.25f + 0.25f * beat) * (level == EffectsLevel.Reduced ? 0.6f : 1f);
                }
            }
            else lastHealth = -1f;
            hitFlash = Mathf.MoveTowards(hitFlash, 0f, dt / 0.45f);
            hurtAlpha = Mathf.Max(hitFlash * 0.7f, low);
        }

        // ---- Comfort vignette

        private const float VelTau = 0.1f, YawTau = 0.1f, AttackTau = 0.15f, ReleaseTau = 0.6f;
        private bool measuring;
        private Vector3 lastPos, vel;
        private float lastYaw, yawRate;

        private static float Blend(float dt, float tau) => 1f - Mathf.Exp(-dt / tau);
        private static float Knee(float x, float start, float full) { float t = Mathf.Clamp01((x - start) / (full - start)); return t * t * (3f - 2f * t); }

        private void UpdateVignette()
        {
            float dt = Time.unscaledDeltaTime;
            var gm = StaticInstance<GameManager>.Instance;
            Player p = gm != null ? gm.PlayerScript : null;
            bool playing = XRBoot.Active && p != null && gm.gameState == GameState.Running && !Cinema.Active && Time.timeScale > 0.01f && dt < 0.1f;
            float need = 0f;
            if (playing && HeadRig.HasPose)
            {
                Vector3 pos = HeadRig.AnchorPosition;
                float yaw = HeadRig.AnchorYaw.eulerAngles.y;
                if (!measuring) { measuring = true; lastPos = pos; lastYaw = yaw; vel = Vector3.zero; yawRate = 0f; }
                Vector3 v = (pos - lastPos) / Mathf.Max(dt, 1e-4f);
                float w = Mathf.DeltaAngle(lastYaw, yaw) / Mathf.Max(dt, 1e-4f);
                lastPos = pos; lastYaw = yaw;
                // Teleports and snap turns are cuts, not motion: start over.
                if (v.sqrMagnitude > 40f * 40f || Mathf.Abs(w) > 600f) { vel = Vector3.zero; yawRate = 0f; }
                else
                {
                    vel += (v - vel) * Blend(dt, VelTau);
                    yawRate += (w - yawRate) * Blend(dt, YawTau);
                }
                float ground = Knee(new Vector2(vel.x, vel.z).magnitude, 0.4f, 6f);
                float fall = Knee(Mathf.Abs(vel.y), 2.5f, 9f);
                float turn = Knee(Mathf.Abs(yawRate), 15f, 120f);
                need = Mathf.Max(ground, Mathf.Max(fall, turn));
            }
            else measuring = false;

            float strength = VRConfig.Vignette.Value == VignetteLevel.Off ? 0f : 1f;
            if (Time.unscaledTime < forcedUntil) { need = 1f; strength = 1f; }
            float target = need * strength;
            vignette += (target - vignette) * Blend(Mathf.Max(dt, 1e-4f), target > vignette ? AttackTau : ReleaseTau);
            if (target <= 0f && vignette < 0.003f) vignette = 0f;
        }

        // The narrowest clear view at full need, as a half-angle.
        private static float MinHalfAngle()
        {
            switch (VRConfig.Vignette.Value)
            {
                case VignetteLevel.Strong: return 27f;
                case VignetteLevel.Medium: return 36f;
                default: return 46f;
            }
        }

        /// <summary>Head-locked: called right before rendering, once the head pose is final.</summary>
        public void Place()
        {
            if (!HeadRig.HasPose) return;
            Vector3 head = HeadRig.HeadWorldPosition;
            Quaternion rot = HeadRig.HeadWorldRotation;
            Vector3 ahead = head + rot * new Vector3(0f, 0f, Distance);

            // The game's fades, and the head in a wall or too far from a body that could not follow (BodyFollow).
            float black = Mathf.Max(fadeAlpha, BodyFollow.ViewFade);
            bool showFade = black > 0.003f;
            if (fade.gameObject.activeSelf != showFade) fade.gameObject.SetActive(showFade);
            if (showFade)
            {
                fade.SetPositionAndRotation(ahead, rot);
                fadeMat.color = new Color(0f, 0f, 0f, black);
            }

            bool showHurt = hurtAlpha > 0.003f;
            if (hurt.gameObject.activeSelf != showHurt) hurt.gameObject.SetActive(showHurt);
            if (showHurt)
            {
                // Red from about 40 degrees off the centre of the view: the edges only.
                float r = Distance * Mathf.Tan(40f * Mathf.Deg2Rad);
                hurt.SetPositionAndRotation(ahead, rot);
                hurt.localScale = new Vector3(r, r, 1f);
                hurtMat.color = new Color(0.55f, 0.02f, 0.02f, hurtAlpha);
            }

            bool showCharm = charmAlpha > 0.003f;
            if (charm.gameObject.activeSelf != showCharm) charm.gameObject.SetActive(showCharm);
            if (showCharm)
            {
                // From about 35 degrees off the centre of the view.
                float r = Distance * Mathf.Tan(35f * Mathf.Deg2Rad);
                charm.SetPositionAndRotation(ahead, rot);
                charm.localScale = new Vector3(r, r, 1f);
                Color c = Hands.CharmPull.Colour;
                charmMat.color = new Color(c.r, c.g, c.b, charmAlpha);
            }

            bool showRing = vignette > 0.003f;
            if (ring.gameObject.activeSelf != showRing) ring.gameObject.SetActive(showRing);
            if (showRing)
            {
                float half = Mathf.Lerp(65f, MinHalfAngle(), vignette);
                float r = Distance * Mathf.Tan(half * Mathf.Deg2Rad);
                ring.SetPositionAndRotation(ahead, rot);
                ring.localScale = new Vector3(r, r, 1f);
                ringMat.color = new Color(0f, 0f, 0f, Mathf.SmoothStep(0f, 1f, vignette / 0.2f));
            }
        }

        private static Mesh Quad(float half)
        {
            var m = new Mesh
            {
                name = "SulfurVR Fade",
                vertices = new[] { new Vector3(-half, -half, 0f), new Vector3(-half, half, 0f), new Vector3(half, half, 0f), new Vector3(half, -half, 0f) },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                uv = new Vector2[4],
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 200f);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        /// <summary>Clear inside radius 1, black from radius 1.7 to 40: scaling it only changes the clear hole.</summary>
        private static Mesh Ring()
        {
            const int seg = 64;
            float[] radii = { 1f, 1.7f, 40f };
            float[] alpha = { 0f, 1f, 1f };
            var verts = new Vector3[seg * radii.Length];
            var cols = new Color[verts.Length];
            for (int r = 0; r < radii.Length; r++)
                for (int i = 0; i < seg; i++)
                {
                    float a = i * Mathf.PI * 2f / seg;
                    verts[r * seg + i] = new Vector3(Mathf.Cos(a) * radii[r], Mathf.Sin(a) * radii[r], 0f);
                    cols[r * seg + i] = new Color(1f, 1f, 1f, alpha[r]);
                }
            var tris = new int[(radii.Length - 1) * seg * 6];
            int k = 0;
            for (int r = 0; r < radii.Length - 1; r++)
                for (int i = 0; i < seg; i++)
                {
                    int a0 = r * seg + i, a1 = r * seg + (i + 1) % seg, b0 = a0 + seg, b1 = a1 + seg;
                    tris[k++] = a0; tris[k++] = b0; tris[k++] = a1;
                    tris[k++] = a1; tris[k++] = b0; tris[k++] = b1;
                }
            var m = new Mesh { name = "SulfurVR Vignette", vertices = verts, colors = cols, uv = new Vector2[verts.Length], triangles = tris };
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 200f);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }
    }
}
