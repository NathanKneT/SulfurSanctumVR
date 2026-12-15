using UnityEngine;

namespace SulfurVR.Hands
{
    // Where the free hand takes the gun (TwoHand): a small gold glint on the gun's front. It shows only as the free hand
    // comes near (from 45 cm), faint, and brightens and grows a little once the grip would take (16 cm, with the tick);
    // half as bright on a gun the game holds in one hand (a support with no effect). Gone while the free hand holds the
    // gun, in menus, with the two-handed hold turned off, and while the game hides the gun (a shrine's flashback, the
    // straitjacket: TwoHand.GlintTarget).
    //
    // Why a glint: gold is the church's and the amulet's colour in SULFUR (the amulet, the rosary beads, the anointed
    // items, the mod's aim dot): the same blessing that marks where the gun points marks where the second hand goes.
    // A ghost hand would cover the gun's front (the part the player looks at to place the hand) and would need a see-
    // through copy of the game's glove; a glint reads at a glance on any gun, in the game's flat colours, and stays out
    // of the way when the free hand is elsewhere. Drawn over the gun (as the aim dot is), so the front's underside
    // still shows it.
    //
    // A hand in front of it (headset test, 2 December: it showed through the free hand passing in front): drawn over
    // everything, it cannot be hidden by the hand's pixels alone without the gun's front hiding it too, so it fades out
    // (in a tenth of a second) while the free hand covers the line from the middle of the eyes to it: a ball around the
    // wrist, the palm or the fingers (the hand's length, wrist to middle knuckle, is 9.8 cm at HandSize 100), its middle
    // nearer the eyes than the glint. Back as quickly once the hand is off that line. The weapon hand never counts: it
    // holds the gun behind the front (on a pistol its knuckles are right by it), the glint stays over it as over the gun.
    internal static class GripGlint
    {
        private static Transform glint;
        private static Material mat;
        private static float alpha, grow = 1f, faded; // faded: 1 while the free hand covers it
        private static int frame = -1;
        private static bool broken;
        // For the report (huddepth): the last frame's numbers, the text made only when asked.
        private static bool aimed;           // the glint has a spot to show this frame
        private static float lastDist;
        private static int coveredBy = -1;    // the free hand's ball over it: 0 wrist, 1 palm, 2 fingers

        private static readonly string[] BallNames = { "wrist", "palm", "fingers" };

        /// <summary>For huddepth: where it is and whether the free hand hides it.</summary>
        internal static string Note
        {
            get
            {
                if (!aimed) return "not shown";
                string hand = coveredBy >= 0 ? $"the free hand's {BallNames[coveredBy]} over it" : "no free hand over it";
                string fade = faded > 0.99f ? ", faded out" : faded > 0.01f ? ", fading" : "";
                return $"{lastDist:0.00} m from the eye, drawn over its gun's front (always on top), alpha {alpha * (1f - faded):0.00}{(grow > 1.01f ? ", ready" : "")}; {hand}{fade}";
            }
        }

        private static readonly Color Gold = new Color(0.98f, 0.70f, 0.30f), Hot = new Color(1f, 0.93f, 0.72f);

        /// <summary>Called by the hand rig once the gun is placed (before rendering), maybe several times a frame.</summary>
        public static void Place()
        {
            bool on = TwoHand.GlintTarget(out Vector3 at, out float strength, out bool ready) && !HandRig.IsDual;
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            Vector3 toEye = eye - at;
            float d = toEye.magnitude;
            on = on && d >= 0.05f && !Scopes.Covers(at); // drawn on top: never over a scope's grown picture
            if (on) toEye /= d;
            int by = on ? Covering(at + toEye * 0.01f, toEye, d - 0.01f) : -1;
            if (frame != Time.frameCount)
            {
                frame = Time.frameCount;
                float dt = Time.unscaledDeltaTime;
                // Not shown yet: the fade starts where it should be, so a glint that comes on under the free hand
                // never flashes before fading out.
                float fadeTo = by >= 0 ? 1f : 0f;
                faded = alpha < 0.01f ? fadeTo : Mathf.MoveTowards(faded, fadeTo, dt / 0.1f);
                alpha = on ? Mathf.MoveTowards(alpha, strength * (ready ? 0.95f : 0.6f), dt / 0.12f) : 0f;
                grow = Mathf.MoveTowards(grow, ready ? 1.35f : 1f, dt / 0.1f);
            }
            aimed = on && alpha >= 0.01f;
            coveredBy = by;
            lastDist = d;
            float shown = alpha * (1f - faded);
            if (!on || shown < 0.01f)
            {
                if (glint != null && glint.gameObject.activeSelf) glint.gameObject.SetActive(false);
                return;
            }
            if (glint == null && !Build()) return;
            float t = Time.unscaledTime;
            mat.color = new Color(1f, 1f, 1f, shown * (0.85f + 0.15f * Mathf.Sin(t * 5f)));
            // Facing the eye, a centimetre toward it, slowly turning (the star's rays catch the light).
            glint.SetPositionAndRotation(at + toEye * 0.01f, Quaternion.LookRotation(-toEye, Vector3.up) * Quaternion.Euler(0f, 0f, t * 25f));
            float s = 0.03f * grow;
            glint.localScale = new Vector3(s, s, 1f);
            if (!glint.gameObject.activeSelf) glint.gameObject.SetActive(true);
        }

