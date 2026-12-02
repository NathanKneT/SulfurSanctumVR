using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Units.AI;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.VR
{
    // Enemy reactions to where the player aims and looks. The flat game takes "where the player aims and looks" from its
    // camera controller (Player.cameraControls, cameraRoot), which in VR holds only the body's yaw, its pitch locked to 0
    // (HeadRig), while the shots leave the barrel in the hand (Hands/HandRig) and the eyes are the real head:
    //   - aim dodge (AIVelocityModifier.TryGetDodgeVelocity): with a gun held, an enemy that has spent 0.33 s within 1 m of
    //     the player's aim line sidesteps (then 3 s of cooldown). The line was level out of the body: enemies above or
    //     below never dodged, nor any enemy the gun pointed at away from the body's facing. It is now the barrel's line,
    //     where the shots go.
    //   - the Wraith slows to half speed while looked at (AiAgent.IsPlayerLooking: a ray from the eyes along the view
    //     hits its hitbox). The real head's look did not count; the ray now leaves the real eyes along the real gaze.
    //   - the melee parry cone (Unit.TryParryWithWeapon: an attack within ParryAngle of the view's flat facing is parried
    //     while the weapon's parry window is open). It followed the body; it now follows the head's flat facing. The flat
    //     game takes it from the camera, not from the weapon (whose transform it has at hand, for the parry effect only),
    //     and flattens it: it is "the side the player faces", which in VR is the head. The weapon hand would sweep the
    //     cone 90 degrees and more within one swing, and parry behind the back while looking ahead.
    // Only the source changes: the game's own code runs with its distances, timers, cones and chances. Its reads of the
    // camera controller are swapped for ours (transpilers); a method whose code is not as expected is left as in the
    // flat game. Flat play never gets these patches (they are applied only when VR starts).
    //
    // The head is not read from the player camera: the game's camera shake (EZCameraShake's CameraShaker.Update) puts
    // the camera back on the body every Update, and HeadRig puts the head back only in LateUpdate and before rendering.
    // The head is the pose HeadRig drew last (right before rendering), kept in the play space (BodyFollow: the body
    // minus what it followed of the head, turned with the body's yaw) and carried with it since, so FixedUpdate (the
    // Wraith) and Update (the parry, the dev commands) all read the same head: the stick and the game's pushes move it,
    // the body following the head does not, and a turn turns it about itself, as the view. Without the follow (headbody
    // off), the body's frame.
    internal sealed class EnemyReactions : MonoBehaviour
    {
        /// <summary>Test hook ("enemyreact body on"): the flat game's sources (the body) again, for a before/after.</summary>
        internal static bool BodySources;

        private static bool InVR => XRBoot.Active && !BodySources;

        private static readonly FieldInfo CameraControls = AccessTools.Field(typeof(Player), "cameraControls");
        private static readonly FieldInfo CameraRoot = AccessTools.Field(typeof(Player), "cameraRoot");
        private static readonly MethodInfo DirectionLooking = AccessTools.Method(typeof(Player), "DirectionLooking", new[] { typeof(bool) });
        private static readonly FieldInfo NavAgent = AccessTools.Field(typeof(AiAgent), "navMeshAgent");
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Transforms handed to the game in place of its camera controller (it reads their position and forward).
        private static Transform aimProxy, gazeProxy, facingProxy;
        private static int aimProxyFrame = -1;

        // The barrel's line as last drawn (the gun is in the hand for rendering; during the game's update it can still
        // be where the flat game holds it).
        private static Weapon lineWeapon;
        private static Vector3 lineFrom, lineDir;
        private static int lineFrame = -100;

        // The head as last drawn on the player camera, in the play space's frame (or the body's, headInPlay false).
        private static Player headPlayer;
        private static bool headInPlay;
        private static Vector3 headLocalPos;
        private static Quaternion headLocalRot = Quaternion.identity;
        private static int headFrame = -100;

        // Test runs: the fake head kept on the nearest enemy, plus an offset (degrees right, up); the player kept alive.
        private static bool tracking;
        private static Vector2 trackOffset;
        private static int trackAppliedFrame = -1;
        private static bool god;

        public static void Patch(Harmony h)
        {
            // Test runs: each dodge, each change of "looked at" and each parry attempt is also logged with both sources.
            bool log = Dev.TestMode.Active;
            PatchOne(h, typeof(AIVelocityModifier), "TryGetDodgeVelocity", "Aim dodge", nameof(DodgeFromBarrel), null, log ? nameof(LogDodge) : null);
            PatchOne(h, typeof(AiAgent), "IsPlayerLooking", "Looked-at check (Wraith)", nameof(LookFromHead), null, log ? nameof(LogLook) : null);
            PatchOne(h, typeof(Unit), "TryParryWithWeapon", "Parry cone", nameof(ParryFromHead), log ? nameof(ParryBefore) : null, log ? nameof(ParryAfter) : null);
        }

        // One patch per method (Harmony runs the transpilers again at each new patch of a method). A failure here must
        // not stop the rest of the mod from starting: that reaction keeps the body's facing.
        private static void PatchOne(Harmony h, Type type, string method, string what, string transpiler, string prefix, string postfix)
        {
            MethodInfo target = AccessTools.Method(type, method);
            if (target == null) { Plugin.Log.LogWarning($"{what}: game method not found, it keeps the body's facing."); return; }
            HarmonyMethod Our(string name) => name != null ? new HarmonyMethod(typeof(EnemyReactions), name) : null;
            try { h.Patch(target, prefix: Our(prefix), postfix: Our(postfix), transpiler: Our(transpiler)); }
            catch (Exception e)
            {
                if (prefix == null && postfix == null) { Plugin.Log.LogWarning($"{what}: not patched, it keeps the body's facing ({e.Message})."); return; }
                Plugin.Log.LogWarning($"{what}: test logs not patched ({e.Message}).");
                PatchOne(h, type, method, what, transpiler, null, null);
            }
        }

        // ---- Transpilers: the camera controller's reads swapped for ours

        private sealed class Swap
        {
            public Func<CodeInstruction, bool> Match;
            public MethodInfo With;
            public int Expected;
            public string Name;
        }

        private static MethodInfo Ours(string name) => AccessTools.Method(typeof(EnemyReactions), name);

        private static IEnumerable<CodeInstruction> DodgeFromBarrel(IEnumerable<CodeInstruction> instructions) =>
            Apply(instructions, "Aim dodge", "the barrel's line",
                  new Swap { Match = i => CameraControls != null && i.LoadsField(CameraControls), With = Ours(nameof(AimLine)), Expected = 2, Name = "Player.cameraControls" });

        private static IEnumerable<CodeInstruction> LookFromHead(IEnumerable<CodeInstruction> instructions) =>
            Apply(instructions, "Looked-at check (Wraith)", "the head's gaze",
                  new Swap { Match = i => CameraRoot != null && i.LoadsField(CameraRoot), With = Ours(nameof(GazeFrom)), Expected = 3, Name = "Player.cameraRoot" },
                  new Swap { Match = i => DirectionLooking != null && i.Calls(DirectionLooking), With = Ours(nameof(GazeDirection)), Expected = 1, Name = "Player.DirectionLooking" });

        private static IEnumerable<CodeInstruction> ParryFromHead(IEnumerable<CodeInstruction> instructions) =>
            Apply(instructions, "Parry cone", "the head's facing",
                  new Swap { Match = i => CameraControls != null && i.LoadsField(CameraControls), With = Ours(nameof(Facing)), Expected = 1, Name = "Player.cameraControls" });

        // Said once per reaction: Harmony runs a transpiler again whenever its method is patched again.
        private static readonly HashSet<string> told = new HashSet<string>();

        // Every swap or none: a method half swapped would mix the two sources.
        private static IEnumerable<CodeInstruction> Apply(IEnumerable<CodeInstruction> instructions, string what, string source, params Swap[] swaps)
        {
            var code = instructions.ToList();
            var found = new List<KeyValuePair<CodeInstruction, MethodInfo>>();
            foreach (var s in swaps)
            {
                var hits = code.Where(s.Match).ToList();
                if (hits.Count != s.Expected || s.With == null)
                {
                    if (told.Add(what)) Plugin.Log.LogWarning($"{what}: {hits.Count} read(s) of {s.Name} where {s.Expected} were expected; left as in the flat game (body facing).");
                    return code;
                }
                foreach (var i in hits) found.Add(new KeyValuePair<CodeInstruction, MethodInfo>(i, s.With));
            }
            foreach (var kv in found)
            {
                kv.Key.opcode = OpCodes.Call; // labels and exception blocks stay on the instruction
                kv.Key.operand = kv.Value;
            }
            if (told.Add(what)) Plugin.Log.LogInfo($"{what} in VR: from {source} ({found.Count} read(s) of the body's facing swapped).");
            return code;
        }

        // ---- What the game reads in VR

        /// <summary>The dodge's aim line (the game reads its position and forward): the barrel's line in VR.</summary>
        public static Transform AimLine(Player p)
        {
            if (!InVR || !Barrel(p, out Vector3 from, out Vector3 dir)) return p.cameraControls;
            if (aimProxy == null) aimProxyFrame = -1; // a new proxy has no pose yet
            Transform t = Proxy(ref aimProxy, "SulfurVR barrel line");
            if (aimProxyFrame != lineFrame)
            {
                t.SetPositionAndRotation(from, Quaternion.LookRotation(dir));
                aimProxyFrame = lineFrame;
            }
            return t;
        }

        /// <summary>Where the looked-at ray starts (the game also checks it for null): the real eyes in VR.</summary>
        public static Transform GazeFrom(Player p)
        {
            if (!UseHead(p, out Vector3 pos, out Quaternion rot)) return p.cameraRoot;
            Transform t = Proxy(ref gazeProxy, "SulfurVR head gaze");
            t.SetPositionAndRotation(pos, rot);
            return t;
        }

        /// <summary>The looked-at ray's direction: the real gaze in VR.</summary>
        public static Vector3 GazeDirection(Player p, bool flat)
        {
            if (!UseHead(p, out _, out Quaternion rot)) return p.DirectionLooking(flat);
            Vector3 f = rot * Vector3.forward;
            return flat ? Vector3.ProjectOnPlane(f, Vector3.up) : f;
        }

        /// <summary>The parry cone's axis (the game flattens its forward): the head's flat facing in VR.</summary>
        public static Transform Facing(Player p)
        {
            if (!UseHead(p, out Vector3 pos, out Quaternion rot)) return p.cameraControls;
            Transform t = Proxy(ref facingProxy, "SulfurVR head facing");
            t.SetPositionAndRotation(pos, Quaternion.LookRotation(HeadFlat(rot)));
            return t;
        }

        /// <summary>The head's flat facing. Looking almost straight up or down, the top of the head tells it.</summary>
        internal static Vector3 HeadFlat(Quaternion head)
        {
            Vector3 f = head * Vector3.forward;
            var flat = new Vector3(f.x, 0f, f.z);
            if (flat.sqrMagnitude < 0.0025f)
            {
                Vector3 u = head * Vector3.up * (f.y > 0f ? -1f : 1f);
                flat = new Vector3(u.x, 0f, u.z);
            }
            return flat.sqrMagnitude > 1e-8f ? flat.normalized : Vector3.forward;
        }

        /// <summary>The game's checks read the head (VR, and a head drawn on the player camera lately), or the body.</summary>
        private static bool UseHead(Player p, out Vector3 pos, out Quaternion rot)
        {
            if (InVR) return HeadPose(p, out pos, out rot);
            pos = Vector3.zero;
            rot = Quaternion.identity;
            return false;
        }

        /// <summary>The head as HeadRig last drew it on the player camera, moved and turned with the play space since.</summary>
        internal static bool HeadPose(Player p, out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero;
            rot = Quaternion.identity;
            if (p == null || !ReferenceEquals(p, headPlayer) || Time.frameCount - headFrame > 5 || p.cameraControls == null) return false;
            if (HeadFrame(p, out Vector3 origin, out Quaternion yaw) != headInPlay) return false; // the follow switched: next render
            pos = origin + yaw * headLocalPos;
            rot = yaw * headLocalRot;
            return true;
        }

        // The body's yaw as HeadRig turns the head with it.
        private static Quaternion BodyYaw(Player p) => Quaternion.Euler(0f, p.cameraControls.eulerAngles.y, 0f);

        // The frame the head is kept in: the play space (true), or the body's feet and yaw without the follow (false).
        private static bool HeadFrame(Player p, out Vector3 origin, out Quaternion yaw)
        {
            if (BodyFollow.PlayFrame(out origin, out yaw)) return true;
            origin = p.transform.position;
            yaw = BodyYaw(p);
            return false;
        }

        /// <summary>The barrel's line as last drawn, if the gun held is the one drawn in the hand.</summary>
        internal static bool Barrel(Player p, out Vector3 from, out Vector3 dir)
        {
            from = dir = Vector3.zero;
            if (p == null || lineWeapon == null || Time.frameCount - lineFrame > 3) return false;
            if (p.equipmentManager == null || !ReferenceEquals(p.equipmentManager.CurrentHoldable, lineWeapon)) return false;
            from = lineFrom;
            dir = lineDir;
            return true;
        }

        private static Transform Proxy(ref Transform t, string name)
        {
            if (t == null)
            {
                var go = new GameObject(name) { hideFlags = HideFlags.HideAndDontSave };
                DontDestroyOnLoad(go);
                t = go.transform;
            }
            return t;
        }

        // ---- Component: the barrel's line and the head as drawn, test commands

        private void Awake()
        {
            // After HeadRig's (added first): it places the head and the hands right before rendering.
            Application.onBeforeRender += BeforeRender;
            Dev.DevCommands.Register("enemyreact", Command);
        }

        private void OnDestroy() => Application.onBeforeRender -= BeforeRender;

        // An exception here would also stop the handlers after this one: none leaves.
        private static bool renderFailed;
        private static void BeforeRender()
        {
            try { CacheBarrel(); }
            catch (Exception e) { lineWeapon = null; RenderFailed(e); }
            try { CacheHead(); }
            catch (Exception e) { headPlayer = null; RenderFailed(e); }
        }

        private static void RenderFailed(Exception e)
        {
            if (renderFailed) return;
            renderFailed = true;
            Plugin.Log.LogWarning("[enemyreact] reading the barrel or the head failed, the body is used meanwhile: " + e);
        }

        private static void CacheBarrel()
        {
            var w = Hands.HandRig.Held as Weapon;
            if (!XRBoot.Active || w == null || w.BarrelTransform == null || w.owner == null || !w.owner.isPlayer) { lineWeapon = null; return; }
            Vector3 dir = Hands.HandRig.VisibleForward(w);
            if (dir.sqrMagnitude < 1e-6f) { lineWeapon = null; return; }
            lineWeapon = w;
            lineFrom = w.BarrelPosition;
            lineDir = dir.normalized;
            lineFrame = Time.frameCount;
        }

        private static void CacheHead()
        {
            Player p = XRBoot.Active ? Gm()?.PlayerScript : null;
            // Only a head HeadRig has just put on the player camera (not a menu or cinematic camera, nor the theater).
            if (p == null || p.playerCamera == null || p.cameraControls == null || !HeadRig.HasPose || Cinema.Active || HeadRig.RenderCamera != p.playerCamera)
            {
                headPlayer = null;
                return;
            }
            headInPlay = HeadFrame(p, out Vector3 origin, out Quaternion yaw);
            Quaternion toFrame = Quaternion.Inverse(yaw);
            headLocalPos = toFrame * (HeadRig.HeadWorldPosition - origin);
            headLocalRot = toFrame * HeadRig.HeadWorldRotation;
            headPlayer = p;
            headFrame = Time.frameCount;
        }

        private void Update()
        {
            if (god)
            {
                try { KeepAlive(); }
                catch (Exception e) { god = false; Plugin.Log.LogWarning("[enemyreact] keeping the player alive stopped: " + e.Message); }
            }
            if (!tracking) return;
            try { Track(); }
            catch (Exception e) { tracking = false; Plugin.Log.LogWarning("[enemyreact] head tracking stopped: " + e.Message); }
        }

        // enemyreact                       the sources, and for the nearest enemies what each reaction sees
        // enemyreact probe <yaw> <pitch> <m>  a virtual enemy's centre that far from the eyes, degrees right of and above
        //                                  the body's facing: would it dodge, is it looked at, is it in the parry cone
        // enemyreact spawn <UnitIds name>  an enemy 6 m ahead of the head (Dev/TestBench), e.g. GoblinSpearman, GhostWraith
        // enemyreact track <yaw> <pitch>|off  the fake head kept on the nearest enemy plus that offset (degrees right, up);
        //                                  set before a spawn, it takes the enemy as soon as it is there
        // enemyreact face <deg>            the body turned so that the nearest enemy is that many degrees right of it
        // enemyreact parry <deg> [open]    the game's own parry check (as patched) for a melee attack that many degrees
        //                                  right of the body's facing, on the weapon held; "open" opens a closed parry
        //                                  window for that one check (a weapon that parries only)
        // enemyreact god on|off            the player kept at full health (enemies still target and hit it)
        // enemyreact body on|off           the flat game's sources (the body) again, for a before/after in the same run
        private static string Command(string[] a)
        {
            switch (a.Length > 0 ? a[0] : "")
            {
                case "":
                    return Report();
                case "probe":
                    if (a.Length < 4) throw new Exception("enemyreact probe <yaw> <pitch> <distance>");
                    return Probe(Num(a[1]), Num(a[2]), Num(a[3]));
                case "spawn":
                    return Dev.TestBench.Spawn(a.Length > 1 ? a[1] : "GoblinSpearman");
                case "track":
                    if (a.Length > 1 && a[1] == "off")
                    {
                        tracking = false;
                        HeadRig.TestYaw = HeadRig.TestPitch = 0f;
                        return "head tracking off, fake head ahead";
                    }
                    tracking = true;
                    trackAppliedFrame = -1;
                    trackOffset = new Vector2(a.Length > 1 ? Num(a[1]) : 0f, a.Length > 2 ? Num(a[2]) : 0f);
                    return $"fake head kept on the nearest enemy, {trackOffset.x:0} deg right and {trackOffset.y:0} deg up of it";
                case "face":
                    return Face(a.Length > 1 ? Num(a[1]) : 0f);
                case "parry":
                    if (a.Length < 2) throw new Exception("enemyreact parry <deg right of the body> [open]");
                    return ParryCheck(Num(a[1]), a.Length > 2 && a[2] == "open");
                case "god":
                    god = !(a.Length > 1 && a[1] == "off");
                    return god ? "player kept at full health" : "player takes damage again";
                case "body":
                    BodySources = a.Length > 1 && a[1] == "on";
                    return BodySources ? "reactions read the body (flat game's sources)" : "reactions read the barrel and the head";
                default:
                    throw new Exception("enemyreact [probe <yaw> <pitch> <m> | spawn <unit> | track <yaw> <pitch>|off | face <deg> | parry <deg> [open] | god on|off | body on|off]");
            }
        }

        private static float Num(string s) => float.Parse(s, Inv);

        private static GameManager Gm() => StaticInstance<GameManager>.Instance;

        private static Player PlayerOrThrow()
        {
            Player p = Gm()?.PlayerScript;
            if (p == null) throw new Exception("no player");
            return p;
        }

        // ---- Geometry shared by the logs and the reports (the game's own formulas, from the sources it reads now)

        /// <summary>The aim line the dodge reads now, and which source it is.</summary>
        private static string DodgeLine(Player p, out Vector3 from, out Vector3 dir)
        {
            if (InVR && Barrel(p, out from, out dir)) return "barrel";
            from = p.cameraControls.position;
            dir = p.cameraControls.forward;
            return "body";
        }

        /// <summary>The looked-at ray the game's check reads now (GazeFrom, GazeDirection), and which source it is.</summary>
        private static string EyeRay(Player p, out Vector3 from, out Vector3 dir)
        {
            if (UseHead(p, out from, out Quaternion rot))
            {
                dir = rot * Vector3.forward;
                return "head";
            }
            from = p.cameraRoot.position;
            dir = p.DirectionLooking(false);
            return NoHead();
        }

        /// <summary>The parry cone's flat axis the game's check reads now (Facing), and which source it is.</summary>
        private static string FacingSource(Player p, out Vector3 flat)
        {
            if (UseHead(p, out _, out Quaternion rot))
            {
                flat = HeadFlat(rot);
                return "head";
            }
            flat = BodyFlat(p);
            return NoHead();
        }

        private static string NoHead() => InVR ? "body (no head drawn)" : "body";

        /// <summary>How far an enemy's centre is from an aim line, as the dodge measures it (along the line from its
        /// feet); infinity if it is behind.</summary>
        private static float OffLine(Vector3 from, Vector3 dir, Vector3 feet, Vector3 centre)
        {
            dir = dir.normalized;
            float t = Vector3.Dot(feet - from, dir);
            return t < 0f ? float.PositiveInfinity : Vector3.Distance(centre, from + dir * t);
        }

        // The enemy's mover (an A* Pathfinding RichAI, an assembly the mod does not reference): read by name.
        private static object Nav(AiAgent a)
        {
            object nav = NavAgent?.GetValue(a);
            return nav is UnityEngine.Object o && o != null ? nav : null;
        }

        private static object Member(object obj, string name)
        {
            if (obj == null) return null;
            var prop = AccessTools.Property(obj.GetType(), name);
            if (prop != null) return prop.GetValue(obj);
            return AccessTools.Field(obj.GetType(), name)?.GetValue(obj);
        }

        /// <summary>Half the enemy's height, as the dodge takes its centre (1 m without a mover).</summary>
        private static float HalfHeight(AiAgent a) => Member(Nav(a), "height") is float h ? h * 0.5f : 1f;

        /// <summary>The enemy's dodge settings (its mover holds them).</summary>
        private static AIVelocityModifier Modifier(Npc n) =>
            Member(Nav(n.AiAgent), "velocityModifier") as AIVelocityModifier ?? n.GetComponentInChildren<AIVelocityModifier>(true);

        private static Vector3 Centre(AiAgent a) => a.transform.position + Vector3.up * HalfHeight(a);

        private static Vector3 BodyFlat(Player p) => Flat(p.cameraControls.forward);

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z).normalized;

        /// <summary>Degrees right of the body's facing, and up.</summary>
        private static string Dir(Player p, Vector3 d)
        {
            d = d.normalized;
            float yaw = Mathf.DeltaAngle(p.cameraControls.eulerAngles.y, Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg);
            float up = Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)) * Mathf.Rad2Deg;
            return $"{yaw:0} deg right, {up:0} up";
        }

        private static string Off(float d) => float.IsInfinity(d) ? "behind" : d.ToString("0.00", Inv) + " m";

        private static string Clean(string s) => s.Replace("(Clone)", "").Trim();

        // Enemies by their UnitIds name, as "enemyreact spawn" takes them (GoblinSpearman, GhostWraith...).
        private static Dictionary<ushort, string> unitNames;

        private static string Name(Component c)
        {
            Unit unit = c is AiAgent a ? a.Owner : c as Unit;
            if (unit == null) return c != null ? Clean(c.name) : "?";
            if (unitNames == null)
            {
                unitNames = new Dictionary<ushort, string>();
                foreach (var f in typeof(UnitIds).GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (f.GetValue(null) is UnitId id && !unitNames.ContainsKey(id.value)) unitNames[id.value] = f.Name;
            }
            return unit.unitSO != null && unitNames.TryGetValue(unit.unitSO.id.value, out string n) ? n : Clean(unit.name);
        }

        private static Npc Nearest(Player p, float within)
        {
            Npc best = null;
            float bestSq = within * within;
            foreach (var n in Gm().aliveNpcs)
            {
                if (n == null || n.AiAgent == null || !n.gameObject.activeInHierarchy) continue;
                float d = (n.transform.position - p.transform.position).sqrMagnitude;
                if (d < bestSq) { bestSq = d; best = n; }
            }
            return best;
        }

        private static readonly RaycastHit[] rayHits = new RaycastHit[10];

        /// <summary>The looked-at test of AiAgent.IsPlayerLooking for a given ray.</summary>
        private static bool LooksAt(AiAgent a, Vector3 from, Vector3 dir)
        {
            if (a.Owner == null) return false;
            int n = Physics.RaycastNonAlloc(new Ray(from, dir), rayHits, Mathf.Min(Vector3.Distance(from, a.Owner.transform.position) + 0.5f, 20f), a.hitboxMask);
            for (int i = 0; i < n; i++)
            {
                var hm = rayHits[i].collider != null ? rayHits[i].collider.GetComponent<Hitmesh>() : null;
                if (hm != null && hm.GetParentOwner() == a.Owner) return true;
            }
            return false;
        }

        private static float ParryHalf(Player p)
        {
            var w = p.equipmentManager != null ? p.equipmentManager.CurrentHoldable as Weapon : null;
            return (w != null ? w.ParryAngle : 90f) * 0.5f;
        }

        // ---- Reports (dev command)

        private static string Sources(Player p)
        {
            var sb = new StringBuilder();
            sb.Append(InVR ? "sources: barrel and head" : XRBoot.Active ? "sources: body (test switch)" : "sources: body (flat)");
            if (god) sb.Append(" (player kept alive)");
            var held = p.equipmentManager != null ? p.equipmentManager.CurrentHoldable : null;
            sb.Append("; held ").Append(held != null ? Clean(held.name) : "nothing");
            string src = DodgeLine(p, out Vector3 from, out Vector3 dir);
            sb.Append($"; aim line from the {src}: {Dir(p, dir)}");
            if (Barrel(p, out Vector3 bf, out Vector3 bd)) sb.Append($" (barrel {Dir(p, bd)}, {Vector3.Distance(bf, p.cameraControls.position):0.00} m from the body's eye)");
            if (HeadPose(p, out _, out Quaternion head)) sb.Append($"; head gaze {Dir(p, head * Vector3.forward)}");
            else sb.Append("; no head drawn");
            string gsrc = EyeRay(p, out _, out Vector3 gaze);
            sb.Append($"; looked-at ray from the {gsrc}: {Dir(p, gaze)}");
            string fsrc = FacingSource(p, out Vector3 face);
            sb.Append($"; parry cone +-{ParryHalf(p):0} deg around the {fsrc}'s facing, {Dir(p, face)}");
            if (held is Weapon w && (w.CanParry(MeleeParryTypes.Melee) || w.CanParry(MeleeParryTypes.Ranged))) sb.Append(" (parry window open)");
            return sb.ToString();
        }

        private static string Report()
        {
            Player p = PlayerOrThrow();
            var sb = new StringBuilder(Sources(p));
            var npcs = Gm().aliveNpcs.Where(n => n != null && n.AiAgent != null && n.gameObject.activeInHierarchy)
                                     .OrderBy(n => (n.transform.position - p.transform.position).sqrMagnitude).Take(8).ToList();
            if (npcs.Count == 0) sb.Append("; no enemy alive");
            foreach (var n in npcs) sb.Append(" | ").Append(Enemy(p, n));
            return sb.ToString();
        }

        private static string Enemy(Player p, Npc n)
        {
            AiAgent a = n.AiAgent;
            Vector3 feet = a.transform.position, c = Centre(a);
            var sb = new StringBuilder($"{Name(a)} {Vector3.Distance(p.transform.position, feet):0.0} m, {Dir(p, c - p.transform.position)}{(a.targetIsPlayer ? ", after you" : "")}");

            var mod = Modifier(n);
            string src = DodgeLine(p, out Vector3 from, out Vector3 dir);
            float off = OffLine(from, dir, feet, c);
            float offBody = OffLine(p.cameraControls.position, p.cameraControls.forward, feet, c);
            if (mod == null) sb.Append($": no dodge; {src} line {Off(off)} off (body {Off(offBody)})");
            else
            {
                sb.Append($": dodge {(mod.canDodge ? "on" : "off")}{(mod.canDodge && mod.NpcBlockDodgeCriterias(n) ? " (blocked now)" : "")}{(mod.isDodging ? ", dodging" : "")}");
                sb.Append($", in line {mod.sightTimer:0.00} of {mod.timeUntilAimDodge:0.00} s; {src} line {Off(off)} off, body line {Off(offBody)} (under {mod.distanceToAimDodge:0.00} m)");
            }

            // The game's check with the sources it reads now (not called: its own calls come from FixedUpdate).
            string gsrc = EyeRay(p, out Vector3 eye, out Vector3 gaze);
            bool looked = LooksAt(a, eye, gaze);
            string headRay = HeadPose(p, out Vector3 hp, out Quaternion hr) ? (LooksAt(a, hp, hr * Vector3.forward) ? "yes" : "no") : "no head drawn";
            bool bodyRay = LooksAt(a, p.cameraRoot.position, p.DirectionLooking(false));
            string last = lookLogged.TryGetValue(a.GetInstanceID(), out bool was) ? $"; its last check said {(was ? "yes" : "no")}" : "";
            sb.Append($"; looked at {(looked ? "yes" : "no")} by the {gsrc} (head ray {headRay}, body ray {(bodyRay ? "yes" : "no")}{last})");

            Vector3 to = c - p.transform.position;
            to.y = 0f;
            float half = ParryHalf(p);
            string fsrc = FacingSource(p, out Vector3 face);
            float f = Vector3.Angle(face, to), body = Vector3.Angle(BodyFlat(p), to);
            sb.Append($"; parry: {f:0} deg off the {fsrc}'s facing ({(f <= half ? "in" : "out")}), {body:0} off the body's ({(body <= half ? "in" : "out")})");
            return sb.ToString();
        }

        private static string Probe(float yaw, float pitch, float dist)
        {
            Player p = PlayerOrThrow();
            string gsrc = EyeRay(p, out Vector3 gazeFrom, out Vector3 gaze);
            Vector3 centre = gazeFrom + Quaternion.Euler(-pitch, p.cameraControls.eulerAngles.y + yaw, 0f) * Vector3.forward * dist;
            Vector3 feet = centre - Vector3.up; // a 2 m enemy
            const float dodgeUnder = 1f;        // AIVelocityModifier's default (each enemy's own is in the report)

            string src = DodgeLine(p, out Vector3 from, out Vector3 dir);
            float off = OffLine(from, dir, feet, centre);
            float offBody = OffLine(p.cameraControls.position, p.cameraControls.forward, feet, centre);
            string In(bool b) => b ? "IN" : "out";

            Vector3 bodyFrom = p.cameraRoot.position, bodyGaze = p.DirectionLooking(false);
            float gazeAngle = Vector3.Angle(gaze, centre - gazeFrom), bodyAngle = Vector3.Angle(bodyGaze, centre - bodyFrom);
            float gazeOff = OffLine(gazeFrom, gaze, centre, centre), bodyGazeOff = OffLine(bodyFrom, bodyGaze, centre, centre);

            Vector3 to = centre - p.transform.position;
            to.y = 0f;
            float half = ParryHalf(p);
            string fsrc = FacingSource(p, out Vector3 facing);
            float face = Vector3.Angle(facing, to), bodyFace = Vector3.Angle(BodyFlat(p), to);

            return $"probe {yaw:0} deg right, {pitch:0} up, {dist:0.0} m from the eyes: " +
                   $"dodge (under {dodgeUnder:0.00} m) {src} line {Off(off)} {In(off < dodgeUnder)}, body line {Off(offBody)} {In(offBody < dodgeUnder)}; " +
                   $"gaze {gsrc} {gazeAngle:0.0} deg off it ({Off(gazeOff)}), body {bodyAngle:0.0} deg ({Off(bodyGazeOff)}); " +
                   $"parry cone +-{half:0}: {fsrc} {face:0} deg {In(face <= half)}, body {bodyFace:0} deg {In(bodyFace <= half)}";
        }

        // ---- Test runs: the fake head kept on an enemy, the body turned, a parry tried, the player kept alive

        private static void Track()
        {
            Player p = Gm()?.PlayerScript;
            if (p == null || p.cameraControls == null) return;
            Npc target = Nearest(p, 40f);
            if (target == null) return;
            bool drawn = HeadPose(p, out Vector3 eye, out Quaternion head);
            if (drawn && headFrame < trackAppliedFrame) return; // the last correction is not drawn yet
            if (!drawn) eye = p.cameraRoot.position;
            Vector3 to = Centre(target.AiAgent) - eye;
            if (to.sqrMagnitude < 1e-4f) return;
            to.Normalize();
            float bodyYaw = p.cameraControls.eulerAngles.y;
            float wantYaw = Mathf.DeltaAngle(bodyYaw, Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg) + trackOffset.x;
            float wantUp = Mathf.Asin(Mathf.Clamp(to.y, -1f, 1f)) * Mathf.Rad2Deg + trackOffset.y;
            if (drawn)
            {
                // Closed loop on the head drawn last (whatever the null headset's own pose and calibration add).
                Vector3 f = head * Vector3.forward;
                float haveYaw = Mathf.DeltaAngle(bodyYaw, Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg);
                float haveUp = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
                HeadRig.TestYaw = Mathf.DeltaAngle(0f, HeadRig.TestYaw + Mathf.DeltaAngle(haveYaw, wantYaw));
                HeadRig.TestPitch = Mathf.Clamp(HeadRig.TestPitch - (wantUp - haveUp), -80f, 80f); // the fake head's pitch is down
            }
            else
            {
                // No head drawn yet (no pose without a fake angle): straight to the angles, the loop corrects next.
                HeadRig.TestYaw = Mathf.DeltaAngle(0f, wantYaw);
                HeadRig.TestPitch = Mathf.Clamp(-wantUp, -80f, 80f);
            }
            if (HeadRig.TestYaw == 0f && HeadRig.TestPitch == 0f) HeadRig.TestYaw = 0.01f; // keep a pose without tracking
            trackAppliedFrame = Time.frameCount;
        }

        private static string Face(float right)
        {
            Player p = PlayerOrThrow();
            Npc n = Nearest(p, 40f);
            if (n == null) throw new Exception("no enemy within 40 m");
            Vector3 to = n.transform.position - p.transform.position;
            float turn = Mathf.DeltaAngle(p.cameraControls.eulerAngles.y, Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg - right);
            HeadRig.Turn(turn);
            return $"body turned {turn:0} deg: {Name(n.AiAgent)} {right:0} deg right of its facing";
        }

        private static string ParryCheck(float right, bool open)
        {
            Player p = PlayerOrThrow();
            Unit u = Gm().PlayerUnit;
            var w = Gm().EquipmentManager != null ? Gm().EquipmentManager.CurrentHoldable as Weapon : null;
            if (u == null || w == null) return "no weapon in hand";
            const MeleeParryTypes type = MeleeParryTypes.Melee;
            string held = Clean(w.name);
            bool wasOpen = w.CanParry(type);
            int parries = w.currentParries;
            MeleeParryTypes types = w.activeParryTypes;
            if (!wasOpen)
            {
                if (!open) return $"{held}: parry window closed (\"open\" opens it for one check)";
                var def = w.weaponDefinition;
                GameObject effect = def == null ? null : w.InAlternativeState ? def.alternativeParryEffectPrefab : def.parryEffectPrefab;
                if (effect == null) return $"{held}: parry window closed and no parry effect (a weapon that does not parry)";
                w.currentParries = 1;
                w.activeParryTypes = type;
            }
            Vector3 at = u.transform.position + Quaternion.Euler(0f, p.cameraControls.eulerAngles.y + right, 0f) * Vector3.forward * 1.5f + Vector3.up;
            bool parried;
            try { parried = u.TryParryWithWeapon(at, type, null); } // the game's own check, as patched
            finally
            {
                if (!wasOpen) { w.currentParries = parries; w.activeParryTypes = types; }
            }
            Vector3 to = at - u.transform.position;
            to.y = 0f;
            string fsrc = FacingSource(p, out Vector3 face);
            return $"attack {right:0} deg right of the body on {held} ({(wasOpen ? "its parry window open" : "window opened for this check")}): " +
                   $"{Vector3.Angle(face, to):0} deg off the {fsrc}'s facing, {Vector3.Angle(BodyFlat(p), to):0} off the body's; " +
                   $"cone +-{w.ParryAngle * 0.5f:0}: {(parried ? "parried" : "not parried")}";
        }

        private static void KeepAlive()
        {
            Unit u = Gm()?.PlayerUnit;
            if (u == null || u.Stats == null || !u.IsAlive) return;
            float max = u.Stats.GetAttribute(EntityAttributes.Stat_MaxHealth);
            if (max > 0f && u.GetCurrentHealth() < max) u.Stats.SetStatus(EntityAttributes.Status_CurrentHealth, max);
        }

        // ---- Test runs: logs from inside the game's own checks

        private static readonly Dictionary<int, float> dodgeLogged = new Dictionary<int, float>();
        private static readonly Dictionary<int, bool> lookLogged = new Dictionary<int, bool>();

        // A test log must never break the enemy's own code: any failure is logged once and the log stops.
        private static bool logsFailed;
        private static void LogFailed(Exception e)
        {
            if (logsFailed) return;
            logsFailed = true;
            Plugin.Log.LogWarning("[enemyreact] test log failed, no more of them: " + e);
        }

        private static void LogDodge(AIVelocityModifier __instance, AiAgent agent, bool __result)
        {
            if (logsFailed) return;
            try { DodgeLog(__instance, agent, __result); }
            catch (Exception e) { LogFailed(e); }
        }

        private static void DodgeLog(AIVelocityModifier mod, AiAgent agent, bool dodging)
        {
            if (!dodging || !mod.isDodging || agent == null) return;
            int id = mod.GetInstanceID();
            if (dodgeLogged.TryGetValue(id, out float t) && t == mod.dodgeTimer) return; // this dodge is logged
            dodgeLogged[id] = mod.dodgeTimer;
            Player p = Gm()?.PlayerScript;
            if (p == null) return;
            Vector3 feet = agent.transform.position, c = Centre(agent);
            string src = DodgeLine(p, out Vector3 from, out Vector3 dir);
            float off = OffLine(from, dir, feet, c);
            float offBody = OffLine(p.cameraControls.position, p.cameraControls.forward, feet, c);
            Plugin.Log.LogInfo($"[enemyreact] dodge: {Name(agent)} sidesteps after {mod.timeUntilAimDodge:0.00} s in the aim line; " +
                               $"{Off(off)} off the {src}'s line (aim {Dir(p, dir)}), {Off(offBody)} off the body's (under {mod.distanceToAimDodge:0.00} m dodges); " +
                               $"it is {Dir(p, c - from)} of the aim's start.");
        }

        private static void LogLook(AiAgent __instance, bool __result)
        {
            if (logsFailed) return;
            try { LookLog(__instance, __result); }
            catch (Exception e) { LogFailed(e); }
        }

        private static void LookLog(AiAgent agent, bool looked)
        {
            int id = agent.GetInstanceID();
            if (lookLogged.TryGetValue(id, out bool was) && was == looked) return;
            lookLogged[id] = looked;
            Player p = Gm()?.PlayerScript;
            if (p == null) return;
            Vector3 c = Centre(agent);
            string src = EyeRay(p, out Vector3 from, out Vector3 gaze); // what the check just read
            float off = Vector3.Angle(gaze, c - from);
            float body = Vector3.Angle(p.DirectionLooking(false), c - p.cameraRoot.position);
            Plugin.Log.LogInfo($"[enemyreact] look: {Name(agent)} {(looked ? "looked at" : "not looked at")} by the {src}: " +
                               $"its centre {off:0} deg off the {src}'s gaze, {body:0} deg off the body's facing.");
        }

        private static void ParryBefore(Unit __instance, Vector3 attackingPosition, MeleeParryTypes parryType, Unit attackingUnit, out string __state)
        {
            __state = null;
            if (logsFailed) return;
            try { __state = ParryLog(__instance, attackingPosition, parryType, attackingUnit); }
            catch (Exception e) { LogFailed(e); }
        }

        private static string ParryLog(Unit unit, Vector3 attackingPosition, MeleeParryTypes parryType, Unit attackingUnit)
        {
            var gm = Gm();
            Player p = gm?.PlayerScript;
            if (!unit.isPlayer || p == null || gm.EquipmentManager == null || !(gm.EquipmentManager.CurrentHoldable is Weapon w) || !w.CanParry(parryType)) return null;
            Vector3 to = attackingPosition - unit.transform.position;
            to.y = 0f;
            string src = FacingSource(p, out Vector3 face); // what the check reads next
            float f = Vector3.Angle(face, to), body = Vector3.Angle(BodyFlat(p), to);
            // The game's damage path passes the player itself as the attacker.
            string by = attackingUnit != null && attackingUnit != unit ? " by " + Name(attackingUnit) : "";
            return $"{parryType} attack{by} {f:0} deg off the {src}'s facing, {body:0} deg off the body's; " +
                   $"cone +-{w.ParryAngle * 0.5f:0} deg ({Clean(w.name)})";
        }

        private static void ParryAfter(bool __result, string __state)
        {
            if (__state != null) Plugin.Log.LogInfo($"[enemyreact] parry: {__state}: {(__result ? "parried" : "not parried")}.");
        }
    }
}
