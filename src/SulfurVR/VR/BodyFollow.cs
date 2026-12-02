using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using CMF;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Movement;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.Weapons;
using UnityEngine;

namespace SulfurVR.VR
{
    // The body goes where the real head goes, so the player is seen, shot at and hit where they look from.
    //
    // Flat, enemies look and shoot at the game's eye (Unit.EyesPosition and Unit.GetPositionToAimAt both return
    // Player.cameraControls, the camera's pivot on the body) and hit the body's hitbox. In VR the camera is the real
    // head, which leans and steps away from the body: without this, a player could look around a corner, or through a
    // wall with the head pushed into it, while enemies still saw and hit the body behind cover.
    //
    // - Body: each physics step, after the game's walker has set its velocity, the body is moved toward the head's
    //   horizontal position, swept with its own capsules against what they collide with (walls, props, units), sliding
    //   along what stops it. It never goes up or down a step, a crate or a ledge by itself (step by step, the ground
    //   its own sensor would find there may only rise or drop as a walkable slope under both ends explains, beyond
    //   StepTol a step and MaxRise net, ups and downs cancelling), and never follows in the air. The camera does not
    //   move: it is placed from a play-space origin (the body minus how far it followed the head), so only the stick,
    //   falls and the game's own pushes move the view. Turning keeps the head where it is; the car cornering turns it with the seat.
    // - Eye: the game's eye for the player is the real head, pulled back out of any wall or prop it is in (enemies
    //   neither see through the wall nor lose the player when the head is in it), and at most LeanFadeFull past the
    //   body's side. The game's own spawn checks for thrown items (a sphere cast from the eye to the hand) keep the
    //   body's eye, as flat: a sphere cast misses a wall its start already touches, and the head can be that close.
    // - Hitbox: shifted under the head when the body could not follow (leaning over a crate) and stretched up to the
    //   head when the real head is higher than the game's crouch, so whatever enemies aim at can be hit; let through
    //   loose things (no collision with them while it overlaps them) rather than shoving them or staying back.
    // - View: the head in a wall or a prop (sphere cast from the body to the head) fades the view to black with its
    //   depth; so does a head more than LeanFadeFrom past the body's side while the world runs and the body is not
    //   catching up (blocked, or not following: ladder, water, car, a dialog or a hold-to-use). A frozen world (pause,
    //   inventory) never fades for the lean: nothing moves there, and the body catches up (or the fade comes) on resume.
    [DefaultExecutionOrder(10001)] // FixedUpdate after the game's walker (default order) has set the body's velocity
    internal sealed class BodyFollow : MonoBehaviour
    {
        public static BodyFollow Instance { get; private set; }

        private const float DeadZone = 0.015f;       // m the head moves before the body follows
        private const float MaxSpeed = 6f;           // m/s the body may catch up at
        private const float Shrink = 0.01f;          // the sweep's capsule is that much thinner (resting contacts)
        private const float Skin = 0.01f;            // and stops that much short of what it hits
        private const float MaxRise = 0.05f;         // m net the ground under the body may rise or drop through following
        private const float StepTol = 0.02f;         // m of that in one physics step (a seam, a threshold): no step
        // The head past the body's side (the widest body capsule's radius from its axis): the view starts to darken
        // there and is black at the second, when the body is not catching up. The eye and the hitbox go no further.
        private const float LeanFadeFrom = 0.30f, LeanFadeFull = 0.50f;
        // The head's sphere for the view and eye checks, and how far it may be pushed past its contact: the view
        // starts to darken with the head 10 cm from a surface and is black at 5 cm (an eye is 3 cm off the head's
        // centre and draws from 3 cm in front of it).
        private const float ViewRadius = 0.12f;
        private const float FadeStart = 0.02f, FadeFull = 0.07f;
        private const float FadeRelease = 0.15f;     // s to clear the black once the head is out (none to set it)
        private const float HeadTop = 0.12f;         // the hitbox reaches this far above the eye
        private const float TeleportSq = 1.5f * 1.5f;
        private const float GameMoveSq = 0.001f * 0.001f; // the game moved the body itself (stick, push, platform)

        private enum Why { None, Off, NoPlayer, NoPose, Cutscene, NoGame, NotRunning, Dead, CameraOff, WalkerOff, Ladder, Kinematic, Locked, Airborne }
        private enum Block { None, Wall, StepUp, StepDown, Ledge }

        private bool followOn = true; // dev command "headbody off" (A/B tests): the old camera, eye and hitbox

        // The player
        private Player player;
        private ExtendedAdvancedWalkerController walker;
        private Mover mover;
        private Rigidbody rig;
        private Transform body;
        private CapsuleCollider moveCap, hitbox;
        private readonly List<CapsuleCollider> bodyCaps = new List<CapsuleCollider>();
        private readonly List<int> capMasks = new List<int>();
        private int viewMask, hitMask;
        private float bodyR;                   // the widest body capsule's radius: the body's side from its axis
        private readonly RaycastHit[] hits = new RaycastHit[24];
        private readonly Collider[] overlaps = new Collider[64];

        // Play space: the camera's horizontal anchor is the body's pivot minus "absorbed", how far the body has
        // followed the head (world, horizontal). Kept per physics step and interpolated per frame.
        private Vector3 absorbed;
        private Vector3 originLast;        // after the previous physics step
        private Quaternion lastYaw = Quaternion.identity;
        private bool haveYaw;
        // What carries the body (the car's seat) and its yaw at the last sync: its turns turn the head with it.
        private Transform carrierT;
        private Quaternion lastCarrier = Quaternion.identity;

        // "headbody off": the old placement, shifted by where the play space had the view (no jump), in the body's yaw
        private Vector3 offLocal;
        private Vector3 gameAnchorRel, lastPlayAnchor; // the game's anchor from the body's pivot, the last play anchor
        private bool haveGameAnchor;

        // Last step, for the view, the eye patch and the dev commands
        private bool following, stuck;
        private Why why = Why.NoPlayer;
        private GameState whyState;
        private Block block;
        private Collider blockCol;
        private Vector3 residual;
        private int steps, moves, blockedSteps, upSteps, downSteps, ledgeSteps;
        // The ground under the body the follow is measured from (where the game or the last follow step put it), kept
        // in its collider's space (a lift carries it; a loose body's ground stays in the world), with the slope there,
        // and the rise or drop the follow made since the game last put the body that no slope explains.
        private Collider groundRefCol;
        private Transform groundRefT;
        private bool groundRefOnT;
        private Vector3 groundRefLocal;
        private float groundRefSlope, unexplained, maxSlopeTan;
        // The ground the last successful check found at the move's end
        private Vector3 checkPoint;
        private Collider checkCol;
        private float checkSlope, checkExtra;
        private bool haveGroundRef;
        private Vector3 lastAfter;
        private bool haveAfter;

        // Last view check
        private Vector3 eye, viewHead;
        private float eyeDepth, viewDepth, lean, fade, fadeTime;
        private bool leanCounts;
        private int viewFrame = -10;

        // The hitbox as the game last set it (it changes it when crouching), and what was written over it
        private float baseHeight, writtenHeight;
        private Vector3 baseCenter, writtenCenter;
        private bool wroteHitbox;
        private Vector3 hitboxShift;
        private float hitboxStretch;
        private Collider hitboxBlocker;
        // Loose things (non-kinematic rigidbodies) the reshaped hitbox is let through instead of shoving them
        private const int MaxPassing = 32;
        private readonly List<Collider> passing = new List<Collider>(MaxPassing);

        // Inside the game's throw spawn checks: the body's eye, as flat
        private static int flatEyeScope;

        /// <summary>How black the view is because the head is in geometry or too far from the body (0..1).</summary>
        public static float ViewFade => Instance != null && Instance.viewFrame >= Time.frameCount - 1 ? Instance.fade : 0f;

