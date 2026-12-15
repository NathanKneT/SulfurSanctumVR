using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.UI
{
    // Where the gun points (setting "Aim helper"): a gold dot on whatever the barrel's axis hits, always the same size
    // to the eye, or a faint laser from the barrel to it. The screen-centre crosshair means nothing in VR, and without
    // anything aiming was "terrible" (second headset test).
    internal sealed class AimDot : MonoBehaviour
    {
        public static AimDot Instance { get; private set; }
        private Transform dot;
        private LineRenderer laser;
        private readonly RaycastHit[] hits = new RaycastHit[16];
        private bool wallShown, wallBehindEyes;   // the dot shows a shot blocked by a wall (GunWall)
        private float wallSince = -1f;            // since when the line differs from what the dot shows
        private Vector3 wallPoint;
        private bool wallFresh = true;            // the next line is shown at once (after a reset)
        private Weapon wallWeapon;                // the gun the wall state is for

        private void Awake()
        {
            Instance = this;
            int layer = VRUI.PanelLayer;
            var mat = new Material(Shader.Find("UI/Default")) { name = "SulfurVR Aim Dot", mainTexture = DotTexture(), renderQueue = 3000 };
            mat.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
            mat.hideFlags = HideFlags.DontUnloadUnusedAsset;
            var go = new GameObject("SulfurVR Aim Dot") { layer = layer };
            DontDestroyOnLoad(go);
            go.AddComponent<MeshFilter>().sharedMesh = Quad();
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.sortingOrder = 31980;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            dot = go.transform;
            go.SetActive(false);

            var lgo = new GameObject("SulfurVR Aim Laser") { layer = layer };
            DontDestroyOnLoad(lgo);
            laser = lgo.AddComponent<LineRenderer>();
            laser.material = new Material(Shader.Find("UI/Default"));
            // Unlike the dot (always on top, to be found through anything), the beam is a thing in the room: a hand or
            // the HUD's plates in front of it hide it. Set here, as outside a canvas nothing sets it.
            laser.material.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.LessEqual);
            laser.startColor = new Color(0.98f, 0.66f, 0.25f, 0.45f);
            laser.endColor = new Color(0.98f, 0.66f, 0.25f, 0.1f);
            laser.startWidth = 0.0025f; laser.endWidth = 0.0015f;
            laser.positionCount = 2;
            laser.useWorldSpace = true;
            laser.sortingOrder = 31979;
            laser.enabled = false;
        }

        /// <summary>Called by the hand rig once the weapon is placed (before rendering).</summary>
        public void Place()
        {
            var mode = VRConfig.AimHelp.Value;
            var weapon = Hands.HandRig.Held as Weapon;
            var p = StaticInstance<GameManager>.Instance?.PlayerScript;
            // Not for throwables: they leave along the arm's swing, not along a barrel.
            bool show = mode != AimHelper.Off && !VR.CleanFrame.HidingPlayHud && weapon != null && !weapon.IsMelee && !(weapon is PerfectRandom.Sulfur.Core.Weapons.ThrowableWeapon) && weapon.BarrelTransform != null && p != null
                        && !Hands.HandRig.HeldInFreeHand && !Hands.HandRig.AmuletOut && !VR.Cinema.Active && !VRUI.MenuOpen
                        && !VR.ComfortPatches.GameHidesHeld(p.equipmentManager); // no dot out of an empty glove (flashback, straitjacket)
            if (!show || weapon != wallWeapon)
            {
                // Hidden (a menu, a level load) or another gun: no wall from before, the next line is taken as it is.
                wallShown = false; wallBehindEyes = false; wallPoint = default; wallSince = -1f; wallFresh = true;
                wallWeapon = show ? weapon : null;
            }
            if (!show)
            {
                if (dot.gameObject.activeSelf) dot.gameObject.SetActive(false);
                laser.enabled = false;
                return;
            }

            Vector3 origin = Hands.HandRig.FiringBarrelPosition(weapon);
            // Where the shots go: the sight line when aimed, bent by the aim assist near an enemy (so the dot sticks a
            // little on it).
            Vector3 dir = Hands.BarrelAssist.Bent(weapon, origin, Hands.HandRig.VisibleForward(weapon));
            float dist = 40f;
            int n = Physics.RaycastNonAlloc(origin, dir, hits, 150f, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                Transform t = hits[i].collider.transform;
                if (t.IsChildOf(p.transform.root) || (p.weaponsRoot != null && t.IsChildOf(p.weaponsRoot))) continue;
                if (hits[i].distance < dist) dist = hits[i].distance;
            }
            Vector3 end = origin + dir * dist;
            Vector3 eye = VR.HeadRig.HeadWorldPosition;
            // A wall between the eyes and the gun takes the shot (GunWall): the dot shows where, with no laser. It changes
            // over only once the line has stayed changed for 0.1 s: along a wall's edge it would flicker.
            bool blocked = Hands.GunWall.Blocked(weapon, Hands.GunWall.SpawnGuess(weapon), out Vector3 wall, out bool behindEyes);
            if (blocked) { wallPoint = wall; wallBehindEyes = behindEyes; }
            if (wallFresh) { wallShown = blocked; wallSince = -1f; wallFresh = false; }
            else if (blocked == wallShown) wallSince = -1f;
            else if (wallSince < 0f) wallSince = Time.unscaledTime;
            else if (Time.unscaledTime - wallSince >= 0.1f) { wallShown = blocked; wallSince = -1f; }
            bool laserOn = mode == AimHelper.Laser;
            // The wall is between the body and the head (the head leaned through it): nothing in view to point at.
            bool visible = !(wallShown && wallBehindEyes);
            // A scope's grown picture shows its own crosshair: the dot behind it is hidden (always drawn on top, it would
            // show over the picture), the laser too (it runs from the barrel into the picture's circle).
            if (Hands.Scopes.PictureShown) laserOn = false;
            if (Hands.Scopes.Covers(end - dir * 0.01f)) visible = false;
            if (wallShown)
            {
                laserOn = false;
                end = wallPoint;
                dir = (wallPoint - eye).normalized;
            }
            // Set once, to what it ends up as (Place can run several times a frame).
            if (dot.gameObject.activeSelf != visible) dot.gameObject.SetActive(visible);
            laser.enabled = visible && laserOn;
            if (!visible) return;
            float toEye = Vector3.Distance(eye, end);
            dot.SetPositionAndRotation(end - dir * 0.01f, Quaternion.LookRotation(end - eye));
            float size = toEye * 0.014f; // about 0.8 degrees, whatever the distance
            dot.localScale = new Vector3(size, size, 1f);
            if (laser.enabled) { laser.SetPosition(0, origin); laser.SetPosition(1, end); }
        }

        private static Mesh Quad()
        {
            var m = new Mesh
            {
                name = "SulfurVR Aim Dot",
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) },
                uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0, 1, 2, 0, 2, 3 }
            };
            m.bounds = new Bounds(Vector3.zero, Vector3.one * 10f);
            m.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return m;
        }

        // A gold dot with a dark ring, readable on light and dark walls.
        private static Texture2D DotTexture()
        {
            const int n = 64;
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { name = "SulfurVR Aim Dot", wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n - 0.5f, dy = (y + 0.5f) / n - 0.5f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy) * 2f; // 0 centre, 1 edge
                    Color gold = new Color(0.98f, 0.70f, 0.30f, 1f), dark = new Color(0.08f, 0.06f, 0.04f, 0.85f), none = new Color(0.08f, 0.06f, 0.04f, 0f);
                    Color c = r < 0.42f ? gold : r < 0.5f ? Color.Lerp(gold, dark, (r - 0.42f) / 0.08f)
                            : r < 0.72f ? dark : r < 0.8f ? Color.Lerp(dark, none, (r - 0.72f) / 0.08f) : none;
                    px[y * n + x] = c;
                }
            t.SetPixels32(px);
            t.Apply(false, true);
            t.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return t;
        }
    }
}
