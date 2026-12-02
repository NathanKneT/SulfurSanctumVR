using System.Collections.Generic;
using System.Linq;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Gameplay;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The priest's free hand (design notes: "Lore", "Ergonomie VR"; mock-up board 1 v2):
    // - the amulet, the game's own medallion, on the back of the glove, held by a hand chain: a loop around the wrist,
    //   strands to the medallion, and a strand up to a ring on the middle finger (the chain as a glove);
    // - around the medallion, a ring that fills with the amulet's charge (gold, glowing once a return is ready);
    // - at low health the medallion glows red with a heartbeat, felt in the controller;
    // - a shrine's refill shows on it as on the game's amulet: the shrine's blood ends on it and it fills red;
    // - a bracer (leather band, brass rims) behind the glove's cuff, whose plate shows the HUD (BodyHud fills it).
    // Everything is placed each frame from the glove's bones, right after the hand rig moved them. When the free hand
    // holds the amulet itself (the game's amulet item), the medallion on the back of the hand steps aside.
    internal sealed class WristGear : MonoBehaviour
    {
        public static WristGear Instance { get; private set; }
        /// <summary>The bracer's plate: a world canvas, 600 x 420 units, for the HUD.</summary>
        public static RectTransform Plate { get; private set; }
        public static CanvasGroup PlateGroup { get; private set; }
        public static bool Visible { get; private set; }

        private const float PlateW = 600f, PlateH = 420f;

        private Transform root, medallion, model, glow, ring, band;
        private readonly List<LineRenderer> chains = new List<LineRenderer>();
        private Material gold, leather, brass, glowMat, ringMat;
        private Mesh ringMesh;
        private Renderer[] medallionRenderers = new Renderer[0];
        private Material emblemMat;          // the Blender amulet's eye, tinted red at low health, bright when charged
        private float lugSpread = 0.48f;      // where the side strands hold the medallion, in diameters
        private Material glovePattern;
        // The chain as real links (Blender "link"): pooled per strand, one every pitch, every other one turned a quarter.
        private Mesh linkMesh;
        private Material linkMat;
        private readonly List<Transform>[] links = { new List<Transform>(), new List<Transform>(), new List<Transform>(), new List<Transform>(), new List<Transform>() };
        private Vector3 chainNormal = Vector3.up;
        private int shownCharge = -1, maxCharge = 5;
        private bool ready;
        private float beatPhase, beatGlow;
        private bool flip;

        private void Awake()
        {
            Instance = this;
            var go = new GameObject("SulfurVR Wrist Gear");
            DontDestroyOnLoad(go);
            root = go.transform;
            go.SetActive(false);
            Dev.DevCommands.Register("amuletinfo", a => Info());
            Dev.DevCommands.Register("amuletflip", a => { flip = !flip; return "flipped " + flip; });
            Dev.DevCommands.Register("amulet", a =>
            {
                var stats = StaticInstance<GameManager>.Instance?.PlayerUnit?.Stats;
                if (stats == null) throw new System.Exception("no player");
                int n = int.Parse(a[0]) - stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge);
                stats.ModifyWorldResource(WorldResources.Resource_AmuletCharge.GetAsset(), n);
                return "charge " + stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge);
            });
            Dev.DevCommands.Register("hurt", a =>
            {
                var unit = StaticInstance<GameManager>.Instance?.PlayerUnit;
                if (unit == null) throw new System.Exception("no player");
                testHealth = a.Length > 0 ? float.Parse(a[0]) : -1f;
                return "test health " + testHealth;
            });
            Dev.DevCommands.Register("shrine", a => TestShrine());
        }

        // ---- A shrine's refill
        //
        // Flat, using a shrine (Shrine.Trigger) brings the amulet up in front of the camera; the shrine sends a line of
        // blood into it (a BezierArm ending on a splash, steered to the amulet's ShrineBloodDestination for 12 s), and
        // the amulet's UseShrine animation fills its three inner circles with blood (FillKeys), then makes its glow
        // circles pop (PopAt). The charges themselves are given at once. In VR that amulet is hidden and the medallion
        // had already gone back to the wrist: the blood ended on nothing in the middle of the view (headset test of
        // December 1st). Here the medallion stays out in front while the game holds the amulet up at the shrine (until
        // its animation puts it away, 7.6 s; never in a flashback), the blood ends on it wherever it is, and it fills
        // with the game's blood red, bottom up, on the game's timing; then the gold flash, and the new charge.

        /// <summary>Seconds after the shrine is used when the game's amulet fills each of its blood circles (bottom,
        /// middle, top: the _Filled curves of HoldableAmulet.Rig_UseShrine_NoCharge), and when its glow pops.</summary>
        private static readonly Vector2[] FillKeys = { new Vector2(2.45f, 2.783f), new Vector2(2.483f, 4.517f), new Vector2(4.15f, 4.517f) };
        private const float PopAt = 4.6f;
        private static readonly Color Blood = new Color(0.745f, 0.298f, 0.267f, 1f); // the amulet's AmuletBloodNEW
        private Shrine pourShrine;           // the shrine pouring into the amulet (null for the test without a shrine)
        private BezierArm[] pourArms;        // its lines of blood
        private float pourStart = -100f, pourUntil = -1f, pop;
        private bool pourShown, pourLogged, pourTest;
        private Vector3 pourEnd;             // where the blood ends on the medallion, as last drawn
        private int pourEndFrame = -10;
        private Component helperOf;          // the amulet item whose AmuletHelper is cached
        private PerfectRandom.Sulfur.Gameplay.Items.AmuletHelper helper;

        // The pour lasts as long as the shrine says, capped at its own duration: a flashback started by the shrine
        // stops its coroutines before the flag is cleared, which would leave it set for the rest of the level.
        private bool PourActive => Time.unscaledTime < pourUntil && (pourTest || (pourShrine != null && pourShrine.shouldUpdateBloodDestination));

        /// <summary>The game holds the amulet up at a shrine: its UseShrine animation, until the game puts it away
        /// (Unselect and PutDownAmulet clear it even when weapon switching is blocked).</summary>
        public static bool AtShrine
        {
            get
            {
                var em = StaticInstance<GameManager>.Instance?.EquipmentManager;
                Component item = em != null ? em.AmuletHoldable : null;
                if (Instance == null || item == null) return false;
                if (Instance.helperOf != item) { Instance.helperOf = item; Instance.helper = item.GetComponent<PerfectRandom.Sulfur.Gameplay.Items.AmuletHelper>(); }
                return Instance.helper != null && Instance.helper.isUsingShrine;
            }
        }

        /// <summary>The player is in a shrine's flashback, where the game hides its weapons and amulet.</summary>
        public static bool InFlashback
        {
            get
            {
                var em = StaticInstance<GameManager>.Instance?.EquipmentManager;
                return em != null && em.flashbackManager != null && em.flashbackManager.isInFlashback;
            }
        }

        public static void Patch(HarmonyLib.Harmony h)
        {
            var m = HarmonyLib.AccessTools.Method(typeof(Shrine), nameof(Shrine.Trigger));
            if (m != null) h.Patch(m, prefix: new HarmonyLib.HarmonyMethod(typeof(WristGear), nameof(BeforeShrineUsed)),
                                      postfix: new HarmonyLib.HarmonyMethod(typeof(WristGear), nameof(ShrineUsed)));
            else Plugin.Log.LogWarning("Shrine.Trigger not found: a shrine's blood will go to the hidden amulet.");
            var u = HarmonyLib.AccessTools.Method(typeof(Shrine), "Update");
            if (u != null) h.Patch(u, postfix: new HarmonyLib.HarmonyMethod(typeof(WristGear), nameof(BloodBackOnMedallion)));
            else Plugin.Log.LogWarning("Shrine.Update not found: a shrine's splash may start off the medallion.");
        }

        // Before: whether the shrine was used up already (bit 0) and pouring already (bit 1).
        private static void BeforeShrineUsed(Shrine __instance, out int __state)
        {
            __state = (__instance.hasBeenTriggered ? 1 : 0) | (__instance.shouldUpdateBloodDestination ? 2 : 0);
        }

        // After: used for real if it got used up or started pouring just now (a refused use, once only or in the
        // straitjacket, changes neither). It then steers its blood toward the amulet, which the game brings out.
        private static void ShrineUsed(Shrine __instance, int __state)
        {
            bool usedNow = (__state & 1) == 0 && __instance.hasBeenTriggered;
            bool pourNow = (__state & 2) == 0 && __instance.shouldUpdateBloodDestination;
            if (Instance != null && (usedNow || pourNow) && __instance.shouldUpdateBloodDestination) Instance.StartPour(__instance);
        }

        // Shrine.Update has just aimed the blood at the hidden amulet, and the particles (the splash) take their
        // emitter's place before any LateUpdate: the end goes back onto the medallion, where it was last drawn.
        private static void BloodBackOnMedallion(Shrine __instance)
        {
            WristGear g = Instance;
            if (g == null || __instance != g.pourShrine || !g.PourActive || Time.frameCount - g.pourEndFrame > 1) return;
            Transform dest = __instance.bloodDestinationTransform;
            if (dest != null) dest.position = g.pourEnd;
        }

        private void StartPour(Shrine shrine)
        {
            pourShrine = shrine;
            pourTest = shrine == null;
            pourArms = shrine != null ? shrine.GetComponentsInChildren<BezierArm>(true) : null;
            pourStart = Time.unscaledTime;
            // The game's pour: the shrine's lock plus 2 s (10 + 2 by default, also for the test without a shrine).
            pourUntil = pourStart + (shrine != null ? shrine.controllerLockDuration : 10f) + 2f;
            pourShown = pourLogged = false;
        }

        /// <summary>The medallion's blood level, 0 to 1, while the refill shows; -1 otherwise.</summary>
        private float PourFill()
        {
            if (!PourActive) return -1f;
            float t = Time.unscaledTime - pourStart, f = 0f;
            if (t >= PopAt) return -1f;
            foreach (Vector2 k in FillKeys) f += Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(k.x, k.y, t));
            return f / FillKeys.Length;
        }

        // The game moves the blood's end onto its hidden amulet each Update; it is moved onto the medallion after, and
        // the shrine's lines are redrawn, so what is drawn ends here.
        private void PourInto(Vector3 end)
        {
            Transform dest = pourShrine.bloodDestinationTransform;
            if (dest == null) return;
            dest.position = pourEnd = end;
            pourEndFrame = Time.frameCount;
            foreach (BezierArm arm in pourArms)
                if (arm != null && arm.isActiveAndEnabled && arm.lineRenderer != null && arm.point1 != null && arm.point2 != null && arm.point3 != null)
                    arm.UpdateArm();
        }

        // Test: a shrine's refill without a shrine, never a real one (that would use it up for good, and could start
        // its flashback): the charges refilled, the amulet brought out with its own UseShrine animation, as
        // Shrine.Trigger does, and the medallion's blood fill. There is no line of blood.
        private string TestShrine()
        {
            var gm = StaticInstance<GameManager>.Instance;
            var em = gm != null ? gm.EquipmentManager : null;
            if (em == null || gm.PlayerUnit == null || em.AmuletHoldable == null) throw new System.Exception("no amulet");
            var stats = gm.PlayerUnit.Stats;
            stats.ModifyWorldResource(WorldResources.Resource_AmuletCharge.GetAsset(), maxCharge - stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge));
            em.ChangeWeapon(InventorySlot.Amulet);
            em.AmuletHoldable.GetComponent<PerfectRandom.Sulfur.Gameplay.Items.AmuletHelper>()?.UseShrine();
            StartPour(null);
            return "refill without a shrine";
        }

        private float testHealth = -1f; // test hook: shown health ratio (the null headset run cannot get hurt safely)
        public static bool Latched;
        private bool wasOut, clackPending;
        private float flyT = 1f, fromScale, floatYaw, flash;
        private Vector3 fromPos;
        private Quaternion fromRot = Quaternion.identity;

        // ---- Building, once the game's glove material is known (it gives the gear the game's own lighting)

        private void Build(Renderer glove)
        {
            glovePattern = glove.sharedMaterial;
            gold = Tinted(glovePattern, new Color(0.86f, 0.64f, 0.28f));
            leather = Tinted(glovePattern, new Color(0.29f, 0.19f, 0.13f));
            brass = Tinted(glovePattern, new Color(0.69f, 0.55f, 0.34f));
            int layer = glove.gameObject.layer, uiLayer = UI.VRUI.PanelLayer;

            medallion = new GameObject("Medallion") { layer = layer }.transform;
            medallion.SetParent(root, false);
            model = MakeMedallionModel(layer);

            glowMat = Overlay("SulfurVR Amulet Glow");
            glow = MeshPart("Glow", Quad(), glowMat, uiLayer, 20, medallion);
            glowMat.mainTexture = RadialTexture();
            ringMat = Overlay("SulfurVR Amulet Ring");
            ringMesh = RingMesh();
            ring = MeshPart("Ring", ringMesh, ringMat, uiLayer, 21, medallion);

            for (int i = 0; i < 5; i++)
            {
                var lgo = new GameObject("Chain " + i) { layer = layer };
                lgo.transform.SetParent(root, false);
                var lr = lgo.AddComponent<LineRenderer>();
                lr.sharedMaterial = gold;
                lr.useWorldSpace = true;
                lr.generateLightingData = true;
                lr.numCapVertices = 2;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                chains.Add(lr);
            }

            var linkModel = Models.Load("link");
            Texture2D pal = Models.Palette();
            if (linkModel != null && pal != null && linkModel.TryGetValue("Link", out linkMesh)) linkMat = Textured(glovePattern, pal, "palette");
            else linkMesh = null;

            band = new GameObject("Bracer") { layer = layer }.transform;
            band.SetParent(root, false);
            MeshPart("Band", Tube(1f, 1f, 24), leather, layer, 0, band);
            MeshPart("RimFront", Tube(1.06f, 0.1f, 24), brass, layer, 0, band).localPosition = new Vector3(0f, 0f, 0.48f);
            MeshPart("RimBack", Tube(1.06f, 0.1f, 24), brass, layer, 0, band).localPosition = new Vector3(0f, 0f, -0.48f);

            var plateGo = new GameObject("Plate", typeof(RectTransform)) { layer = uiLayer };
            plateGo.transform.SetParent(root, false);
            var canvas = plateGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 10;
            PlateGroup = plateGo.AddComponent<CanvasGroup>();
            PlateGroup.interactable = false; PlateGroup.blocksRaycasts = false;
            Plate = (RectTransform)plateGo.transform;
            Plate.sizeDelta = new Vector2(PlateW, PlateH);
            var border = UiBox(Plate, "Border", new Vector2(PlateW, PlateH), new Color(0.98f, 0.66f, 0.25f, 1f));
            UiBox(border, "Screen", new Vector2(PlateW - 10f, PlateH - 10f), new Color(0.07f, 0.17f, 0.18f, 0.96f));
            Plugin.Log.LogInfo($"Wrist gear built (glove shader {glovePattern.shader.name}, medallion {(medallionRenderers.Length > 0 ? medallionRenderers[0].name : "none")}).");
        }

        private static RectTransform UiBox(RectTransform parent, string name, Vector2 size, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = parent.gameObject.layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.sizeDelta = size;
            var img = go.AddComponent<UnityEngine.UI.Image>();
            img.color = c;
            img.raycastTarget = false;
            return rt;
        }

        // A copy of the game's material in one flat colour: its albedo texture (the low-poly palette) becomes a plain
        // texture of that colour, so the game's own shading still applies.
        internal static Material Tinted(Material src, Color c)
        {
            var solid = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = "SulfurVR solid", filterMode = FilterMode.Point };
            var px = new Color[16];
            for (int i = 0; i < px.Length; i++) px[i] = c;
            solid.SetPixels(px);
            solid.Apply(false, true);
            solid.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return Textured(src, solid, "tint");
        }

        /// <summary>A copy of the game's material with another albedo texture (a flat colour, or the props' palette).</summary>
        internal static Material Textured(Material src, Texture2D solid, string tag)
        {
            var m = new Material(src) { name = "SulfurVR " + src.name + " " + tag };
            int replaced = 0;
            foreach (string name in m.GetTexturePropertyNames())
            {
                string low = name.ToLowerInvariant();
                if (low.Contains("normal") || low.Contains("bump") || low.Contains("noise") || low.Contains("ramp") || low.Contains("mask")) continue;
                bool albedo = (src.mainTexture != null && m.GetTexture(name) == src.mainTexture)
                              || low.Contains("main") || low.Contains("base") || low.Contains("albedo") || low.Contains("diffuse");
                if (!albedo) continue;
                m.SetTexture(name, solid);
                replaced++;
            }
            foreach (string col in new[] { "_BaseColor", "_Color", "_Tint", "_MainColor" }) if (m.HasProperty(col)) m.SetColor(col, Color.white);
            if (replaced == 0) Plugin.Log.LogWarning("Wrist gear: no albedo texture found on " + src.shader.name + "; textures: " + string.Join(",", m.GetTexturePropertyNames()));
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        // A glow drawn with the UI shader on a mesh, outside any canvas: its depth test (unity_GUIZTestMode) is set here,
        // a canvas would only set it for itself. Unset, it was whatever the last canvas drawn left, or none, and the
        // glow showed over the fingers some frames (headset test, 2 December). Depth-tested: a hand or the gun in front
        // hides it.
        internal static Material Overlay(string name)
        {
            var m = new Material(Shader.Find("UI/Default")) { name = name, renderQueue = 3000 };
            m.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.LessEqual);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private Transform MeshPart(string name, Mesh mesh, Material mat, int layer, int order, Transform parent)
        {
            var go = new GameObject(name) { layer = layer };
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = order;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.transform;
        }

        // The Blender amulet (an eye medallion with a bail and two side lugs for the chain, as on the mock-ups), else
        // the game's own amulet mesh (the "Amulet" renderer of the amulet item), else a plain gold disc.
        // The model is laid flat: its front is the medallion's normal (+Z), its diameter 1.
        private Transform MakeMedallionModel(int layer)
        {
            var src = Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>().FirstOrDefault(r => r.name == "Amulet" && r.sharedMesh != null);
            var holder = new GameObject("Model") { layer = layer }.transform;
            holder.SetParent(medallion, false);
            var own = Models.Load("amulet");
            Texture2D pal = Models.Palette();
            if (own != null && pal != null && own.TryGetValue("Body", out Mesh body))
            {
                const float diameter = 0.045f;
                var bodyMat = Textured(glovePattern, pal, "palette");
                emblemMat = Textured(glovePattern, pal, "palette eye");
                var list = new List<Renderer>();
                foreach (var kv in own)
                {
                    var go = new GameObject(kv.Key) { layer = layer };
                    go.transform.SetParent(holder, false);
                    go.transform.localScale = Vector3.one / diameter;
                    go.AddComponent<MeshFilter>().sharedMesh = kv.Value;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = kv.Key == "Emblem" ? emblemMat : bodyMat;
                    mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    list.Add(mr);
                }
                medallionRenderers = list.ToArray();
                if (Models.Point("amulet", "ChainRight", out Vector3 lug)) lugSpread = Mathf.Abs(lug.x) / diameter;
                Plugin.Log.LogInfo($"Medallion from the Blender amulet ({string.Join(", ", own.Keys)}), side lugs at {lugSpread:F2} diameters.");
            }
            else if (src != null)
            {
                Mesh mesh = src.sharedMesh;
                Bounds b = mesh.bounds;
                Vector3 e = b.size;
                int thin = e.x <= e.y && e.x <= e.z ? 0 : e.y <= e.z ? 1 : 2;
                Vector3 thinAxis = thin == 0 ? Vector3.right : thin == 1 ? Vector3.up : Vector3.forward;
                Vector3 upAxis = thin == 1 ? Vector3.forward : Vector3.up;
                Quaternion r = Quaternion.Inverse(Quaternion.LookRotation(thinAxis, upAxis));
                float diameter = Mathf.Max(e.x, e.y, e.z);
                var mgo = new GameObject("Amulet") { layer = layer };
                mgo.transform.SetParent(holder, false);
                mgo.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = mgo.AddComponent<MeshRenderer>();
                mr.sharedMaterials = src.sharedMaterials;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                float s = 1f / Mathf.Max(diameter, 1e-5f);
                mgo.transform.localRotation = r;
                mgo.transform.localScale = Vector3.one * s;
                mgo.transform.localPosition = -(r * b.center) * s;
                medallionRenderers = new Renderer[] { mr };
                Plugin.Log.LogInfo($"Medallion from the game's amulet mesh {mesh.name}: {mesh.vertexCount} vertices, size {e:F4}, thin axis {thin}, materials {string.Join(",", src.sharedMaterials.Select(m => m != null ? m.name : "-"))}.");
            }
            else
            {
                var disc = MeshPart("Disc", Tube(0.5f, 0.12f, 32, true), gold, layer, 0, holder);
                medallionRenderers = new[] { disc.GetComponent<Renderer>() };
                Plugin.Log.LogWarning("The game's amulet mesh was not found: plain medallion.");
            }
            return holder;
        }

        // ---- Each frame, after the hand rig

        private void LateUpdate() => UpdateState();

        public void Place()
        {
            Glove glove = HandRig.FreeGlove;
            Transform w = glove?.Wrist, mid = glove?.Middle1, idx = glove?.Index1, lit = glove?.Little1;
            SkinnedMeshRenderer gr = glove?.Renderer;
            bool on = VR.XRBoot.Active && VR.HeadRig.HasPose && w != null && mid != null && idx != null && lit != null
                      && gr != null && gr.enabled && gr.gameObject.activeInHierarchy && !VR.Cinema.Active
                      && StaticInstance<GameManager>.Instance?.PlayerScript != null;
            if (on && gold == null) Build(gr);
            Visible = on;
            if (root.gameObject.activeSelf != on) root.gameObject.SetActive(on);
            if (!on) return;

            // The hand's frame from its bones: f toward the fingers, s toward the index (thumb side), n out of the back.
            Vector3 wp = w.position;
            Vector3 f = mid.position - wp;
            float L = f.magnitude;
            if (L < 1e-4f) return;
            f /= L;
            Vector3 s = (idx.position - lit.position).normalized;
            bool mirrored = VRConfig.LeftHanded; // the free hand is then a mirrored left hand, i.e. a right hand
            Vector3 n = (mirrored ? Vector3.Cross(s, f) : Vector3.Cross(f, s)).normalized;
            s = Vector3.Cross(n, f) * (mirrored ? -1f : 1f); // square the frame
            Vector3 P(float a, float b, float c) => wp + f * (a * L) + s * (b * L) + n * (c * L);

            // Medallion on the back of the hand. When the game brings the amulet out (it speaks), this medallion
            // leaves the wrist and floats in front of the player; when it is done, it flies back and clicks onto the
            // back of the hand with a buzz (third headset test: the game's own amulet vanished toward the neck, and the
            // link with the wrist was lost). It is worn once it has been out, or when owned and the amulet has introduced
            // itself (the game's "Amulet_Introduced": unset in the intro until then, set past it, loop-around included).
            bool outNow = HandRig.AmuletOut;
            if (outNow) Latched = true;
            float dia = 0.4f * L;                  // about 4 cm on a human-size glove
            Vector3 c0 = P(0.52f, 0f, 0.3f);       // mid-back of the hand, standing on the glove
            Quaternion onHand = Quaternion.LookRotation(n, f) * (flip ? Quaternion.Euler(0f, 180f, 0f) : Quaternion.identity);
            if (outNow != wasOut)
            {
                wasOut = outNow;
                flyT = 0f;
                fromPos = medallion.gameObject.activeSelf ? medallion.position : c0;
                fromRot = medallion.gameObject.activeSelf ? medallion.rotation : onHand;
                fromScale = medallion.gameObject.activeSelf ? medallion.localScale.x : dia;
                floatYaw = VR.HeadRig.HeadWorldRotation.eulerAngles.y;
            }
            flyT = Mathf.MoveTowards(flyT, 1f, Time.unscaledDeltaTime / (outNow ? 0.45f : 0.35f));
            bool flying = flyT < 1f;
            bool introduced = SulfurSaveState.active != null && PerfectRandom.Sulfur.Core.DataStorage.PlayerProgress.GetCheckpointReached("Amulet_Introduced");
            bool worn = Latched || (HandRig.AmuletOwned && introduced);
            bool showMedallion = !HandRig.HeldInFreeHand && (outNow || flying || worn);
            if (medallion.gameObject.activeSelf != showMedallion) medallion.gameObject.SetActive(showMedallion);
            Vector3 toPos = c0; Quaternion toRot = onHand; float toScale = dia;
            if (outNow)
            {
                // In front, a little below the eyes, facing them; the heading follows the head lazily; a slow sway.
                float headYaw = VR.HeadRig.HeadWorldRotation.eulerAngles.y;
                float off = Mathf.DeltaAngle(floatYaw, headYaw);
                if (Mathf.Abs(off) > 25f) floatYaw += (off - Mathf.Sign(off) * 25f) * Mathf.Min(1f, Time.unscaledDeltaTime * 4f);
                Vector3 eye = VR.HeadRig.HeadWorldPosition;
                toPos = eye + Quaternion.Euler(0f, floatYaw, 0f) * new Vector3(0f, -0.12f, 0.42f) + Vector3.up * (Mathf.Sin(Time.unscaledTime * 1.6f) * 0.008f);
                toRot = Quaternion.LookRotation(eye - toPos, Vector3.up) * Quaternion.Euler(0f, 0f, Mathf.Sin(Time.unscaledTime * 1.1f) * 6f);
                toScale = 0.075f;
            }
            float e = Mathf.SmoothStep(0f, 1f, flyT);
            medallion.SetPositionAndRotation(Vector3.Lerp(fromPos, toPos, e), Quaternion.Slerp(fromRot, toRot, e));
            medallion.localScale = Vector3.one * Mathf.Lerp(fromScale, toScale, e);
            if (!outNow && clackPending && flyT >= 1f) // arrived on the hand
            {
                clackPending = false;
                Input.SteamVRInput.Haptic(!VRConfig.LeftHanded, 0.06f, 1f, 160f);
                flash = 1f;
                AmuletStow.MedallionHome(); // the log times the way back
            }
            if (outNow) clackPending = true;
            // A shrine's blood ends on the medallion's face (the game aims it at its own amulet, hidden here).
            if (showMedallion && !pourTest && PourActive) PourInto(medallion.TransformPoint(new Vector3(0f, 0f, 0.1f)));
            float gs = (2.6f + beatGlow * 0.6f) * (1f + 0.5f * pop); // pop: the game's glow circles grow by half when full
            glow.localPosition = new Vector3(0f, 0f, 0.12f);
            glow.localScale = new Vector3(gs, gs, 1f);
            // In front of the medallion's face (the model's front comes up to 0.096) and of its bail and lugs, which
            // reach into the ring's band: depth-tested now, lower it would lose segments behind them.
            ring.localPosition = new Vector3(0f, 0f, 0.13f);
            ring.localRotation = Quaternion.identity;

            // The forearm's axis: the hands have no forearm, it continues the hand straight.
            Vector3 arm = f;
            Vector3 up = n;
            Vector3 side = Vector3.Cross(up, arm);

            // The hand chain: a loop at the wrist, strands to the medallion, one to a ring on the middle finger.
            chainNormal = n;
            Vector3 wristC = wp;
            float wr = 0.36f * L;
            var loop = new Vector3[17];
            for (int i = 0; i < loop.Length; i++)
            {
                float a = i * Mathf.PI * 2f / (loop.Length - 1);
                loop[i] = wristC + (side * Mathf.Cos(a) + up * Mathf.Sin(a)) * wr;
            }
            SetChain(0, loop, L);
            if (showMedallion)
            {
                SetChain(1, Sag(c0 - f * (dia * 0.5f), wristC + up * wr, n, L * 0.02f), L);
                SetChain(2, Sag(c0 + s * (dia * lugSpread), wristC + side * (wr * 0.95f) + up * (wr * 0.3f), n, L * 0.03f), L);
                SetChain(3, Sag(c0 - s * (dia * lugSpread), wristC - side * (wr * 0.95f) + up * (wr * 0.3f), n, L * 0.03f), L);
                Transform m2 = glove.Middle2 != null ? glove.Middle2 : mid;
                Vector3 fingerRing = Vector3.Lerp(mid.position, m2.position, 0.5f) + n * (0.11f * L);
                SetChain(4, Sag(c0 + f * (dia * 0.5f), fingerRing, n, L * 0.01f), L);
            }
            bool onWrist = showMedallion && !outNow && !flying;
            for (int i = 1; i < chains.Count; i++) ShowChain(i, onWrist);
            ShowChain(0, worn); // the wrist loop

            // The bracer, a band just behind the glove's cuff.
            Vector3 bc = wp - arm * (0.24f * L);
            band.SetPositionAndRotation(bc, Quaternion.LookRotation(arm, up));
            band.localScale = new Vector3(0.4f * L, 0.4f * L, 0.32f * L);

            // Its plate sits still on top of the forearm, just behind the wrist (never over the hand), turned the way
            // the eyes look at a raised wrist: measured on the first headset session, the eye was behind the wrist
            // (toward the elbow), over the back of the hand and a little toward the thumb. Third headset test: a plate
            // that turned and grew in front of the hand hid it.
            Vector3 face = (-0.73f * f + 0.65f * n + 0.21f * s).normalized;  // from the plate toward the eye
            Vector3 platePos = wp - f * (0.45f * L) + n * (0.42f * L);
            Vector3 plateUp = Vector3.ProjectOnPlane(f, face);                  // text up toward the hand
            if (plateUp.sqrMagnitude < 1e-6f) plateUp = n;
            float plateWidth = 0.95f * L;                                        // about 9 cm
            Plate.SetPositionAndRotation(platePos, Quaternion.LookRotation(-face, plateUp.normalized));
            Plate.localScale = Vector3.one * (plateWidth / PlateW);
        }


        private static Vector3[] Sag(Vector3 a, Vector3 b, Vector3 n, float sag)
        {
            var pts = new Vector3[6];
            for (int i = 0; i < pts.Length; i++)
            {
                float t = i / (pts.Length - 1f);
                pts[i] = Vector3.Lerp(a, b, t) + n * (Mathf.Sin(t * Mathf.PI) * sag);
            }
            return pts;
        }

        private void SetChain(int i, Vector3[] pts, float L)
        {
            if (linkMesh == null)
            {
                var lr = chains[i];
                lr.positionCount = pts.Length;
                lr.SetPositions(pts);
                lr.startWidth = lr.endWidth = 0.028f * L;
                return;
            }
            float scale = L / 0.098f, pitch = 0.0068f * scale;
            var pool = links[i];
            int used = 0;
            float carry = 0f;
            for (int k = 0; k + 1 < pts.Length; k++)
            {
                Vector3 a = pts[k], d = pts[k + 1] - a;
                float seg = d.magnitude;
                if (seg < 1e-6f) continue;
                Vector3 dir = d / seg;
                Vector3 nrm = Vector3.ProjectOnPlane(chainNormal, dir);
                if (nrm.sqrMagnitude < 1e-8f) nrm = Vector3.ProjectOnPlane(Vector3.up, dir);
                nrm.Normalize();
                Quaternion flat = Quaternion.LookRotation(nrm, Vector3.Cross(nrm, dir)); // X along the chain
                float t = carry;
                for (; t < seg; t += pitch)
                {
                    if (used == pool.Count)
                    {
                        var go = new GameObject("Link") { layer = chains[i].gameObject.layer };
                        go.transform.SetParent(root, false);
                        go.AddComponent<MeshFilter>().sharedMesh = linkMesh;
                        var mr = go.AddComponent<MeshRenderer>();
                        mr.sharedMaterial = linkMat;
                        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        pool.Add(go.transform);
                    }
                    Transform lt = pool[used];
                    if (!lt.gameObject.activeSelf) lt.gameObject.SetActive(true);
                    lt.SetPositionAndRotation(a + dir * t, used % 2 == 0 ? flat : flat * Quaternion.Euler(90f, 0f, 0f));
                    lt.localScale = Vector3.one * scale;
                    used++;
                }
                carry = t - seg;
            }
            for (int k = used; k < pool.Count; k++) if (pool[k].gameObject.activeSelf) pool[k].gameObject.SetActive(false);
            chains[i].enabled = false;
        }

        private void ShowChain(int i, bool on)
        {
            if (linkMesh == null) { chains[i].enabled = on; return; }
            chains[i].enabled = false;
            if (!on) foreach (var l in links[i]) if (l.gameObject.activeSelf) l.gameObject.SetActive(false);
        }

        // ---- The amulet's charge, health and heartbeat

        private void UpdateState()
        {
            if (gold == null || !Visible) return;
            var gm = StaticInstance<GameManager>.Instance;
            Unit unit = gm != null ? gm.PlayerUnit : null;
            if (unit == null) return;

            int charge = unit.Stats.GetWorldResourceStash(WorldResources.Resource_AmuletCharge);
            var res = WorldResources.Resource_AmuletCharge.GetAsset();
            if (res != null && res.maxAmountStored > 0) maxCharge = res.maxAmountStored;
            // A shrine's refill: the ring fills with blood like the game's amulet; the charges it gave at once (and the
            // "ready" buzz) show when it is full, with the gold flash of the game's glow circles.
            float pour = PourFill();
            if (pour >= 0f)
            {
                PaintRing(pour, true);
                pourShown = true;
                if (pour > 0f && !pourLogged)
                {
                    pourLogged = true;
                    Plugin.Log.LogInfo($"[amulet] Shrine refill shown on the medallion ({(HandRig.AmuletOut ? "out in front" : "on the wrist")}): " +
                                       $"{(!pourTest ? $"the blood of {pourShrine.name} ends on it ({pourArms.Length} line(s) of blood under the shrine)" : "test without a shrine, no line of blood")}, " +
                                       $"red fill until {PopAt:0.0} s, charge {charge}/{maxCharge}.");
                }
            }
            else if (charge != shownCharge || pourShown)
            {
                bool nowReady = charge >= maxCharge;
                if (nowReady && !ready && shownCharge >= 0) Input.SteamVRInput.Haptic(VRConfig.LeftHanded ? false : true, 0.25f, 0.5f, 90f);
                if (pourShown && Time.unscaledTime - pourStart < PopAt + 1f) { flash = 1f; pop = 1f; } // not when seen again later
                pourShown = false;
                ready = nowReady;
                shownCharge = charge;
                PaintRing(Mathf.Clamp01(charge / (float)maxCharge));
            }

            // Heartbeat below a quarter of health, faster as it drops: a red glow and a double thump in the hand.
            float h = testHealth >= 0f ? testHealth : unit.normalizedHealth;
            bool low = h <= 0.25f && unit.UnitState != UnitState.Dead;
            float dt = Time.unscaledDeltaTime;
            if (low)
            {
                float bpm = Mathf.Lerp(150f, 85f, h / 0.25f);
                float before = beatPhase;
                beatPhase += dt * bpm / 60f;
                bool free = !VRConfig.LeftHanded; // the free hand: left, or right for a left weapon hand
                if (before < 1f && beatPhase >= 1f) { beatPhase -= 1f; Input.SteamVRInput.Haptic(free, 0.05f, 0.8f, 55f); }
                else if (before < 0.22f && beatPhase >= 0.22f) Input.SteamVRInput.Haptic(free, 0.04f, 0.45f, 55f);
                float lub = Mathf.Exp(-beatPhase * 9f), dub = beatPhase > 0.22f ? 0.6f * Mathf.Exp(-(beatPhase - 0.22f) * 9f) : 0f;
                beatGlow = Mathf.Clamp01(lub + dub);
                glowMat.color = new Color(0.9f, 0.12f, 0.1f, 0.35f + 0.55f * beatGlow);
                TintEmblem(Color.Lerp(new Color(0.85f, 0.3f, 0.25f), new Color(1f, 0.15f, 0.1f), beatGlow));
            }
            else
            {
                beatPhase = 0f; beatGlow = 0f;
                // Charged: a steady gold glow that breathes; otherwise none.
                float breathe = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 2.2f);
                glowMat.color = ready ? new Color(1f, 0.78f, 0.35f, 0.35f + 0.2f * breathe) : new Color(1f, 0.78f, 0.35f, 0f);
                TintEmblem(ready ? Color.Lerp(Color.white, new Color(1.25f, 1.1f, 0.8f), breathe) : Color.white);
            }
            // Filling at a shrine: a blood-red glow and eye that deepen with the level.
            if (pour >= 0f)
            {
                glowMat.color = new Color(Blood.r, Blood.g, Blood.b, 0.15f + 0.6f * pour);
                TintEmblem(Color.Lerp(Color.white, Blood, pour));
            }
            // The game's glow circles, popped when the amulet is full, settle back in about 1.9 s (4.6 to 6.5 s).
            if (pop > 0f) pop = Mathf.MoveTowards(pop, 0f, Time.unscaledDeltaTime / 1.9f);
            // The click onto the hand, or the end of a refill: a gold flash that fades.
            if (flash > 0f)
            {
                flash = Mathf.MoveTowards(flash, 0f, Time.unscaledDeltaTime / 0.5f);
                glowMat.color = new Color(1f, 0.82f, 0.4f, Mathf.Max(glowMat.color.a, 0.75f * flash));
            }
            bool showGlow = glowMat.color.a > 0.01f;
            if (glow.gameObject.activeSelf != showGlow) glow.gameObject.SetActive(showGlow);
        }

        private void TintEmblem(Color c)
        {
            if (emblemMat == null) return;
            foreach (string name in new[] { "_Tint", "_BaseColor", "_Color" })
                if (emblemMat.HasProperty(name)) { emblemMat.SetColor(name, c); return; }
        }

        // Segments up to the charge in gold, the rest dim; a brighter gold once full. With blood (a shrine's refill),
        // the segments below a level rising from the bottom, like the game's amulet filling, in its blood red.
        private void PaintRing(float fill, bool blood = false)
        {
            var cols = new Color[ringMesh.vertexCount];
            int seg = cols.Length / 2;
            Color on = blood ? Blood : ready ? new Color(1f, 0.85f, 0.45f, 1f) : new Color(0.98f, 0.66f, 0.25f, 0.95f);
            Color off = new Color(0.1f, 0.12f, 0.12f, 0.55f);
            for (int i = 0; i < seg; i++)
            {
                float t = i / (float)(seg - 1);
                // From 12 o'clock round: a segment's height is cos(2 pi t), -1 at the bottom.
                bool lit = fill > 0f && (blood ? Mathf.Cos(t * Mathf.PI * 2f) <= fill * 2f - 1f : t <= fill + 1e-4f);
                Color c = lit ? on : off;
                cols[i] = cols[i + seg] = c;
            }
            ringMesh.colors = cols;
        }

        private string Info()
        {
            var amulets = Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>().Where(r => r.name.Contains("Amulet")).ToList();
            string list = string.Join(" | ", amulets.Select(r => $"{Dev.DevCommands.PathOf(r.transform)} mesh {(r.sharedMesh ? r.sharedMesh.name + " " + r.sharedMesh.bounds.size.ToString("F4") : "-")} mats {string.Join(",", r.sharedMaterials.Select(m => m ? m.name + "/" + m.shader.name : "-"))}"));
            var g = HandRig.FreeGlove?.Renderer;
            string props = "";
            if (g != null)
            {
                var sh = g.sharedMaterial.shader;
                var names = new List<string>();
                for (int i = 0; i < sh.GetPropertyCount(); i++) names.Add(sh.GetPropertyName(i) + ":" + sh.GetPropertyType(i));
                props = string.Join(",", names) + "; mainTexture " + (g.sharedMaterial.mainTexture ? g.sharedMaterial.mainTexture.name : "-");
            }
            string bones = "";
            Glove fg = HandRig.FreeGlove;
            Transform w = fg?.Wrist;
            if (w != null)
            {
                string Rel(Transform t) => t != null ? (t.position - w.position).ToString("F3") : "-";
                bones = $"wrist {w.position:F3} lossy {w.lossyScale:F3}; middle {Rel(fg.Middle1)} middle2 {Rel(fg.Middle2)} index {Rel(fg.Index1)} little {Rel(fg.Little1)}; " +
                        $"head {VR.HeadRig.HeadWorldPosition:F3}";
            }
            Transform end = pourShrine != null ? pourShrine.bloodDestinationTransform : null;
            string pourInfo = PourActive ? $"pouring {Time.unscaledTime - pourStart:F1} s ({(!pourTest ? pourShrine.name : "test")}), fill {PourFill():F2}" +
                                        (end != null ? $", blood end {end.position:F2}" : "") : "no pour";
            return $"visible {Visible}, charge {shownCharge}/{maxCharge}, ready {ready}, {pourInfo}, medallion {(medallion != null ? medallion.position.ToString("F2") : "-")}; {bones}; glove {(g ? g.sharedMaterial.name + "/" + g.sharedMaterial.shader.name : "-")} props {props}; amulet renderers: {list}";
        }

        // ---- Meshes

        /// <summary>An open tube along Z, radius r, length len (centred); capped (a disc) when asked.</summary>
        private static Mesh Tube(float r, float len, int seg, bool capped = false)
        {
            var v = new List<Vector3>(); var nrm = new List<Vector3>(); var tris = new List<int>();
            for (int i = 0; i <= seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                var d = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                v.Add(d * r + Vector3.forward * (len * 0.5f)); nrm.Add(d);
                v.Add(d * r - Vector3.forward * (len * 0.5f)); nrm.Add(d);
            }
            for (int i = 0; i < seg; i++)
            {
                int a0 = i * 2, a1 = a0 + 1, b0 = a0 + 2, b1 = a0 + 3;
                tris.AddRange(new[] { a0, b0, a1, a1, b0, b1 });
            }
            if (capped)
                foreach (float z in new[] { len * 0.5f, -len * 0.5f })
                {
                    int c = v.Count;
                    v.Add(new Vector3(0f, 0f, z)); nrm.Add(z > 0 ? Vector3.forward : Vector3.back);
                    for (int i = 0; i <= seg; i++)
                    {
                        float a = i * Mathf.PI * 2f / seg;
                        v.Add(new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, z)); nrm.Add(z > 0 ? Vector3.forward : Vector3.back);
                    }
                    for (int i = 0; i < seg; i++)
                        if (z > 0) tris.AddRange(new[] { c, c + 1 + i, c + 2 + i }); else tris.AddRange(new[] { c, c + 2 + i, c + 1 + i });
                }
            var m = new Mesh { name = "SulfurVR Tube" };
            m.SetVertices(v); m.SetNormals(nrm); m.SetTriangles(tris, 0);
            m.SetUVs(0, new Vector2[v.Count]);
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private static Mesh Quad()
        {
            var m = new Mesh
            {
                name = "SulfurVR Glow",
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) },
                uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        /// <summary>A flat ring around the medallion (radii 0.6 to 0.7 of its diameter), from 12 o'clock clockwise.</summary>
        private static Mesh RingMesh()
        {
            const int seg = 60;
            var v = new Vector3[seg * 2];
            for (int i = 0; i < seg; i++)
            {
                float a = Mathf.PI * 0.5f - i * Mathf.PI * 2f / (seg - 1);
                var d = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
                v[i] = d * 0.6f; v[i + seg] = d * 0.7f;
            }
            var tris = new List<int>();
            for (int i = 0; i < seg - 1; i++) tris.AddRange(new[] { i, i + seg, i + 1, i + 1, i + seg, i + seg + 1 });
            var m = new Mesh { name = "SulfurVR Charge Ring", vertices = v, uv = new Vector2[v.Length], colors = Enumerable.Repeat(Color.white, v.Length).ToArray() };
            m.SetTriangles(tris, 0);
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        internal static Texture2D RadialTexture()
        {
            const int n = 64;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "SulfurVR Glow", wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n - 0.5f, dy = (y + 0.5f) / n - 0.5f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy) * 2f;
                    float a = Mathf.Clamp01(1f - r);
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(a * a * 255f));
                }
            t.SetPixels32(px);
            t.Apply(false, true);
            t.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return t;
        }
    }
}