        public static void Patch(Harmony h)
        {
            var eyes = AccessTools.PropertyGetter(typeof(Unit), nameof(Unit.EyesPosition));
            var aim = AccessTools.Method(typeof(Unit), nameof(Unit.GetPositionToAimAt));
            if (eyes != null) h.Patch(eyes, postfix: new HarmonyMethod(typeof(BodyFollow), nameof(PlayerEye)));
            else Plugin.Log.LogWarning("Unit.EyesPosition not found: enemies see the body, not the head.");
            if (aim != null) h.Patch(aim, postfix: new HarmonyMethod(typeof(BodyFollow), nameof(PlayerEye)));
            else Plugin.Log.LogWarning("Unit.GetPositionToAimAt not found: enemies aim at the body, not the head.");

            // A thrown item (ThrowableWeapon.Throw) and the snowman head (Weapon.SpawnOnStartShoot) are spawned at the
            // barrel, pulled back toward the eye if a sphere cast from the eye hits something on the way.
            var on = new HarmonyMethod(typeof(BodyFollow), nameof(FlatEyeOn));
            var off = new HarmonyMethod(typeof(BodyFollow), nameof(FlatEyeOff));
            foreach (var m in new[]
                     {
                         AccessTools.Method(typeof(ThrowableWeapon), nameof(ThrowableWeapon.Throw), System.Type.EmptyTypes),
                         AccessTools.Method(typeof(Weapon), "SpawnOnStartShoot", new[] { typeof(int) }),
                     })
            {
                if (m == null) { Plugin.Log.LogWarning("[headbody] a throw spawn check was not found: it sees from the head."); continue; }
                try { h.Patch(m, prefix: on, finalizer: off); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"[headbody] patch on {m.Name} failed ({e.Message}): it sees from the head."); }
            }
        }

        // Unit.EyesPosition and Unit.GetPositionToAimAt, for the player: the real head (sight rays, aim, homing...).
        private static void PlayerEye(Unit __instance, ref Vector3 __result)
        {
            if (__instance.isPlayer && flatEyeScope == 0 && TryEye(out Vector3 e)) __result = e;
        }

        private static void FlatEyeOn() => flatEyeScope++;

        private static System.Exception FlatEyeOff(System.Exception __exception)
        {
            if (flatEyeScope > 0) flatEyeScope--;
            return __exception;
        }

        /// <summary>The player's eye for the game: the head, out of geometry, within reach of the body.</summary>
        public static bool TryEye(out Vector3 e)
        {
            var self = Instance;
            bool ok = self != null && self.followOn && XRBoot.Active && HeadRig.HasPose && !Cinema.Active && self.player != null
                      && self.viewFrame >= Time.frameCount - 2;
            e = ok ? self.eye : Vector3.zero;
            return ok;
        }

        private void Awake()
        {
            Instance = this;
            Dev.DevCommands.Register("headpos", a =>
            {
                var inv = CultureInfo.InvariantCulture;
                var to = new Vector3(float.Parse(a[0], inv), float.Parse(a[1], inv), float.Parse(a[2], inv));
                float s = a.Length > 3 ? float.Parse(a[3], inv) : 0f;
                MoveTestHead(to, s);
                return $"fake head offset to {to:F2} m over {s:0.0} s";
            });
            Dev.DevCommands.Register("headbody", a =>
            {
                if (a.Length == 0) return Info();
                switch (a[0])
                {
                    case "on":
                        if (!followOn)
                        {
                            followOn = true;
                            // The play space starts where the old placement had the view (no jump); the body then
                            // follows the head from where it is.
                            if (Bind())
                            {
                                Vector3 target = body.position + (haveGameAnchor ? gameAnchorRel : Vector3.zero) + Yaw() * offLocal;
                                Vector3 a2 = rig.position + AxisOffset() - target;
                                absorbed = new Vector3(a2.x, 0f, a2.z);
                                originLast = rig.position - absorbed;
                                lastYaw = Yaw(); haveYaw = true; carrierT = null;
                                stuck = false; haveGroundRef = false;
                            }
                            offLocal = Vector3.zero;
                        }
                        return "body follows the head";
                    case "off":
                        if (followOn)
                        {
                            followOn = false;
                            // The old placement, kept where the play space had the view (no jump).
                            if (Bind() && haveGameAnchor)
                            {
                                Vector3 d = lastPlayAnchor - (body.position + gameAnchorRel);
                                offLocal = Quaternion.Inverse(Yaw()) * new Vector3(d.x, 0f, d.z);
                            }
                            RestoreHitbox();
                            fade = 0f; viewFrame = -10;
                        }
                        return "body no longer follows the head (the old camera, the body's eye, no fade)";
                    case "test": return StartTest(a.Length > 1 ? a[1] : "lean");
                    default: throw new System.Exception("headbody [on|off|test lean|step|turn|wall|recenter|wallrecenter]");
                }
            });
        }

        // ---- Binding

        private bool Bind()
        {
            var gm = StaticInstance<GameManager>.Instance;
            Player p = gm != null ? gm.PlayerScript : null;
            if (p == null || p.movement == null) { if (player != null) Unbind(); why = Why.NoPlayer; return false; }
            if (p != player) Attach(p, gm);
            return rig != null && moveCap != null;
        }

        private void Unbind()
        {
            RestoreHitbox();
            ReleasePassing(true);
            player = null; walker = null; mover = null; rig = null; body = null; moveCap = null; hitbox = null;
            bodyCaps.Clear(); capMasks.Clear();
            eye = Vector3.zero; viewFrame = -10; fade = 0f;
            carrierT = null; haveGameAnchor = false; groundRefT = null; groundRefCol = null;
        }

        private void Attach(Player p, GameManager gm)
        {
            Unbind();
            player = p;
            walker = p.movement;
            mover = walker.Mover;
            body = walker.transform;
            rig = walker.GetComponent<Rigidbody>();
            moveCap = walker.playerCollider != null ? walker.playerCollider : walker.GetComponent<CapsuleCollider>();
            hitbox = walker.hitboxCollider;
            wroteHitbox = false; hitboxBlocker = null;
            stuck = false; haveGroundRef = false; haveAfter = false; block = Block.None; blockCol = null;
            // Every solid capsule of the body's own rigidbody (the walker's capsule and the blocker around it), each
            // swept against the layers its own layer collides with.
            bodyR = 0f;
            foreach (var c in body.GetComponentsInChildren<CapsuleCollider>(true))
                if (!c.isTrigger && c.GetComponentInParent<Rigidbody>() == rig)
                {
                    bodyCaps.Add(c);
                    capMasks.Add(CollisionMask(c.gameObject.layer));
                    CapsuleWorld(c, Vector3.zero, out _, out _, out float r);
                    bodyR = Mathf.Max(bodyR, r);
                }
            int own = (1 << body.gameObject.layer) | (hitbox != null ? 1 << hitbox.gameObject.layer : 0) | (1 << 2) | (1 << UI.VRUI.PanelLayer);
            viewMask = (gm.geometryLayer.value | gm.enemyOcclusionLayers.value) & ~own;
            hitMask = hitbox != null ? CollisionMask(hitbox.gameObject.layer) : 0;
            // The slopes the follow may climb or descend with the ground: what the walker walks, at most 45 degrees.
            maxSlopeTan = Mathf.Tan(Mathf.Min(walker.slopeLimit, 45f) * Mathf.Deg2Rad);
            Reset();

            var sb = new System.Text.StringBuilder("[headbody] attached: ");
            sb.Append($"rigidbody interpolation {(rig != null ? rig.interpolation.ToString() : "none")}, kinematic {(rig != null && rig.isKinematic)}, physics step {Time.fixedDeltaTime * 1000f:0.0} ms; ");
            for (int k = 0; k < bodyCaps.Count; k++)
            {
                var c = bodyCaps[k];
                CapsuleWorld(c, Vector3.zero, out Vector3 a0, out Vector3 a1, out float r);
                sb.Append($"capsule {c.name} (layer {c.gameObject.layer}) r {r:0.00} from {Mathf.Min(a0.y, a1.y) - r - body.position.y:0.00} to {Mathf.Max(a0.y, a1.y) + r - body.position.y:0.00} m, sweeps {Layers(capMasks[k])}; ");
            }
            sb.Append($"body side {bodyR:0.00} m from the axis; ");
            if (mover != null)
            {
                var s = mover.sensor;
                sb.Append($"ground sensor {mover.sensorType}, radius {(s != null ? s.sphereCastRadius : 0f):0.00}, reach {(s != null ? s.castLength : 0f):0.00} m, step height ratio {mover.stepHeightRatio:0.00} of {mover.colliderHeight:0.00} m, thickness {mover.colliderThickness:0.00}, slope limit {walker.slopeLimit:0} deg; ");
            }
            if (hitbox != null)
            {
                var hr = hitbox.attachedRigidbody;
                sb.Append($"hitbox {hitbox.name} (layer {hitbox.gameObject.layer}, own rigidbody {(hr != null && hr != rig)}, kinematic {(hr != null && hr.isKinematic)}, trigger {hitbox.isTrigger}) r {hitbox.radius:0.00} h {hitbox.height:0.00} centre {hitbox.center:F2} dir {hitbox.direction}, touches {Layers(hitMask)}; ");
            }
            sb.Append($"walker heights stand {walker.heightWhenStanding:0.00} crouch {walker.heightWhenCrouching:0.00}, hitbox stand {walker.hitboxHeightWhenStanding:0.00} crouch {walker.hitboxHeightWhenCrouching:0.00}; ");
            sb.Append($"view blocked by {Layers(viewMask)}.");
            Plugin.Log.LogInfo(sb.ToString());
        }

