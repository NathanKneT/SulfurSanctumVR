using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.XR;

namespace SulfurVR.Hands
{
    // Scopes and holographic / reflex sights in VR (setting Scopes, ScopeResolution).
    //
    // The flat game (core.cs, WeaponAttachmentVisual, EquipmentManager.LerpADSRoutine, ScopeBlurringRendererFeature):
    // a sight attachment has a lens cap (scopeCap, a material with "_Alpha"), a reticle transform, a tube (scopeRenderers,
    // "_MorphFactor") and a world FOV for aiming (worldADSFOV). At the hip SetScopeState(1): the cap is opaque (the dark
    // lens). Aiming lerps it to 0: the cap fades out, the tube swells toward the camera, the gun and its muzzle/laser
    // attachments are hidden, the world camera zooms to worldADSFOV, the fog is pushed back, and a full-screen pass blurs
    // everything outside the scope's circle. Nothing is a picture: the "magnified view" is the whole camera zoomed, seen
    // through a hole. A holo or reflex sight is the same with a small or no zoom: its reticle only lines up because the
    // flat camera sits exactly on the sight's axis. In VR the mod keeps SetScopeState at 1 (TwoHand.ScopeAsIs: no zoom,
    // no hidden gun), so the lens was always the opaque cap (GitHub #1: "black inside the scope") and the holo sights showed
    // no usable reticle (Nexus).
    //
    // Here:
    // - A magnified scope (worldADSFOV giving 1.4x or more against the flat 58.7 deg) gets a picture-in-picture lens: a
    //   small camera on the gun's shot line, at the lens, renders the world (not the Weapons/Hands layers, not the UI) into
    //   a square texture (512 by default) shown on a disc over the game's cap, with a dark ring at its edge and a thin
    //   crosshair. It renders only while the lens is within 50 cm of the head and the head is behind it (within 30 deg of
    //   its axis; off again past 56 cm / 36 deg); otherwise the camera is off and the game's own cap shows, as in the flat
    //   game at the hip. The game's own fog push-back while scoped applies to that camera only.
    //   The picture's size: the lens itself is a pinhole at arm's length (a 1.6 cm cap at 32 cm is under 3 deg: the first
    //   headset test found it unusable), so while it is looked through the disc grows, in about a third of a second, from
    //   the lens's own size to a fixed angle at the eye (ScopeViewSize, 14 deg by default): putting the eye to the
    //   eyepiece (4 to 20 deg: past 20 it covers the weapon hand's glove). It stays on the lens, on the scope's axis (the
    //   crosshair is where the gun shoots), turns to face the eye and, once bigger than the lens (past 6% grown, back
    //   under 3%), is drawn over the gun and the scope's own meshes (depth test off; nothing but the gun's rear and the
    //   hand can be between the eye and the lens) and writes its depth (a colourless disc), so see-through things farther
    //   away drawn after it (the bracer's plates, the loot lines, the weapon card) stay behind it; the aim dot, its laser
    //   and the grip glint, always drawn on top, hide while behind it for either eye. Distance, angle, size and facing are measured from
    //   the sighting eye (the one nearer the axis; with a cheek weld the head's centre is some 20 deg off it). It is only
    //   full-size with that eye well behind the lens (under 15 deg off the axis, within 50 cm) and shrinks back to the lens
    //   toward the gate's edges, so a gun swung past the face never flashes a big picture. Anything that stops a bullet
    //   between the head and the lens (GunWall's test: the gun pushed through a wall or door) closes the gate until the
    //   line has been clear for 0.15 s: no picture of the room behind. A menu open (pause, inventory, dialog) closes it
    //   too: the picture's depth would cut a hole in the panel. Smoothing (size, distance, facing) steps once a frame
    //   (Place runs twice). The camera's field of view is the angle
    //   shown divided by the zoom: the game's magnification at any size. The gate: in the first headset session the
    //   player's natural hold put sights 45-50 cm from the head (holo sights first seen at 45 and 50 cm) and the scope
    //   only came on when pulled in to 31.9 cm, right at the old 32 cm edge: hence 50 cm.
    // - A holo or reflex sight: the cap goes clear (the game's own aimed look, _Alpha 0) and the reticle is drawn at
    //   "infinity": 10 m along the shot line from the head, over everything, a constant 3 deg across, and only where the
    //   sight's glass is seen (a stencil bit written by the glass's own mesh): each eye sees it through the glass only,
    //   exactly where the gun shoots. The game's reticle mesh (on the glass) is hidden meanwhile.
    // - Flat play: nothing (the component exists only in VR). NPC guns: never (only the player's held gun).
    // - Cleanup: the camera and its texture are destroyed when the gun or the sight goes, on a scene change and on quit.
    [DefaultExecutionOrder(10025)] // after HandRig (10010): the gun is in the hand
    internal sealed class Scopes : MonoBehaviour
    {
        internal enum Kind { None, Magnified, Holo }

        public static Scopes Instance { get; private set; }
        /// <summary>The scope's camera while one exists (VRUI keeps the flat scope blur and screen effects out of it).</summary>
        public static Camera Camera { get; private set; }

        private const float RefFov = 58.7f;         // the flat game's vertical FOV at its default 90 deg horizontal, 16:9
        private const float MinMagnified = 1.4f;    // below: a holo / reflex sight
        private const float NearOn = 0.50f, NearOff = 0.56f, AngleOn = 30f, AngleOff = 36f;
        private const float AngleFull = 15f;  // the picture at its full size with the head this close to the lens's axis
        private const float GrowTime = 0.1f;  // the picture's growth from the lens's size (time constant, seconds)
        private const float OnTopOn = 0.06f, OnTopOff = 0.03f; // grown past this share: drawn over the scope's own meshes
        // A holo sight without a known glass: shown with the head this close to its line, hidden again past the second.
        private const float HoloAxisOn = 0.06f, HoloAxisOff = 0.08f;
        private const float PartShare = 0.75f; // a glass or reticle part is smaller than this share of the whole sight
        private const float HoloReach = 0.6f, HoloAngle = 35f, HoloDistance = 10f, HoloSize = 3f;
        private const int StencilBit = 128;         // a bit of its own (outlines or decals may use the low bits)
        // The lens late among the transparent queues: smoke or sparks beyond it never draw over the picture.
        private const int QueueLens = 3900, QueueMask = 3090;

        // The sight now
        private Holdable held;
        private Weapon gun;
        private WeaponAttachmentVisual sight;
        private Kind kind;
        private float magnification = 1f;
        private MeshRenderer cap;
        // The holo window: the cap, else a part of the sight named like a glass (the game's holo and reflex sights have
        // no cap, no reticle and no scope data: their look is in their own meshes).
        private Renderer glass;
        private string glassFrom = "none";
        // Matched against the part's own GameObject name only (never materials: "RedDotGlass", "SightRedReticle" and a
        // housing called "RedDot" would all match). The game's Holographic Sight: RedDot (housing), RedDot/Glass,
        // RedDot/Reticle; its Reflex Sight: OKP7/RecticleCover/Glass and .../Glass/Reticle (scope dump, 15 December).
        private static readonly string[] GlassWords = { "glass", "lens" };
        private static readonly string[] ReticleWords = { "reticle", "reticule", "recticle", "crosshair" };
        private static readonly string[] HousingWords = { "cover", "mount", "housing", "body", "frame", "base" }; // "RecticleCover"
        private readonly HashSet<int> skippedSights = new HashSet<int>();
        private Vector3 capExtents;
        private bool capTouched;
        private readonly List<Renderer> gameReticle = new List<Renderer>();
        private readonly List<Renderer> reticleHidden = new List<Renderer>();
        private readonly List<WeaponAttachmentVisual> scan = new List<WeaponAttachmentVisual>();
        private float nextScan;
        private bool scanFailed;
        private string sightName = "", lastRelease = "none yet";

        // The magnified view
        private GameObject root;
        private Transform lens;
        private MeshRenderer lensR, crossR;
        private Material lensMat, crossMat;
        private RenderTexture rt;
        private UniversalAdditionalCameraData camData;
        private bool near, lookedThrough, freshLook, onTop, fullLogged;
        private int looks, renderedFrames, renderFrame = -1;
        private float eyeDist = 0.1f, fovNow, lensRadius, lastDist, lastAngle;
        private float grow, shownDeg, maxShownDeg;
        private int stepFrame = -1, wallFrame = -1, sightEye; // sightEye: -1 left, 1 right, 0 not chosen yet
        private bool wallNow, wallLogged;
        private Vector3 lensCentre;
        private float eyesApart = -1f;   // the headset's eye views apart (m), or -1: the 3.2 cm fallback (for the logs)
        private float lastWall = -10f;   // when a wall was last between the head and the lens (unscaled)
        private Vector3 faceDir;         // the disc's facing, toward the sighting eye (smoothed)
        private string EyesText => eyesApart > 0f ? $"the headset's views, {eyesApart * 100f:0.0} cm apart" : "3.2 cm each side of the head";
        private MeshRenderer depthR;     // the picture's depth, written once it is drawn over the scope
        private static Material depthMat;
        // The closest the head came to the gate without opening it (by its share of the gate), for tuning from a log.
        private float missScore = float.MaxValue, missDist, missAngle;
        private float[] cullDistances;
        private float fogStartSeen = float.NaN, fogEndSeen = float.NaN;

        // The holo reticle
        private GameObject maskGo, clearGo;
        private Transform holo;
        private MeshRenderer holoR;
        private Material maskMat, clearMat, holoMat;
        private bool holoShown, holoClipped, suspended;
        private Color tint = new Color(1f, 0.27f, 0.16f, 1f);
        private string tintFrom = "default";