        // The free hand's ball (0 wrist, 1 palm, 2 fingers) on the line from the eye to the glint, its middle nearer the
        // eye than the glint; -1: none.
        private static int Covering(Vector3 g, Vector3 toEye, float d)
        {
            if (!HandRig.HandFrame(!VRConfig.LeftHanded, out Vector3 w, out Vector3 f, out Vector3 n, out float L)) return -1;
            for (int k = 0; k < 3; k++)
            {
                Vector3 c; float r;
                if (k == 0) { c = w; r = 0.35f * L; }                                  // the wrist
                else if (k == 1) { c = w + f * (0.5f * L) - n * (0.1f * L); r = 0.55f * L; } // the palm, wrist to knuckles
                else { c = w + f * (1.35f * L) - n * (0.05f * L); r = 0.45f * L; }       // the fingers
                Vector3 rel = c - g;
                float along = Vector3.Dot(rel, toEye);
                if (along <= 0f || along >= d) continue;
                if ((rel - toEye * along).sqrMagnitude < r * r) return k;
            }
            return -1;
        }

        private static bool Build()
        {
            if (broken || UI.VRUI.PanelLayer < 0) return false;
            var shader = Shader.Find("UI/Default");
            if (shader == null) { broken = true; Plugin.Log.LogWarning("[twohand] UI/Default shader not found: no glint on the gun's front."); return false; }
            mat = new Material(shader) { name = "SulfurVR Grip Glint", mainTexture = GlintTexture(), renderQueue = 3000 };
            mat.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            mat.hideFlags = HideFlags.DontUnloadUnusedAsset;
            var go = new GameObject("SulfurVR Grip Glint") { layer = UI.VRUI.PanelLayer };
            Object.DontDestroyOnLoad(go);
            go.AddComponent<MeshFilter>().sharedMesh = Quad();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = 31978; // under the aim dot
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            glint = go.transform;
            go.SetActive(false);
            return true;
        }

        private static Mesh Quad()
        {
            var m = new Mesh
            {
                name = "SulfurVR Grip Glint",
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) },
                uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 10f);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        // A four-point gold star with a soft core: the glint of a polished, blessed spot.
        private static Texture2D GlintTexture()
        {
            const int n = 64;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "SulfurVR Grip Glint", wrapMode = TextureWrapMode.Clamp };
            var px = new Color[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f; // -1..1
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float core = Mathf.Exp(-r * r / 0.02f);
                    float halo = Mathf.Exp(-r * r / 0.12f) * 0.35f;
                    float rays = (Mathf.Exp(-Mathf.Abs(dx) / 0.03f) + Mathf.Exp(-Mathf.Abs(dy) / 0.03f)) * Mathf.Clamp01(1f - r) * 0.75f;
                    float a = Mathf.Clamp01(core + halo + rays) * Mathf.Clamp01((1f - r) * 5f);
                    Color c = Color.Lerp(Gold, Hot, Mathf.Clamp01(core * 1.3f));
                    px[y * n + x] = new Color(c.r, c.g, c.b, a);
                }
            t.SetPixels(px);
            t.Apply(false, true);
            t.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return t;
        }
    }
}
