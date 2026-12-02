using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.Stats;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.UI.Inventory;
using PerfectRandom.Sulfur.Core.Weapons;
using SulfurVR.Hands;
using SulfurVR.Input;
using UnityEngine;
using UnityEngine.EventSystems;

namespace SulfurVR.UI
{
    // The inventory by hand (setting InventoryHandGrab): the panel opens within reach (VRUI), and a hand reaching into
    // it works like a finger on a touch screen that can also close on things.
    // - Touching: the laser's own hand in the panel (the middle of its fingers a few cm from it, or through it) points
    //   there instead of its laser: the ring, the game's frame and the item's description follow the fingers, with
    //   the same ticks, and its trigger clicks the button under them (Buy, Craft, a tab...). The other hand in the
    //   panel only shows its own ring on what its grip would take: the laser keeps pointing and clicking. With no
    //   laser on the panel (or no tracked laser hand) a hand in it points.
    // - Taking: the grip closes on the item under the fingers (the game's own drag, a firm pulse). A grip that goes
    //   down in or at the panel is the inventory's until it opens: the game does not get it as R1 or L1
    //   (VirtualGamepad asks GripClaimed), and one that went down away from it stays the game's.
    // - In the panel the item is carried as on the laser (snapped to the cells, green or red ring) and placed where
    //   the grip opens, through the game's own drop: on a weapon's slot an oil anoints the weapon, a scroll binds to it.
    // - Out of the panel the item is in the hand: its artwork on a card (HeldCard; the game has no 3D model for oils,
    //   scrolls, attachments or food). Brought to the gun in the other hand, the card's frame turns green if the gun
    //   would take it (a light tick in both hands) or red (a low buzz); let go there, the game's own drop on the gun's
    //   slot applies it, and the card goes into the gun with a gold flash. A refusal says why on the gun's slot, as
    //   the flat game would only send it home. Let go anywhere else, the item flies back home.
    // - The laser keeps everything else (buttons, far cells) and its trigger. A hand never takes anything while the
    //   laser carries an item, and only a hand close to the panel claims its grip. A carrying hand whose tracking
    //   drops keeps the item LostGrace seconds.
    internal sealed partial class InventoryPointer
    {
        private struct Reach
        {
            public bool Valid;          // tracked (or the test's fake hand)
            public bool In;             // in the panel: it points there and its grip takes
            public bool Claim;          // close enough that its grip is the inventory's
            public bool Owned;          // the grip went down while claimed: the inventory's until it opens
            public bool Used;           // that squeeze already took something (or closed on nothing)
            public bool Grip, Pressed;
            public float PressAt;
            public Vector3 World;       // the grab point: the middle of the fingers
            public float Depth;         // metres through the panel (negative: in front of it)
            public Vector2 Raw, Pixel;  // where it is over the panel, raw and smoothed
            public Target Hover;        // what its own ring is on, while the laser keeps the game's frame
            public InventoryItem HoverItem;
        }

        // Index 0 is the right hand, 1 the left.
        private readonly Reach[] reach = new Reach[2];
        private readonly bool[] fakeGrip = new bool[2];
        private readonly bool[] fakePosed = new bool[2];   // a test's fake hand joins only once a step has placed it
        private bool handsOn, byHand, outside, gunNear;
        private int heldHand;
        private float handLostAt = -1f;
        // The controllers' grips as VirtualGamepad sees them: whether each went down claimed (kept until it opens).
        private static readonly bool[] padGripDown = new bool[2], padGripKept = new bool[2];
        private PaperdollSlot gunSlot;
        private string gunRefusal;
        private Vector3 gunPoint;

        // The zone in front of and through the panel (metres along its normal, + away from the eyes) and around it
        // (pixels), entered tighter than left so a hand at its edge does not flicker in and out. A hand resting in
        // front of the chest is about 7 cm in front of a panel at 50 cm: outside.
        private const float EnterFront = -0.03f, EnterBack = 0.15f, ExitFront = -0.07f, ExitBack = 0.22f, ClaimFront = -0.06f;
        private const float EnterMargin = 60f, ExitMargin = 160f, ClaimMargin = 180f;
        private const float GrabWindow = 0.35f;            // a squeeze just before the fingers are in still takes
        private const float GunEnter = 0.11f, GunExit = 0.16f;
        private const float LostGrace = 0.25f;             // a carrying hand's tracking may drop this long

        /// <summary>The game's inventory is open without the VR menu over it.</summary>
        public static bool InventoryOpen => !VRMenu.Open && Uim != null && Uim.InventoryUI != null && Uim.InventoryUI.IsOpened;

        /// <summary>The inventory panel opens within reach (VRUI): the hand grab is on and the game's inventory is
        /// open, without the VR menu over it.</summary>
        public static bool ReachPanel(out float distance)
        {
            distance = VRConfig.InventoryReach != null ? Mathf.Clamp(VRConfig.InventoryReach.Value, 0.35f, 1f) : 0.5f;
            return VRConfig.InventoryHandGrab != null && VRConfig.InventoryHandGrab.Value && InventoryOpen;
        }

        /// <summary>That hand's grip belongs to the inventory: it went down while the hand was in or at the panel,
        /// and it stays the inventory's until it opens, wherever the hand goes (so a grip held across the zone's edge
        /// never becomes R1 or L1 halfway). Called every frame by VirtualGamepad, grip up or down.</summary>
        public static bool GripClaimed(bool left)
        {
            int i = left ? 1 : 0;
            bool down = (left ? SteamVRInput.GripLeft : SteamVRInput.GripRight).Down;
            if (!down) padGripKept[i] = false;
            else if (!padGripDown[i]) padGripKept[i] = Instance != null && Instance.handsOn && Instance.reach[i].Claim;
            padGripDown[i] = down;
            return padGripKept[i];
        }