        // Dev settings (commands only)
        internal static bool GameReticle;   // "scope reticle game": the game's reticle texture instead of the plain one
        internal static float HoloCapAlpha; // "scope capalpha <0-1>": the holo glass's _Alpha (the game's aimed look: 0)
        internal static bool Shadows;       // "scope shadows on": the scope camera draws shadows (off: cheaper)
        private static float eyeTest = -1f; // "scope eye <cm>": test runs move the fake gun so the lens sits there
        private static WeaponSO pendingGun;
        private static ItemDefinition pendingSight;
        private static float pendingUntil;

        private static Mesh vignetteDisc, plainDisc, quad;
        private static Texture2D crosshairTex, ringDotTex;
        private static readonly int FogStartId = Shader.PropertyToID("_FogStart"), FogEndId = Shader.PropertyToID("_FogEnd");
        private static readonly FieldInfo RendererIndexField = typeof(UniversalAdditionalCameraData).GetField("m_RendererIndex", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private void Awake()
        {
            Instance = this;
            SceneManager.activeSceneChanged += SceneChanged;
            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
            Dev.DevCommands.Register("scope", Command);
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= SceneChanged;
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.endCameraRendering -= EndCamera;
            Release("the mod closed");
            if (root != null) Destroy(root);
        }

        public static void Patch(Harmony h)
        {
            var m = AccessTools.Method(typeof(WeaponAttachmentVisual), nameof(WeaponAttachmentVisual.SetScopeState));
            if (m != null) h.Patch(m, postfix: new HarmonyMethod(typeof(Scopes), nameof(AfterScopeState)));
            else Plugin.Log.LogWarning("WeaponAttachmentVisual.SetScopeState not found: holo sights keep the game's opaque glass.");
            // Each sight with a zoom sets the fog for every camera from its scopeState (pinned at 0 in VR) as the camera
            // starts: for the scope's camera it would undo the scoped fog, whatever the order of the handlers. After it,
            // the scope's camera gets the scoped fog; other cameras keep what the game set (and its OnEndCamera restores).
            var b = AccessTools.Method(typeof(WeaponAttachmentVisual), "OnBeginCamera");
            if (b != null) h.Patch(b, postfix: new HarmonyMethod(typeof(Scopes), nameof(AfterSightBeginCamera)));
            else Plugin.Log.LogWarning("WeaponAttachmentVisual.OnBeginCamera not found: the scope's view may keep the normal fog.");
        }

        private static void AfterSightBeginCamera(Camera cam)
        {
            if (Instance != null && cam != null && cam == Camera) Instance.ScopedFog();
        }

        // The game set the cap's _Alpha (aiming in or out; VR keeps it at 1): the bound sight's glass keeps the mod's.
        private static void AfterScopeState(WeaponAttachmentVisual __instance)
        {
            if (!VR.XRBoot.Active || Instance == null || __instance == null || __instance != Instance.sight) return;
            Instance.capTouched = false;
            Instance.ApplyCap();
        }

        private void SceneChanged(Scene a, Scene b) => Release("scene change");

        // ---- Finding the held gun's sight

        private void Update()
        {
            if (!VR.XRBoot.Active) return;
            Holdable now = HandRig.Held;
            if (!ReferenceEquals(now, held))
            {
                if (Bound) Release(now == null ? "the gun went" : "another item in hand");
                held = now;
                nextScan = 0f;
            }
            if (pendingSight != null) TryPendingAttach();
            if (Bound && (!sight || !sight.gameObject.activeInHierarchy)) { Release("the sight came off the gun"); nextScan = 0f; }
            if (!Bound && Time.unscaledTime >= nextScan)
            {
                // Scan reads the game's sight parts: a game update that renames one (1.1 did) makes it fail to load before
                // it sets nextScan. Caught here, logged once, and retried slowly instead of every frame.
                try { Scan(); }
                catch (Exception e)
                {
                    nextScan = Time.unscaledTime + 5f;
                    if (!scanFailed) { scanFailed = true; Plugin.Log.LogError("[scope] cannot read the gun's sights: " + e); }
                }
            }
            if (eyeTest > 0f && Bound && sight) EyeTest();
        }

        private void LateUpdate() => Place();

        // Bound to a sight (the reference kept, even once Unity destroyed it, so that it is let go cleanly).
        private bool Bound => !ReferenceEquals(sight, null);

        // The player's gun in hand, shown, outside a loading screen (that hides the world from the headset).
        private bool Usable() => VRConfig.Scopes.Value && HandRig.HoldsGun && !HandRig.IsDual && gun != null && UI.VRUI.WorldHiddenCamera == null &&
                                 !VR.ComfortPatches.GameHidesHeld(StaticInstance<GameManager>.Instance?.PlayerScript?.equipmentManager);

        private void Scan()
        {
            nextScan = Time.unscaledTime + 1f;
            gun = held as Weapon;
            if (gun == null || !Usable()) return;
            gun.GetComponentsInChildren(true, scan);
            WeaponAttachmentVisual best = null;
            foreach (var v in scan)
            {
                if (v == null || v.attachmentSlot != WeaponAttachmentSlot.Sight || !v.gameObject.activeInHierarchy) continue;
                if (skippedSights.Contains(v.GetInstanceID())) continue;
                if (v.scopeCap == null && v.scopeReticle == null && FindGlass(v, null, null) == null)
                {
                    // No cap, no reticle, no glass: nothing to look through (logged once per sight).
                    if (skippedSights.Add(v.GetInstanceID()))
                        Plugin.Log.LogInfo($"[scope] {(v.attachmentDefinition != null ? v.attachmentDefinition.displayName : v.name)} on {gun.name}: no cap, reticle or glass part: left as it is.");
                    continue;
                }
                if (best == null || (v.primaryScope && !best.primaryScope)) best = v;
            }
            scan.Clear();
            if (best != null) Bind(best);
        }

        internal static Kind Classify(WeaponAttachmentVisual v, out float mag)
        {
            mag = 1f;
            if (v == null) return Kind.None;
            float f = v.worldADSFOV;
            if (f > 0.5f && f < 170f) mag = Mathf.Tan(RefFov * 0.5f * Mathf.Deg2Rad) / Mathf.Tan(f * 0.5f * Mathf.Deg2Rad);
            return mag >= MinMagnified ? Kind.Magnified : Kind.Holo;
        }

        private void Bind(WeaponAttachmentVisual v)
        {
            sight = v;
            kind = Classify(v, out magnification);
            sightName = v.attachmentDefinition != null ? v.attachmentDefinition.displayName : v.name;
            cap = v.scopeCap;
            var mf = cap != null ? cap.GetComponent<MeshFilter>() : null;
            capExtents = mf != null && mf.sharedMesh != null ? mf.sharedMesh.bounds.extents : Vector3.zero;
            gameReticle.Clear();
            if (v.scopeReticle != null) v.scopeReticle.GetComponentsInChildren(true, gameReticle);
            var partLog = new StringBuilder();
            glass = cap;
            glassFrom = cap != null ? "the cap " + cap.name : "none";
            if (cap == null)
            {
                glass = FindGlass(v, v.scopeReticle == null ? gameReticle : null, partLog);
                if (glass != null) glassFrom = glass.name;
            }
            if (partLog.Length > 0) Plugin.Log.LogInfo($"[scope] {sightName} parts:{partLog}");
            ReadTint();
            near = lookedThrough = holoShown = suspended = fullLogged = wallLogged = false;
            sightEye = 0;
            lastWall = -10f;
            looks = renderedFrames = 0;
            grow = shownDeg = maxShownDeg = 0f;
            missScore = float.MaxValue;
            capTouched = false;
            EnsureRoot();
            if (kind == Kind.Magnified) BindMagnified();
            else BindHolo();
            ApplyCap();
            Plugin.Log.LogInfo($"[scope] {sightName} on {gun.name}: " +
                               (kind == Kind.Magnified ? $"magnified {magnification:0.0}x (worldADSFOV {v.worldADSFOV:0.#} against {RefFov}), lens view {rt.width}x{rt.height}, " +
                                                         $"picture {ViewSize():0.#} deg at the eye; on under {NearOn * 100f:0} cm and {AngleOn:0} deg (off past {NearOff * 100f:0} cm / {AngleOff:0} deg), full size under {AngleFull:0} deg"
                                                       : $"holo/reflex (worldADSFOV {v.worldADSFOV:0.#}, {magnification:0.00}x), reticle at infinity {(holoClipped ? "clipped to the glass" : "NOT clipped (no glass mesh): shown with the head on the sight's line")}, glass {glassFrom}") +
                               $"; lens radius {LensRadius() * 100f:0.0} cm ({(capExtents != Vector3.zero ? "the cap's mesh" : "the scope radius")}), cap {(cap != null ? cap.name : "none")}, " +
                               $"game reticle {gameReticle.Count} renderer(s), tint {tintFrom}.");
        }

        /// <summary>Lets go of the sight: the game's cap and reticle as they were, no camera, no texture.</summary>
        private void Release(string why)
        {
            if (!Bound && kind == Kind.None && Camera == null && rt == null) return;
            if (Bound || kind != Kind.None)
                Plugin.Log.LogInfo($"[scope] released {sightName} ({why}): looked through {looks} time(s), {renderedFrames} frame(s) rendered" +
                                   (kind == Kind.Magnified ? $", picture up to {maxShownDeg:0.0} deg{MissText()}." : "."));
            SetOnTop(false);
            lastRelease = why;
            if (cap != null && capTouched) { cap.material.SetFloat("_Alpha", 1f); }
            capTouched = false;
            HideGameReticle(false);
            if (maskGo != null) Destroy(maskGo);
            if (clearGo != null) Destroy(clearGo);
            maskGo = clearGo = null;
            if (lens != null) lens.gameObject.SetActive(false);
            if (holo != null) holo.gameObject.SetActive(false);
            if (Camera != null) Destroy(Camera.gameObject);
            Camera = null; camData = null;
            if (rt != null) { rt.Release(); Destroy(rt); rt = null; }
            sight = null; cap = null; glass = null; glassFrom = "none"; kind = Kind.None; near = holoShown = suspended = false;
            gameReticle.Clear();
            cullDistances = null;
            nextScan = Time.unscaledTime + 0.25f;
        }

        // ---- Placing (LateUpdate, and again right before rendering once the head and the gun have their final pose)

        public void Place()
        {
            if (!VR.XRBoot.Active || !Bound) return;
            if (!sight || !gun || !ReferenceEquals(HandRig.Held, gun)) { Release("the gun went"); return; }
            if (!VRConfig.Scopes.Value) { Release("Scopes turned off"); return; }
            // Still this gun, but not in a tracked hand, hidden by the game or behind a loading screen: off for now.
            if (!Usable()) { SetNear(false); ShowHolo(false); Suspend(true); return; }
            Suspend(false);
            Vector3 fwd = HandRig.VisibleForward(gun), up = HandRig.VisibleUp(gun);
            if (fwd.sqrMagnitude < 1e-6f) return;
            Vector3 head = VR.HeadRig.HeadWorldPosition;
            Vector3 c = LensCenter(fwd);
            Vector3 to = c - head;
            lastDist = to.magnitude;
            lastAngle = Vector3.Angle(fwd, to);
            if (kind == Kind.Holo || near) HideGameReticle(true);
            bool visible = CapVisible() && VR.HeadRig.HasPose;
            if (kind == Kind.Magnified) PlaceMagnified(c, fwd, up, head, visible);
            else
            {
                // Clipped to the glass, the stencil decides per eye; without a glass, only with the head on the sight's
                // line (a few cm), as if it were looked through.
                bool through = holoClipped ? lastAngle < HoloAngle : Vector3.Cross(head - c, fwd).magnitude < (holoShown ? HoloAxisOff : HoloAxisOn);
                PlaceHolo(fwd, up, head, visible && Vector3.Dot(to, fwd) > 0f && lastDist < HoloReach && through);
            }
        }

        // The glass and (without scopeReticle) the reticle parts by their names or their materials' names.
        // The glass (a mesh named like one) and, into reticles if given, the reticle parts, by their GameObject names;
        // a part as big as most of the sight (its housing) is never either. Each part taken or refused goes to log.
        private static Renderer FindGlass(WeaponAttachmentVisual v, List<Renderer> reticles, StringBuilder log)
        {
            var parts = v.GetComponentsInChildren<Renderer>(true);
            Bounds all = default;
            bool any = false;
            foreach (var r in parts)
            {
                if (r == null) continue;
                if (!any) { all = r.bounds; any = true; } else all.Encapsulate(r.bounds);
            }
            float whole = any ? all.size.magnitude : 0f;
            Renderer glass = null;
            foreach (var r in parts)
            {
                if (r == null) continue;
                string n = r.gameObject.name.ToLowerInvariant();
                if (HousingWords.Any(n.Contains)) continue;
                bool isReticle = ReticleWords.Any(n.Contains), isGlass = !isReticle && GlassWords.Any(n.Contains);
                if (!isReticle && !isGlass) continue;
                float size = r.bounds.size.magnitude;
                bool small = whole > 0f && size < whole * PartShare;
                string what = $" {r.gameObject.name} ({size * 100f:0.0} cm across, the sight {whole * 100f:0.0} cm)";
                if (!small) { log?.Append(what + ": too big for a " + (isReticle ? "reticle" : "glass") + ", left alone;"); continue; }
                if (isReticle)
                {
                    if (reticles == null) continue;
                    if (!reticles.Contains(r)) reticles.Add(r);
                    log?.Append(what + ": the game's reticle, hidden;");
                }
                else if (glass == null && r is MeshRenderer && r.GetComponent<MeshFilter>() is MeshFilter mf && mf.sharedMesh != null)
                {
                    glass = r;
                    log?.Append(what + ": the glass;");
                }
            }
            return glass;
        }

        private Vector3 LensCenter(Vector3 fwd)
        {
            if (cap != null) return cap.bounds.center;
            if (glass != null) return glass.bounds.center;
            if (sight.scopeStart != null && sight.scopeEnd != null)
            {
                Vector3 a = sight.scopeStart.position, b = sight.scopeEnd.position;
                return Vector3.Dot(a, fwd) < Vector3.Dot(b, fwd) ? a : b; // the rear end, toward the eye
            }
            return sight.scopeReticle != null ? sight.scopeReticle.position : sight.transform.position;
        }

        private float LensRadius()
        {
            if (cap != null && capExtents != Vector3.zero)
            {
                Vector3 s = cap.transform.lossyScale;
                float x = Mathf.Abs(capExtents.x * s.x), y = Mathf.Abs(capExtents.y * s.y), z = Mathf.Abs(capExtents.z * s.z);
                // A disc: two large extents and a thin one; the smaller of the two large ones is its radius.
                float big = Mathf.Max(x, Mathf.Max(y, z)), small = Mathf.Min(x, Mathf.Min(y, z));
                float mid = x + y + z - big - small;
                if (mid > 0.003f) return Mathf.Clamp(mid, 0.004f, 0.06f);
            }
            float r = sight.scopeRadius * (sight.scopeRoot != null ? Mathf.Abs(sight.scopeRoot.lossyScale.x) : 1f);
            return r > 0.003f ? Mathf.Clamp(r, 0.004f, 0.06f) : 0.015f;
        }

        private bool CapVisible()
        {
            if (cap == null && glass != null) return glass.enabled && glass.gameObject.activeInHierarchy && !HandRig.Hidden.Contains(glass);
            if (cap == null) return sight.gameObject.activeInHierarchy;
            return cap.enabled && cap.gameObject.activeInHierarchy && !cap.forceRenderingOff && !HandRig.Hidden.Contains(cap);
        }

        // The cap's _Alpha: clear on a holo sight (the game's aimed look), clear behind the lens while it shows the
        // picture, otherwise the game's own (1, set by the game itself; only put back if the mod changed it).
        private void ApplyCap()
        {
            if (cap == null) return;
            float want = kind == Kind.Holo ? (suspended ? -1f : HoloCapAlpha) : kind == Kind.Magnified && near ? 0f : -1f;
            if (want < 0f)
            {
                if (capTouched) { cap.material.SetFloat("_Alpha", 1f); capTouched = false; }
                return;
            }
            if (!cap.material.HasFloat("_Alpha")) return;
            cap.material.SetFloat("_Alpha", want);
            capTouched = true;
        }

        // ---- The magnified view

        private void BindMagnified()
        {
            int res = Mathf.Clamp(VRConfig.ScopeResolution.Value, 128, 2048);
            // Mipmapped: the picture is shown smaller than the texture (about 250 headset pixels across at 14 deg, a few
            // dozen while it grows from the lens), and plain bilinear would shimmer.
            rt = new RenderTexture(res, res, 24, RenderTextureFormat.Default)
            {
                name = "SulfurVR Scope View", antiAliasing = 1, useMipMap = true, autoGenerateMips = true,
                filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp
            };
            rt.Create();
            var go = new GameObject("SulfurVR Scope Camera");
            go.transform.SetParent(root.transform, false);
            Camera = go.AddComponent<Camera>();
            Camera.enabled = false;
            Camera.stereoTargetEye = StereoTargetEyeMask.None;
            Camera.targetTexture = rt;
            Camera.aspect = 1f;
            Camera.nearClipPlane = 0.05f;
            Camera.allowMSAA = false;
            Camera.useOcclusionCulling = false;
            camData = go.AddComponent<UniversalAdditionalCameraData>();
            camData.allowXRRendering = false;
            camData.antialiasing = AntialiasingMode.None;
            XRDevice.DisableAutoXRCameraTracking(Camera, true);
            SyncCamera();
            lensMat.mainTexture = rt;
            crossMat.mainTexture = ReticleTexture(true);
            // The plain crosshair is white, drawn near-black; the game's own texture keeps its colours.
            crossMat.color = UsesGameTexture() ? Color.white : new Color(0.04f, 0.035f, 0.03f, 1f);
        }

        // The headset camera's pipeline settings (renderer, post-processing, volumes, sky), its mask without the hands,
        // the held items and the UI.
        private void SyncCamera()
        {
            Camera src = VR.HeadRig.RenderCamera;
            if (Camera == null || src == null || src == Camera) return;
            Camera.clearFlags = src.clearFlags;
            Camera.backgroundColor = src.backgroundColor;
            Camera.allowHDR = src.allowHDR;
            Camera.depth = src.depth - 5f; // drawn before the headset's eyes: the lens shows this frame's picture
            Camera.cullingMask = Mask(src);
            Camera.farClipPlane = src.farClipPlane;
            var srcData = src.GetComponent<UniversalAdditionalCameraData>();
            if (srcData != null && camData != null)
            {
                camData.renderPostProcessing = srcData.renderPostProcessing;
                camData.volumeLayerMask = srcData.volumeLayerMask;
                camData.volumeTrigger = srcData.volumeTrigger != null ? srcData.volumeTrigger : src.transform;
                if (RendererIndexField != null)
                {
                    try { camData.SetRenderer((int)RendererIndexField.GetValue(srcData)); }
                    catch (Exception) { }
                }
            }
            if (camData != null) camData.renderShadows = Shadows;
            // The game's own culling while scoped (CameraLayerClipping): every layer out to the pushed-back fog; the
            // layers the headset never culls by distance (0) stay so.
            cullDistances = src.layerCullDistances;
            fogStartSeen = fogEndSeen = float.NaN;
        }

        private static int excludedLayers = -1;

        private static int Mask(Camera src)
        {
            if (excludedLayers < 0)
            {
                excludedLayers = 0;
                foreach (string n in new[] { "Weapons", "Hands", "Player", "UI" })
                {
                    int l = LayerMask.NameToLayer(n);
                    if (l >= 0) excludedLayers |= 1 << l;
                }
            }
            return src.cullingMask & ~excludedLayers & ~(1 << UI.VRUI.PanelLayer);
        }

        private void UpdateCulling()
        {
            float s = RenderSettings.fogStartDistance, e = RenderSettings.fogEndDistance;
            if (cullDistances == null || (s == fogStartSeen && e == fogEndSeen)) return;
            fogStartSeen = s; fogEndSeen = e;
            float a = Mathf.Max(s, 0f), b = Mathf.Max(e, 25f);
            float d = Mathf.Max(b + a * 2f, sight.ExtendedFogDistance(b) + sight.ExtendedFogDistance(a) * 2f);
            for (int i = 0; i < cullDistances.Length; i++) if (cullDistances[i] != 0f) cullDistances[i] = d;
            Camera.layerCullDistances = cullDistances;
            if (Camera.farClipPlane < d) Camera.farClipPlane = d;
        }

        private void PlaceMagnified(Vector3 c, Vector3 fwd, Vector3 up, Vector3 head, bool visible)
        {
            // Measured from the sighting eye (the one nearer the scope's axis), not the head's centre: with a cheek weld
            // at 8-10 cm the centre is some 20 deg off the axis while that eye looks straight down it.
            Vector3 eye = SightingEye(c, fwd, head);
            Vector3 toLens = c - eye;
            lastDist = toLens.magnitude;
            lastAngle = Vector3.Angle(fwd, toLens);
            lensCentre = c;
            bool ahead = visible && Vector3.Dot(toLens, fwd) > 0f;
            // Not under a menu (the pause, the inventory, a dialog): its panel is depth-tested and the picture's depth
            // would cut a hole in it; the camera's cost is saved too.
            bool want = ahead && !UI.VRUI.MenuOpen && (near ? lastDist < NearOff && lastAngle < AngleOff : lastDist < NearOn && lastAngle < AngleOn);
            // A wall or door between the head and the lens (the gun pushed through it, GunWall lets it go 70 cm in): no
            // picture of the room behind it, until the line has been clear for 0.15 s (a line grazing a door frame
            // would flash the picture on and off).
            bool walled = want && WallHeld();
            if (walled && !wallLogged)
            {
                wallLogged = true;
                Plugin.Log.LogInfo($"[scope] the {sightName}'s lens is behind a wall from the head: no picture until it comes back.");
            }
            SetNear(want && !walled);
            if (!near)
            {
                if (ahead && !walled && !UI.VRUI.MenuOpen && looks == 0) NoteMiss();
                return;
            }
            Quaternion rot = Quaternion.LookRotation(fwd, up);
            lensRadius = LensRadius();
            // Smoothed once a frame (Place runs in LateUpdate and again before rendering; head tremor never pumps the zoom
            // or the size); a new look starts from the lens's own size.
            if (freshLook)
            {
                eyeDist = Mathf.Clamp(lastDist, 0.03f, 0.7f);
                grow = 0f;
                faceDir = toLens.sqrMagnitude > 1e-6f ? toLens.normalized : fwd;
                freshLook = false;
                stepFrame = Time.frameCount;
            }
            else if (stepFrame != Time.frameCount)
            {
                stepFrame = Time.frameCount;
                float dt = Mathf.Max(Time.unscaledDeltaTime, 0.001f);
                eyeDist = Mathf.Lerp(eyeDist, Mathf.Clamp(lastDist, 0.03f, 0.7f), 1f - Mathf.Exp(-dt / 0.1f));
                grow = Mathf.Lerp(grow, GrowTarget(), 1f - Mathf.Exp(-dt / GrowTime));
                // The facing follows the sighting eye smoothly (a switch of eye never turns the disc in one frame).
                if (toLens.sqrMagnitude > 1e-6f) faceDir = Vector3.Slerp(faceDir, toLens.normalized, 1f - Mathf.Exp(-dt / 0.08f));
            }
            // The angle shown at the eye: from the lens's own to the setting's (never smaller than the lens).
            float lensHalf = Mathf.Atan(lensRadius / eyeDist);
            float half = Mathf.Lerp(lensHalf, Mathf.Max(lensHalf, ViewSize() * 0.5f * Mathf.Deg2Rad), grow);
            float shownRadius = eyeDist * Mathf.Tan(half);
            shownDeg = 2f * half * Mathf.Rad2Deg;
            if (shownDeg > maxShownDeg) maxShownDeg = shownDeg;
            // On the lens, turning from the scope's axis to face the sighting eye as it grows (round at any head angle).
            Quaternion face = faceDir.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(faceDir, up) : rot;
            lens.SetPositionAndRotation(c - fwd * 0.002f, Quaternion.Slerp(rot, face, grow));
            lens.localScale = new Vector3(shownRadius, shownRadius, shownRadius);
            SetOnTop(onTop ? grow > OnTopOff : grow > OnTopOn);
            // The game's magnification at any size and eye distance: the angle shown over the zoom.
            fovNow = Mathf.Clamp(2f * Mathf.Atan(Mathf.Tan(half) / Mathf.Max(magnification, 1f)) * Mathf.Rad2Deg, 0.5f, 60f);
            Camera.transform.SetPositionAndRotation(c, rot);
            Camera.fieldOfView = fovNow;
            Camera src = VR.HeadRig.RenderCamera;
            if (src != null) Camera.cullingMask = Mask(src);
            UpdateCulling();
            if (!lookedThrough)
            {
                lookedThrough = true;
                Plugin.Log.LogInfo($"[scope] looking through the {sightName}: lens {lastDist * 100f:0.0} cm from the {EyeName} eye, {lastAngle:0.0} deg off its axis, " +
                                   $"radius {lensRadius * 100f:0.0} cm ({2f * lensHalf * Mathf.Rad2Deg:0.0} deg at the eye); picture growing to {ViewSize():0.#} deg " +
                                   $"({GrowTarget() * 100f:0}% at this distance and angle); camera into {rt.width}x{rt.height}, mask {Camera.cullingMask:X}; eyes {EyesText}.");
            }
            if (!fullLogged && grow > 0.95f)
            {
                fullLogged = true;
                Plugin.Log.LogInfo($"[scope] the {sightName}'s picture at full size: {shownDeg:0.0} deg across (radius {shownRadius * 100f:0.0} cm at {lastDist * 100f:0.0} cm from the {EyeName} eye, " +
                                   $"{lastAngle:0.0} deg off the axis), camera {fovNow:0.00} deg for {magnification:0.0}x; {Density()}.");
            }
        }

        // ---- The sighting eye

        private string EyeName => sightEye < 0 ? "left" : "right";

        // Each eye's position: the headset camera's stereo views when they look like eyes (3 to 10 cm apart, beside the
        // head), else 3.2 cm each side of the head's centre (world scale applied).
        private void Eyes(Vector3 head, out Vector3 left, out Vector3 right)
        {
            Camera cam = VR.HeadRig.RenderCamera;
            Vector3 side = VR.HeadRig.HeadWorldRotation * Vector3.right;
            if (cam != null && cam.stereoEnabled)
            {
                try
                {
                    left = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse.GetColumn(3);
                    right = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Right).inverse.GetColumn(3);
                    float apart = Vector3.Distance(left, right);
                    if (apart > 0.03f && apart < 0.1f && Vector3.Distance((left + right) * 0.5f, head) < 0.05f && Vector3.Dot(right - left, side) > 0f)
                    {
                        eyesApart = apart;
                        return;
                    }
                }
                catch (Exception) { }
            }
            Vector3 half = side * (0.032f / Mathf.Max(0.1f, VRConfig.WorldScale.Value));
            left = head - half; right = head + half;
            eyesApart = -1f;
        }

        // The eye nearer the scope's axis; the other only once it is 2 deg nearer (no flip-flop with the head centred).
        private Vector3 SightingEye(Vector3 c, Vector3 fwd, Vector3 head)
        {
            Eyes(head, out Vector3 l, out Vector3 r);
            float al = Vector3.Angle(fwd, c - l), ar = Vector3.Angle(fwd, c - r);
            if (sightEye == 0) sightEye = ar <= al ? 1 : -1;
            else if (sightEye > 0 && al < ar - 2f) sightEye = -1;
            else if (sightEye < 0 && ar < al - 2f) sightEye = 1;
            return sightEye > 0 ? r : l;
        }

        // Anything that stops a bullet between the head and the lens (GunWall's own test, once a frame), or did less than
        // 0.15 s ago.
        private bool WallHeld()
        {
            if (wallFrame != Time.frameCount)
            {
                wallFrame = Time.frameCount;
                wallNow = GunWall.Hides(gun, lensCentre);
                if (wallNow) lastWall = Time.unscaledTime;
            }
            return Time.unscaledTime - lastWall < 0.15f;
        }

        /// <summary>The magnified picture is shown grown, over the scope (what is behind it in its circle is hidden).</summary>
        public static bool PictureShown => Instance != null && Instance.near && Instance.onTop && Instance.kind == Kind.Magnified;

        /// <summary>This point is behind the grown picture for either eye (the aim dot, the grip glint: drawn on top,
        /// they would show over it).</summary>
        public static bool Covers(Vector3 point)
        {
            if (!PictureShown) return false;
            var s = Instance;
            s.Eyes(VR.HeadRig.HeadWorldPosition, out Vector3 l, out Vector3 r);
            return s.CoversFrom(l, point) || s.CoversFrom(r, point);
        }

        // From this eye: farther than the picture and inside its circle as that eye sees it (plus half a degree).
        private bool CoversFrom(Vector3 eye, Vector3 point)
        {
            Vector3 toLens = lensCentre - eye, toPoint = point - eye;
            float d = toLens.magnitude;
            if (d < 0.01f || toPoint.sqrMagnitude <= d * d) return false; // nearer than the picture: in front of it
            float half = Mathf.Atan(Mathf.Abs(lens.localScale.x) / d) * Mathf.Rad2Deg;
            return Vector3.Angle(toLens, toPoint) < half + 0.5f;
        }

        private static float ViewSize() => Mathf.Clamp(VRConfig.ScopeViewSize.Value, 4f, 20f);

        // How big the picture wants to be (0: the lens's size, 1: the setting's): full with the head well behind the lens,
        // back to the lens toward the gate's edges (the angle from AngleFull to AngleOff, the distance from NearOn to NearOff).
        private float GrowTarget()
        {
            float a = Mathf.InverseLerp(AngleOff, AngleFull, lastAngle);
            float d = Mathf.InverseLerp(NearOff, NearOn, lastDist);
            return Mathf.SmoothStep(0f, 1f, Mathf.Min(a, d));
        }

        // Texture pixels per degree of the picture against the headset's (its eye texture over its vertical field).
        private string Density()
        {
            float tex = rt != null && shownDeg > 0.1f ? rt.width / shownDeg : 0f;
            Camera src = VR.HeadRig.RenderCamera;
            float eye = XRSettings.eyeTextureHeight > 0 && src != null && src.fieldOfView > 1f ? XRSettings.eyeTextureHeight / src.fieldOfView : 0f;
            return $"texture {rt?.width ?? 0} px: {tex:0} px per degree, the headset's eye about {eye:0}";
        }

        // The picture over the scope's own meshes once it is bigger than the lens (depth test off), inside it before.
        private void SetOnTop(bool on)
        {
            if (on == onTop || lensMat == null) return;
            onTop = on;
            int z = (int)(on ? CompareFunction.Always : CompareFunction.LessEqual);
            lensMat.SetInt("unity_GUIZTestMode", z);
            crossMat.SetInt("unity_GUIZTestMode", z);
            if (depthR != null) depthR.enabled = on;
        }

        // Depth only (colour kept: blend zero, one), over whatever is there (the picture is), both faces.
        private static Material DepthMaterial()
        {
            if (depthMat != null) return depthMat;
            var sh = Shader.Find("Hidden/Internal-Colored");
            if (sh == null)
            {
                Plugin.Log.LogWarning("[scope] shader Hidden/Internal-Colored not found: the scope's picture writes no depth (the weapon card or bracer may show over it).");
                return null;
            }
            depthMat = new Material(sh) { name = "SulfurVR Scope Depth", renderQueue = QueueLens + 2 };
            depthMat.hideFlags = HideFlags.DontUnloadUnusedAsset;
            depthMat.SetInt("_SrcBlend", (int)BlendMode.Zero);
            depthMat.SetInt("_DstBlend", (int)BlendMode.One);
            depthMat.SetInt("_ZWrite", 1);
            depthMat.SetInt("_ZTest", (int)CompareFunction.Always);
            depthMat.SetInt("_Cull", (int)CullMode.Off);
            depthMat.SetColor("_Color", new Color(0f, 0f, 0f, 0f));
            return depthMat;
        }

        // Never looked through yet, the lens ahead of the head: the closest the head came to opening the gate (its share
        // of the gate's distance or angle, the larger), for the release log: a gate too strict for how the player holds.
        private void NoteMiss()
        {
            float score = Mathf.Max(lastDist / NearOn, lastAngle / AngleOn);
            if (score >= missScore || score > 2f) return;
            missScore = score; missDist = lastDist; missAngle = lastAngle;
        }

        private string MissText() => looks > 0 ? "" : missScore < float.MaxValue
            ? $"; never looked through, closest {missDist * 100f:0.0} cm at {missAngle:0.0} deg (on under {NearOn * 100f:0} cm and {AngleOn:0} deg)"
            : "; never looked through, never near";

        private void SetNear(bool on)
        {
            if (on == near && (Camera == null || Camera.enabled == on)) return;
            if (on && !near) { looks++; freshLook = true; }
            near = on;
            if (!on) { SetOnTop(false); grow = 0f; shownDeg = 0f; }
            if (Camera != null)
            {
                if (on) SyncCamera();
                Camera.enabled = on;
            }
            if (lens != null) lens.gameObject.SetActive(on && kind == Kind.Magnified);
            if (kind == Kind.Magnified) HideGameReticle(on); // the picture has its own crosshair
            ApplyCap();
        }

        private void BeginCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (cam == null || cam != Camera || sight == null) return;
            if (renderFrame != Time.frameCount) { renderFrame = Time.frameCount; renderedFrames++; }
            ScopedFog();
        }

