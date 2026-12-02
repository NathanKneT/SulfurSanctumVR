using PerfectRandom.Sulfur.Core;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace SulfurVR.VR
{
    // Cutscenes on a cinema screen, like the cinema-screen cutscenes of VR mods and ports (Titanfall's, for one): while
    // the game plays a real cutscene (a CinematicHandler camera), that camera draws into a texture instead of the
    // headset, and the player sits in a dark room in front of a big curved screen showing it. The head moves freely in
    // the room, so no camera move of the cutscene is forced on the body. The game's UI (the skip prompt) sits on the
    // screen. Back to gameplay, the player camera takes over again: the player "steps into" the picture.
    //
    // The room is 10 km under any level, on the panel's layer, drawn by a stereo camera of its own.
    [DefaultExecutionOrder(9990)]
    internal sealed class Cinema : MonoBehaviour
    {
        public static Cinema Instance { get; private set; }
        public static bool Active { get; private set; }
        public static Camera Theater { get; private set; }
        /// <summary>Where the game's UI panel goes while the screen is up: in front of the screen, same angular size.</summary>
        public static Vector3 PanelPosition { get; private set; }
        public static Quaternion PanelRotation { get; private set; }
        public static float PanelWidth { get; private set; }

        public static readonly Vector3 Origin = new Vector3(0f, -10000f, 0f);
        private const int Width = 1920, Height = 1080;
        private const float Radius = 3.5f, ArcWidth = 3.7f;   // about 60 x 33 degrees: a big screen, inside any headset's view
        private const float GlowScaleX = 1.55f, GlowScaleY = 1.7f, GlowAlpha = 0.32f;

        private RenderTexture picture, glowTex;
        private Transform room, screen;
        private Material screenMat, glowMat, floorMat;
        private Camera cine;
        private RenderTexture savedTarget;
        private StereoTargetEyeMask savedEye;
        private float shown;               // 0..1, the screen's fade-in

        private void Awake()
        {
            Instance = this;
            int layer = UI.VRUI.PanelLayer;
            picture = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32)
            { name = "SulfurVR Cinema", useMipMap = true, autoGenerateMips = true, filterMode = FilterMode.Trilinear };
            picture.Create();
            glowTex = new RenderTexture(16, 9, 0, RenderTextureFormat.ARGB32) { name = "SulfurVR Cinema Glow", filterMode = FilterMode.Bilinear };
            glowTex.Create();

            var camGo = new GameObject("SulfurVR Theater Camera");
            DontDestroyOnLoad(camGo);
            camGo.transform.position = Origin;
            Theater = camGo.AddComponent<Camera>();
            Theater.enabled = false;
            Theater.stereoTargetEye = StereoTargetEyeMask.Both;
            Theater.clearFlags = CameraClearFlags.SolidColor;
            Theater.backgroundColor = new Color(0.012f, 0.016f, 0.02f, 1f);
            Theater.cullingMask = 1 << layer;
            Theater.depth = 100f;
            Theater.nearClipPlane = 0.03f; Theater.farClipPlane = 60f;
            var data = camGo.AddComponent<UniversalAdditionalCameraData>();
            data.renderPostProcessing = false;
            data.renderShadows = false;

            var roomGo = new GameObject("SulfurVR Theater");
            DontDestroyOnLoad(roomGo);
            room = roomGo.transform;
            room.position = Origin;

            screenMat = NewMaterial("SulfurVR Cinema Screen", picture, 3000);
            screen = Part("Screen", Arc(Radius, ArcWidth, ArcWidth * Height / Width, 48, 0f, 0f), screenMat, layer, 2);
            glowMat = NewMaterial("SulfurVR Cinema Glow", glowTex, 3000);
            Part("Glow", Arc(Radius + 0.25f, ArcWidth * GlowScaleX, ArcWidth * Height / Width * GlowScaleY, 48,
                (1f - 1f / GlowScaleX) * 0.5f, (1f - 1f / GlowScaleY) * 0.5f), glowMat, layer, 1).SetParent(screen, false);
            floorMat = NewMaterial("SulfurVR Theater Floor", null, 3000);
            floorMat.color = new Color(0.11f, 0.29f, 0.30f, 1f); // the game's teal, faint (alpha in the vertices)
            Part("Floor", Disc(7f, 0.22f), floorMat, layer, 0).SetParent(screen, false);
            room.gameObject.SetActive(false);

            Dev.DevCommands.Register("cinema", a => $"active {Active}, camera {(cine != null ? cine.name : "-")}, setting {VRConfig.CinemaScreen.Value}");
        }

        private Transform Part(string name, Mesh mesh, Material mat, int layer, int order)
        {
            var go = new GameObject(name) { layer = layer };
            go.transform.SetParent(room, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = order;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go.transform;
        }

        private static Material NewMaterial(string name, Texture tex, int queue)
        {
            var m = new Material(Shader.Find("UI/Default")) { name = name, mainTexture = tex, renderQueue = queue };
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        private static Camera CinematicCamera()
        {
            var gm = StaticInstance<GameManager>.Instance;
            // Kept for the whole cutscene, also between two shots (the next camera is enabled a frame later).
            return gm != null ? gm._cinematicCamera : null;
        }

        private void LateUpdate()
        {
            Camera want = XRBoot.Active && VRConfig.CinemaScreen.Value ? CinematicCamera() : null;
            if (want != cine)
            {
                Release();
                if (want != null) Capture(want);
            }
            Active = cine != null;
            if (Theater.enabled != Active) Theater.enabled = Active;
            if (room.gameObject.activeSelf != Active) room.gameObject.SetActive(Active);
            if (!Active) return;

            shown = Mathf.MoveTowards(shown, 1f, Time.unscaledDeltaTime / 0.4f);
            float s = Mathf.SmoothStep(0f, 1f, shown);
            screenMat.color = new Color(1f, 1f, 1f, s);
            glowMat.color = new Color(1f, 1f, 1f, s * GlowAlpha);
            // The light the picture throws around it: the picture averaged down to 16 x 9 (its mip chain does the blur).
            Graphics.Blit(picture, glowTex);
        }

        private void Capture(Camera cam)
        {
            cine = cam;
            savedTarget = cam.targetTexture;
            savedEye = cam.stereoTargetEye;
            cam.targetTexture = picture;
            cam.stereoTargetEye = StereoTargetEyeMask.None;
            shown = 0f;

            // The screen faces where the head looks now, centred at eye height.
            Vector3 head = HeadRig.HeadOffset;
            float yaw = HeadRig.HeadRotation.eulerAngles.y;
            screen.localPosition = head;
            screen.localRotation = Quaternion.Euler(0f, yaw, 0f);
            // The floor: about 1.6 m under the eyes.
            screen.Find("Floor").localPosition = new Vector3(0f, -1.6f, 0f);

            Quaternion rot = room.rotation * screen.localRotation;
            float d = Radius - 0.6f;
            float halfAngle = ArcWidth / Radius * 0.5f;
            PanelPosition = room.position + head + rot * new Vector3(0f, 0f, d);
            PanelRotation = rot;
            PanelWidth = 2f * d * Mathf.Tan(halfAngle);
            Plugin.Log.LogInfo($"Cinema: {cam.name} on the screen.");
        }

        private void Release()
        {
            if (cine != null)
            {
                cine.targetTexture = savedTarget;
                cine.stereoTargetEye = savedEye;
                Plugin.Log.LogInfo($"Cinema: {cine.name} back to normal.");
            }
            cine = null;
            Active = false;
        }

        private void OnDestroy() => Release();

        /// <summary>
        /// A screen curved around the viewer (at the origin, looking along +Z). With feather margins (fractions of the
        /// width and height), the alpha falls from 1 inside to 0 at the edges: the glow.
        /// </summary>
        private static Mesh Arc(float radius, float width, float height, int seg, float featherX, float featherY)
        {
            bool feather = featherX > 0f || featherY > 0f;
            float[] vs = feather ? new[] { 0f, featherY, 1f - featherY, 1f } : new[] { 0f, 1f };
            int cols = seg + 1, rows = vs.Length;
            var verts = new Vector3[cols * rows];
            var uv = new Vector2[verts.Length];
            var colors = new Color[verts.Length];
            float span = width / radius;
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    float u = (float)c / seg, v = vs[r];
                    float a = (u - 0.5f) * span;
                    int i = r * cols + c;
                    verts[i] = new Vector3(Mathf.Sin(a) * radius, (v - 0.5f) * height, Mathf.Cos(a) * radius);
                    uv[i] = new Vector2(u, v);
                    float alpha = 1f;
                    if (feather)
                    {
                        float ax = Mathf.Clamp01(Mathf.Min(u, 1f - u) / Mathf.Max(featherX, 1e-4f));
                        float ay = Mathf.Clamp01(Mathf.Min(v, 1f - v) / Mathf.Max(featherY, 1e-4f));
                        alpha = Mathf.SmoothStep(0f, 1f, ax) * Mathf.SmoothStep(0f, 1f, ay);
                    }
                    colors[i] = new Color(1f, 1f, 1f, alpha);
                }
            var tris = new int[seg * (rows - 1) * 6];
            int k = 0;
            for (int r = 0; r < rows - 1; r++)
                for (int c = 0; c < seg; c++)
                {
                    int a0 = r * cols + c, a1 = a0 + 1, b0 = a0 + cols, b1 = b0 + 1;
                    tris[k++] = a0; tris[k++] = b0; tris[k++] = a1;
                    tris[k++] = a1; tris[k++] = b0; tris[k++] = b1;
                }
            var m = new Mesh { name = feather ? "SulfurVR Cinema Glow" : "SulfurVR Cinema Screen", vertices = verts, uv = uv, colors = colors, triangles = tris };
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        /// <summary>A flat disc on the floor, faint in the middle and gone at the rim.</summary>
        private static Mesh Disc(float radius, float centreAlpha)
        {
            const int seg = 48;
            var verts = new Vector3[seg + 1];
            var colors = new Color[verts.Length];
            verts[0] = Vector3.zero;
            colors[0] = new Color(1f, 1f, 1f, centreAlpha);
            for (int i = 0; i < seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                verts[i + 1] = new Vector3(Mathf.Cos(a) * radius, 0f, Mathf.Sin(a) * radius);
                colors[i + 1] = new Color(1f, 1f, 1f, 0f);
            }
            var tris = new int[seg * 3];
            for (int i = 0; i < seg; i++) { tris[i * 3] = 0; tris[i * 3 + 1] = 1 + (i + 1) % seg; tris[i * 3 + 2] = 1 + i; }
            var m = new Mesh { name = "SulfurVR Theater Floor", vertices = verts, colors = colors, uv = new Vector2[verts.Length], triangles = tris };
            m.RecalculateBounds();
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }
    }
}