        private static int CollisionMask(int layer)
        {
            int m = 0;
            for (int i = 0; i < 32; i++) if (!Physics.GetIgnoreLayerCollision(layer, i)) m |= 1 << i;
            return m & ~(1 << 2); // not Ignore Raycast
        }

        private static string Layers(int mask)
        {
            var names = new List<string>();
            for (int i = 0; i < 32; i++)
                if ((mask & (1 << i)) != 0) { string n = LayerMask.LayerToName(i); names.Add(string.IsNullOrEmpty(n) ? i.ToString() : n); }
            return string.Join("/", names);
        }

        private bool Own(Collider c) => c != null && (c.attachedRigidbody == rig || c.transform.IsChildOf(body));

        /// <summary>The camera goes back onto the body: new player, recenter.</summary>
        public void Recentered()
        {
            if (Bind()) Reset();
        }

        private void Reset()
        {
            if (player == null || rig == null) return;
            lastYaw = Yaw(); haveYaw = true;
            absorbed = HeadFlat();                 // the head right over the body's axis
            originLast = rig.position - absorbed;
            residual = Vector3.zero;
            stuck = false; haveGroundRef = false;
        }

        // ---- Frames of reference

        private static float Scale => Mathf.Max(0.1f, VRConfig.WorldScale.Value);
        private Quaternion Yaw() => Quaternion.Euler(0f, player.cameraControls.eulerAngles.y, 0f);

        // The head's horizontal offset from the calibration point, in the world.
        private Vector3 HeadFlat()
        {
            Vector3 h = HeadRig.HeadOffset;
            return Yaw() * (new Vector3(h.x, 0f, h.z) / Scale);
        }

        // Carried by something else: the car (the body is parented to its seat, the walker off) or a kinematic body.
        // The view then rides on the body's rendered transform and turns with it.
        private bool Carried() =>
            rig.isKinematic || (!walker.enabled && body.parent != null && body.GetComponentInParent<DriveableCar>() != null);

        // The seat the body rides on (the car), or null.
        private Transform Carrier() => body.parent != null && Carried() ? body.parent : null;