        // The game's fog while scoped (WeaponAttachmentVisual.OnBeginCamera at scopeState 1), for this camera only. Set
        // here and again after the sight's own handler (AfterSightBeginCamera), whichever runs last.
        private void ScopedFog()
        {
            if (sight == null) return;
            float s = RenderSettings.fogStartDistance, e = RenderSettings.fogEndDistance;
            if (s <= 0f && e <= 1f) { Shader.SetGlobalFloat(FogStartId, 0f); Shader.SetGlobalFloat(FogEndId, 0f); }
            else { Shader.SetGlobalFloat(FogStartId, sight.ExtendedFogDistance(s)); Shader.SetGlobalFloat(FogEndId, sight.ExtendedFogDistance(e)); }
        }

        private void EndCamera(ScriptableRenderContext ctx, Camera cam)
        {
            if (cam == null || cam != Camera) return;
            Shader.SetGlobalFloat(FogStartId, RenderSettings.fogStartDistance);
            Shader.SetGlobalFloat(FogEndId, RenderSettings.fogEndDistance);
        }

        // ---- The holo / reflex reticle

        private void BindHolo()
        {
            holoMat.mainTexture = ReticleTexture(false);
            holoMat.color = UsesGameTexture() ? Color.white : tint;
            holoClipped = false;
            if (glass != null)
            {
                var mf = glass.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    maskGo = Child(glass.transform, "SulfurVR Holo Mask", mf.sharedMesh, maskMat);
                    clearGo = Child(glass.transform, "SulfurVR Holo Mask Clear", mf.sharedMesh, clearMat);
                    holoClipped = true;
                }
            }
            holoMat.SetFloat("_StencilComp", (float)(holoClipped ? CompareFunction.Equal : CompareFunction.Always));
            HideGameReticle(true);
        }

