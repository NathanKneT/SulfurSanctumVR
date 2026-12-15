using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Units;
using PerfectRandom.Sulfur.Core.World;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The hands push loose props (user, headset test 2026-12-01: walking into a barrel pushes it, the hands should too).
    //
    // What the game pushes: its loose props (barrels, crates, bottles...) are non-kinematic rigidbodies on the
    // "Breakable" layer (where the Poltergeist picks the props it throws, and where Breakable units live), a few maybe
    // on "StaticDoodad". The player's body (CMF's walker, a dynamic Rigidbody) pushes them by plain contact, and the
    // game's melee hits push any rigidbody on those two layers that is not an enemy (MeleeCollider.HitRigidbody). A
    // breakable breaks on damage, on any contact when it is marked so (Breakable.breakOnFirstContact: the body does it
    // too), or when it hits something faster than 12.2 m/s; a prop faster than 8.7 m/s hurts whoever it hits
    // (PhysicsVelocityDamage).
    //
    // How: no collider of ours, so no game script ever sees a contact with a hand, the layer matrix is untouched, and
    // nothing can be crushed into a wall or shot away by depenetration. Each physics step, a capsule per hand (palm to
    // mid-fingers, from the pose the glove is drawn at) is overlapped with those layers; a pushable body it touches gets
    // the hand's speed along the contact normal, reached at a limited acceleration (500 N over the mass, between 15 and
    // 250 m/s2), plus a gentle push out (at most 0.4 m/s) while the hand is in it; a share of the push turns into spin
    // (barrels tip, bottles topple), at most 12 rad/s.
    // - The ground's friction is made up on top (Grip): SULFUR's gravity is 20 m/s2 (DynamicsManager, twice the
    //   Earth's), so a prop resting on the floor loses 12 m/s2 to friction at the default 0.6, 20 m/s2 at 1.0: as much
    //   as or more than the 15 m/s2 a hand gave a 40-80 kg prop, which then never moved (first push-1 run: 0.00 m with
    //   39-74 pushes). The body has no such limit: the walker drives it at its speed and the contact gives the prop
    //   whatever it takes. Once a step for a body, after both hands, what the world took from its horizontal speed in
    //   the last step, along the horizontal part of what the hands drive it with (hands moving into it, the prop not
    //   ahead of them, even slowly), is given back: at most what friction at 1 can take (its weight), so the caps hold
    //   for what the prop gains. None up a slope where its weight's share along the way is more than the hand lifts
    //   (500 N: a heavy crate is not walked up a ramp, a 40 kg one crosses a gentle cave floor as on the level): seen
    //   from its speed, confirmed by the ground under it (a crate tipping on the level or a seam in the floor is not a
    //   slope), remembered while it stands on it and read from the ground again 1 s on. None while it rises without
    //   moving along (lifted, onto a step), nor while something holds it (more taken than friction could, and it did
    //   not move: a wall, a unit, a stack), tested again by a step of make-up 0.3 s on.
    // - The hand's speed: the controller's own (SteamVR) plus the body's walking speed, counted up to 3 m/s; well under
    //   the game's damage speeds.
    // - A hand moving away never pulls. Lifting: never faster than the hand rises, and only what 500 N can carry
    //   against gravity (25 kg at 20 m/s2); heavier props slide, a still hand never lifts anything.
    // - A fast hand also sweeps the path it took since the step before, in the body's frame (so walking, a snap turn or
    //   a teleport never sweep): a punch does not pass through a bottle. A body the hand touched the step before is
    //   not swept (a hand leaving it does not drag it along), nor one behind where the hand was.
    // - With the capsule's axis inside a prop (a fast hand into a heavy one), the push goes along the hand's motion if
    //   it goes in, else along the side the hand came in from, else nowhere. A hand still touching a prop never pushes
    //   it against the side it came in from: once through it, a hand coming out of its far side does not drag it along,
    //   and a still hand or one coming back does not pull it back.
    // Held items push like the hand that holds them: the capsule stays on the hand, a gun or blade is not a bat.
    // Not pushed: kinematic bodies and those frozen in place (constraints), the player, enemies and other units
    // (breakables excepted, unless a unit threw or carries them), items on the ground and anything the game interacts
    // with (Interactable: pickups, doors, chests), cars, and anything over 400 kg. Breakables are never broken by a
    // hand: no contact event reaches them (a prop that breaks on any contact can still break when the push throws it
    // against something, as the body's push does).
    // Off while a menu, the inventory, a dialogue, a cutscene, a load or SteamVR's dashboard is up, while the game is
    // paused, for a hand whose tracking is lost, and with Body.HandPush off.
    // A contact gives that hand a short tick, stronger for a harder hit.
    internal sealed class HandPush : MonoBehaviour
    {
        private const float Radius = 0.04f;              // capsule radius at 100% hand size
        private const float MaxSpeed = 3f;               // hand speed counted, and the most a push gives along the normal
        private const float PushForce = 500f, MinAccel = 15f, MaxAccel = 250f;
        private const float MaxMass = 400f;
        private const float DepthGain = 8f, MaxDepthSpeed = 0.4f; // the push out while the hand is in the prop
        private const float SpinShare = 0.35f, MaxSpin = 12f;
        private const float MaxGrip = 1f;                // ground friction made up, at most this times the prop's weight
        private const float Rising = 0.05f;              // m/s up, not moving along: lifted or onto a step, none made up
        private const float MinRise = 0.005f;            // m/s up counted for a slope (contact jitter under it)
        private const float NoProgress = 0.02f, MovingAgain = 0.05f; // m/s along the drive: held by something; free again
        private const float HoldStuck = 0.3f, HoldClimb = 1f; // s a prop is left without make-up before it is tested again
        private const float JumpSpeed = 15f;             // arm faster than this between two frames: recenter or a glitch
        private const float MaxSweep = 0.3f;             // arm path longer than this in one step: same
        private const float HapticGap = 0.08f;

        public static HandPush Instance { get; private set; }

        private enum Why : byte { Ok, Player, Unit, Interactable, Car, Kinematic, Frozen, Heavy, Broken, Owned }

        private enum Block : byte { None, NotStarted, Off, Physics, NoPlayer, GameState, Dead, Paused, Menu, Dashboard, Cutscene }

        private sealed class Hand
        {
            public readonly bool Left;
            public bool Has, HadFixed;
            public Vector3 LastBody, ArmVel, FixedBody;  // body frame: the anchor's yaw and position taken out
            public float NextHaptic;
            public HashSet<Rigidbody> Touching = new HashSet<Rigidbody>(), TouchingNow = new HashSet<Rigidbody>();
            public readonly Dictionary<Rigidbody, Vector3> Normals = new Dictionary<Rigidbody, Vector3>(); // last push side
            public Hand(bool left) { Left = left; }
        }

        private struct Entry { public Why Fixed; public Unit Unit; public Component What; }

        private struct Contact
        {
            public Rigidbody Rb;
            public Vector3 Point, Normal;
            public float Depth;
            public bool Through; // out of its far side: still touched (its side kept), never pushed
        }

        // A body touched this physics step: its velocity when first touched, what the hands gave it (not yet in its
        // velocity: applied by the simulation), and what they drive it with (each hand moving into it: the normal's
        // horizontal part times the hand's speed along it), the way the ground's friction is made up after both hands.
        private struct Touch
        {
            public Vector3 Before, Push, Drive;
        }

        private readonly Hand left = new Hand(true), right = new Hand(false);
        private static readonly Dictionary<Rigidbody, Entry> Cache = new Dictionary<Rigidbody, Entry>();
        private static readonly Dictionary<Rigidbody, Touch> Pending = new Dictionary<Rigidbody, Touch>();
        // The velocity each body touched the step before would have had without the world (friction, drag, something in
        // the way): its velocity then plus what the hands gave it.
        private static readonly Dictionary<Rigidbody, Vector3> Expected = new Dictionary<Rigidbody, Vector3>();
        // Bodies whose friction is not made up for a while, with the way they were driven: something holds them (a wall,
        // a unit, a stack), or they stand on a slope steeper than the hand lifts them up (Climb); tested again from Until.
        private struct Mark
        {
            public Vector3 Way;
            public float Until;
            public bool Climb;
        }
        private static readonly Dictionary<Rigidbody, Mark> Marks = new Dictionary<Rigidbody, Mark>();
        private static readonly List<Contact> Contacts = new List<Contact>();
        private static readonly List<Rigidbody> Stale = new List<Rigidbody>(), Touched = new List<Rigidbody>();
        private static readonly Collider[] Hits = new Collider[32];
        private static readonly Collider[] Wide = new Collider[512];
        private static readonly RaycastHit[] Down = new RaycastHit[8];
        private static int mask = -1;
        private static string maskText = "not set up";
        private static bool loggedSetUp;
        private Block block = Block.NotStarted;
        private GameState blockState;
        private int contacts, pushes, ticks, grips, held;
        private float gripped; // m/s of ground friction made up, in all; held: steps it was not (a slope, a lift, a hold)
        private Rigidbody lastPushed;
        private bool testing;

        private void Awake()
        {
            Instance = this;
            // pushables [radius]: the bodies around the hands (or the player) and whether the hands push them.
            Dev.DevCommands.Register("pushables", a => List(a.Length > 0 ? Num(a[0]) : 1.5f));
            // handpush [on|off|test <hand speed m/s> <distance m>]: state and counters; on/off; the push test.
            Dev.DevCommands.Register("handpush", a =>
            {
                string verb = a.Length > 0 ? a[0] : "";
                if (verb == "on" || verb == "off") { VRConfig.HandPush.Value = verb == "on"; return "HandPush " + VRConfig.HandPush.Value; }
                if (verb == "test")
                {
                    if (testing) return "a test is already running";
                    StartCoroutine(Test(a.Length > 1 ? Num(a[1]) : 1.2f, a.Length > 2 ? Num(a[2]) : 1.2f));
                    return "test started (see the [push] test line)";
                }
                return State();
            });
        }

        private static float Num(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        // ---- Hand poses and speeds

        /// <summary>The hand's capsule in the world: palm to mid-fingers, on the palm side.</summary>
        private static bool Probe(bool isLeft, out Vector3 a, out Vector3 b, out float r)
        {
            a = b = Vector3.zero;
            r = Radius * Mathf.Clamp(VRConfig.HandSize.Value, 50f, 150f) / 100f;
            if (!HandRig.HandFrame(isLeft, out Vector3 wrist, out Vector3 f, out Vector3 n, out float len)) return false;
            a = wrist + f * (0.45f * len) - n * (0.1f * len);
            b = wrist + f * (1.3f * len) - n * (0.05f * len);
            return true;
        }

        /// <summary>A hand pushes only with a fresh pose (not one kept from before a tracking loss). The null headset of
        /// the test runs has no controllers: its fake hands stand in.</summary>
        private static bool Usable(bool isLeft)
        {
            if (!(isLeft ? SteamVRInput.LeftHeld : SteamVRInput.RightHeld)) return true;
            return HandRig.FakeHands && !(isLeft ? SteamVRInput.LeftHand : SteamVRInput.RightHand).Valid;
        }

        // The body's frame: the world with the anchor (the player's position and yaw, moved in HeadRig.LateUpdate)
        // taken out. Only the arm moves in it: walking, snap turns and teleports do not.
        private static Vector3 ToBody(Vector3 world) => Quaternion.Inverse(VR.HeadRig.AnchorYaw) * (world - VR.HeadRig.AnchorPosition);
        private static Vector3 FromBody(Vector3 body) => VR.HeadRig.AnchorPosition + VR.HeadRig.AnchorYaw * body;

        private void Update()
        {
            Track(left);
            Track(right);
        }

        // The arm's own velocity in the world, smoothed over about 30 ms: SteamVR's estimate for the controller (plus
        // the turn of the hand around it), else (fake hands) from frame to frame in the body's frame, where a jump
        // faster than an arm moves (recenter, tracking glitch) is dropped.
        private static void Track(Hand h)
        {
            if (!Usable(h.Left) || !Probe(h.Left, out Vector3 a, out Vector3 b, out _)) { h.Has = false; h.ArmVel = Vector3.zero; return; }
            Vector3 mid = (a + b) * 0.5f;
            Vector3 body = ToBody(mid);
            float dt = Time.unscaledDeltaTime; // real time: the arm's speed, also while the rosary slows the game
            bool have = ControllerVelocity(h.Left, mid, out Vector3 v);
            if (!have && h.Has && dt > 1e-5f)
            {
                Vector3 vb = (body - h.LastBody) / dt;
                if (vb.sqrMagnitude <= JumpSpeed * JumpSpeed) { v = VR.HeadRig.AnchorYaw * vb; have = true; }
            }
            if (have) h.ArmVel = Vector3.Lerp(h.ArmVel, v, 1f - Mathf.Exp(-Mathf.Max(dt, 0f) / 0.03f));
            h.LastBody = body;
            h.Has = true;
        }

        private static bool ControllerVelocity(bool isLeft, Vector3 at, out Vector3 v)
        {
            v = Vector3.zero;
            var pose = isLeft ? SteamVRInput.LeftHand : SteamVRInput.RightHand;
            if (!pose.Valid || !pose.HasVelocity || !HandRig.ControllerPose(isLeft, out Vector3 cPos, out _)) return false;
            VR.HeadRig.TrackingToWorld(Vector3.zero, Quaternion.identity, out _, out Quaternion toWorld);
            float scale = Mathf.Max(0.1f, VRConfig.WorldScale.Value);
            Vector3 w = toWorld * pose.AngularVelocity;
            v = toWorld * pose.Velocity / scale + Vector3.Cross(w, at - cPos);
            return true;
        }

        /// <summary>The body's walking speed (horizontal, as Throwing adds it).</summary>
        private static Vector3 BodyVelocity()
        {
            try
            {
                var p = StaticInstance<GameManager>.Instance?.PlayerScript;
                Vector3 v = p != null && p.movement != null ? p.movement.GetVelocity() : Vector3.zero;
                return new Vector3(v.x, 0f, v.z);
            }
            catch { return Vector3.zero; }
        }

        // ---- When

        private Block Blocked()
        {
            if (!VRConfig.HandPush.Value) return Block.Off;
            if (Physics.simulationMode != SimulationMode.FixedUpdate) return Block.Physics;
            var gm = StaticInstance<GameManager>.Instance;
            if (gm == null || gm.PlayerScript == null || gm.PlayerUnit == null) return Block.NoPlayer;
            if (gm.gameState != GameState.Running) { blockState = gm.gameState; return Block.GameState; }
            if (gm.PlayerUnit.unitState == UnitState.Dead) return Block.Dead;
            if (Time.timeScale <= 0.01f) return Block.Paused;
            if (UI.VRUI.MenuOpen || UI.VRMenu.Open) return Block.Menu;
            if (SteamVRInput.DashboardOpen) return Block.Dashboard;
            if (VR.Cinema.Active) return Block.Cutscene;
            return Block.None;
        }

        private string BlockText()
        {
            switch (block)
            {
                case Block.None: return "active";
                case Block.NotStarted: return "blocked: not started";
                case Block.Off: return "blocked: off (Body.HandPush)";
                case Block.Physics: return "blocked: physics not running";
                case Block.NoPlayer: return "blocked: no player";
                case Block.GameState: return "blocked: game " + blockState;
                case Block.Dead: return "blocked: player dead";
                case Block.Paused: return "blocked: paused";
                case Block.Menu: return "blocked: menu open";
                case Block.Dashboard: return "blocked: SteamVR dashboard";
                default: return "blocked: cutscene";
            }
        }

        // ---- What

        /// <summary>The layers the game's loose props live on, among those the player's body collides with; logged once a
        /// session with the rest of the rules.</summary>
        private static void SetUp()
        {
            var gm = StaticInstance<GameManager>.Instance;
            Collider body = gm != null && gm.PlayerUnit != null ? gm.PlayerUnit.mainCollider : null;
            int playerLayer = body != null ? body.gameObject.layer : LayerMask.NameToLayer("Player");
            int m = 0;
            var sb = new StringBuilder();
            foreach (string name in new[] { "Breakable", "StaticDoodad" })
            {
                int l = LayerMask.NameToLayer(name);
                if (l < 0) { sb.Append(name).Append(" (no such layer) "); continue; }
                bool touches = playerLayer < 0 || !Physics.GetIgnoreLayerCollision(playerLayer, l);
                if (touches) m |= 1 << l;
                sb.Append($"{name} ({l}, the body {(touches ? "pushes it" : "passes through: left out")}) ");
            }
            if (m == 0)
            {
                int l = LayerMask.NameToLayer("Breakable");
                m = l >= 0 ? 1 << l : 0;
                sb.Append("- none touched by the body: Breakable alone ");
            }
            mask = m;
            maskText = $"mask 0x{m:X8} = {sb.ToString().TrimEnd()}";
            if (gm == null || gm.PlayerUnit == null || loggedSetUp) return;
            loggedSetUp = true;
            float g = Mathf.Abs(Physics.gravity.y);
            Plugin.Log.LogInfo($"[push] hand push set up: no collider of its own (overlap queries each physics step), a capsule " +
                $"per hand r {Radius * 100f:0} cm at 100% hand size, palm to mid-fingers; player layer {playerLayer} " +
                $"({LayerMask.LayerToName(playerLayer)}); {maskText}; pushable = non-kinematic, not frozen rigidbodies on those " +
                $"layers, not the player, not units except breakables no unit owns, not interactables (items on the ground, " +
                $"doors, chests), not cars, at most {MaxMass:0} kg; hand speed (controller + walking) counted up to " +
                $"{MaxSpeed:0} m/s, {PushForce:0} N over the mass ({MinAccel:0} to {MaxAccel:0} m/s2) plus the ground's friction " +
                $"(gravity {Physics.gravity.y:0.##} m/s2; made up once a step after both hands, along their drive, at most " +
                $"{MaxGrip:0.#} x the weight, none up a slope where the weight's share is over {PushForce:0} N (from the ground " +
                $"under it, read again {HoldClimb:0} s on), while the prop is lifted, or while something holds it (tested again " +
                $"{HoldStuck:0.#} s on)), lifting {PushForce:0} N only (up to " +
                $"{(g > 0.01f ? PushForce / g : MaxMass):0} kg), spin at most {MaxSpin:0} rad/s; setting HandPush " +
                $"{VRConfig.HandPush.Value}.");
        }

        /// <summary>Whether the hands may push this body (no allocation: it runs for every touched body each step).</summary>
        private static Why Verdict(Rigidbody rb, out Entry e)
        {
            if (!Cache.TryGetValue(rb, out e))
            {
                e = Fixed(rb);
                if (Cache.Count > 4096) Cache.Clear();
                Cache[rb] = e;
            }
            if (e.Fixed != Why.Ok) return e.Fixed;
            if (rb.isKinematic) return Why.Kinematic;
            // Held in place on the ground plane: the body cannot push it either.
            const RigidbodyConstraints Flat = RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ;
            if ((rb.constraints & Flat) == Flat) return Why.Frozen;
            if (rb.mass > MaxMass) return Why.Heavy;
            if (e.Unit != null)
            {
                if (e.Unit.unitState == UnitState.Dead) return Why.Broken;
                // Owned by a unit: thrown or carried (a grenade, the Poltergeist's missile). A breakable inside another
                // one is owned by it (Unit.Start): still a prop.
                if (e.Unit.owner != null && !(e.Unit.owner is Breakable)) return Why.Owned;
            }
            return Why.Ok;
        }

        private static Why Verdict(Rigidbody rb) => Verdict(rb, out _);

        // What does not change for a body (the rest is checked each time: kinematic, mass, broken, owned).
        private static Entry Fixed(Rigidbody rb)
        {
            var e = new Entry { Unit = rb.GetComponentInParent<Unit>() };
            e.What = e.Unit;
            var gm = StaticInstance<GameManager>.Instance;
            if ((gm != null && gm.PlayerScript != null && rb.transform.IsChildOf(gm.PlayerScript.transform)) || (e.Unit != null && e.Unit.isPlayer))
                e.Fixed = Why.Player;
            else if (e.Unit != null && !(e.Unit is Breakable))
                e.Fixed = Why.Unit;
            else
            {
                var it = rb.GetComponentInParent<Interactable>();
                if (it != null) { e.Fixed = Why.Interactable; e.What = it; }
                else if (rb.GetComponentInParent<PhysicsVelocityCarDamage>() != null || rb.GetComponentInParent<DriveableCar>() != null) e.Fixed = Why.Car;
            }
            return e;
        }

        private static string Describe(Rigidbody rb, Why why, Entry e)
        {
            switch (why)
            {
                case Why.Ok: return "PUSHABLE";
                case Why.Player: return "the player";
                case Why.Unit: return "a unit (" + (e.What != null ? e.What.GetType().Name : "?") + ")";
                case Why.Interactable: return "interactable (" + (e.What != null ? e.What.GetType().Name : "?") + ")";
                case Why.Car: return "a car";
                case Why.Kinematic: return "kinematic";
                case Why.Frozen: return "frozen in place (" + rb.constraints + ")";
                case Why.Heavy: return $"too heavy ({rb.mass:0} kg)";
                case Why.Broken: return "broken";
                default: return "owned by " + (e.Unit != null && e.Unit.owner != null ? e.Unit.owner.name : "?");
            }
        }

        // Shapes Collider.ClosestPoint works on (a dynamic body's mesh collider is always convex).
        private static bool Shape(Collider c) => c is BoxCollider || c is SphereCollider || c is CapsuleCollider || (c is MeshCollider m && m.convex);

        // ---- Pushing

        private void FixedUpdate()
        {
            Pending.Clear();
            Block why = Blocked();
            if (why != Block.None)
            {
                block = why;
                Release(left);
                Release(right);
                Expected.Clear();
                Marks.Clear();
                return;
            }
            block = Block.None;
            if (!loggedSetUp || mask == -1) SetUp();
            Vector3 bodyVel = BodyVelocity();
            Step(left, bodyVel);
            Step(right, bodyVel);
            MakeUp();
            // What each touched body should have next step, but for the world (bodies no longer touched are forgotten).
            Expected.Clear();
            foreach (var kv in Pending) Expected[kv.Key] = kv.Value.Before + kv.Value.Push;
        }

        // The ground's friction, once a step for each touched body, after both hands: along the horizontal part of what
        // they drive it with together (a hand resting on a crate's lid drives nothing, the other one's push on its side is
        // still made up; two hands on two faces of a corner drive it between them). Horizontal: never lifts, never pulls.
        private void MakeUp()
        {
            Touched.Clear();
            foreach (var kv in Pending) Touched.Add(kv.Key);
            for (int i = 0; i < Touched.Count; i++)
            {
                Rigidbody rb = Touched[i];
                if (rb == null) continue;
                Touch t = Pending[rb];
                Vector3 grip = Grip(rb, t);
                if (grip.sqrMagnitude < 1e-6f) continue;
                rb.AddForce(grip, ForceMode.VelocityChange);
                t.Push += grip;
                Pending[rb] = t;
                grips++;
                gripped += grip.magnitude;
                lastPushed = rb;
            }
            // Bodies no longer touched are forgotten.
            Stale.Clear();
            foreach (var k in Marks.Keys) if (!Pending.ContainsKey(k)) Stale.Add(k);
            for (int i = 0; i < Stale.Count; i++) Marks.Remove(Stale[i]);
        }

        private static void Release(Hand h)
        {
            h.Touching.Clear();
            h.Normals.Clear();
            h.HadFixed = false;
        }

        private void Step(Hand h, Vector3 bodyVel)
        {
            if (!Usable(h.Left) || !Probe(h.Left, out Vector3 a, out Vector3 b, out float r)) { Release(h); return; }
            Vector3 mid = (a + b) * 0.5f;
            Vector3 vel = Vector3.ClampMagnitude(h.ArmVel + bodyVel, MaxSpeed);
            // The sweep follows the arm alone: where the hand was in the body's frame, put back with this step's anchor.
            Vector3 body = ToBody(mid);
            float moved = (body - h.FixedBody).sqrMagnitude;
            bool sweep = h.HadFixed && moved > r * r && moved < MaxSweep * MaxSweep;
            Vector3 from = FromBody(h.FixedBody);
            h.FixedBody = body;
            h.HadFixed = true;

            Contacts.Clear();
            int count = Physics.OverlapCapsuleNonAlloc(a, b, r, Hits, mask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++) Consider(h, Hits[i], a, b, r, vel);
            if (sweep)
            {
                count = Physics.OverlapCapsuleNonAlloc(from, mid, r, Hits, mask, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; i++) ConsiderSwept(h, Hits[i], from, mid, vel);
            }

            h.TouchingNow.Clear();
            for (int i = 0; i < Contacts.Count; i++) Push(h, Contacts[i], vel);
            var t = h.Touching;
            h.Touching = h.TouchingNow;
            h.TouchingNow = t;
            // The sides of bodies no longer touched are forgotten.
            Stale.Clear();
            foreach (var k in h.Normals.Keys) if (!h.Touching.Contains(k)) Stale.Add(k);
            for (int i = 0; i < Stale.Count; i++) h.Normals.Remove(Stale[i]);
        }

        private static Vector3 OnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = Vector3.Dot(p - a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-8f);
            return a + ab * Mathf.Clamp01(t);
        }

        private static int IndexOf(Rigidbody rb)
        {
            for (int i = 0; i < Contacts.Count; i++) if (Contacts[i].Rb == rb) return i;
            return -1;
        }

        private static void Consider(Hand h, Collider col, Vector3 a, Vector3 b, float r, Vector3 vel)
        {
            Rigidbody rb = col != null ? col.attachedRigidbody : null;
            if (rb == null || !Shape(col) || Verdict(rb) != Why.Ok) return;

            var c = new Contact { Rb = rb };
            // The closest points of the capsule's axis and the collider, refined twice.
            Vector3 s = OnSegment(a, b, col.bounds.center);
            Vector3 p = col.ClosestPoint(s);
            s = OnSegment(a, b, p);
            p = col.ClosestPoint(s);
            Vector3 d = p - s;
            float dist = d.magnitude;
            // The side the hand came in from, while it keeps touching the body (Normals only keeps the bodies touched
            // the step before).
            bool kept = h.Normals.TryGetValue(rb, out Vector3 side);
            if (dist > 1e-4f)
            {
                if (dist > r + 0.005f) return;
                c.Normal = d / dist;
                c.Point = p;
                c.Depth = r - dist;
                // Out of the far side of a prop the hand went through: it is leaving it, so no push (as the sweep, it
                // never drags a prop along), but the prop stays touched with the side the hand came in from, so a
                // still hand or one coming back does not push it back toward where it came from.
                if (kept && Vector3.Dot(c.Normal, side) < 0f) { c.Normal = side; c.Depth = 0f; c.Through = true; }
            }
            else
            {
                // The axis is inside (a fast hand into a heavy prop): along the hand's motion if it goes in, else the
                // side the hand came in from, else no push (a still hand under a prop never floats it). Never against
                // the side it came in from: a hand coming back out does not drag the prop along.
                if (vel.sqrMagnitude > 0.04f && Vector3.Dot(vel, col.bounds.center - s) > 0f) c.Normal = vel.normalized;
                else if (kept) c.Normal = side;
                else return;
                if (kept && Vector3.Dot(c.Normal, side) < 0f) c.Normal = side;
                c.Point = s;
                c.Depth = r;
            }
            // Several colliders of one body: a real contact over one the hand leaves through (even a grazing one, its depth
            // just under 0, against a through one's 0), else the deepest.
            int at = IndexOf(rb);
            if (at < 0) Contacts.Add(c);
            else if (c.Through != Contacts[at].Through ? !c.Through : c.Depth > Contacts[at].Depth) Contacts[at] = c;
        }

        // On the arm's path since the step before (not where the hand is now): pushed along the hand's motion. Not a body
        // the hand already touched the step before (leaving it, the path starts on it), nor one behind where the hand was.
        private static void ConsiderSwept(Hand h, Collider col, Vector3 from, Vector3 to, Vector3 vel)
        {
            Rigidbody rb = col != null ? col.attachedRigidbody : null;
            if (rb == null || !Shape(col) || vel.sqrMagnitude < 0.04f || IndexOf(rb) >= 0 || h.Touching.Contains(rb)) return;
            if (Verdict(rb) != Why.Ok) return;
            Vector3 p = col.ClosestPoint(OnSegment(from, to, col.bounds.center));
            if (Vector3.Dot(p - from, vel) <= 0f) return;
            Contacts.Add(new Contact { Rb = rb, Normal = vel.normalized, Point = p, Depth = 0f });
        }

        private void Push(Hand h, Contact c, Vector3 vel)
        {
            Rigidbody rb = c.Rb;
            if (rb == null) return;
            h.TouchingNow.Add(rb);
            bool first = !h.Touching.Contains(rb);
            if (first) contacts++;
            Vector3 n = c.Normal;
            h.Normals[rb] = n;
            if (!Pending.TryGetValue(rb, out Touch t)) { t = new Touch { Before = rb.linearVelocity }; Pending[rb] = t; }
            float vn = Vector3.Dot(vel, n);
            if (vn < -0.1f || c.Through) return; // the hand moves away, or leaves it out of its far side: nothing pulls

            Vector3 pend = t.Push; // the other hand's push this step, not yet in the body's velocity
            Vector3 bodyV = rb.linearVelocity + pend;
            float propN = Vector3.Dot(rb.GetPointVelocity(c.Point) + pend, n);
            if (first) Tick(h, vn - propN);
            float target = Mathf.Min(MaxSpeed, Mathf.Max(0f, vn) + Mathf.Min(c.Depth * DepthGain, MaxDepthSpeed));
            float need = target - propN;
            // The hand drives the prop when it moves into it (even slowly) and the prop is not ahead of it: the ground's
            // friction is made up along that after both hands (MakeUp), even when this hand has nothing to add.
            if (vn > 0.01f && need > -0.01f)
            {
                t.Drive += new Vector3(n.x, 0f, n.z) * vn;
                Pending[rb] = t;
            }
            if (need <= 0.01f) return; // nothing to add: never a prop already as fast as the hand
            float dt = Time.fixedDeltaTime;
            float force = PushForce / Mathf.Max(rb.mass, 0.01f);
            float dv = Mathf.Min(need, Mathf.Clamp(force, MinAccel, MaxAccel) * dt);
            dv = Mathf.Min(dv, MaxSpeed - Vector3.Dot(bodyV, n));
            if (dv <= 0f) return;
            Vector3 push = n * dv;
            // Lifting: never faster than the hand rises, and only with the hand's own force against gravity (500 N:
            // 25 kg at most at SULFUR's 20 m/s2); the push out of a prop never lifts it.
            if (push.y > 0f)
                push.y = Mathf.Min(push.y, Mathf.Min(Mathf.Max(0f, vel.y - bodyV.y), Mathf.Min(force, MaxAccel) * dt));
            if (push.sqrMagnitude < 1e-6f) return;

            rb.AddForce(push, ForceMode.VelocityChange);
            t.Push = pend + push;
            Pending[rb] = t;
            // Part of the hand's push as spin about the centre of mass: a barrel pushed high tips, a bottle topples.
            Vector3 arm = c.Point - rb.worldCenterOfMass;
            float room = MaxSpin - rb.angularVelocity.magnitude;
            if (room > 0f && arm.sqrMagnitude > 1e-4f)
            {
                Vector3 w = Vector3.Cross(arm, push) / Mathf.Max(arm.sqrMagnitude, 0.01f) * SpinShare;
                rb.AddTorque(Vector3.ClampMagnitude(w, room), ForceMode.VelocityChange);
            }
            pushes++;
            lastPushed = rb;
        }

        // What the world took from the prop's horizontal speed in the last step along the hands' drive (the ground's
        // friction), measured against what it would have had: given back, so the hand's push is what the prop gains, as
        // with the body's. At most what friction at MaxGrip can take in a step (its weight at 1). Nothing the first step
        // it is touched (nothing measured yet), and none:
        // - up a slope where its weight's share along the way (mass x g x the slope) is more than the hand lifts (500 N):
        //   a heavy crate is not walked up a ramp, a light one still is, and a gentle cave floor changes nothing for a
        //   40 kg crate. Seen from its speed (up over along), confirmed by the ground under it (its speed alone is noisy:
        //   a crate tipping on the level, a seam in a mesh floor). Over 25 kg (a slope can matter) the ground's verdict is
        //   remembered along that way while it stands (stopped on the ramp, it gets none back) and read again from the
        //   ground after HoldClimb or when driven another way; lighter, or no ground found, only that step goes without;
        // - while it rises without moving along (lifted, or onto a step);
        // - once something holds it: more taken than friction could and no progress is a wall, a unit or a stack, not
        //   the ground. Remembered along that way until it moves along again, or HoldStuck later: a step of make-up then
        //   tests it again (the obstacle may have moved away, or the ground's friction is just over 1).
        private Vector3 Grip(Rigidbody rb, Touch t)
        {
            Vector3 drive = new Vector3(t.Drive.x, 0f, t.Drive.z);
            if (drive.sqrMagnitude < 1e-4f || !Expected.TryGetValue(rb, out Vector3 was)) return Vector3.zero;
            Vector3 d = drive.normalized;
            Vector3 now = t.Before;
            float along = now.x * d.x + now.z * d.z;
            float g = Mathf.Abs(Physics.gravity.y), time = Time.fixedTime;
            bool marked = Marks.TryGetValue(rb, out Mark m);
            bool heavy = rb.mass * g > PushForce; // over 25 kg at SULFUR's gravity: a slope can be more than the hand lifts
            if (along > MovingAgain)
            {
                if (now.y > MinRise && rb.mass * g * now.y / along > PushForce)
                {
                    // Rising faster than the hand could lift it along. Lighter than 25 kg (lifted, or popped up): that
                    // step only. Heavier: up a slope if the ground under it says so (remembered); no ground found, that
                    // step only; the level under it (tipping, a seam), made up as usual.
                    if (!heavy) { held++; return Vector3.zero; }
                    if (!Slope(rb, d, out float rise)) { held++; return Vector3.zero; }
                    if (rb.mass * g * rise > PushForce)
                    {
                        Marks[rb] = new Mark { Way = d, Until = time + HoldClimb, Climb = true };
                        held++;
                        return Vector3.zero;
                    }
                }
                if (marked) Marks.Remove(rb); // moving along on the level or a gentle slope: free again
            }
            else
            {
                if (now.y > Rising) { held++; return Vector3.zero; }
                if (marked)
                {
                    bool same = Vector3.Dot(d, m.Way) > 0.9f;
                    if (time < m.Until && same) { held++; return Vector3.zero; }
                    // A slope's mark run out, or driven another way: the ground under it says whether that way still
                    // climbs too steeply (no blind step of make-up to find out).
                    if (m.Climb && Slope(rb, d, out float rise) && rb.mass * g * rise > PushForce)
                    {
                        Marks[rb] = new Mark { Way = d, Until = time + HoldClimb, Climb = true };
                        held++;
                        return Vector3.zero;
                    }
                    Marks.Remove(rb); // a hold tested again by a step of make-up; driven another way; the level again
                }
            }
            float lost = (was.x - now.x) * d.x + (was.z - now.z) * d.z;
            if (lost <= 0f) return Vector3.zero;
            float most = MaxGrip * g * Time.fixedDeltaTime;
            if (lost > most + NoProgress && along < NoProgress)
            {
                Marks[rb] = new Mark { Way = d, Until = time + HoldStuck };
                held++;
                return Vector3.zero;
            }
            return d * Mathf.Min(lost, most);
        }

        // The ground under a body's centre of mass (level geometry, or a body it stands on; not itself): how much it rises
        // per metre along d (a wall-steep face counts as 10). Only when a slope's verdict is to be made or renewed.
        private static bool Slope(Rigidbody rb, Vector3 d, out float rise)
        {
            rise = 0f;
            var gm = StaticInstance<GameManager>.Instance;
            int layers = (gm != null ? gm.geometryLayer.value : 0) | mask;
            int count = Physics.RaycastNonAlloc(rb.worldCenterOfMass, Vector3.down, Down, 3f, layers, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            Vector3 n = Vector3.up;
            for (int i = 0; i < count; i++)
            {
                if (Down[i].collider == null || Down[i].collider.attachedRigidbody == rb || Down[i].distance >= best) continue;
                best = Down[i].distance;
                n = Down[i].normal;
            }
            if (best == float.MaxValue) return false;
            rise = n.y > 0.1f ? -(n.x * d.x + n.z * d.z) / n.y : 10f;
            return true;
        }

        private void Tick(Hand h, float impact)
        {
            if (impact < 0.1f || Time.unscaledTime < h.NextHaptic) return;
            h.NextHaptic = Time.unscaledTime + HapticGap;
            float k = Mathf.Clamp01(impact / 2.5f);
            SteamVRInput.Haptic(h.Left, 0.02f + 0.03f * k, 0.15f + 0.55f * k, 120f);
            ticks++;
        }

        // ---- Dev

        private string State()
        {
            if (mask == -1) SetUp();
            return $"HandPush {VRConfig.HandPush.Value}, {BlockText()}; {maskText}; " +
                   $"left {(Usable(true) ? "tracked" : "lost")} arm {left.ArmVel.magnitude:0.00} m/s, right {(Usable(false) ? "tracked" : "lost")} " +
                   $"arm {right.ArmVel.magnitude:0.00} m/s, body {BodyVelocity().magnitude:0.00} m/s; contacts {contacts}, pushes {pushes}, " +
                   $"ground friction made up {grips} times ({gripped:0.0} m/s in all, gravity {Physics.gravity.y:0.##} m/s2) and " +
                   $"held back {held} times (up a steep slope, lifted, or held by something), " +
                   $"haptic ticks {ticks}, last pushed {(lastPushed != null ? lastPushed.name : "-")}";
        }

        private static string List(float radius)
        {
            if (mask == -1) SetUp();
            var centers = new List<(string name, Vector3 at)>();
            foreach (bool l in new[] { true, false })
                if (Probe(l, out Vector3 a, out Vector3 b, out _)) centers.Add((l ? "left hand" : "right hand", (a + b) * 0.5f));
            var gm = StaticInstance<GameManager>.Instance;
            if (centers.Count == 0 && gm != null && gm.PlayerScript != null) centers.Add(("player", gm.PlayerScript.transform.position));
            if (centers.Count == 0) return "no hands and no player";

            var seen = new HashSet<Rigidbody>();
            var rows = new List<(float d, string text)>();
            int pushable = 0;
            foreach (var (name, at) in centers)
            {
                int count = Physics.OverlapSphereNonAlloc(at, radius, Wide, ~0, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; i++)
                {
                    Rigidbody rb = Wide[i].attachedRigidbody;
                    if (rb == null || !seen.Add(rb)) continue;
                    int layer = Wide[i].gameObject.layer;
                    string verdict;
                    if ((mask & (1 << layer)) == 0) verdict = "not on a push layer";
                    else
                    {
                        Why why = Verdict(rb, out Entry e);
                        if (why == Why.Ok) pushable++;
                        verdict = Describe(rb, why, e);
                    }
                    float d = Vector3.Distance(at, rb.worldCenterOfMass);
                    rows.Add((d, $"{rb.name} [{LayerMask.LayerToName(layer)}] {rb.mass:0.##} kg{(rb.isKinematic ? " kinematic" : "")} " +
                                 $"{d:0.00} m from the {name}: {verdict}"));
                }
            }
            rows.Sort((x, y) => x.d.CompareTo(y.d));
            var sb = new StringBuilder($"{rows.Count} bodies within {radius:0.##} m, {pushable} pushable ({maskText})");
            for (int i = 0; i < rows.Count && i < 25; i++) sb.Append(" | ").Append(rows[i].text);
            if (rows.Count > 25) sb.Append(" | ...");
            return sb.ToString();
        }

        private static Bounds BodyBounds(Rigidbody rb)
        {
            bool any = false;
            var bb = new Bounds(rb.worldCenterOfMass, Vector3.zero);
            foreach (var c in rb.GetComponentsInChildren<Collider>())
            {
                if (c.isTrigger || !c.enabled || c.attachedRigidbody != rb) continue;
                if (!any) { bb = c.bounds; any = true; }
                else bb.Encapsulate(c.bounds);
            }
            return bb;
        }

        /// <summary>The nearest pushable body of a reasonable size around a point (searched 10, 25, then 60 m around:
        /// the wide searches can fill up with static props).</summary>
        private static Rigidbody Nearest(Vector3 at)
        {
            foreach (float radius in new[] { 10f, 25f, 60f })
            {
                Rigidbody best = null;
                float bestD = float.MaxValue;
                int count = Physics.OverlapSphereNonAlloc(at, radius, Wide, mask, QueryTriggerInteraction.Ignore);
                for (int i = 0; i < count; i++)
                {
                    Rigidbody rb = Wide[i].attachedRigidbody;
                    if (rb == null || !Shape(Wide[i]) || Verdict(rb) != Why.Ok) continue;
                    Bounds bb = BodyBounds(rb);
                    if (bb.size.x > 1.5f || bb.size.z > 1.5f || bb.size.y > 2f || bb.size.y < 0.05f) continue;
                    float d = (rb.worldCenterOfMass - at).sqrMagnitude;
                    if (d < bestD) { bestD = d; best = rb; }
                }
                if (best != null) return best;
            }
            return null;
        }

        /// <summary>Nothing but the prop itself in a box.</summary>
        private static bool Free(Vector3 center, Vector3 extents, Rigidbody self)
        {
            int count = Physics.OverlapBoxNonAlloc(center, extents, Wide, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++) if (Wide[i].attachedRigidbody != self) return false;
            return true;
        }

        private static string Mat(Collider c)
        {
            if (c == null) return "nothing found";
            var m = c.sharedMaterial;
            return m == null ? $"{c.name}: default 0.6/0.6" : $"{c.name}: {m.name} {m.staticFriction:0.##}/{m.dynamicFriction:0.##} {m.frictionCombine}";
        }

        // PhysX's combine: the stronger mode of the two wins (average < minimum < multiply < maximum).
        private static int Rank(PhysicsMaterial m)
        {
            switch (m != null ? m.frictionCombine : PhysicsMaterialCombine.Average)
            {
                case PhysicsMaterialCombine.Maximum: return 3;
                case PhysicsMaterialCombine.Multiply: return 2;
                case PhysicsMaterialCombine.Minimum: return 1;
                default: return 0;
            }
        }

        /// <summary>The static friction coefficient between two colliders (no material: Unity's default, 0.6).</summary>
        private static float Friction(Collider a, Collider b)
        {
            PhysicsMaterial ma = a != null ? a.sharedMaterial : null, mb = b != null ? b.sharedMaterial : null;
            float fa = ma != null ? ma.staticFriction : 0.6f, fb = mb != null ? mb.staticFriction : 0.6f;
            switch (Mathf.Max(Rank(ma), Rank(mb)))
            {
                case 3: return Mathf.Max(fa, fb);
                case 2: return fa * fb;
                case 1: return Mathf.Min(fa, fb);
                default: return (fa + fb) * 0.5f;
            }
        }

        private static Collider FirstCollider(Rigidbody rb)
        {
            foreach (var c in rb.GetComponentsInChildren<Collider>())
                if (!c.isTrigger && c.enabled && c.attachedRigidbody == rb) return c;
            return null;
        }

        private static int testRuns;

        // Test runs (null headset): the nearest pushable prop is stood on the floor 0.5 m from the fake weapon hand
        // (ahead, else to the front-right, the right or the front-left: where its spot and its path are free), the hand
        // lowered to its middle and swept toward it at the given speed over the given distance, held, then brought back
        // the same way. The fake head looks down at the prop meanwhile, so the captures show it and the hand. The prop
        // must go with the hand (HandPush on), never faster than the push allows, and not come back with it. One
        // "[push] test N prop" line (its physics: what can hold it in place) and one "[push] test N result" line per run.
        private IEnumerator Test(float speed, float distance)
        {
            testing = true;
            int run = ++testRuns;
            string tag = $"[push] test {run}";
            bool fakeBefore = HandRig.FakeHands;
            float pitchBefore = VR.HeadRig.TestPitch;
            try
            {
                const float Gap = 0.5f;
                speed = Mathf.Max(0.1f, speed);
                bool weaponLeft = VRConfig.LeftHanded;
                HandRig.FakeHands = true;
                HandRig.FakeWeaponMove = Vector3.zero;
                yield return null;
                yield return null;
                var gm = StaticInstance<GameManager>.Instance;
                if (gm == null || gm.PlayerScript == null) { Plugin.Log.LogInfo($"{tag} result: not in a level."); yield break; }
                if (mask == -1) SetUp();
                Rigidbody rb = Nearest(gm.PlayerScript.transform.position);
                if (rb == null) { Plugin.Log.LogInfo($"{tag} result: no pushable prop within 60 m of the player."); yield break; }
                if (!Probe(weaponLeft, out Vector3 a, out Vector3 b, out _)) { Plugin.Log.LogInfo($"{tag} result: no hand pose."); yield break; }
                Vector3 mid = (a + b) * 0.5f;
                Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);

                // Where to stand it: the first direction where its spot and its path over the push are free.
                Bounds bb = BodyBounds(rb);
                Vector3 local = Vector3.forward, dir = yaw * local, center = Vector3.zero;
                Collider floor = null;
                string where = "ahead (no free direction found)";
                var tries = new[]
                {
                    (Vector3.forward, "ahead"), (new Vector3(0.7071f, 0f, 0.7071f), "front-right"),
                    (Vector3.right, "right"), (new Vector3(-0.7071f, 0f, 0.7071f), "front-left")
                };
                for (int i = 0; i < tries.Length; i++)
                {
                    Vector3 d = yaw * tries[i].Item1;
                    float half = Mathf.Abs(bb.extents.x * d.x) + Mathf.Abs(bb.extents.z * d.z);
                    Vector3 spot = mid + d * (Gap + half);
                    float bottom = spot.y - bb.extents.y;
                    Collider under = null;
                    if (Physics.Raycast(new Vector3(spot.x, mid.y + 0.5f, spot.z), Vector3.down, out RaycastHit hit, 4f, gm.geometryLayer, QueryTriggerInteraction.Ignore))
                    {
                        bottom = hit.point.y + 0.02f;
                        under = hit.collider;
                    }
                    Vector3 c = new Vector3(spot.x, bottom + bb.extents.y, spot.z);
                    if (i == 0) { center = c; floor = under; }
                    Vector3 shrunk = bb.extents * 0.9f;
                    if (!Free(c, shrunk, rb) || Physics.BoxCast(c, shrunk, d, Quaternion.identity, distance, ~0, QueryTriggerInteraction.Ignore)) continue;
                    local = tries[i].Item1;
                    dir = d;
                    center = c;
                    floor = under;
                    where = tries[i].Item2;
                    break;
                }
                Vector3 side = Vector3.Cross(Vector3.up, dir);

                Vector3 was = rb.position;
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.transform.position += center - bb.center;
                rb.position = rb.transform.position;
                Physics.SyncTransforms();
                rb.WakeUp();
                // The fake head looks down at the prop (the hands follow the head's yaw only): the captures show the prop,
                // the lowered hand and the push, 1.3 m or more below the eyes otherwise.
                Vector3 look = center - VR.HeadRig.HeadWorldPosition;
                VR.HeadRig.TestPitch = Mathf.Clamp(Mathf.Atan2(-look.y, new Vector2(look.x, look.z).magnitude) * Mathf.Rad2Deg, 0f, 70f);
                Plugin.Log.LogInfo($"{tag}: {rb.name} [{LayerMask.LayerToName(rb.gameObject.layer)}] {rb.mass:0.##} kg, size {bb.size:F2}, " +
                                   $"brought from {Vector3.Distance(was, rb.position):0.0} m away to stand {Gap} m {where} of the " +
                                   $"{(weaponLeft ? "left" : "right")} hand at {mid:F2}; head pitched {VR.HeadRig.TestPitch:0} deg down to see it.");
                yield return new WaitForSeconds(1.2f);
                if (rb == null) { Plugin.Log.LogInfo($"{tag} result: the prop went away (broken?)."); yield break; }

                // What can hold it in place, against the hand's 15 m/s2 or more: constraints, drag, the ground's friction.
                Collider own = FirstCollider(rb);
                float mu = Friction(own, floor), g = Mathf.Abs(Physics.gravity.y);
                Plugin.Log.LogInfo($"{tag} prop: constraints {rb.constraints}, drag {rb.linearDamping:0.##}, " +
                                   $"{(rb.IsSleeping() ? "asleep" : "awake")}, {(rb.useGravity ? "gravity" : "no gravity")} " +
                                   $"{Physics.gravity.y:0.##} m/s2; its material {Mat(own)}, the floor's {Mat(floor)}: friction about " +
                                   $"{mu:0.##} x {g:0.#} = {mu * g:0.#} m/s2 (the hand alone gives " +
                                   $"{Mathf.Clamp(PushForce / Mathf.Max(rb.mass, 0.01f), MinAccel, MaxAccel):0.#} m/s2; friction up to " +
                                   $"{MaxGrip * g:0.#} m/s2 is made up).");

                Vector3 start = rb.position;
                float dy = Mathf.Clamp(BodyBounds(rb).center.y - mid.y, -1.6f, 0.6f);
                HandRig.FakeWeaponMove = new Vector3(0f, dy, 0f);
                yield return new WaitForSeconds(0.3f);
                int c0 = contacts, p0 = pushes, t0 = ticks, g0 = grips, h0 = held;
                float gr0 = gripped;
                float top = 0f, z = 0f;
                while (z < distance && rb != null)
                {
                    z = Mathf.Min(distance, z + speed * Time.deltaTime);
                    HandRig.FakeWeaponMove = new Vector3(0f, dy, 0f) + local * z;
                    top = Mathf.Max(top, rb.linearVelocity.magnitude);
                    yield return null;
                }
                for (float t = 0f; t < 0.4f && rb != null; t += Time.deltaTime) { top = Mathf.Max(top, rb.linearVelocity.magnitude); yield return null; }
                if (rb == null) { Plugin.Log.LogInfo($"{tag} result: the prop went away (broken?)."); yield break; }
                Vector3 pushed = rb.position - start;
                while (z > 0f)
                {
                    z = Mathf.Max(0f, z - speed * Time.deltaTime);
                    HandRig.FakeWeaponMove = new Vector3(0f, dy, 0f) + local * z;
                    yield return null;
                }
                yield return new WaitForSeconds(1.5f);
                if (rb == null) { Plugin.Log.LogInfo($"{tag} result: the prop went away (broken?)."); yield break; }
                Vector3 after = rb.position - start;
                int gn = grips - g0;
                Plugin.Log.LogInfo($"{tag} result: {rb.name}, hand {speed:0.0} m/s over {distance:0.00} m {where}, HandPush " +
                                   $"{VRConfig.HandPush.Value}: moved {Vector3.Dot(pushed, dir):0.00} m along the push, " +
                                   $"{Vector3.Dot(pushed, side):0.00} m sideways, {pushed.y:0.00} m up; {Vector3.Dot(after, dir):0.00} m " +
                                   $"along once the hand was back; top speed {top:0.00} m/s; contacts {contacts - c0}, pushes {pushes - p0}, " +
                                   $"ground friction made up {gn} times ({(gn > 0 ? (gripped - gr0) / gn : 0f):0.00} m/s each) and " +
                                   $"held back {held - h0} times (up a steep slope, lifted, or held by something), " +
                                   $"haptic ticks {ticks - t0} (none on the null headset). Expected: on, 0.3 m or more along, top speed " +
                                   $"about {MaxSpeed:0} m/s or less, not back with the hand; off, under 0.05 m and no pushes.");
            }
            finally
            {
                HandRig.FakeWeaponMove = Vector3.zero;
                HandRig.FakeHands = fakeBefore;
                VR.HeadRig.TestPitch = pitchBefore;
                testing = false;
            }
        }
    }
}