        // A seat's heading: its forward axis laid flat (a roll does not turn it, as for the view's Yaw()). Pitched
        // steeper than NoseFrom (a forward near vertical says little), blended into its right axis laid flat, alone past
        // NoseFull. Each axis is taken in the sense nearer the last heading (only turns from it count): a nose-over
        // never reads as half a turn.
        private const float NoseFrom = 50f, NoseFull = 70f;
        private static Quaternion FlatYaw(Transform t, Quaternion last)
        {
            Vector3 lastF = last * Vector3.forward;
            Vector3 f = t.forward;
            f.y = 0f;
            Vector3 r = Vector3.Cross(t.right, Vector3.up); // the right axis's heading, flat (right x up = forward)
            if (Vector3.Dot(f, lastF) < 0f) f = -f;
            if (Vector3.Dot(r, lastF) < 0f) r = -r;
            float w = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(Mathf.Cos(NoseFrom * Mathf.Deg2Rad), Mathf.Cos(NoseFull * Mathf.Deg2Rad), f.magnitude));
            Vector3 h = Vector3.Lerp(f.sqrMagnitude > 1e-8f ? f.normalized : Vector3.zero, r.sqrMagnitude > 1e-8f ? r.normalized : Vector3.zero, w);
            return h.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(h, Vector3.up) : last;
        }

        // A turn of the body: the carrier's part (the car cornering) turns the head with the seat, the play space and
        // all; the rest is the player's own turn (stick, snap), which keeps the head where it is: the play-space
        // origin turns around the head, not the head around the origin.
        private void SyncYaw()
        {
            Quaternion y = Yaw();
            Transform ct = Carrier();
            Quaternion cy = ct != null ? FlatYaw(ct, lastCarrier) : Quaternion.identity;
            if (!haveYaw || !ReferenceEquals(ct, carrierT)) { carrierT = ct; lastCarrier = cy; } // got in or out: no turn from that
            if (!haveYaw) { lastYaw = y; haveYaw = true; return; }
            // Carried, every sync counts (a slow curve's turn is never used up unapplied); otherwise only a turn.
            if (ct == null && Mathf.Abs(Quaternion.Dot(y, lastYaw)) > 0.9999999f) return;
            Quaternion c = ct != null ? cy * Quaternion.Inverse(lastCarrier) : Quaternion.identity;
            if (ct != null)
            {
                Vector3 na = c * absorbed;
                na.y = 0f;
                originLast -= na - absorbed;
                absorbed = na;
            }
            Vector3 h = HeadRig.HeadOffset;
            Vector3 flat = new Vector3(h.x, 0f, h.z) / Scale;
            Vector3 d = y * flat - (c * lastYaw) * flat;
            absorbed += d;
            originLast -= d;
            lastYaw = y;
            lastCarrier = cy;
        }

        // Centre of the walker's capsule over the pivot (world, horizontal).
        private Vector3 AxisOffset()
        {
            Vector3 c = moveCap.transform.TransformPoint(moveCap.center) - body.position;
            return new Vector3(c.x, 0f, c.z);
        }

        // ---- Camera anchor

        /// <summary>The camera's anchor (the calibrated head point) with its horizontal place taken from the play
        /// space, so the body following the head never moves the view. Physics poses are interpolated here (the
        /// game's body only moves on physics steps).</summary>
        public Vector3 PlayAnchor(Vector3 anchor)
        {
            try
            {
                if (!Bind()) return anchor;
                gameAnchorRel = anchor - body.position;
                haveGameAnchor = true;
                if (!followOn) return anchor + Yaw() * offLocal; // the old placement (dev "headbody off")
                lastPlayAnchor = Anchor(anchor);
                return lastPlayAnchor;
            }
            catch (System.Exception e) { Failed("camera anchor", e); return anchor; }
        }

        private static int failures;
        private static void Failed(string what, System.Exception e)
        {
            if (failures++ < 5) Plugin.Log.LogError($"[headbody] {what} failed: {e}");
        }

        /// <summary>The play space now (physics side): its origin (the body's pivot minus what it followed of the head)
        /// and the body's yaw. A head kept as origin + yaw * offset stays put while the body follows it and turns about
        /// itself on a turn, as the view does (with the car, it turns with the body). False without the follow.</summary>
        public static bool PlayFrame(out Vector3 origin, out Quaternion yaw)
        {
            origin = Vector3.zero;
            yaw = Quaternion.identity;
            var self = Instance;
            if (self == null || !self.followOn) return false;
            try
            {
                if (!self.Bind()) return false;
                self.SyncYaw();
                origin = (self.Carried() ? self.body.position : self.rig.position) - self.absorbed;
                yaw = self.Yaw();
                return true;
            }
            catch (System.Exception e) { Failed("play frame", e); return false; }
        }

        private Vector3 Anchor(Vector3 anchor)
        {
            if (!Bind()) return anchor;
            SyncYaw();
            Vector3 o;
            if (Carried())
            {
                // Carried by the car: its rendered transform, as before.
                o = body.position - absorbed;
                originLast = rig.position - absorbed;
            }
            else
            {
                Vector3 cur = rig.position - absorbed;
                if ((cur - originLast).sqrMagnitude > TeleportSq) originLast = cur; // teleported: a cut, not a slide
                float a = Time.fixedDeltaTime > 0f ? Mathf.Clamp01((Time.time - Time.fixedTime) / Time.fixedDeltaTime) : 1f;
                o = Vector3.Lerp(originLast, cur, a);
            }
            Vector3 off = AxisOffset();
            return new Vector3(o.x + off.x, o.y + (anchor.y - body.position.y), o.z + off.z);
        }

        // ---- Physics step: the body follows

        private void FixedUpdate()
        {
            try { Step(); }
            catch (System.Exception e) { following = false; Failed("physics step", e); }
        }

        private void Step()
        {
            if (!Bind()) { following = false; return; }
            SyncYaw();
            Vector3 pos = rig.position;
            originLast = pos - absorbed;
            // The game's own motion since the last step (stick, pushes, platforms): the ground is measured again from
            // where the game put the body.
            Vector3 gameMove = haveAfter ? pos - lastAfter : Vector3.zero;
            gameMove.y = 0f;
            lastAfter = pos; haveAfter = true;
            why = CanFollow(out whyState);
            following = why == Why.None;
            residual = HeadFlat() - absorbed;
            if (!following) { stuck = false; haveGroundRef = false; block = Block.None; blockCol = null; return; }
            steps++;
            if (!haveGroundRef || gameMove.sqrMagnitude > GameMoveSq || (groundRefOnT && groundRefT == null))
            {
                TakeGroundRef(mover.GetGroundPoint(), mover.GetGroundCollider(), SlopeTan(mover.GetGroundNormal()));
                unexplained = 0f;
            }
            else
            {
                // The walker stands on another collider than the reference's (onto a lift, off it, a seam): the
                // reference moves to it, its height change charged like a follow step's (a swap cannot climb).
                Collider gc = mover.GetGroundCollider();
                if (gc != null && !ReferenceEquals(gc, groundRefCol))
                {
                    Vector3 gp = mover.GetGroundPoint();
                    Vector3 rp = RefPoint();
                    float gs = SlopeTan(mover.GetGroundNormal());
                    float run = new Vector2(gp.x - rp.x, gp.z - rp.z).magnitude;
                    float extra = Unexplained(gp.y - rp.y, run, gs);
                    if (Mathf.Abs(unexplained + extra) <= MaxRise)
                    {
                        TakeGroundRef(gp, gc, gs);
                        unexplained += extra;
                    }
                }
            }
            if (residual.magnitude <= DeadZone) { block = Block.None; blockCol = null; stuck = false; return; }

            Vector3 want = Vector3.ClampMagnitude(residual, MaxSpeed * Time.fixedDeltaTime);
            Vector3 moved = Sweep(pos, want, out blockCol);
            Block b = blockCol != null ? Block.Wall : Block.None;
            // Never up or down a step, a crate or a ledge by following alone (the view would climb or drop with the
            // body): a move that would is cut back, then dropped. The rest of the lean is the lean fade's.
            Block ground = Block.None;
            bool groundOk = false;
            for (int k = 0; k < 3 && moved.sqrMagnitude > 1e-8f; k++)
            {
                Block g = GroundCheck(pos + moved, pos);
                if (g == Block.None) { groundOk = true; break; }
                if (ground == Block.None) ground = g;
                moved = k < 2 ? moved * 0.5f : Vector3.zero;
            }
            if (ground != Block.None)
            {
                b = ground;
                if (ground == Block.StepUp) upSteps++;
                else if (ground == Block.StepDown) downSteps++;
                else ledgeSteps++;
            }
            block = b;
            stuck = b != Block.None;
            if (stuck) blockedSteps++;
            if (moved.sqrMagnitude > 1e-8f)
            {
                rig.position = pos + moved; // before the step: the game's own motion is added on top
                lastAfter = pos + moved;
                absorbed += moved;
                residual -= moved;
                moves++;
                if (groundOk)
                {
                    // The ground there is the reference from now on.
                    TakeGroundRef(checkPoint, checkCol, checkSlope);
                    unexplained += checkExtra;
                }
            }
        }

        private Why CanFollow(out GameState st)
        {
            var gm = StaticInstance<GameManager>.Instance;
            st = gm != null ? gm.gameState : GameState.Uninitialized;
            if (!followOn) return Why.Off;
            if (!XRBoot.Active || !HeadRig.HasPose) return Why.NoPose;
            if (Cinema.Active) return Why.Cutscene;
            if (gm == null) return Why.NoGame;
            if (st != GameState.Running) return Why.NotRunning; // a frozen world (pause, inventory) has no physics steps
            if (player.playerUnit != null && player.playerUnit.UnitState == UnitState.Dead) return Why.Dead;
            if (player.playerCamera == null || !player.playerCamera.isActiveAndEnabled) return Why.CameraOff;
            if (!walker.isActiveAndEnabled) return Why.WalkerOff;
            if (player.isUsingLadder) return Why.Ladder;
            if (rig.isKinematic) return Why.Kinematic;
            if (gm.HasLock(GameManager.PlayerLocks.PlayerMovement)) return Why.Locked;
            if (!Grounded()) return Why.Airborne;
            return Why.None;
        }

        // On the ground by the walker's own sensor (not its coyote time past a ledge).
        private bool Grounded() => mover != null && mover.sensor != null && mover.IsGrounded() && mover.sensor.HasDetectedHit();

        // While the world runs, the lean darkens the view whenever the body is not catching up with the head: blocked
        // while following, or not following at all (ladder, water, car, a movement lock, in the air, a dialog).
        private static bool LeanCounts(Why w, GameState st)
        {
            switch (w)
            {
                case Why.None:
                case Why.WalkerOff:
                case Why.Ladder:
                case Why.Kinematic:
                case Why.Locked:
                case Why.Airborne:
                    return true;
                case Why.NotRunning:
                    return st == GameState.Dialog || st == GameState.Inventory;
                default:
                    return false;
            }
        }

        private static string WhyText(Why w, GameState st)
        {
            switch (w)
            {
                case Why.Off: return "off (dev)";
                case Why.NoPlayer: return "no player";
                case Why.NoPose: return "no head pose";
                case Why.Cutscene: return "cutscene";
                case Why.NoGame: return "no game";
                case Why.NotRunning: return "game " + st;
                case Why.Dead: return "dead";
                case Why.CameraOff: return "player camera off";
                case Why.WalkerOff: return "walker off (water or car)";
                case Why.Ladder: return "ladder";
                case Why.Kinematic: return "kinematic";
                case Why.Locked: return "movement locked";
                case Why.Airborne: return "in the air";
                default: return "on";
            }
        }

        // How far the body can go along "want" from "from" (its pivot), sliding along what stops it.
        private Vector3 Sweep(Vector3 from, Vector3 want, out Collider by)
        {
            by = null;
            Vector3 moved = Vector3.zero, remaining = want;
            for (int iter = 0; iter < 4; iter++)
            {
                float len = remaining.magnitude;
                if (len < 1e-4f) break;
                Vector3 dir = remaining / len;
                if (!Cast(from + moved, dir, len + Skin, out float dist, out Vector3 normal, out Collider what)) { moved += remaining; break; }
                // The swept capsule is Shrink thinner: the real one touched Shrink earlier along the obstacle's normal
                // (at most 4 cm back along a grazing move; the slide below keeps the motion along the obstacle).
                float cos = Mathf.Max(0.25f, -Vector3.Dot(dir, normal));
                float go = Mathf.Clamp(dist - Shrink / cos - Skin, 0f, len);
                moved += dir * go;
                remaining -= dir * go;
                by = what;
                Vector3 n = new Vector3(normal.x, 0f, normal.z);
                if (n.sqrMagnitude < 1e-6f) break;
                n.Normalize();
                float into = Vector3.Dot(remaining, n);
                if (into < 0f) remaining -= n * into; // keep the part along the obstacle
                if (Vector3.Dot(remaining, want) <= 1e-6f) break;
            }
            return moved;
        }

        private bool Cast(Vector3 pivot, Vector3 dir, float dist, out float best, out Vector3 normal, out Collider what)
        {
            best = float.MaxValue; normal = Vector3.zero; what = null;
            Vector3 shift = pivot - body.position;
            for (int k = 0; k < bodyCaps.Count; k++)
            {
                var c = bodyCaps[k];
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                CapsuleWorld(c, shift, out Vector3 p0, out Vector3 p1, out float r);
                int n = Physics.CapsuleCastNonAlloc(p0, p1, Mathf.Max(0.01f, r - Shrink), dir, hits, dist, capMasks[k], QueryTriggerInteraction.Ignore);
                for (int i = 0; i < n; i++)
                {
                    var hcol = hits[i].collider;
                    if (Own(hcol)) continue;
                    float d = hits[i].distance;
                    Vector3 nrm = hits[i].normal;
                    if (d <= 0f && hits[i].point == Vector3.zero)
                    {
                        // Already overlapping it: only moving deeper is stopped.
                        if (!Physics.ComputePenetration(c, c.transform.position + shift, c.transform.rotation,
                                hcol, hcol.transform.position, hcol.transform.rotation, out Vector3 sep, out _)) continue;
                        if (Vector3.Dot(sep, dir) >= 0f) continue;
                        d = 0f; nrm = sep;
                    }
                    if (d < best) { best = d; normal = nrm; what = hcol; }
                }
            }
            return what != null;
        }

        private static void CapsuleWorld(CapsuleCollider c, Vector3 shift, out Vector3 p0, out Vector3 p1, out float radius)
        {
            Transform t = c.transform;
            Vector3 s = t.lossyScale;
            s = new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            Vector3 axis; float along, across;
            switch (c.direction)
            {
                case 0: axis = t.right; along = s.x; across = Mathf.Max(s.y, s.z); break;
                case 2: axis = t.forward; along = s.z; across = Mathf.Max(s.x, s.y); break;
                default: axis = t.up; along = s.y; across = Mathf.Max(s.x, s.z); break;
            }
            radius = c.radius * across;
            float half = Mathf.Max(0f, c.height * along * 0.5f - radius);
            Vector3 centre = t.TransformPoint(c.center) + shift;
            p0 = centre + axis * half;
            p1 = centre - axis * half;
        }

        // The reference ground: kept in its collider's space (a lift carries it), unless that collider is a loose
        // body (a tumbling prop, a corpse): then in the world.
        private void TakeGroundRef(Vector3 point, Collider col, float slope)
        {
            groundRefCol = col;
            var rb = col != null ? col.attachedRigidbody : null;
            groundRefT = col != null && (rb == null || rb.isKinematic) ? col.transform : null;
            groundRefOnT = groundRefT != null;
            groundRefLocal = groundRefOnT ? groundRefT.InverseTransformPoint(point) : point;
            groundRefSlope = slope;
            haveGroundRef = true;
        }

        private Vector3 RefPoint() => groundRefOnT && groundRefT != null ? groundRefT.TransformPoint(groundRefLocal) : groundRefLocal;

        private float RefY() => RefPoint().y;

        // The part of a height change d over a horizontal run that no walkable slope explains (the gentler of the
        // reference's and "slope"), signed like d: a bump that goes up and comes back down cancels out.
        private float Unexplained(float d, float run, float slope)
        {
            float extra = Mathf.Max(0f, Mathf.Abs(d) - run * Mathf.Min(groundRefSlope, slope));
            return d >= 0f ? extra : -extra;
        }

        // tan of a walkable ground's slope from its surface normal; 0 when flat, or too steep to walk (a step's face).
        private float SlopeTan(Vector3 n)
        {
            float cos = Vector3.Dot(n.normalized, body.up);
            if (cos <= 0.01f) return 0f;
            float tan = Mathf.Sqrt(Mathf.Max(0f, 1f - cos * cos)) / cos;
            return tan <= maxSlopeTan + 1e-4f ? tan : 0f;
        }

        // The ground the walker's own sensor would find with the body's pivot moved from "from" to "pivot", against the
        // ground under it now. A slope explains a rise or drop of the move's length times the gentler of the two
        // slopes (by their real surface normals: a crate's top, a step's tread or their edge read flat; anything
        // steeper than walkable, none): an edge always starts from the ground before it, so it stays blocked, a ramp
        // follows. What no slope explains may be StepTol per step and MaxRise net since the game last put the body
        // (up and back down cancel: swaying over a ramp's foot or a threshold never uses it up).
        private Block GroundCheck(Vector3 pivot, Vector3 from)
        {
            if (!GroundAt(pivot - body.position, out float y, out Vector3 normal, out Collider col)) return Block.Ledge;
            float slope = SlopeTan(normal);
            float run = new Vector2(pivot.x - from.x, pivot.z - from.z).magnitude;
            float d = y - RefY();
            float extra = Unexplained(d, run, slope);
            if (Mathf.Abs(extra) > StepTol || Mathf.Abs(unexplained + extra) > MaxRise) return d > 0f ? Block.StepUp : Block.StepDown;
            checkPoint = new Vector3(pivot.x, y, pivot.z);
            checkCol = col;
            checkSlope = slope;
            checkExtra = extra;
            return Block.None;
        }

        // The walker's ground sensor (CMF Sensor: a ray, a sphere or an array of rays down from the capsule's centre,
        // as far as the game casts it), moved by "shift": the height of the ground it would report.
        private bool GroundAt(Vector3 shift, out float y, out Vector3 normal, out Collider col)
        {
            y = 0f;
            normal = Vector3.up;
            col = null;
            var s = mover.sensor;
            Vector3 o = s.tr.TransformPoint(s.origin) + shift;
            Vector3 down = -s.tr.up;
            float len = s.castLength;
            int mask = s.layermask.value;
            switch (s.castType)
            {
                case Sensor.CastType.Spherecast:
                {
                    float r = s.sphereCastRadius;
                    int n = Physics.SphereCastNonAlloc(o, r, down, hits, Mathf.Max(0f, len - r), mask, QueryTriggerInteraction.Ignore);
                    float best = float.MaxValue;
                    Collider at = null;
                    Vector3 point = Vector3.zero;
                    for (int i = 0; i < n; i++)
                    {
                        if (Own(hits[i].collider) || (hits[i].distance <= 0f && hits[i].point == Vector3.zero)) continue;
                        if (hits[i].distance < best) { best = hits[i].distance; point = hits[i].point; at = hits[i].collider; }
                    }
                    if (at == null) return false;
                    y = point.y;
                    col = at;
                    // The surface under the contact, straight down (as the sensor's real normal): an edge reads flat.
                    if (at.Raycast(new Ray(point - down, down), out RaycastHit under, 1.5f)) normal = under.normal;
                    return true;
                }
                case Sensor.CastType.RaycastArray:
                {
                    var starts = s.raycastArrayStartPositions;
                    if (starts == null || starts.Length == 0) goto case Sensor.CastType.Raycast;
                    float sum = 0f;
                    Vector3 nsum = Vector3.zero;
                    int count = 0;
                    foreach (var st in starts)
                        if (GroundRay(o + s.tr.TransformDirection(st), down, len, mask, out float hy, out Vector3 hn, out Collider hc))
                        {
                            sum += hy; nsum += hn; count++;
                            if (col == null) col = hc; // the sensor names its first hit's collider
                        }
                    if (count == 0) return false;
                    y = sum / count; // the sensor averages its hits
                    normal = nsum.normalized;
                    return true;
                }
                case Sensor.CastType.Raycast:
                default:
                    return GroundRay(o, down, len, mask, out y, out normal, out col);
            }
        }

        private bool GroundRay(Vector3 from, Vector3 dir, float len, int mask, out float y, out Vector3 normal, out Collider col)
        {
            y = 0f;
            normal = Vector3.up;
            col = null;
            int n = Physics.RaycastNonAlloc(from, dir, hits, len, mask, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                if (Own(hits[i].collider)) continue;
                if (hits[i].distance < best) { best = hits[i].distance; y = hits[i].point.y; normal = hits[i].normal; col = hits[i].collider; }
            }
            return best < float.MaxValue;
        }

        // ---- Per frame: the game's eye, the view check, the hitbox

        /// <summary>Called by the head rig once the camera is placed (late update and right before rendering).</summary>
        public void AfterPlace()
        {
            try { View(); }
            catch (System.Exception e) { Failed("view check", e); }
        }

        private void View()
        {
            if (!Bind() || !HeadRig.HasPose || Cinema.Active) return;
            if (!followOn) { fade = 0f; viewFrame = -10; RestoreHitbox(); ReleasePassing(false); TrackTest(); return; } // the old behaviour
            SyncYaw();
            Vector3 head = HeadRig.HeadWorldPosition;
            Vector3 r = HeadFlat() - absorbed; // the head's offset from the body's axis, physics side
            CapsuleWorld(moveCap, rig.position - body.position, out Vector3 p0, out Vector3 p1, out _);
            Vector3 axis = (p0 + p1) * 0.5f;
            float lo = Mathf.Min(p0.y, p1.y), hi = Mathf.Max(p0.y, p1.y);

            // The eye: the head over the body (physics side), pulled out of geometry, never further than LeanFadeFull
            // past the body's side.
            lean = new Vector2(r.x, r.z).magnitude;
            Vector3 reach = Vector3.ClampMagnitude(new Vector3(r.x, 0f, r.z), bodyR + LeanFadeFull);
            Vector3 physHead = new Vector3(axis.x + reach.x, head.y, axis.z + reach.z);
            eye = OutOf(physHead, axis, lo, hi, out eyeDepth);

            // The view: the rendered head (may lag the body by a physics step while moving).
            viewHead = head;
            OutOf(head, axis, lo, hi, out viewDepth);
            float target = Smooth(FadeStart, FadeFull, viewDepth);
            // The lean, only while the world runs and the body is not catching up with the head.
            Why now = CanFollow(out GameState st);
            leanCounts = Time.timeScale > 0f && LeanCounts(now, st) && !(now == Why.None && !stuck);
            if (leanCounts) target = Mathf.Max(target, Smooth(LeanFadeFrom, LeanFadeFull, lean - bodyR));
            float tNow = Time.unscaledTime;
            float dt = viewFrame >= Time.frameCount - 1 ? Mathf.Max(0f, tNow - fadeTime) : 1f;
            fade = target >= fade ? target : Mathf.MoveTowards(fade, target, dt / FadeRelease);
            fadeTime = tNow;
            viewFrame = Time.frameCount;

            UpdateHitbox(eye, new Vector3(eye.x - axis.x, 0f, eye.z - axis.z)); // the hitbox under the game's eye
            TrackTest();
        }

        private static float Smooth(float from, float to, float x) => Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(from, to, x));

        // The point pulled back toward the body until the head's sphere is clear (depth = how far it was pulled).
        private Vector3 OutOf(Vector3 point, Vector3 axis, float lo, float hi, out float depth)
        {
            // From inside the walker's capsule (always clear): on its axis, at the point's height.
            Vector3 o = new Vector3(axis.x, Mathf.Clamp(point.y, lo, hi), axis.z);
            Vector3 d = point - o;
            float dist = d.magnitude;
            depth = 0f;
            if (dist < 1e-4f) return point;
            Vector3 dir = d / dist;
            int n = Physics.SphereCastNonAlloc(o, ViewRadius, dir, hits, dist, viewMask, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            for (int i = 0; i < n; i++)
            {
                if (Own(hits[i].collider)) continue;
                if (hits[i].distance <= 0f && hits[i].point == Vector3.zero) continue;
                best = Mathf.Min(best, hits[i].distance);
            }
            if (best == float.MaxValue) return point;
            depth = dist - best;
            return o + dir * best;
        }

        // The hitbox under the game's eye (it only moves off the body where the body could not follow) and up to the
        // top of the head.
        private void UpdateHitbox(Vector3 eyeWorld, Vector3 shiftWorld)
        {
            if (hitbox == null || hitbox.direction != 1) return;
            var hr = hitbox.attachedRigidbody;
            if (hr == null || hr == rig || !hr.isKinematic) return; // only a separate, kinematic hitbox is safe to reshape
            ReleasePassing(false);
            if (!wroteHitbox || !Mathf.Approximately(hitbox.height, writtenHeight) || hitbox.center != writtenCenter)
            {
                baseHeight = hitbox.height;          // the game changed it (crouch): its values are the base again
                baseCenter = hitbox.center;
            }
            Transform t = hitbox.transform;
            Vector3 local = t.InverseTransformVector(shiftWorld);
            float sy = Mathf.Max(1e-3f, Mathf.Abs(t.lossyScale.y));
            float top = t.TransformPoint(baseCenter + new Vector3(0f, baseHeight * 0.5f, 0f)).y;
            float stretch = Mathf.Clamp(eyeWorld.y + HeadTop - top, 0f, 0.8f) / sy;
            var c = new Vector3(baseCenter.x + local.x, baseCenter.y + stretch * 0.5f, baseCenter.z + local.z);
            float h = baseHeight + stretch;
            if (wroteHitbox && (c - writtenCenter).sqrMagnitude < 0.003f * 0.003f && Mathf.Abs(h - writtenHeight) < 0.003f) return;
            // The hitbox is a kinematic body: reshaped into something loose (bottles on a table, a crate, a thrown
            // grenade) it would shove it. It is let through those instead, so it stays under the eye (a peek over a
            // shelf of bottles can still be shot); only past MaxPassing of them is it kept back.
            hitboxBlocker = null;
            if (!LetThrough(c, h))
            {
                var up = new Vector3(baseCenter.x, c.y, baseCenter.z);
                if (new Vector2(local.x, local.z).sqrMagnitude > 1e-6f && LetThrough(up, h)) { c = up; shiftWorld = Vector3.zero; }
                else { RestoreHitbox(); return; }
            }
            hitboxShift = shiftWorld; hitboxStretch = stretch * sy;
            hitbox.center = c;
            hitbox.height = h;
            writtenCenter = hitbox.center;
            writtenHeight = hitbox.height;
            wroteHitbox = true;
        }

        private int OverlapHitbox(Vector3 centerLocal, float height)
        {
            Transform t = hitbox.transform;
            Vector3 s = t.lossyScale;
            float r = hitbox.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
            float half = Mathf.Max(0f, height * Mathf.Abs(s.y) * 0.5f - r);
            Vector3 c = t.TransformPoint(centerLocal), up = t.up * half;
            return Physics.OverlapCapsuleNonAlloc(c + up, c - up, r, overlaps, hitMask, QueryTriggerInteraction.Ignore);
        }

        // Something the hitbox would shove: a non-kinematic rigidbody that is not the player's.
        private bool Loose(Collider col)
        {
            if (col == null || Own(col)) return false;
            var rb = col.attachedRigidbody;
            return rb != null && !rb.isKinematic;
        }

        // Physics.IgnoreCollision needs both colliders active (and Unity forgets a pair once either is deactivated).
        private static bool Live(Collider c) => c != null && c.enabled && c.gameObject.activeInHierarchy;

        // The loose things inside the hitbox at that shape no longer collide with it (false: too many to keep track).
        // A pair the game already ignores is left to the game; one of ours that lost its ignore (its object was
        // switched off and on) gets it again.
        private bool LetThrough(Vector3 centerLocal, float height)
        {
            if (hitMask == 0 || !Live(hitbox)) return true;
            int n = OverlapHitbox(centerLocal, height);
            bool changed = false, ok = true;
            for (int i = 0; i < n; i++)
            {
                var col = overlaps[i];
                if (!Loose(col) || !Live(col)) continue;
                bool ignored = Physics.GetIgnoreCollision(hitbox, col);
                if (passing.Contains(col)) { if (!ignored) Physics.IgnoreCollision(hitbox, col, true); continue; }
                if (ignored) continue;
                if (passing.Count >= MaxPassing) { hitboxBlocker = col; ok = false; break; }
                Physics.IgnoreCollision(hitbox, col, true);
                passing.Add(col);
                changed = true;
            }
            if (changed) LogPassing();
            return ok;
        }

        // Those the hitbox (as it is now) no longer overlaps collide with it again; all of them when the player goes.
        // One switched off or destroyed (picked up, pooled) is only forgotten: Unity has dropped its pair already.
        private void ReleasePassing(bool all)
        {
            if (passing.Count == 0) return;
            bool hitboxLive = Live(hitbox);
            int n = !all && hitboxLive && hitMask != 0 ? OverlapHitbox(hitbox.center, hitbox.height) : 0;
            bool changed = false;
            for (int i = passing.Count - 1; i >= 0; i--)
            {
                var col = passing[i];
                if (hitboxLive && Live(col))
                {
                    bool inside = false;
                    for (int k = 0; k < n; k++) if (overlaps[k] == col) { inside = true; break; }
                    if (inside)
                    {
                        if (!Physics.GetIgnoreCollision(hitbox, col)) Physics.IgnoreCollision(hitbox, col, true);
                        continue;
                    }
                    Physics.IgnoreCollision(hitbox, col, false);
                }
                passing.RemoveAt(i);
                changed = true;
            }
            if (changed) LogPassing();
        }

        private void LogPassing()
        {
            var sb = new System.Text.StringBuilder("[headbody] the hitbox passes through ").Append(passing.Count).Append(" loose thing(s)");
            for (int i = 0; i < passing.Count && i < 6; i++) sb.Append(i == 0 ? ": " : ", ").Append(passing[i] != null ? passing[i].name : "(gone)");
            if (passing.Count > 6) sb.Append(", ...");
            Plugin.Log.LogInfo(sb.ToString());
        }

        private void RestoreHitbox()
        {
            if (hitbox == null || !wroteHitbox) return;
            if (Mathf.Approximately(hitbox.height, writtenHeight) && hitbox.center == writtenCenter)
            {
                hitbox.center = baseCenter;
                hitbox.height = baseHeight;
            }
            wroteHitbox = false;
            hitboxShift = Vector3.zero; hitboxStretch = 0f;
        }

        // ---- Dev: info, fake head motion, tests

        private string BlockText()
        {
            switch (block)
            {
                case Block.Wall: return blockCol != null ? blockCol.name : "something";
                case Block.StepUp: return "a step up";
                case Block.StepDown: return "a step down";
                case Block.Ledge: return "a ledge";
                default: return "nothing";
            }
        }

        private string Info()
        {
            if (!Bind()) return "no player";
            var unit = player.playerUnit;
            Vector3 gameEye = unit != null ? unit.EyesPosition : Vector3.zero;
            Vector3 gameAim = unit != null ? unit.GetPositionToAimAt() : Vector3.zero;
            Quaternion inv = Quaternion.Inverse(Yaw());
            string inside = hitbox != null ? ((hitbox.ClosestPoint(eye) - eye).sqrMagnitude < 1e-6f ? "yes" : $"no ({Vector3.Distance(hitbox.ClosestPoint(eye), eye) * 100f:0.0} cm out)") : "no hitbox";
            return $"follow {(following ? "on" : "off: " + WhyText(why, whyState))}; body {rig.position:F2}, side {bodyR * 100f:0} cm from the axis, crouching {walker.isCrouching}, grounded {Grounded()}, ground {(haveGroundRef ? $"{RefY():F2}" : "not measured")} ({unexplained * 100f:+0.0;-0.0;0.0} cm net unexplained by slopes); " +
                   $"head offset {HeadRig.HeadOffset:F2} (fake {HeadRig.TestPos:F2}); " +
                   $"followed {inv * absorbed:F2}, left over {inv * residual:F2} ({residual.magnitude * 100f:0.0} cm, body frame x right z ahead), " +
                   $"blocked by {BlockText()}{(stuck ? " (not catching up)" : "")}; steps {steps}, moves {moves}, blocked {blockedSteps} (step up {upSteps}, step down {downSteps}, ledge {ledgeSteps}); " +
                   $"camera {HeadRig.HeadWorldPosition:F2} ({CameraOffAxis() * 100f:0.0} cm off the body's axis), eye {eye:F2} ({Vector3.Distance(eye, HeadRig.HeadWorldPosition) * 100f:0.0} cm from the camera, pulled {eyeDepth * 100f:0.0} cm), " +
                   $"game EyesPosition {gameEye:F2} ({Vector3.Distance(gameEye, eye) * 100f:0.0} cm from the eye), aim point {gameAim:F2}, flat eye {player.cameraControls.position:F2}; " +
                   $"view depth {viewDepth * 100f:0.0} cm, lean {lean * 100f:0.0} cm ({(lean - bodyR) * 100f:0} past the side, {(leanCounts ? "counted" : "not counted")}), fade {fade:0.00}; " +
                   $"eye inside the hitbox {inside}, hitbox shift {hitboxShift * 100f:F0} cm, stretch {hitboxStretch * 100f:0} cm, passes through {passing.Count} loose thing(s){(hitboxBlocker != null ? $", kept off {hitboxBlocker.name} (too many)" : "")}; " +
                   $"riding {(carrierT != null ? carrierT.name : "nothing")}, ground reference on {(groundRefOnT ? (groundRefT != null ? groundRefT.name : "(gone)") : "the world")} (slope {Mathf.Atan(groundRefSlope) * Mathf.Rad2Deg:0} deg)";
        }

        // Horizontal distance from the camera to the walker's capsule axis (standing still: the left over).
        private float CameraOffAxis()
        {
            Vector3 c = moveCap.transform.TransformPoint(moveCap.center) + (rig.position - body.position);
            Vector3 d = HeadRig.HeadWorldPosition - c;
            return new Vector2(d.x, d.z).magnitude;
        }

        private Coroutine headMove;
        private void MoveTestHead(Vector3 to, float seconds)
        {
            if (headMove != null) StopCoroutine(headMove);
            headMove = StartCoroutine(MoveHead(to, seconds));
        }

        private IEnumerator MoveHead(Vector3 to, float seconds)
        {
            Vector3 from = HeadRig.TestPos;
            for (float t = 0f; t < seconds; t += Time.unscaledDeltaTime)
            {
                HeadRig.TestPos = Vector3.Lerp(from, to, Mathf.SmoothStep(0f, 1f, t / seconds));
                yield return null;
            }
            HeadRig.TestPos = to;
            headMove = null;
        }

        // Tests: the fake head moves (body frame: x right, y up, z ahead), the log says what the body, the eye, the
        // view and the camera did. "Camera off" is how far the view moved beyond the head's own motion (anything the
        // player did not do); it should stay under a few millimetres.
        private int testN;
        private bool tracking;
        private Vector3 camStart, testPosStart;
        private float camErr, maxFade;

        private string StartTest(string name)
        {
            if (!Bind()) throw new System.Exception("no player");
            testN++;
            StartCoroutine(RunTest(testN, name));
            return $"test {testN} {name} started";
        }

        private void Track()
        {
            tracking = true; camErr = 0f; maxFade = 0f;
            camStart = HeadRig.HeadWorldPosition; testPosStart = HeadRig.TestPos;
        }

        private void TrackTest()
        {
            if (!tracking) return;
            Vector3 expected = camStart + Yaw() * ((HeadRig.TestPos - testPosStart) / Scale);
            camErr = Mathf.Max(camErr, Vector3.Distance(HeadRig.HeadWorldPosition, expected));
            maxFade = Mathf.Max(maxFade, fade);
        }

        private static IEnumerator Until(float start, float t)
        {
            while (Time.unscaledTime - start < t) yield return null;
        }

        private string Snapshot(Vector3 bodyStart)
        {
            Quaternion inv = Quaternion.Inverse(Yaw());
            var unit = player.playerUnit;
            Vector3 gameEye = unit != null ? unit.EyesPosition : Vector3.zero;
            Vector3 gameAim = unit != null ? unit.GetPositionToAimAt() : Vector3.zero;
            Vector3 cam = HeadRig.HeadWorldPosition;
            string inside = hitbox != null ? ((hitbox.ClosestPoint(gameAim) - gameAim).sqrMagnitude < 1e-6f ? "inside" : $"{Vector3.Distance(hitbox.ClosestPoint(gameAim), gameAim) * 100f:0.0} cm outside") : "no hitbox";
            return (tracking ? $"camera off the head's own motion by {camErr * 1000f:0.0} mm so far; " : "") +
                   $"body moved {inv * (rig.position - bodyStart):F2} m (x right, z ahead), left over {residual.magnitude * 100f:0.0} cm, blocked by {BlockText()}, follow {(following ? "on" : WhyText(why, whyState))}; " +
                   $"game eye {Vector3.Distance(gameEye, cam) * 100f:0.0} cm from the camera (pulled {eyeDepth * 100f:0.0} cm out of geometry), aim point {Vector3.Distance(gameAim, gameEye) * 100f:0.0} cm from it and {inside} the hitbox, " +
                   $"flat eye {Vector3.Distance(player.cameraControls.position, cam) * 100f:0.0} cm away; view depth {viewDepth * 100f:0.0} cm, lean {lean * 100f:0.0} cm ({(lean - bodyR) * 100f:0} past the side), fade {fade:0.00}";
        }

        private IEnumerator RunTest(int n, string name)
        {
            float t0 = Time.unscaledTime;
            Vector3 bodyStart = rig.position, tp0 = HeadRig.TestPos;
            string tag = $"[headbody] test {n} {name}";
            Plugin.Log.LogInfo($"{tag}: start, body {bodyStart:F2}, camera {HeadRig.HeadWorldPosition:F2}, fake head {tp0:F2}, follow {(following ? "on" : WhyText(why, whyState))}");
            switch (name)
            {
                case "lean":
                case "step":
                {
                    // Lean: 35 cm right in 0.5 s. Step: 80 cm left in 0.8 s.
                    Vector3 to = tp0 + (name == "lean" ? new Vector3(0.35f, 0f, 0f) : new Vector3(-0.8f, 0f, 0f));
                    float go = name == "lean" ? 0.5f : 0.8f;
                    yield return Until(t0, 0.5f);
                    Track();
                    MoveTestHead(to, go);
                    yield return Until(t0, 1.8f);
                    Plugin.Log.LogInfo($"{tag} out: {Snapshot(bodyStart)}");
                    yield return Until(t0, 2.0f);
                    MoveTestHead(tp0, go);
                    yield return Until(t0, 3.0f);
                    break;
                }
                case "turn":
                {
                    // Leaned 35 cm right, a 45 degree snap turn each way: the camera must not move.
                    yield return Until(t0, 0.5f);
                    MoveTestHead(tp0 + new Vector3(0.35f, 0f, 0f), 0.5f);
                    yield return Until(t0, 1.5f);
                    Vector3 c1 = HeadRig.HeadWorldPosition, b1 = rig.position;
                    Track();
                    HeadRig.Turn(45f);
                    yield return Until(t0, 2.4f);
                    Plugin.Log.LogInfo($"{tag} turned: camera moved {Vector3.Distance(HeadRig.HeadWorldPosition, c1) * 100f:0.0} cm, body {Vector3.Distance(rig.position, b1) * 100f:0.0} cm; {Snapshot(bodyStart)}");
                    yield return Until(t0, 2.5f);
                    HeadRig.Turn(-45f);
                    yield return Until(t0, 3.0f);
                    MoveTestHead(tp0, 0.5f);
                    yield return Until(t0, 4.0f);
                    break;
                }
                case "wall":
                case "wallrecenter":
                {
                    // The head walks to the nearest wall in 2 s and 15 cm into it, stays 1.5 s, comes back in 1 s.
                    // wallrecenter: recenters while in the wall (the fake head offset becomes the new zero).
                    if (!FindWall(out Vector3 dirW, out float dist, out string what))
                    {
                        Plugin.Log.LogInfo($"{tag} result: no wall within 4 m around the head");
                        yield break;
                    }
                    Vector3 local = Quaternion.Inverse(Yaw()) * dirW;
                    Vector3 to = tp0 + new Vector3(local.x, 0f, local.z) * ((dist + 0.15f) * Scale);
                    Plugin.Log.LogInfo($"{tag}: wall {what} {dist:0.00} m away along {local:F2} (body frame), head to {to:F2}");
                    yield return Until(t0, 0.5f);
                    Track();
                    MoveTestHead(to, 2f);
                    yield return Until(t0, 3.5f);
                    float wallFromAxis = WallDistance(dirW);
                    Plugin.Log.LogInfo($"{tag} deep: body axis {wallFromAxis * 100f:0} cm from the wall (side {bodyR * 100f:0} cm), eye {Vector3.Distance(eye, viewHead) * 100f:0} cm short of the head; {Snapshot(bodyStart)}");
                    if (name == "wallrecenter")
                    {
                        Vector3 c1 = HeadRig.HeadWorldPosition;
                        tracking = false;
                        HeadRig.TestPos = tp0;
                        HeadRig.Instance?.Recenter();
                        yield return Until(t0, 4.0f);
                        Plugin.Log.LogInfo($"{tag} recentered: camera jumped {Vector3.Distance(HeadRig.HeadWorldPosition, c1) * 100f:0} cm back onto the body, fade {fade:0.00}; {Snapshot(bodyStart)}");
                        yield return Until(t0, 4.5f);
                        break;
                    }
                    yield return Until(t0, 4.0f);
                    MoveTestHead(tp0, 1f);
                    yield return Until(t0, 5.5f);
                    break;
                }
                case "recenter":
                {
                    // Leaned 50 cm right (the body followed), then recentered there: the view must not jump.
                    yield return Until(t0, 0.5f);
                    MoveTestHead(tp0 + new Vector3(0.5f, 0f, 0f), 0.5f);
                    yield return Until(t0, 1.5f);
                    Vector3 c1 = HeadRig.HeadWorldPosition;
                    HeadRig.TestPos = tp0;
                    HeadRig.Instance?.Recenter();
                    yield return Until(t0, 2.0f);
                    Plugin.Log.LogInfo($"{tag} recentered: camera moved {Vector3.Distance(HeadRig.HeadWorldPosition, c1) * 100f:0.0} cm; {Snapshot(bodyStart)}");
                    break;
                }
                default:
                    Plugin.Log.LogInfo($"{tag} result: unknown test (lean, step, turn, wall, recenter, wallrecenter)");
                    yield break;
            }
            bool was = tracking;
            tracking = false;
            Plugin.Log.LogInfo($"{tag} result: camera off the head's own motion by {(was ? $"{camErr * 1000f:0.0} mm" : "n/a")}, darkest fade {maxFade:0.00}, fade now {fade:0.00}; {Snapshot(bodyStart)}");
        }

        // The nearest wall around the head (24 directions, 4 m), as a direction and a distance.
        private bool FindWall(out Vector3 dir, out float dist, out string what)
        {
            dir = Vector3.forward; dist = float.MaxValue; what = null;
            Vector3 from = eye;
            for (int i = 0; i < 24; i++)
            {
                Vector3 d = Quaternion.Euler(0f, i * 15f, 0f) * Vector3.forward;
                int n = Physics.RaycastNonAlloc(from, d, hits, 4f, viewMask, QueryTriggerInteraction.Ignore);
                for (int k = 0; k < n; k++)
                {
                    if (Own(hits[k].collider) || Mathf.Abs(hits[k].normal.y) > 0.3f) continue;
                    if (hits[k].distance < dist) { dist = hits[k].distance; dir = d; what = hits[k].collider.name; }
                }
            }
            return what != null;
        }

        private float WallDistance(Vector3 dir)
        {
            CapsuleWorld(moveCap, rig.position - body.position, out Vector3 p0, out Vector3 p1, out _);
            Vector3 axis = (p0 + p1) * 0.5f;
            axis.y = eye.y;
            int n = Physics.RaycastNonAlloc(axis, dir, hits, 5f, viewMask, QueryTriggerInteraction.Ignore);
            float best = -1f;
            for (int k = 0; k < n; k++)
                if (!Own(hits[k].collider) && (best < 0f || hits[k].distance < best)) best = hits[k].distance;
            return best;
        }
    }
}