        private static GameObject Child(Transform parent, string name, Mesh mesh, Material mat)
        {
            var go = new GameObject(name) { layer = parent.gameObject.layer };
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            return go;
        }

        private void PlaceHolo(Vector3 fwd, Vector3 up, Vector3 head, bool show)
        {
            ShowHolo(show);
            if (!show) return;
            Vector3 p = head + fwd * HoloDistance;
            holo.SetPositionAndRotation(p, Quaternion.LookRotation(p - head, up));
            float size = 2f * HoloDistance * Mathf.Tan(HoloSize * 0.5f * Mathf.Deg2Rad);
            holo.localScale = new Vector3(size, size, size);
            if (!lookedThrough)
            {
                lookedThrough = true;
                Plugin.Log.LogInfo($"[scope] looking through the {sightName}: glass {lastDist * 100f:0.0} cm from the head, {lastAngle:0.0} deg off its axis; " +
                                   $"reticle {HoloSize:0.#} deg at {HoloDistance:0} m on the shot line, {(holoClipped ? "seen through the glass only" : "not clipped")}.");
            }
        }

        // A holo sight on a gun not usable for now (dual wield, the hand untracked, hidden by the game, a loading screen):
        // the game's glass and reticle as at the hip until it is usable again.
        private void Suspend(bool on)
        {
            if (on == suspended) return;
            suspended = on;
            if (kind == Kind.Holo) HideGameReticle(!on);
            ApplyCap();
        }