        /// <summary>Where a hand closes on things: the middle of its fingers.</summary>
        internal static bool GrabPoint(bool left, out Vector3 p)
        {
            p = default;
            if (!HandRig.HandFrame(left, out Vector3 wrist, out Vector3 f, out Vector3 n, out float len)) return false;
            p = wrist + f * (0.6f * len) - n * (0.18f * len);
            return true;
        }

        private static bool PadGrip(int i) => i == 1 ? SteamVRInput.GripLeft.Down : SteamVRInput.GripRight.Down;

        // HandRig draws a test's hand where the controller is missing (the null headset).
        private static bool FakeHand(int i) => HandRig.FakeHands && !(i == 1 ? SteamVRInput.LeftHand : SteamVRInput.RightHand).Valid;

        private static string Side(int i) => i == 1 ? "left" : "right";

        private static bool Inside(Vector2 px, float margin) =>
            px.x >= -margin && px.y >= -margin && px.x <= VRUI.Width + margin && px.y <= VRUI.Height + margin;

        // ---- Every frame

        private void SenseHands()
        {
            bool on = ReachPanel(out _) && VRUI.Panel != null;
            if (on && !handsOn) Log("hand grab on: a hand reaching into the panel points there, its grip takes.");
            handsOn = on;
            bool laserCarries = held != null && !byHand;
            Transform p = VRUI.Panel;
            float now = Time.unscaledTime;
            for (int i = 0; i < 2; i++)
            {
                ref Reach r = ref reach[i];
                bool pad = PadGrip(i), grip = pad || fakeGrip[i];
                r.Pressed = grip && !r.Grip;
                r.Grip = grip;
                if (!grip) r.Used = false;
                bool wasIn = r.In;
                bool carrying = held != null && byHand && heldHand == i;
                // A test's fake hand (the null headset) counts only once a step placed it: inventory-1's resting
                // hands stay out of it.
                Vector3 g = default;
                bool sensed = on && (fakePosed[i] || !FakeHand(i)) && GrabPoint(i == 1, out g);
                if (!sensed)
                {
                    // Lost while carrying: still where it was for a moment (TickHand waits LostGrace before dropping).
                    r.Valid = false;
                    if (!(on && carrying)) { r.In = false; r.Claim = false; r.Hover = default; r.HoverItem = null; }
                    OwnGrip(ref r, i, pad, now);
                    continue;
                }
                r.Valid = true;
                r.World = g;
                r.Depth = Vector3.Dot(g - p.position, p.forward);
                Vector3 local = p.InverseTransformPoint(g);
                r.Raw = new Vector2(local.x + VRUI.Width * 0.5f, local.y + VRUI.Height * 0.5f);
                bool deep = wasIn ? r.Depth > ExitFront && r.Depth < ExitBack : r.Depth > EnterFront && r.Depth < EnterBack;
                r.In = deep && Inside(r.Raw, wasIn ? ExitMargin : EnterMargin);
                if (r.In)
                {
                    // A light smoothing, as for the laser: a cell is about 2 cm here and a hand shakes.
                    float k = 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 1e-4f) / 0.03f);
                    r.Pixel = wasIn ? Vector2.Lerp(r.Pixel, r.Raw, k) : r.Raw;
                }
                else { r.Hover = default; r.HoverItem = null; }
                r.Claim = !laserCarries && (r.In || carrying
                                            || (r.Depth > ClaimFront && r.Depth < ExitBack && Inside(r.Raw, ClaimMargin)));
                OwnGrip(ref r, i, pad, now);
                if (r.In != wasIn)
                {
                    if (r.In && !carrying) InventoryFeedback.Cell(i == 1);
                    Log($"hand ({Side(i)}) {(r.In ? "in the panel" : "out of the panel")}: {Mathf.Abs(r.Depth) * 100f:0} cm " +
                        $"{(r.Depth >= 0f ? "through it" : "in front")}, at {r.Raw.x:0},{r.Raw.y:0}{(carrying ? ", carrying " + Name(held) : "")}.");
                }
            }
        }

        // Whose grip it is: a controller's grip is the inventory's if it went down claimed (decided once, see
        // GripClaimed, so the game and the inventory never both get it); a test's fake grip the same way.
        private void OwnGrip(ref Reach r, int i, bool pad, float now)
        {
            bool kept = GripClaimed(i == 1);
            if (pad) r.Owned = kept;
            else if (!fakeGrip[i]) r.Owned = false;
            else if (r.Pressed) r.Owned = r.Claim;
            if (r.Pressed) { r.Used = false; r.PressAt = now; }
        }

        // The inventory closed (or a menu came over it): nothing is reached into any more.
        private void HandsAway()
        {
            for (int i = 0; i < 2; i++)
            {
                reach[i].In = reach[i].Claim = reach[i].Owned = false; reach[i].Valid = false;
                reach[i].Hover = default; reach[i].HoverItem = null;
            }
            handsOn = false;
            if (ReferenceEquals(held, null)) HeldCard.Instance?.Hide();
        }

        // The hand in the panel that may point there: the laser's own hand first, else the one deeper in.
        private int TouchingHand(int laserHand)
        {
            if (!handsOn) return -1;
            if (laserHand >= 0 && reach[laserHand].Valid && reach[laserHand].In) return laserHand;
            int best = -1;
            for (int i = 0; i < 2; i++)
                if (reach[i].Valid && reach[i].In && (best < 0 || reach[i].Depth > reach[best].Depth)) best = i;
            return best;
        }

        // The fingers point instead of the laser: the game's frame, the description and the ticks follow them. Its
        // trigger clicks the button under them (LaserPointer), never a cell or an item: the grip takes those.
        private LaserView FingerPointing(InventoryUI ui, int i, int laserHand, bool l1Pressed)
        {
            Vector2 f = reach[i].Pixel;
            var v = TickPointing(ui, new LaserInput { HasPixel = true, Pixel = f, Left = i == 1, OnButton = LaserPointer.ButtonAt(f) }, l1Pressed);
            v.FingerPoints = true;
            v.FingerPixel = f;
            v.HideBeam = i == laserHand || laserHand < 0;
            v.ConsumedPress = v.OnTarget;
            reach[i].Hover = default; reach[i].HoverItem = null;
            OtherHandRing(ref v, i);
            return v;
        }

        // A hand carries the item: no trigger click anywhere meanwhile. The beam goes if it is the laser's hand; if it
        // is the other one, the laser shows only where it points and the carried item's ring is the hand's.
        private LaserView Carrying(LaserView v, int laserHand)
        {
            v.ConsumedPress = true;
            v.FingerPoints = false;
            v.OnTarget = false;
            v.HideBeam = heldHand == laserHand || laserHand < 0;
            if (!v.HideBeam && v.HasSnap)
            {
                v.HandRing = true;
                v.HandRingPixel = v.SnapPixel; v.HandRingPixels = v.RingPixels; v.HandRingColor = v.RingColor;
                v.HasSnap = false;
            }
            return v;
        }

        // A hand in the panel that is not the pointer (the laser keeps pointing and clicking): its own ring on what
        // its grip would take, with its own ticks, but not the game's frame, which stays the pointer's.
        private void OtherHandRing(ref LaserView view, int exclude)
        {
            if (!handsOn) return;
            for (int i = 0; i < 2; i++)
            {
                if (i == exclude) continue;
                ref Reach r = ref reach[i];
                if (!r.Valid || !r.In) continue;
                Target t = FindTarget(r.Pixel, r.Hover, false);
                var item = t.Kind != Kind.None ? t.Item : null;
                if (!t.Same(r.Hover))
                {
                    if (item != null && item != r.HoverItem) InventoryFeedback.Item(i == 1);
                    else if (t.Kind != Kind.None) InventoryFeedback.Cell(i == 1);
                    r.Hover = t; r.HoverItem = item;
                }
                view.HandRing = true;
                if (t.Kind != Kind.None)
                {
                    view.HandRingPixel = item != null && t.Kind == Kind.Cell ? Center(item.RectTransform) : TargetCenter(t);
                    view.HandRingPixels = item != null ? 20f : 14f;
                    view.HandRingColor = item != null ? InventoryFeedback.Gold : new Color(0.98f, 0.76f, 0.36f, 0.6f);
                }
                else
                {
                    view.HandRingPixel = r.Pixel; view.HandRingPixels = 8f;
                    view.HandRingColor = new Color(0.98f, 0.66f, 0.25f, 0.5f);
                }
                return;
            }
        }

        private bool TryHandGrab(InventoryUI ui)
        {
            if (!handsOn) return false;
            for (int i = 0; i < 2; i++)
            {
                ref Reach r = ref reach[i];
                if (!r.In || !r.Owned || r.Used || !r.Grip || Time.unscaledTime - r.PressAt > GrabWindow) continue;
                r.Used = true;
                bool left = i == 1;
                Target t = FindTarget(r.Pixel, default, false);
                var item = t.Kind != Kind.None ? t.Item : null;
                if (item == null) item = ItemNear(ui, r.Pixel, 48f, out t);
                if (item == null) { Log($"hand ({Side(i)}) closes on nothing at {r.Pixel.x:0},{r.Pixel.y:0}."); continue; }
                if (ui.draggingItem != null)
                {
                    Refuse("Busy", r.Pixel, left);
                    Log($"hand ({Side(i)}) closes on {Name(item)}, but the game's frame holds {Name(ui.draggingItem)}.");
                    continue;
                }
                if (ui.InspectGamepadLock) ui.ToggleLockItemDescription();
                BeginHold(ui, t, item, new LaserInput { HasPixel = true, Pixel = r.Pixel, Left = left }, $"with the {Side(i)} hand");
                if (held != item) continue;
                byHand = true; heldHand = i; outside = false; gunNear = false; gunSlot = null;
                return true;
            }
            return false;
        }

        // The item whose picture is nearest the fingers, within a radius (pixels): a hand is less precise than a laser.
        private InventoryItem ItemNear(InventoryUI ui, Vector2 px, float radius, out Target t)
        {
            t = default;
            InventoryItem best = null;
            float bestD = radius;
            foreach (var item in AllItems(ui))
            {
                if (item.RectTransform == null || !item.isActiveAndEnabled) continue;
                float d = Distance(VRUI.PixelRect(item.RectTransform), px);
                if (d <= bestD) { bestD = d; best = item; }
            }
            if (best != null)
                t = best.paperdollSlot != null ? new Target { Kind = Kind.Slot, Slot = best.paperdollSlot }
                    : new Target { Kind = Kind.Cell, Grid = best.ContainingGrid, Cell = best.gridPosition };
            return best;
        }

        private LaserView TickHand(InventoryUI ui, bool l1Pressed)
        {
            int i = heldHand;
            bool left = i == 1;
            ref Reach r = ref reach[i];
            if (!r.Valid)
            {
                // Tracking drops for a frame or two now and then: the item stays in the hand that long.
                if (handLostAt < 0f) handLostAt = Time.unscaledTime;
                if (handsOn && Time.unscaledTime - handLostAt < LostGrace)
                    return new LaserView { Active = true, Holding = true };
                PutBack($"dropped (the {Side(i)} hand was lost for {LostGrace:0.00} s)");
                return new LaserView { Active = true };
            }
            handLostAt = -1f;

            if (dropPending || r.In)
            {
                // In the panel: carried as on the laser, placed where the grip opens.
                if (outside)
                {
                    outside = false; gunNear = false; gunSlot = null;
                    HeldCard.Instance?.Hide();
                    InventoryFeedback.Cell(left);
                    Log($"{Name(held)} back in the panel ({Side(i)} hand).");
                }
                return TickHeld(ui, new LaserInput { HasPixel = true, Pixel = r.Pixel, Held = r.Grip, Left = left }, l1Pressed);
            }

            // Out of the panel: in the hand.
            var view = new LaserView { Active = true, Holding = true };
            if (!outside)
            {
                outside = true;
                Park();
                HeldCard.Instance?.Show(held, left);
                InventoryFeedback.Leave(left);
                Log($"{Name(held)} out of the panel in the {Side(i)} hand.");
            }
            FeedMouse(lastSent);
            if (l1Pressed) { QuickSlot(held, heldLeft); return view; }
            UpdateGun(i);
            if (!r.Grip) LetGoOutside(ui);
            return view;
        }

        // The game draws the dragged item at the pointer: off the texture, where no cell or slot is under it, while the
        // item is out of the panel in the hand.
        private void Park()
        {
            var park = new Vector2(-600f, -600f);
            ExecuteEvents.Execute(held.gameObject, Ped(park, park - lastSent), ExecuteEvents.dragHandler);
            lastSent = park;
            FeedMouse(park);
            heldTarget = default; heldValid = false; lastGrid = null;
        }

        // ---- The gun in the other hand

        private static InventoryItem GunItem(out PaperdollSlot slot)
        {
            slot = null;
            var h = HandRig.Held;
            if (h == null || HandRig.HeldInFreeHand || HandRig.AmuletOut || h.inventoryItem == null) return null;
            slot = h.inventoryItem.paperdollSlot;
            return h.inventoryItem;
        }

        // The gun from the palm that holds it to the muzzle.
        private static bool GunSegment(Holdable h, out Vector3 a, out Vector3 b)
        {
            a = HandRig.WeaponPalm(out Vector3 palm, out _, out _, out _) ? palm : h.transform.position;
            var w = h as Weapon;
            if (w != null && w.BarrelTransform != null) b = w.BarrelPosition;
            else b = h.transform.position + (w != null ? HandRig.VisibleForward(w) : h.transform.forward) * 0.2f;
            return true;
        }

        private static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = b - a;
            float t = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return a + ab * t;
        }

        private void UpdateGun(int i)
        {
            bool cardLeft = i == 1, gunLeft = VRConfig.LeftHanded;
            PaperdollSlot slot = null;
            float d = float.MaxValue;
            var gun = cardLeft != gunLeft ? GunItem(out slot) : null;
            if (gun != null && slot != null && GunSegment(HandRig.Held, out Vector3 a, out Vector3 b))
            {
                gunPoint = ClosestOnSegment(a, b, reach[i].World);
                d = Vector3.Distance(gunPoint, reach[i].World);
            }
            bool near = slot != null && d < (gunNear ? GunExit : GunEnter);
            if (near && (!gunNear || slot != gunSlot))
            {
                // Only what the game uses on a weapon goes into it here; a weapon is swapped in the panel.
                gunRefusal = UsedOnSlot(held, slot) ? Refusal(held, slot)
                    : held.IsWeaponUpgrade ? "Not for this weapon"
                    : held.itemDefinition.slotType == SlotType.Weapon ? "Swap it in the panel" : "Not for a weapon";
                gunSlot = slot;
                bool ok = gunRefusal == null;
                InventoryFeedback.Near(cardLeft, gunLeft, ok);
                HeldCard.Instance?.Mark(ok ? InventoryFeedback.Good : InventoryFeedback.Bad);
                Log($"{Name(held)} at the gun in the {(gunLeft ? "left" : "right")} hand ({Name(gun)}, {slot.exactSlot}, " +
                    $"{d * 100f:0} cm): {(ok ? "it would take it" : gunRefusal)}.");
            }
            else if (!near && gunNear)
            {
                HeldCard.Instance?.Mark(InventoryFeedback.Gold);
                gunSlot = null;
                Log($"{Name(held)} away from the gun.");
            }
            gunNear = near;
        }

        private void LetGoOutside(InventoryUI ui)
        {
            var item = held;
            bool left = heldLeft;
            if (!gunNear || gunSlot == null) { PutBack("let go out of the panel"); return; }
            var slot = gunSlot;
            var gun = slot.itemInSlot;
            Vector2 slotPx = Center(slot.RectTransform);
            if (gunRefusal != null)
            {
                // The flat game's answer (the item goes home), with the reason on the gun's slot.
                string why = gunRefusal;
                item.DroppedOnInvalid();
                EndHold();
                HeldCard.Instance?.FlyTo(VRUI.PixelToWorld(Center(item.RectTransform)));
                Refuse(why, slotPx, left, false);
                Log($"anoint {Name(gun)} ({slot.exactSlot}) with {Name(item)} by hand: refused ({why}), put back ({Where(item)}).");
                return;
            }
            Anoint(ui, item, slot, left);
        }

        // The game's own drop on the gun's slot, as if the item had been carried there in the panel.
        private void Anoint(InventoryUI ui, InventoryItem item, PaperdollSlot slot, bool left)
        {
            var gun = slot.itemInSlot;
            string name = Name(item), done = DoneWord(item);
            Vector3 at = gunPoint;
            Vector2 slotPx = Center(slot.RectTransform);
            ui.paperdoll.SetHoveredSlot(slot);
            item.HandleDropOnPaperdollSlot();
            if (item != null && ui.draggingItem == item) item.GenericDragEnd();
            EndHold();
            if (Gone(item))
            {
                HeldCard.Instance?.Into(at);
                InventoryFeedback.Anointed(VRConfig.LeftHanded);
                InventoryFeedback.Place(left);
                InventoryFeedback.Say(done, slotPx, InventoryFeedback.Good, 30f);
                Log($"anoint {Name(gun)} ({slot.exactSlot}) with {name} by hand: done ({done}; {GunInfo(gun)}).");
                return;
            }
            if (item != null && item.isBeingDragged) item.DroppedOnInvalid();
            if (item != null) HeldCard.Instance?.FlyTo(VRUI.PixelToWorld(Center(item.RectTransform)));
            Refuse("Can't go there", slotPx, left, false);
            Log($"anoint {Name(gun)} ({slot.exactSlot}) with {name} by hand: refused by the game ({Where(item)}).");
        }

        // ---- The game's answers, in words (the flat game only sends a refused item home)

        // Why the game would not use that item on what is in that slot (InventoryItem.HandleDropOnPaperdollSlot,
        // DropOnOccupiedPaperDollSlot, IsEnchantmentCompatible, IsAttachmentCompatible...), or null if it would.
        private static string Refusal(InventoryItem item, PaperdollSlot slot)
        {
            var gun = slot != null ? slot.itemInSlot : null;
            if (item == null || gun == null) return "Nothing there";
            if (slot.lockedSlot) return "Locked";
            if (!item.OwnedByPlayer) return "Buy it first";
            var def = item.itemDefinition;
            try
            {
                if (def.id == ItemIds.Attachment_Insurance && slot.slotType == SlotType.BasicMelee) return AttachmentRefusal(gun, def);
                if (item.IsWeaponUpgrade && slot.slotType == SlotType.Weapon)
                {
                    if (item.IsAttachment) return AttachmentRefusal(gun, def);
                    if (item.IsEnchantment)
                    {
                        // Oils and scrolls: one slot per rank (5 ranks), one scroll (an elemental enchantment) per weapon.
                        var e = def.appliesEnchantment.GetAsset();
                        if (e == null) return "Doesn't fit";
                        if (!gun.itemDefinition.HasRank) return "No oil slots";
                        if (gun.EmptyEnchantmentSlots() <= 0) return gun.GetRankLevel() == 0 ? "Rank too low" : "No free slot";
                        if (e.IsElemental && gun.HasElementalEnchantment) return "One scroll per weapon";
                        if (gun.HasEnchantment(e)) return "Already on it";
                        return null;
                    }
                    if (item.IsCaliberModifier)
                        return gun.CanRecieveCaliberMod(def.modifiesCaliber) ? null
                            : gun.CurrentCaliber == def.modifiesCaliber ? "Already on it" : "Doesn't fit";
                    if (item.IsItemConsumable) return gun.itemDefinition.slotType == SlotType.Weapon ? null : "Not for this";
                    return "Doesn't fit";
                }
                if (item.IsRepairKit) return gun.IsRepairable ? null : "Not damaged";
            }
            catch (System.Exception ex)
            {
                Plugin.Log.LogWarning($"[inv] checking {Name(item)} on {Name(gun)}: {ex.Message}");
                return "Doesn't fit";
            }
            return "Not for a weapon";
        }

        private static string AttachmentRefusal(InventoryItem gun, ItemDefinition def)
        {
            if (gun.HasAttachment(def)) return "Already on it";
            if (gun.IsAttachmentCompatible(def)) return null;
            return gun.compatibleAttachments != null && gun.compatibleAttachments.Any(a => a != null && a.id == def.id) ? "Slot taken" : "Doesn't fit";
        }

        private static string DoneWord(InventoryItem item)
        {
            if (item == null || item.itemDefinition == null) return "Applied";
            if (item.IsEnchantment)
            {
                var e = item.itemDefinition.appliesEnchantment.GetAsset();
                return e != null && e.IsElemental ? "Scroll bound" : "Anointed";
            }
            if (item.IsAttachment) return "Attached";
            if (item.IsCaliberModifier) return "Rechambered";
            if (item.IsRepairKit) return "Repaired";
            return "Applied";
        }

        private static string GunInfo(InventoryItem gun)
        {
            if (gun == null || gun.itemDefinition == null) return "-";
            if (!gun.itemDefinition.HasRank) return "no rank";
            var names = gun.enchantments.Where(e => e != null).Select(e => e.name + (e.IsElemental ? " (scroll)" : ""));
            return $"rank {gun.GetRankLevel()}, {gun.enchantments.Count} on it ({string.Join(", ", names)}), {Mathf.Max(0, gun.EmptyEnchantmentSlots())} free";
        }

        // ---- Test commands (the null headset has no controllers: fake hands, fake grips)
        //   invgrab [state]                          the hands, the held item, the gun and its oils, the card
        //   invgrab hand <left|right> <target> [cm]  the fake hand's fingers on item:Id / cell:x,y / slot:Name / px:x,y /
        //                                            given[:oil|:scroll|:attachment] / gunslot, cm into the panel (3);
        //                                            "out [cm]" in front of the panel (20), "high" above it, "gun" at the gun in the other
        //                                            hand, "rest" (the gun hand: the gun across the chest, in front of
        //                                            the panel; the other: low, away from it)
        //   invgrab grip <left|right> [on|off]       the fake grip
        //   invgrab give oil|scroll|attachment [n]   n different ones the gun in hand would take (scroll: elemental)
        //   invgrab rank <0-5> / free <n>            the gun in hand's rank / a rank with n free oil slots
        //   invgrab anoint <hand> <target>           take, out of the panel, to the gun, let go (a script)
        //   invgrab away <hand> <target> [cm|pose]   take, out of the panel (above it, or cm in front), let go there
        //   invgrab drag <hand> <from> <to>          take, carry in the panel, let go
        private readonly List<KeyValuePair<string, string>> given = new List<KeyValuePair<string, string>>(); // kind, item name
        private readonly Vector3[] posed = { Vector3.zero, new Vector3(-0.2f, -0.3f, 0.35f) }; // right: offset; left: position
        private float leftYaw;
        private Coroutine handScript;

        private void RegisterHandCommands()
        {
            if (GetComponent<HeldCard>() == null) gameObject.AddComponent<HeldCard>();
            Dev.DevCommands.Register("invgrab", HandCommand);
        }

        private static int SideOf(string s) => s.StartsWith("l", System.StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        private string HandCommand(string[] a)
        {
            if (a.Length == 0 || a[0] == "state") return HandState();
            switch (a[0])
            {
                case "hand":
                    if (a.Length < 3) return "invgrab hand <left|right> <item:Id|cell:x,y|slot:Name|px:x,y|given[:kind]|gunslot> [cm] | out [cm] | high | gun | rest";
                    PoseHand(SideOf(a[1]), a.Skip(2).ToArray(), out string posedTo);
                    return posedTo;
                case "grip":
                    if (a.Length < 2) return "invgrab grip <left|right> [on|off]";
                    int g = SideOf(a[1]);
                    fakeGrip[g] = a.Length < 3 || a[2] != "off";
                    return $"{Side(g)} grip {(fakeGrip[g] ? "down" : "up")}";
                case "give": return Give(a.Length > 1 ? a[1] : "oil", a.Length > 2 ? int.Parse(a[2]) : 1);
                case "rank": return SetRank(a.Length > 1 ? int.Parse(a[1]) : 5, false);
                case "free": return SetRank(a.Length > 1 ? int.Parse(a[1]) : 1, true);
                case "anoint":
                case "away":
                case "drag":
                    return Script(a);
            }
            return "invgrab [state] | hand | grip | give | rank | free | anoint | away | drag";
        }

        private string HandState()
        {
            var sb = new StringBuilder();
            sb.Append($"hand grab {(VRConfig.InventoryHandGrab.Value ? "on" : "off")}{(handsOn ? " (panel within reach)" : " (not active)")}; ");
            for (int i = 0; i < 2; i++)
            {
                var r = reach[i];
                sb.Append($"{Side(i)}: {(!r.Valid ? "not sensed" : r.In ? "in the panel" : "away")}");
                if (r.Valid) sb.Append($" ({r.Depth * 100f:0} cm, at {r.Raw.x:0},{r.Raw.y:0})");
                // A grip down is claimed or not since it went down; a grip up says what a squeeze there would be.
                sb.Append($", grip {(r.Grip ? "down" : "up")} {((r.Grip ? r.Owned : r.Claim) ? "claimed" : "free")}; ");
            }
            sb.Append(held != null
                ? $"holding {Name(held)} {(byHand ? "in the " + Side(heldHand) + " hand, " + (outside ? "out of the panel" + (gunNear ? ", at the gun: " + (gunRefusal ?? "it would take it") : "") : "in the panel") : "on the laser")}; "
                : "holding nothing; ");
            var gun = GunItem(out var slot);
            sb.Append(gun != null ? $"gun in the {(VRConfig.LeftHanded ? "left" : "right")} hand: {Name(gun)} ({(slot != null ? slot.exactSlot.ToString() : "no slot")}), {GunInfo(gun)}; "
                                  : "no gun in hand; ");
            sb.Append(HeldCard.Instance != null ? HeldCard.Instance.State : "no card");
            return sb.ToString();
        }

        private bool PoseHand(int i, string[] a, out string result)
        {
            if (a.Length == 0) { result = "no target"; return false; }
            if (a[0] == "rest") { result = Rest(i); return true; }
            if (!HandTarget(i, a, out Vector3 world, out string what)) { result = what; return false; }
            result = PoseAt(i, world) + " (" + what + ")";
            return true;
        }

        private bool HandTarget(int i, string[] a, out Vector3 world, out string what)
        {
            world = default;
            what = a[0];
            var p = VRUI.Panel;
            if (p == null) { what = "no panel"; return false; }
            float cm = a.Length > 1 ? float.Parse(a[1], CultureInfo.InvariantCulture) : float.NaN;
            if (a[0] == "gun")
            {
                if ((i == 1) == VRConfig.LeftHanded) { what = "that hand holds the gun"; return false; }
                var h = HandRig.Held;
                if (h == null || GunItem(out _) == null || !GunSegment(h, out Vector3 s0, out Vector3 s1)) { what = "no gun in hand"; return false; }
                Vector3 mid = (s0 + s1) * 0.5f;
                world = mid + (VR.HeadRig.HeadWorldPosition - mid).normalized * 0.03f;
                what = "at the gun " + h.name;
                return true;
            }
            if (a[0] == "high")
            {
                // Out of the panel above its top, a little in front: far from a gun held at the chest.
                world = VRUI.PixelToWorld(new Vector2(VRUI.Width * 0.5f, VRUI.Height)) + p.up * 0.12f - p.forward * 0.1f;
                what = "above the panel";
                return true;
            }
            if (a[0] == "out")
            {
                float out_ = float.IsNaN(cm) ? 20f : cm;
                Vector2 px = reach[i].Valid && Inside(reach[i].Raw, 0f) ? reach[i].Raw : new Vector2(VRUI.Width * 0.5f, VRUI.Height * 0.5f);
                world = VRUI.PixelToWorld(px) - p.forward * (out_ / 100f);
                what = $"{out_:0} cm in front of the panel";
                return true;
            }
            string spec = a[0];
            if (spec == "gunslot")
            {
                // The slot of the gun in hand, else of the first weapon in the slots (the rank and give commands' too).
                GunItem(out var slot);
                if (slot == null) slot = WeaponInSlots()?.paperdollSlot;
                if (slot == null) { what = "no weapon in the slots"; return false; }
                spec = "slot:" + slot.exactSlot;
            }
            else if (spec.StartsWith("given"))
            {
                string name = GivenName(spec.Length > 6 ? spec.Substring(6) : null);
                if (name == null) { what = "nothing given is left (" + spec + ")"; return false; }
                spec = "item:" + name;
            }
            if (!Resolve(spec, out Vector2 at, out what)) return false;
            world = VRUI.PixelToWorld(at) + p.forward * ((float.IsNaN(cm) ? 3f : cm) / 100f);
            return true;
        }

        // The fake hand moved until the middle of its fingers is on the point (the hand's frame is a fixed offset
        // from the fake controller, so one correction is enough; a second makes sure).
        private string PoseAt(int i, Vector3 world)
        {
            bool left = i == 1;
            Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
            Vector3 g = default;
            for (int k = 0; k < 3; k++)
            {
                ApplyPose(i);
                if (!GrabPoint(left, out g)) return "no hand frame (fake hands off?)";
                Vector3 miss = world - g;
                if (miss.sqrMagnitude < 1e-6f) break;
                posed[i] += Quaternion.Inverse(yaw) * miss;
            }
            ApplyPose(i);
            GrabPoint(left, out g);
            return $"{Side(i)} hand's fingers {Vector3.Distance(g, world) * 100f:0.0} cm from the target";
        }

        private void ApplyPose(int i)
        {
            fakePosed[i] = true;
            // handfake reads its numbers in the system's culture.
            var c = CultureInfo.CurrentCulture;
            string F(float v) => v.ToString("0.####", c);
            Vector3 v = posed[i];
            if (i == 0) Dev.DevCommands.Run("handfake", "rightpos", F(v.x), F(v.y), F(v.z));
            else Dev.DevCommands.Run("handfake", "left", F(v.x), F(v.y), F(v.z), F(-VRConfig.GripPitch.Value), F(leftYaw), "0");
        }

        private string Rest(int i)
        {
            bool gunHand = (i == 1) == VRConfig.LeftHanded;
            if (i == 0)
            {
                Dev.DevCommands.Run("handfake", "aim", gunHand ? "-60" : "0", "0");
                posed[0] = gunHand ? new Vector3(-0.05f, 0.08f, -0.12f) : new Vector3(0.05f, -0.15f, -0.15f);
            }
            else
            {
                leftYaw = gunHand ? 60f : 0f;
                posed[1] = gunHand ? new Vector3(-0.15f, -0.22f, 0.23f) : new Vector3(-0.25f, -0.45f, 0.2f);
            }
            ApplyPose(i);
            return $"{Side(i)} hand at rest ({(gunHand ? "the gun across the chest, in front of the panel" : "low, away from the panel")})";
        }

        // The first item given by "invgrab give" (of that kind) still in the inventory.
        private string GivenName(string kind)
        {
            if (!Open(out var ui)) return null;
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; ScanGrids(); }
            var names = new HashSet<string>(AllItems(ui).Where(x => x.itemDefinition != null).Select(x => x.itemDefinition.name));
            foreach (var g in given)
                if ((kind == null || g.Key == kind) && names.Contains(g.Value)) return g.Value;
            return null;
        }

        private static InventoryItem WeaponInSlots()
        {
            var doll = Uim?.InventoryUI?.paperdoll;
            if (doll == null) return null;
            foreach (var k in WeaponSlots)
            {
                var s = doll.GetSlot(k);
                if (s != null && s.itemInSlot != null) return s.itemInSlot;
            }
            return null;
        }

        private string Give(string kind, int n)
        {
            if (kind != "oil" && kind != "scroll" && kind != "attachment") return "invgrab give oil|scroll|attachment [n]";
            if (Uim == null || Uim.PlayerBackpackGrid == null) return "no backpack";
            var gun = GunItem(out _) ?? WeaponInSlots();
            bool attachment = kind == "attachment";
            var names = new List<string>();
            var ids = typeof(ItemIds).GetFields(BindingFlags.Public | BindingFlags.Static)
                                     .Where(f => f.FieldType == typeof(ItemId) && f.Name.StartsWith(attachment ? "Attachment_" : "Enchantment_"))
                                     .OrderBy(f => f.Name);
            foreach (var f in ids)
            {
                if (names.Count >= n) break;
                ItemDefinition def;
                try { def = ((ItemId)f.GetValue(null)).GetAsset(); }
                catch { continue; }
                if (def == null || given.Any(x => x.Value == def.name)) continue; // a different one each time
                try
                {
                    if (attachment) { if (gun == null || !gun.IsAttachmentCompatible(def)) continue; }
                    else
                    {
                        if (!def.IsEnchantment) continue;
                        var e = def.appliesEnchantment.GetAsset();
                        if (e == null || e.IsElemental != (kind == "scroll")) continue;
                        if (gun != null && gun.HasEnchantment(e)) continue;
                    }
                }
                catch { continue; }
                if (!Uim.PlayerBackpackGrid.AddItem(def)) return $"no room for {def.name} (gave {string.Join(", ", names)})";
                given.Add(new KeyValuePair<string, string>(kind, def.name));
                names.Add(def.name);
            }
            nextScan = 0f;
            return $"gave {names.Count} {kind}(s): {string.Join(", ", names)} (for {Name(gun)})";
        }

        private static readonly float[] RankExperience = { 0f, 50f, 125f, 312.5f, 781.25f, 1953.125f };

        // The gun's rank set outright (its experience), so each oil slot case can be tested.
        private string SetRank(int n, bool free)
        {
            var gun = GunItem(out _) ?? WeaponInSlots();
            if (gun == null) return "no weapon";
            if (!gun.itemDefinition.HasRank) return Name(gun) + " has no rank";
            if (free) n = gun.enchantments.Count + n;
            n = Mathf.Clamp(n, 0, 5);
            int before = gun.GetRankLevel();
            gun.stats.SetAttributeBaseValue(ItemAttributes.Experience, n == 0 ? 0f : RankExperience[n] + 1f);
            if (gun.GetRankLevel() > before) gun.OnRankUp();
            return $"{Name(gun)}: rank {before} -> {gun.GetRankLevel()}, {GunInfo(gun)}";
        }

        private string Script(string[] a)
        {
            if (a.Length < 3) return $"invgrab {a[0]} <left|right> <target>{(a[0] == "drag" ? " <to>" : "")}";
            int i = SideOf(a[1]);
            if (handScript != null) StopCoroutine(handScript);
            fakeGrip[i] = false;
            switch (a[0])
            {
                case "drag": handScript = StartCoroutine(DragScript(i, a[2], a.Length > 3 ? a[3] : "cell:free")); break;
                case "anoint": handScript = StartCoroutine(TakeOutScript(i, a[2], true, new[] { "out", "20" })); break;
                default:
                    // Let go above the panel (away from a gun held at the chest), or "out <cm>" in front of it.
                    var to = a.Length > 3 ? (float.TryParse(a[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? new[] { "out", a[3] } : a.Skip(3).ToArray())
                                          : new[] { "high" };
                    handScript = StartCoroutine(TakeOutScript(i, a[2], false, to));
                    break;
            }
            return $"{a[0]} with the {Side(i)} hand from {a[2]}{(a[0] == "drag" && a.Length > 3 ? " to " + a[3] : "")}";
        }

        private bool ScriptPose(int i, params string[] a)
        {
            bool ok = PoseHand(i, a, out string r);
            Log($"hand script ({Side(i)}): {string.Join(" ", a)}: {r}");
            return ok;
        }

        private bool HoldsByHand(int i) => held != null && byHand && heldHand == i;

        private IEnumerator Grab(int i, string from)
        {
            if (!ScriptPose(i, from)) yield break;
            yield return new WaitForSecondsRealtime(0.25f);
            fakeGrip[i] = true;
            yield return new WaitForSecondsRealtime(0.25f);
            if (!HoldsByHand(i)) { fakeGrip[i] = false; Log($"hand script ({Side(i)}): nothing taken at {from}."); }
        }

        private IEnumerator TakeOutScript(int i, string from, bool toGun, string[] outPose)
        {
            yield return StartCoroutine(Grab(i, from));
            if (!HoldsByHand(i)) { handScript = null; yield break; }
            ScriptPose(i, outPose);
            yield return new WaitForSecondsRealtime(0.3f);
            if (toGun)
            {
                if (!ScriptPose(i, "gun")) { fakeGrip[i] = false; handScript = null; yield break; }
                yield return new WaitForSecondsRealtime(0.6f);   // long enough for a capture of the green frame
            }
            fakeGrip[i] = false;
            yield return new WaitForSecondsRealtime(0.3f);
            Log($"hand script ({Side(i)}): {(toGun ? "brought to the gun and let go" : "let go out of the panel")}.");
            handScript = null;
        }

        private IEnumerator DragScript(int i, string from, string to)
        {
            yield return StartCoroutine(Grab(i, from));
            if (!HoldsByHand(i)) { handScript = null; yield break; }
            // The end is found once the item is held (cell:free looks for room for it).
            if (!HandTarget(i, new[] { to }, out Vector3 end, out string what) || !GrabPoint(i == 1, out Vector3 start))
            {
                Log($"hand script ({Side(i)}): no {to} ({what}).");
                fakeGrip[i] = false;
                handScript = null;
                yield break;
            }
            for (int k = 1; k <= 8; k++)
            {
                PoseAt(i, Vector3.Lerp(start, end, k / 8f));
                yield return null;
                yield return null;
            }
            yield return new WaitForSecondsRealtime(0.5f);
            fakeGrip[i] = false;
            yield return new WaitForSecondsRealtime(0.3f);
            Log($"hand script ({Side(i)}): carried from {from} to {what} and let go.");
            handScript = null;
        }
    }
}