        // The game's reticle renderers off while the mod draws its own (holo bound, or the scope's picture shown); only
        // those the mod turned off come back. Asked again every frame while hidden: the game may turn them back on.
        private void HideGameReticle(bool hide)
        {
            if (!hide)
            {
                foreach (var r in reticleHidden) if (r != null) r.forceRenderingOff = false;
                reticleHidden.Clear();
                return;
            }
            foreach (var r in gameReticle)
            {
                if (r == null || r.forceRenderingOff) continue;
                r.forceRenderingOff = true;
                if (!reticleHidden.Contains(r)) reticleHidden.Add(r);
            }
        }

        private void ShowHolo(bool on)
        {
            if (holo == null || on == holoShown) return;
            if (on) looks++;
            holoShown = on;
            holo.gameObject.SetActive(on);
        }

        // ---- Objects, meshes, textures

        private void EnsureRoot()
        {
            if (root != null) return;
            root = new GameObject("SulfurVR Scopes");
            DontDestroyOnLoad(root);
            int layer = LayerMask.NameToLayer("Weapons");
            if (layer < 0) layer = 0;
            BuildMeshes();

            lens = new GameObject("Lens") { layer = layer }.transform;
            lens.SetParent(root.transform, false);
            lensMat = UiMat("SulfurVR Scope Lens", null, QueueLens, CompareFunction.LessEqual);
            crossMat = UiMat("SulfurVR Scope Crosshair", null, QueueLens + 1, CompareFunction.LessEqual);
            lensR = Part(lens, "Picture", vignetteDisc, lensMat, layer, 0f);
            crossR = Part(lens, "Crosshair", plainDisc, crossMat, layer, -0.0005f);
            // Its depth, once it is drawn over the scope: see-through things farther than the picture and drawn after
            // it (the bracer's plates, the loot lines, the weapon card: higher sorting orders) stay behind it; nearer
            // ones still draw over it. Without the shader: none (warned), those may show over the picture.
            if (DepthMaterial() is Material dm)
            {
                depthR = Part(lens, "Depth", plainDisc, dm, layer, 0f);
                depthR.enabled = false;
            }
            lens.gameObject.SetActive(false);

            holo = new GameObject("Holo Reticle") { layer = layer }.transform;
            holo.SetParent(root.transform, false);
            holoMat = UiMat("SulfurVR Holo Reticle", null, QueueMask + 1, CompareFunction.Always);
            Stencil(holoMat, StencilBit, CompareFunction.Equal, StencilOp.Keep, false);
            holoR = Part(holo, "Quad", quad, holoMat, layer, 0f);
            holo.gameObject.SetActive(false);

            // The glass's own mesh writes the stencil bit where it is seen (depth-tested: a hand in front hides it), the
            // reticle draws only there, then the bit is cleared again for the rest of the frame.
            maskMat = UiMat("SulfurVR Holo Mask", Texture2D.whiteTexture, QueueMask, CompareFunction.LessEqual);
            Stencil(maskMat, StencilBit, CompareFunction.Always, StencilOp.Replace, true);
            clearMat = UiMat("SulfurVR Holo Mask Clear", Texture2D.whiteTexture, QueueMask + 2, CompareFunction.LessEqual);
            Stencil(clearMat, 0, CompareFunction.Always, StencilOp.Replace, true);
        }

        private static MeshRenderer Part(Transform parent, string name, Mesh mesh, Material mat, int layer, float z)
        {
            var go = new GameObject(name) { layer = layer };
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(0f, 0f, z);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            return r;
        }

        private static Material UiMat(string name, Texture tex, int queue, CompareFunction ztest)
        {
            var m = new Material(Shader.Find("UI/Default")) { name = name, renderQueue = queue };
            if (tex != null) m.mainTexture = tex;
            m.SetInt("unity_GUIZTestMode", (int)ztest);
            return m;
        }

        private static void Stencil(Material m, int refValue, CompareFunction comp, StencilOp op, bool noColor)
        {
            m.SetFloat("_Stencil", refValue);
            m.SetFloat("_StencilComp", (float)comp);
            m.SetFloat("_StencilOp", (float)op);
            m.SetFloat("_StencilReadMask", StencilBit);
            m.SetFloat("_StencilWriteMask", StencilBit);
            if (noColor) m.SetFloat("_ColorMask", 0f);
        }

        private static void BuildMeshes()
        {
            if (vignetteDisc != null) return;
            // Unit discs in the XY plane facing the eye (the UI shader draws both sides), UVs over the whole texture.
            // The picture's disc darkens toward its rim through its vertex colours: the ring a real eyepiece shows.
            vignetteDisc = Disc("SulfurVR Scope Disc", new[] { 0.7f, 0.88f, 1f }, new[] { 1f, 0.35f, 0f });
            plainDisc = Disc("SulfurVR Scope Disc Plain", new[] { 1f }, new[] { 1f });
            quad = new Mesh { name = "SulfurVR Holo Quad" };
            quad.vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f) };
            quad.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) };
            quad.colors = new[] { Color.white, Color.white, Color.white, Color.white };
            quad.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            quad.RecalculateBounds();
        }

        private static Mesh Disc(string name, float[] radii, float[] shades)
        {
            const int seg = 48;
            var v = new List<Vector3> { Vector3.zero };
            var uv = new List<Vector2> { new Vector2(0.5f, 0.5f) };
            var col = new List<Color> { Color.white };
            for (int r = 0; r < radii.Length; r++)
                for (int i = 0; i < seg; i++)
                {
                    float a = i * Mathf.PI * 2f / seg;
                    var p = new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * radii[r];
                    v.Add(p);
                    uv.Add(new Vector2(0.5f + 0.5f * p.x, 0.5f + 0.5f * p.y));
                    col.Add(new Color(shades[r], shades[r], shades[r], 1f));
                }
            var t = new List<int>();
            for (int i = 0; i < seg; i++) { t.Add(0); t.Add(1 + (i + 1) % seg); t.Add(1 + i); }
            for (int r = 1; r < radii.Length; r++)
            {
                int a0 = 1 + (r - 1) * seg, b0 = 1 + r * seg;
                for (int i = 0; i < seg; i++)
                {
                    int j = (i + 1) % seg;
                    t.Add(a0 + i); t.Add(a0 + j); t.Add(b0 + i);
                    t.Add(a0 + j); t.Add(b0 + j); t.Add(b0 + i);
                }
            }
            var m = new Mesh { name = name };
            m.SetVertices(v); m.SetUVs(0, uv); m.SetColors(col); m.SetTriangles(t, 0);
            m.RecalculateBounds();
            return m;
        }

        // The reticle: the game's own texture ("scope reticle game", if its reticle material has one), else a plain one
        // drawn here: a thin crosshair with heavier outer posts (scope), a ring and a dot (holo). White, tinted by the
        // material: near-black in a scope, the game reticle's colour (or a warm red) on a holo sight.
        private Texture ReticleTexture(bool scope)
        {
            if (GameReticle && GameReticleTexture(out Texture t, out _)) return t;
            return scope ? (crosshairTex ?? (crosshairTex = Draw("SulfurVR Scope Crosshair", Crosshair)))
                         : (ringDotTex ?? (ringDotTex = Draw("SulfurVR Holo Ring Dot", RingDot)));
        }

        private static float Crosshair(float x, float y)
        {
            const float px = 128f;
            float r = Mathf.Sqrt(x * x + y * y);
            if (r > 1f) return 0f;
            float thin = 0.6f, thick = 2.6f;
            float h = Mathf.Clamp01((Mathf.Abs(x) > 0.4f ? thick : thin) + 0.5f - Mathf.Abs(y) * px);
            float v = Mathf.Clamp01((Mathf.Abs(y) > 0.4f ? thick : thin) + 0.5f - Mathf.Abs(x) * px);
            return Mathf.Max(h, v);
        }

        private static float RingDot(float x, float y)
        {
            const float px = 128f;
            float r = Mathf.Sqrt(x * x + y * y);
            float ring = Mathf.Clamp01(3.2f + 0.5f - Mathf.Abs(r - 0.8f) * px);
            float dot = Mathf.Clamp01((0.09f - r) * px + 0.5f);
            return Mathf.Max(ring, dot);
        }

        private static Texture2D Draw(string name, Func<float, float, float> alpha)
        {
            const int n = 256;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, true) { name = name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float a = alpha((x + 0.5f) / n * 2f - 1f, (y + 0.5f) / n * 2f - 1f);
                    px[y * n + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            tex.SetPixels32(px);
            tex.Apply(true, true);
            return tex;
        }

        private bool UsesGameTexture() => GameReticle && GameReticleTexture(out _, out _);

        private bool GameReticleTexture(out Texture tex, out string from)
        {
            tex = null; from = null;
            foreach (var r in gameReticle)
            {
                var m = r != null ? r.sharedMaterial : null;
                if (m == null || m.shader == null) continue;
                var sh = m.shader;
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    if (sh.GetPropertyType(i) != ShaderPropertyType.Texture) continue;
                    var t = m.GetTexture(sh.GetPropertyNameId(i));
                    if (t == null) continue;
                    tex = t; from = $"{m.name}.{sh.GetPropertyName(i)}";
                    return true;
                }
            }
            return false;
        }

        private void ReadTint()
        {
            tint = new Color(1f, 0.27f, 0.16f, 1f);
            tintFrom = "default warm red";
            foreach (var r in gameReticle)
            {
                var m = r != null ? r.sharedMaterial : null;
                if (m == null) continue;
                foreach (string p in new[] { "_ReticleColor", "_Tint", "_EmissionColor", "_BaseColor", "_Color", "_TintColor" })
                {
                    if (!m.HasColor(p)) continue;
                    Color c = m.GetColor(p);
                    float hi = Mathf.Max(c.r, Mathf.Max(c.g, c.b)), lo = Mathf.Min(c.r, Mathf.Min(c.g, c.b));
                    if (hi < 0.05f || hi - lo < 0.15f) continue; // black, white or grey: not a reticle's colour
                    tint = new Color(c.r / hi, c.g / hi, c.b / hi, 1f);
                    tintFrom = $"{m.name}.{p}";
                    return;
                }
            }
        }

        // ---- Test runs

        // "scope eye <cm>": the fake gun moved so the lens sits that far in front of the weapon hand's eye, on its view line
        // (a cheek weld: that eye looks down the scope's axis).
        private void EyeTest()
        {
            if (!HandRig.FakeHands || !VR.HeadRig.HasPose) return;
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 fwd = HandRig.VisibleForward(gun);
            Eyes(VR.HeadRig.HeadWorldPosition, out Vector3 l, out Vector3 r);
            Vector3 want = (VRConfig.DominantHand.Value == WeaponHand.Left ? l : r) + yaw * Vector3.forward * eyeTest;
            Vector3 delta = want - LensCenter(fwd);
            HandRig.FakeWeaponMove += Quaternion.Inverse(yaw) * Vector3.ClampMagnitude(delta, 0.05f) * 0.5f;
        }

        private void TryPendingAttach()
        {
            if (Time.unscaledTime > pendingUntil)
            {
                Plugin.Log.LogWarning($"[scope] {pendingSight.displayName} not attached: the {pendingGun?.displayName} was never in hand.");
                pendingSight = null; pendingGun = null;
                return;
            }
            if (!(HandRig.Held is Weapon w) || w.weaponDefinition == null || pendingGun == null || !SameItem(w.weaponDefinition, pendingGun)) return;
            var def = pendingSight;
            pendingSight = null; pendingGun = null;
            Plugin.Log.LogInfo("[scope] " + Attach(w, def));
        }

        private static Dictionary<ItemId, string> idNames;

        /// <summary>An item id as its ItemIds field name (ItemId has no name of its own).</summary>
        internal static string IdName(ItemId id)
        {
            if (idNames == null)
            {
                idNames = new Dictionary<ItemId, string>();
                foreach (var f in typeof(ItemIds).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (f.FieldType == typeof(ItemId) && f.GetValue(null) is ItemId v && !idNames.ContainsKey(v)) idNames[v] = f.Name;
            }
            return idNames.TryGetValue(id, out string n) ? n : "item " + id.GetHashCode();
        }

        private static bool SameItem(ItemDefinition a, ItemDefinition b) => a != null && b != null && (ReferenceEquals(a, b) || a.id.Equals(b.id));

        // The held gun gets this sight (what was in its sight slot is taken off), through the game's own attaching.
        private string Attach(Weapon w, ItemDefinition def)
        {
            var item = w.inventoryItem;
            if (item == null) return "the held gun has no inventory item";
            var visuals = w.GetComponentsInChildren<WeaponAttachmentVisual>(true);
            if (!visuals.Any(v => v.attachmentDefinition != null && SameItem(v.attachmentDefinition, def)))
                return $"the {w.name} has no {def.displayName}: compatible sights: {SightList(visuals)}";
            foreach (var old in (item.attachments ?? new List<ItemDefinition>()).ToList())
                if (visuals.Any(v => v.attachmentSlot == WeaponAttachmentSlot.Sight && v.attachmentDefinition != null && SameItem(v.attachmentDefinition, old)))
                    item.RemoveAttachment(old);
            item.AddAttachment(def, false);
            w.SyncAttachments();
            Release("attaching another sight");
            nextScan = 0f;
            return $"{def.displayName} attached to the {w.name}";
        }

        private static string SightList(IEnumerable<WeaponAttachmentVisual> visuals)
        {
            var s = visuals.Where(v => v.attachmentSlot == WeaponAttachmentSlot.Sight && v.attachmentDefinition != null)
                           .Select(v => $"{IdName(v.attachmentDefinition.id)} ({Classify(v, out float m)} {m:0.0}x)").ToList();
            return s.Count == 0 ? "none" : string.Join(", ", s);
        }

        // A player gun with a sight of this kind (or a given sight id) in its prefab, given and drawn (TwoHand.GiveGun),
        // the sight attached once it is in hand. What a gun takes is what its prefab carries (Weapon.GetCompatibleAttachments
        // builds the list from its WeaponAttachmentVisuals at runtime; WeaponSO.compatibleAttachments is empty: the first
        // null-headset run found no gun). The held gun is tried first. Throws when none takes one (cmd! fails the run).
        private string GiveScoped(string what, string gunId)
        {
            Kind want = what == "holo" ? Kind.Holo : what == "scope" ? Kind.Magnified : Kind.None;
            if (gunId == null && HandRig.Held is Weapon w)
            {
                var v = w.GetComponentsInChildren<WeaponAttachmentVisual>(true).FirstOrDefault(x => SightMatches(x, want, what));
                if (v != null) return "the gun in hand: " + Attach(w, v.attachmentDefinition);
            }
            var guns = Resources.FindObjectsOfTypeAll<WeaponSO>()
                .Where(d => d != null && d.usableByPlayer && d.hasPrefab)
                .GroupBy(d => d.id).Select(g => g.First())
                .OrderBy(d => d.weaponType).ThenBy(d => d.displayName, StringComparer.Ordinal);
            foreach (var d in guns)
            {
                if (gunId != null && IdName(d.id) != gunId && d.name != gunId) continue;
                var prefab = WeaponPrefab.Load(d);
                if (prefab == null) continue;
                foreach (var v in prefab.GetComponentsInChildren<WeaponAttachmentVisual>(true))
                {
                    if (!SightMatches(v, want, what)) continue;
                    string given = TwoHand.GiveGun(d);
                    pendingGun = d; pendingSight = v.attachmentDefinition; pendingUntil = Time.unscaledTime + 10f;
                    Classify(v, out float m);
                    return $"{given}; {v.attachmentDefinition.displayName} ({IdName(v.attachmentDefinition.id)}, {Classify(v, out _)} {m:0.0}x) attached once it is in hand";
                }
            }
            throw new Exception($"no player gun{(gunId != null ? " " + gunId : "")} takes a {what} sight");
        }

        private static bool SightMatches(WeaponAttachmentVisual v, Kind want, string what) =>
            v != null && v.attachmentSlot == WeaponAttachmentSlot.Sight && v.attachmentDefinition != null &&
            (want != Kind.None ? Classify(v, out _) == want : IdName(v.attachmentDefinition.id) == what || v.attachmentDefinition.name == what);

        // ---- Dev commands

        private string Command(string[] a)
        {
            string sub = a.Length > 0 ? a[0].ToLowerInvariant() : "";
            switch (sub)
            {
                case "": return State();
                case "dump": return Dump();
                case "gun":
                    if (a.Length < 2) throw new Exception("scope gun scope|holo|<attachment id> [gun id]");
                    return GiveScoped(a[1], a.Length > 2 ? a[2] : null);
                case "attach":
                {
                    if (!(HandRig.Held is Weapon w)) return "no gun held";
                    var visuals = w.GetComponentsInChildren<WeaponAttachmentVisual>(true);
                    string what = a.Length > 1 ? a[1] : "scope";
                    Kind k = what == "holo" ? Kind.Holo : what == "scope" ? Kind.Magnified : Kind.None;
                    var v = visuals.FirstOrDefault(x => x.attachmentSlot == WeaponAttachmentSlot.Sight && x.attachmentDefinition != null &&
                                                        (k != Kind.None ? Classify(x, out _) == k : IdName(x.attachmentDefinition.id) == what || x.attachmentDefinition.name == what));
                    return v == null ? $"the {w.name} takes no {what} sight: {SightList(visuals)}" : Attach(w, v.attachmentDefinition);
                }
                case "expect":
                {
                    // Test runs: fails (cmd! ends the run) unless a sight of this kind is bound, and, with "looking", the
                    // player looks through it (the scope's camera renders, or the holo reticle shows).
                    string want = a.Length > 1 ? a[1] : "any";
                    Kind k = want == "holo" ? Kind.Holo : want == "scope" ? Kind.Magnified : Kind.None;
                    bool looking = a.Length > 2 && a[2] == "looking", idle = a.Length > 2 && a[2] == "idle";
                    if (!Bound || !sight) throw new Exception("no sight bound: " + State());
                    if (k != Kind.None && kind != k) throw new Exception($"bound {kind}, expected {k}: " + State());
                    if (looking && !(kind == Kind.Magnified ? Camera != null && Camera.enabled : holoShown)) throw new Exception("not looking through it: " + State());
                    if (looking && kind == Kind.Magnified && renderedFrames == 0) throw new Exception("the scope's camera never rendered: " + State());
                    if (idle && (near || holoShown || (Camera != null && Camera.enabled))) throw new Exception("still looking through it: " + State());
                    if (a.Length > 2 && a[2] == "view") ExpectView(a.Length > 3 ? Num(a[3]) : ViewSize());
                    if (idle && kind == Kind.Magnified && cap != null && cap.material.HasFloat("_Alpha") && cap.material.GetFloat("_Alpha") < 0.99f)
                        throw new Exception("the cap is not back to the game's: " + State());
                    return "as expected: " + State();
                }
                case "eye":
                    if (a.Length > 1 && a[1] == "off") { eyeTest = -1f; HandRig.FakeWeaponMove = Vector3.zero; return "fake gun back in place"; }
                    eyeTest = (a.Length > 1 ? Num(a[1]) : 8f) / 100f;
                    HandRig.FakeHands = true;
                    return $"fake gun moved so the lens sits {eyeTest * 100f:0} cm in front of the weapon hand's eye";
                case "reticle":
                    if (a.Length > 1) GameReticle = a[1] == "game";
                    Rebind();
                    return "reticle " + (GameReticle ? (GameReticleTexture(out _, out string f) ? "the game's (" + f + ")" : "the game's: none found, plain") : "plain");
                case "capalpha":
                    if (a.Length > 1) HoloCapAlpha = Mathf.Clamp01(Num(a[1]));
                    capTouched = false; ApplyCap();
                    return $"holo glass _Alpha {HoloCapAlpha:0.00}";
                case "shadows":
                    if (a.Length > 1) Shadows = a[1] == "on";
                    if (camData != null) camData.renderShadows = Shadows;
                    return "scope camera shadows " + (Shadows ? "on" : "off");
                case "res":
                    if (a.Length > 1) VRConfig.ScopeResolution.Value = (int)Num(a[1]);
                    Rebind();
                    return $"scope texture {VRConfig.ScopeResolution.Value}";
                case "view":
                    if (a.Length > 1) VRConfig.ScopeViewSize.Value = Mathf.Clamp(Num(a[1]), 4f, 20f);
                    fullLogged = false;
                    return $"scope picture {ViewSize():0.#} deg across at the eye (now {(near ? $"{shownDeg:0.0} deg, grown {grow * 100f:0}%" : "not looked through")})";
                case "on": VRConfig.Scopes.Value = true; nextScan = 0f; return "scopes on";
                case "off": VRConfig.Scopes.Value = false; Release("Scopes turned off"); return "scopes off";
                default: throw new Exception("scope [dump | gun scope|holo|<id> [gun] | expect scope|holo|any [looking|idle|view [deg]] | attach scope|holo|<id> | eye <cm>|off | view <deg> | reticle plain|game | capalpha <0-1> | shadows on|off | res <px> | on | off]");
            }
        }

        // "scope expect scope view [deg]": the magnified picture looked through and grown, the disc as seen from the
        // sighting eye this many degrees across (the setting by default; never less than the lens itself), drawn over the
        // scope's meshes with its depth, the camera on the lens looking down the gun's shot line (the crosshair is where it
        // shoots) with its field of view that angle over the zoom (the game's magnification kept).
        private void ExpectView(float wantDeg)
        {
            if (kind != Kind.Magnified || !near || Camera == null || !Camera.enabled || lens == null)
                throw new Exception("no magnified picture shown: " + State());
            Eyes(VR.HeadRig.HeadWorldPosition, out Vector3 l, out Vector3 r);
            float dist = Vector3.Distance(sightEye > 0 ? r : l, lensCentre);
            float seen = 2f * Mathf.Atan(lens.localScale.x / Mathf.Max(dist, 0.01f)) * Mathf.Rad2Deg;
            float lensDeg = 2f * Mathf.Atan(LensRadius() / Mathf.Max(eyeDist, 0.01f)) * Mathf.Rad2Deg; // as PlaceMagnified
            wantDeg = Mathf.Max(wantDeg, lensDeg);
            float wantFov = 2f * Mathf.Atan(Mathf.Tan(wantDeg * 0.5f * Mathf.Deg2Rad) / Mathf.Max(magnification, 1f)) * Mathf.Rad2Deg;
            if (Mathf.Abs(seen - wantDeg) > 0.5f)
                throw new Exception($"the picture is {seen:0.00} deg across from the {EyeName} eye, expected {wantDeg:0.00} (grown {grow * 100f:0}%, wanted {GrowTarget() * 100f:0}%): " + State());
            if (Mathf.Abs(Camera.fieldOfView - wantFov) > 0.1f)
                throw new Exception($"the scope's camera is at {Camera.fieldOfView:0.00} deg, {wantDeg:0.00} deg for {magnification:0.0}x wants {wantFov:0.00}: " + State());
            if (!onTop) throw new Exception("the grown picture is not drawn over the scope's meshes: " + State());
            if (depthR != null && !depthR.enabled) throw new Exception("the grown picture writes no depth: " + State());
            float off = Vector3.Angle(Camera.transform.forward, HandRig.VisibleForward(gun));
            if (off > 0.1f) throw new Exception($"the scope's camera looks {off:0.00} deg off the gun's shot line: " + State());
            if (Vector3.Distance(Camera.transform.position, lensCentre) > 0.001f) throw new Exception("the scope's camera is off the lens: " + State());
            Plugin.Log.LogInfo($"[scope] picture {seen:0.00} deg across from the {EyeName} eye (expected {wantDeg:0.00}), camera {Camera.fieldOfView:0.00} deg for {magnification:0.0}x, " +
                               $"{off:0.000} deg off the shot line; eyes {EyesText}; {Density()}.");
        }

        private void Rebind()
        {
            var s = sight;
            if (s == null) return;
            Release("settings changed");
            if (s && s.gameObject.activeInHierarchy && Usable()) Bind(s);
        }

        private static float Num(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        private string State()
        {
            string s;
            if (sight == null)
                s = $"no sight bound ({(HandRig.Held is Weapon w ? $"the {w.name}: sights {SightList(w.GetComponentsInChildren<WeaponAttachmentVisual>(true))}" : "no gun held")}; " +
                    $"setting {VRConfig.Scopes.Value}, last release: {lastRelease})";
            else
            {
                string capA = cap != null && cap.material.HasFloat("_Alpha") ? cap.material.GetFloat("_Alpha").ToString("0.00", CultureInfo.InvariantCulture) : "-";
                s = $"{sightName} on {gun?.name}: " +
                    (kind == Kind.Magnified
                        ? $"magnified {magnification:0.0}x (worldADSFOV {sight.worldADSFOV:0.#}), texture {(rt != null ? $"{rt.width}x{rt.height}" : "none")}, " +
                          $"camera {(Camera != null && Camera.enabled ? $"rendering at {fovNow:0.00} deg" : "off")}, {renderedFrames} frame(s) rendered, shadows {Shadows}, " +
                          $"picture {(near ? $"{shownDeg:0.0} deg (grown {grow * 100f:0}%, {(onTop ? "over the scope" : "inside the lens")})" : "off")} of {ViewSize():0.#}, up to {maxShownDeg:0.0}{MissText()}"
                        : $"holo/reflex ({magnification:0.00}x), reticle {(holoShown ? "shown" : "hidden")}, {(holoClipped ? "clipped to the glass" : "not clipped")}, " +
                          $"glass {glassFrom}, tint {tintFrom}, game reticle renderers hidden {reticleHidden.Count}") +
                    $"; lens {lastDist * 100f:0.0} cm from the {(kind == Kind.Magnified ? EyeName + " eye" : "head")}, {lastAngle:0.0} deg off its axis, radius {LensRadius() * 100f:0.0} cm, near {near}, " +
                    $"looked through {looks}x; cap _Alpha {capA}; reticle {(GameReticle ? "game" : "plain")}";
            }
            Plugin.Log.LogInfo("[scope] " + s);
            return s;
        }

        // Every sight-like attachment on the held gun: data, transforms in the gun's frame, renderers with their
        // materials, shaders and properties (cap, reticle, tube); and the gun's compatible attachments.
        private string Dump()
        {
            if (!(HandRig.Held is Weapon w)) return "no gun held";
            var sb = new StringBuilder($"[scope] dump of {w.name} ({(w.weaponDefinition != null ? IdName(w.weaponDefinition.id) : "?")}):");
            var compat = w.inventoryItem?.compatibleAttachments;  // game 1.1: on the inventory item, gone from WeaponSO
            sb.Append($"\n  compatible: {(compat == null || compat.Count == 0 ? "none" : string.Join(", ", compat.Where(c => c != null).Select(c => IdName(c.id))))}");
            sb.Append($"\n  attached: {(w.inventoryItem?.attachments == null ? "?" : string.Join(", ", w.inventoryItem.attachments.Select(c => IdName(c.id))))}");
            Transform g = w.transform;
            foreach (var v in w.GetComponentsInChildren<WeaponAttachmentVisual>(true))
            {
                Kind k = Classify(v, out float m);
                sb.Append($"\n  {Dev.DevCommands.PathOf(v.transform)} [{v.attachmentSlot}, {(v.gameObject.activeInHierarchy ? "shown" : "hidden")}] " +
                          $"{(v.attachmentDefinition != null ? IdName(v.attachmentDefinition.id) : "-")} \"{v.attachmentDefinition?.displayName}\": {k} {m:0.00}x, worldADSFOV {v.worldADSFOV:0.##}, weaponADSFOV {v.weaponADSFOV:0.##}, " +
                          $"primary {v.primaryScope}, scopeRadius {v.scopeRadius:0.###}, reticleScale {v.reticleScale:0.##}, scopeState {v.scopeState:0.##}, " +
                          $"fog x{v.fogExtensionMultiply:0.##} +{v.fogExtensionAdd:0.#}; start {Local(g, v.scopeStart)}, end {Local(g, v.scopeEnd)}, root {Local(g, v.scopeRoot)}");
                if (v.attachmentSlot != WeaponAttachmentSlot.Sight && v.scopeCap == null) continue;
                if (v.scopeCap != null) DumpRenderer(sb, "cap", v.scopeCap, g);
                if (v.scopeReticle != null)
                {
                    sb.Append($"\n    reticle transform {Dev.DevCommands.PathOf(v.scopeReticle)} at {Local(g, v.scopeReticle)}, scale {v.scopeReticle.localScale:F3}");
                    foreach (var r in v.scopeReticle.GetComponentsInChildren<Renderer>(true)) DumpRenderer(sb, "reticle", r, g);
                }
                if (v.scopeRenderers != null) foreach (var r in v.scopeRenderers) if (r != null) DumpRenderer(sb, "tube", r, g);
                if (v.scopeCap == null && v.scopeReticle == null)
                    foreach (var r in v.GetComponentsInChildren<Renderer>(true)) DumpRenderer(sb, "part", r, g); // holo / reflex: their own meshes
                sb.Append($"\n    turned off while scoped: {v.renderersToTurnOfWhileScoped?.Length ?? 0} renderer(s); all renderers {v.allRenderers?.Length ?? 0}");
            }
            Plugin.Log.LogInfo(sb.ToString());
            return "dumped to the log";
        }

        private static string Local(Transform g, Transform t) => t == null ? "none" : g.InverseTransformPoint(t.position).ToString("F3");

        private static void DumpRenderer(StringBuilder sb, string what, Renderer r, Transform g)
        {
            var mf = r.GetComponent<MeshFilter>();
            var b = mf != null && mf.sharedMesh != null ? mf.sharedMesh.bounds : default;
            sb.Append($"\n    {what} {Dev.DevCommands.PathOf(r.transform)} [{r.GetType().Name}, layer {r.gameObject.layer}, {(r.enabled ? "on" : "off")}{(r.forceRenderingOff ? ", forced off" : "")}] " +
                      $"at {Local(g, r.transform)}, mesh {(mf != null && mf.sharedMesh != null ? $"{mf.sharedMesh.name} extents {b.extents:F4} centre {b.center:F4}" : "none")}, scale {r.transform.lossyScale:F3}");
            foreach (var m in r.sharedMaterials)
            {
                if (m == null) continue;
                var sh = m.shader;
                sb.Append($"\n      material {m.name}, shader {(sh != null ? sh.name : "none")}, queue {m.renderQueue}, keywords [{string.Join(" ", m.shaderKeywords)}]");
                if (sh == null) continue;
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    string n = sh.GetPropertyName(i);
                    switch (sh.GetPropertyType(i))
                    {
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range: sb.Append($" {n}={m.GetFloat(n):0.###}"); break;
                        case ShaderPropertyType.Color: sb.Append($" {n}={m.GetColor(n)}"); break;
                        case ShaderPropertyType.Vector: sb.Append($" {n}={m.GetVector(n)}"); break;
                        case ShaderPropertyType.Texture: var t = m.GetTexture(n); sb.Append($" {n}={(t != null ? $"{t.name} {t.width}x{t.height}" : "-")}"); break;
                        default: sb.Append($" {n}"); break;
                    }
                }
            }
        }
    }
}
