using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using PerfectRandom.Sulfur.Core;
using PerfectRandom.Sulfur.Core.Items;
using PerfectRandom.Sulfur.Core.UI;
using PerfectRandom.Sulfur.Core.UI.Inventory;
using UnityEngine;
using UnityEngine.EventSystems;

namespace SulfurVR.UI
{
    /// <summary>What the laser gives the inventory each frame.</summary>
    internal struct LaserInput
    {
        public bool HasPixel;     // the laser is on the panel
        public Vector2 Pixel;     // where, in UI texture pixels
        public bool Pressed;      // the trigger went down this frame
        public bool Held;         // the trigger is down (with some slack, so a relaxed finger keeps the item)
        public bool Left;         // the laser's hand
        public bool OnButton;     // the UI raycast hits a button there (the magnets then give way to it)
        public bool NoLaser;      // no laser at all this frame (its hand is not tracked, the null headset)
    }

    /// <summary>What the laser should draw.</summary>
    internal struct LaserView
    {
        public bool Active;           // the inventory is in charge of the laser
        public bool ConsumedPress;    // the trigger press was used here (no plain click)
        public bool OnTarget;         // the laser is on a cell or a slot (the inventory gives the hover ticks)
        public bool HasSnap;
        public Vector2 SnapPixel;     // where the laser's ring sits (the cell, the slot, the item)
        public float RingPixels;      // its radius
        public Color RingColor;
        public bool Holding;
        // The hand grab (InventoryPointer.Hand.cs):
        public bool FingerPoints;     // a hand's fingers in the panel are the pointer, at FingerPixel
        public Vector2 FingerPixel;
        public bool HideBeam;         // they are the laser hand's (or there is no laser): no beam, its trigger clicks there
        public bool HandRing;         // the other hand in the panel: its own ring (the laser keeps pointing and clicking)
        public Vector2 HandRingPixel;
        public float HandRingPixels;
        public Color HandRingColor;
    }

    // The laser in the inventory, built on the game's own mouse and gamepad code (VRUI films the canvases the way the
    // flat game shows them, so that code finds the right cells again):
    // - Pointing: the gamepad frame of the game follows the laser, cell by cell and slot by slot (with a magnet a
    //   little around them). So the game shows its gold frame and the item's description, and its gamepad buttons
    //   (Cross use, Triangle throw away, L3 examine, R3 sort) act on what the laser points at.
    // - Taking: the trigger on an item starts the game's drag (as a mouse would). The item follows the laser, snapped
    //   to the cells it would land on, and the game colours those cells. Letting go places it there, through the
    //   game's own drop. A short tap keeps the item on the laser: the next press places it. R1 turns it; Circle or
    //   Square puts it back; Cross places it; Triangle throws it away.
    //   Let go over nothing, or over a spot with no room, the item goes back where it was: the flat game would drop it
    //   on the ground or into any free spot, too easy to do by accident with a laser.
    // - The rosary: L1 on an item (pointed at or held) puts it in the first free quick slot of its kind (1-2 weapons,
    //   3-5 gadgets and food); again, it moves on to the next one. The slot shows its number big and the hand gets two
    //   ticks.
    // - Off the panel, the trigger takes and places at the gamepad frame (moved with the stick), as the game's own
    //   gamepad "move" did.
    // - The hand (InventoryPointer.Hand.cs): a hand reaching into the panel points instead of the laser, its grip takes
    //   what it touches, and the item is carried by hand, in the panel or out of it.
    internal sealed partial class InventoryPointer : MonoBehaviour
    {
        public static InventoryPointer Instance { get; private set; }
        /// <summary>An item is on the laser (taken with the trigger).</summary>
        public static bool Holding => Instance != null && Instance.held != null;

        private enum Kind { None, Cell, Slot }

        private struct Target
        {
            public Kind Kind;
            public ItemGrid Grid;
            public Vector2Int Cell;      // for a held item: the cell its bottom-left corner lands on
            public PaperdollSlot Slot;

            public InventoryItem Item =>
                Kind == Kind.Slot ? Slot.itemInSlot : Kind == Kind.Cell ? Grid.GetSlotAt(Cell)?.ItemInSlot : null;

            public bool Same(Target o) => Kind == o.Kind && Grid == o.Grid && Cell == o.Cell && Slot == o.Slot;
        }

        private const float SlotMagnet = 16f;     // pixels around a paperdoll slot that still count as on it
        private const float GridMagnet = 0.45f;   // cells around a grid that still count as on its edge
        private const float Hysteresis = 0.12f;   // of a cell: the laser must be this far into a new cell to switch

        private readonly List<ItemGrid> grids = new List<ItemGrid>();
        private float nextScan;
        private bool wasOpen;

        // Pointing
        private Target hover;
        private InventoryItem hoverItem;
        private bool synced, forceSync;
        private float quietUntil, nextErrorLog;
        private Target syncedTarget;
        private bool lastL1;

        // Holding
        private InventoryItem held;
        private bool heldLeft, sticky, dropPending, heldRotated;
        private int dropFrame;
        private float pressTime;
        private Vector2 pressPixel, lastSent, grabOffset, lastLaser;
        private Target heldTarget;
        private bool heldValid;
        private Vector2Int lastBottomLeft;
        private ItemGrid lastGrid;
        // Where the held item came from, to tell "placed" from "the game sent it back".
        private ItemGrid originGrid;
        private Vector2Int originCell;
        private PaperdollSlot originSlot;
        private Vector2Int originSize;

        private void Awake()
        {
            Instance = this;
            gameObject.AddComponent<InventoryFeedback>();
            Dev.DevCommands.Register("inv", a => State());
            Dev.DevCommands.Register("invslot", a => QuickSlotCommand());
            Dev.DevCommands.Register("invlocks", a => Locks());
            RegisterHandCommands();
        }

        public static void Patch(Harmony h)
        {
            void Pre(System.Type t, string method, string prefix)
            {
                var m = AccessTools.Method(t, method);
                if (m != null) h.Patch(m, prefix: new HarmonyMethod(typeof(InventoryPointer), prefix));
                else Plugin.Log.LogWarning($"{t.Name}.{method} not found: the VR inventory may misbehave there.");
            }
            Pre(typeof(InventoryUI), nameof(InventoryUI.NavigateUse), nameof(CrossWhileHolding));
            Pre(typeof(InventoryUI), nameof(InventoryUI.NavigateDropOrAlternativeUse), nameof(TriangleWhileHolding));
            Pre(typeof(InventoryUI), nameof(InventoryUI.NavigateCancel), nameof(CancelWhileHolding));
            Pre(typeof(InventoryUI), nameof(InventoryUI.Navigate), nameof(StickWhileHolding));
            Pre(typeof(InventoryUI), nameof(InventoryUI.ToggleGamepadLegend), nameof(ControllerLegend));
            Pre(typeof(InventoryItem), "HandleDropOutside", nameof(NeverOnTheFloor));
            var describe = AccessTools.Method(typeof(PerfectRandom.Sulfur.Core.UI.ItemDescription.ItemDescription), "LateUpdate");
            if (describe != null) h.Patch(describe, postfix: new HarmonyMethod(typeof(InventoryPointer), nameof(KeepDescriptionOnPanel)));
        }

        // ---- The game's buttons while an item is on the laser

        // Cross: the game would put the item back (its gamepad "use" with nothing under the frame). Here it places it.
        private static bool CrossWhileHolding()
        {
            if (!Holding) return true;
            Instance.RequestDrop("Cross");
            return false;
        }

        // Triangle: throw the held item away, as the flat game does when an item is dragged off the inventory.
        private static bool TriangleWhileHolding()
        {
            if (!Holding) return true;
            Instance.ThrowAway();
            return false;
        }

        // Circle (and Square, which closes the inventory in VR): put the item back first, close on the next press. The
        // same for an item taken at the gamepad frame (the game would keep it until it is placed somewhere).
        private static bool CancelWhileHolding(InventoryUI __instance)
        {
            if (Holding) { Instance.PutBack("cancelled"); return false; }
            var item = __instance.draggingItem;
            if (item == null || !__instance.IsOpened || __instance.InspectGamepadLock || Uim.informationDialogsActive.Count > 0) return true;
            item.DroppedOnInvalid();
            if (__instance.draggingItem == item) item.GenericDragEnd();
            InventoryFeedback.Place(Instance != null && Instance.heldLeft);
            Log($"{Name(item)} taken at the frame, cancelled: put back ({Where(item)}).");
            if (Instance != null) Instance.forceSync = true;
            return false;
        }

        // The sticks would move the game's frame and, with it, the held item.
        private static bool StickWhileHolding() => !Holding;

        // The legend always shows the controller's buttons in VR (a mouse-style drag switched it to the keyboard's).
        private static void ControllerLegend(ref bool state) => state = true;

        // A drag the laser started never ends on the ground: the item goes back instead.
        private static bool NeverOnTheFloor(InventoryItem __instance)
        {
            if (Instance == null || Instance.held != __instance) return true;
            Plugin.Log.LogInfo($"[inv] {Name(__instance)} let go off the inventory: put back.");
            __instance.DroppedOnInvalid();
            return false;
        }

        // The description box keeps inside the panel: the game keeps it inside the window, which is wider than the
        // UI texture on a big monitor.
        private static void KeepDescriptionOnPanel(PerfectRandom.Sulfur.Core.UI.ItemDescription.ItemDescription __instance)
        {
            var t = __instance.transform;
            float over = t.position.x + 160f * __instance.currentScale - VRUI.Width;
            if (over > 0f) t.position -= new Vector3(over, 0f, 0f);
        }

        // ---- Every frame, from the laser

        private static UIManager Uim => StaticInstance<UIManager>.Instance;

        private static bool Open(out InventoryUI ui)
        {
            ui = Uim != null ? Uim.InventoryUI : null;
            return ui != null && ui.IsOpened && !VRMenu.Open && Uim.informationDialogsActive.Count == 0;
        }

        public LaserView Tick(LaserInput input)
        {
            try { return TickInventory(input); }
            catch (System.Exception e)
            {
                // Game code threw under us: never leave an item hanging off the laser (one already in a slot stays).
                if (Time.unscaledTime >= nextErrorLog) { nextErrorLog = Time.unscaledTime + 5f; Plugin.Log.LogWarning("[inv] " + e); }
                if (!ReferenceEquals(held, null))
                {
                    try { if (held != null && held.isBeingDragged && held.paperdollSlot == null) held.DroppedOnInvalid(); }
                    catch (System.Exception e2) { Plugin.Log.LogWarning("[inv] put back: " + e2.Message); }
                    EndHold();
                }
                return default;
            }
        }

        private LaserView TickInventory(LaserInput input)
        {
            if (!Open(out var ui))
            {
                // The VR menu or one of the game's dialogs came over the inventory: the held item goes home first.
                if (held != null && ui != null && ui.IsOpened && held.isBeingDragged) held.DroppedOnInvalid();
                if (!ReferenceEquals(held, null)) EndHold();
                if (wasOpen) { wasOpen = false; hover = default; hoverItem = null; synced = false; InventoryFeedback.Caption(false); }
                HandsAway();
                return default;
            }
            if (!wasOpen) { wasOpen = true; nextScan = 0f; forceSync = true; lastL1 = L1Down(); }
            Prepare(ui);
            if (input.HasPixel) lastLaser = input.Pixel;
            bool l1 = L1Down(), l1Pressed = l1 && !lastL1;
            lastL1 = l1;

            if (!ReferenceEquals(held, null) && (held == null || ui.draggingItem != held || !held.isBeingDragged))
            {
                // The game ended the drag itself (the inventory closed, the item was used...).
                Log($"{Name(held)} is no longer held (the game ended the drag).");
                EndHold();
            }

            // The hands first: one carrying an item, one closing on an item in the panel. A hand in the panel points
            // there instead of the laser only if it is the laser's own hand (or the laser is not on the panel); another
            // hand resting or reaching in only shows its own ring, and the laser keeps pointing and clicking.
            SenseHands();
            int laserHand = input.NoLaser ? -1 : input.Left ? 1 : 0;
            if (held != null && byHand) return Carrying(TickHand(ui, l1Pressed), laserHand);
            if (held == null && TryHandGrab(ui)) return Carrying(TickHand(ui, false), laserHand);
            int touch = held == null ? TouchingHand(laserHand) : -1;
            if (touch >= 0 && (touch == laserHand || laserHand < 0 || !input.HasPixel)) return FingerPointing(ui, touch, laserHand, l1Pressed);
            var view = held != null ? TickHeld(ui, input, l1Pressed) : TickPointing(ui, input, l1Pressed);
            if (held == null) OtherHandRing(ref view, laserHand);
            return view;
        }

        private static bool L1Down() => Input.VirtualGamepad.Pad != null && Input.VirtualGamepad.Pad.leftShoulder.isPressed;

        private void Prepare(InventoryUI ui)
        {
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; ScanGrids(); }
            // The description's offsets are scaled by the window's size over 1920; the panel is 1920 wide.
            if (Uim.inventoryCanvasConversionRatio != Vector2.one) Uim.inventoryCanvasConversionRatio = Vector2.one;
            // The controllers are a gamepad: its frame, its prompts (a click of the PC's mouse turns them off).
            var reader = StaticInstance<GameManager>.Instance?.InputReader;
            if (reader != null && !reader.GamepadUsed) { reader.GamepadUsed = true; forceSync = true; }
            // The game leaves its gamepad frame without a grid after some moves (the recipe book): its drags need one.
            if (ui.NavigationCurrentGrid == null) ui.NavigationCurrentGrid = ui.bagSpaceItemGrid;

            var g0 = ui.paperdoll != null ? ui.paperdoll.GetSlot(InventorySlot.Gadget0) : null;
            if (g0 != null && g0.isActiveAndEnabled)
            {
                Rect r = VRUI.PixelRect(g0.RectTransform);
                InventoryFeedback.Caption(true, new Vector2(r.xMin, r.yMax + 22f));
            }
            else InventoryFeedback.Caption(false);
        }

        private void ScanGrids()
        {
            grids.Clear();
            foreach (var g in FindObjectsByType<ItemGrid>(FindObjectsSortMode.None))
                if (g != null && g.isActiveAndEnabled && g.gridSetup && g.slots != null && g.RectTransform != null) grids.Add(g);
        }

        // ---- Pointing

        private LaserView TickPointing(InventoryUI ui, LaserInput input, bool l1Pressed)
        {
            var view = new LaserView { Active = true };
            Target t = input.HasPixel ? FindTarget(input.Pixel, hover, input.OnButton) : default;
            if (!t.Same(hover))
            {
                var item = t.Kind != Kind.None ? t.Item : null;
                bool quiet = Time.unscaledTime < quietUntil;
                if (item != null && item != hoverItem) { if (!quiet) InventoryFeedback.Item(input.Left); }
                else if (t.Kind != Kind.None && !quiet) InventoryFeedback.Cell(input.Left);
                hover = t;
                hoverItem = item;
                if (Dev.TestMode.Active) Log($"pointing at {Describe(t)}{(item != null ? " (" + Name(item) + ")" : "")}");
            }

            // The gamepad frame goes where the laser points (not while an item is being examined: the game keeps it
            // still then too, and while an item is held by the game's own gamepad move it follows the laser).
            // Off the panel the frame stays where it was, so the stick can take over from there.
            if (input.HasPixel && !ui.InspectGamepadLock && (forceSync || !synced || !t.Same(syncedTarget)))
                SyncFrame(ui, t);
            if (input.HasPixel) FeedMouse(input.Pixel);

            InventoryItem pointed = t.Kind != Kind.None ? t.Item : null;
            if (l1Pressed)
            {
                if (ui.draggingItem != null) QuickSlot(ui.draggingItem, input.Left);   // taken at the frame
                else if (pointed != null) QuickSlot(pointed, input.Left);
                else { InventoryFeedback.Invalid(input.Left); Log("L1 with nothing pointed at."); }
            }

            if (input.Pressed)
            {
                view.ConsumedPress = true;
                if (ui.InspectGamepadLock) ui.ToggleLockItemDescription();
                else if (ui.draggingItem != null) FrameDrop(ui, input.Left);          // an item taken by the frame
                else if (pointed != null) BeginHold(ui, t, pointed, input);
                else if (t.Kind == Kind.None && !input.HasPixel && ui.IsNavigating) FrameTake(ui, input.Left);
                else view.ConsumedPress = false;                                       // a button: a plain click
            }

            view.OnTarget = t.Kind != Kind.None;
            if (t.Kind != Kind.None)
            {
                view.HasSnap = true;
                view.SnapPixel = pointed != null && t.Kind == Kind.Cell ? Center(pointed.RectTransform) : TargetCenter(t);
                view.RingPixels = pointed != null ? 20f : 14f;
                view.RingColor = pointed != null ? InventoryFeedback.Gold : new Color(0.98f, 0.76f, 0.36f, 0.6f);
            }
            return view;
        }

        // The game's gamepad frame on what the laser points at (or off, when it points at nothing).
        private void SyncFrame(InventoryUI ui, Target t)
        {
            synced = true; forceSync = false; syncedTarget = t;
            LeaveSpecialFrames(ui);
            if (t.Kind == Kind.Cell)
            {
                ui.NavigatingPaperdoll = false;
                ui.NavigationPointerPaperdoll = null;
                ui.NavigationCurrentGrid = t.Grid;
                ui.IsNavigating = true;
                ui.SetPointerOnGridPosition(t.Cell);
                return;
            }
            if (t.Kind == Kind.Slot)
            {
                if (t.Slot.itemInSlot == null && ui.NavigatedCurrentItem != null)
                {
                    ui.NavigatedCurrentItem.OnNavigateExit();
                    ui.NavigatedCurrentItem = null;
                }
                ui.NavigationPointerPaperdoll = t.Slot;
                ui.NavigatingPaperdoll = true;
                ui.NavigationItemHovered = t.Slot.itemInSlot;
                ui.IsNavigating = true;
                ui.UpdateNavigationIndicator();
                return;
            }
            // Nothing pointed at: no frame and no description, so Cross and Triangle cannot act on something the
            // laser left. The stick brings the frame back where it was.
            if (ui.draggingItem != null) return;
            if (ui.NavigatedCurrentItem != null) { ui.NavigatedCurrentItem.OnNavigateExit(); ui.NavigatedCurrentItem = null; }
            ui.NavigationItemHovered = null;
            ui.IsNavigating = false;
            ui.UpdateNavigationIndicator();
        }

        // The recipe book, the info tab, the ammo list and the shop's button have frames of their own: leave them.
        private static void LeaveSpecialFrames(InventoryUI ui)
        {
            if (ui.NavigatingRecipeBook)
            {
                ui.NavigatingRecipeBook = false;
                if (ui.currentServiceStation != null) ui.currentServiceStation.OnNavigateAway();
            }
            ui.NavigatingInfoTab = false;
            if (ui.NavigatingResources)
            {
                if (ui.CurrentResource != null) ui.CurrentResource.OnNavigateExit();
                ui.NavigatingResources = false;
            }
            if (ui.serviceButtonSelected != null)
            {
                ui.serviceButtonSelected = null;
                if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
            }
            if (ui.NavigationCurrentGrid == null) ui.NavigationCurrentGrid = ui.bagSpaceItemGrid;
        }

        // The game's paperdoll slots (and its one-item-per-slot grids) look at the mouse position: it is the laser's.
        // Its other grids keep following the gamepad frame, so R3 sorts the grid the laser is on.
        private static void FeedMouse(Vector2 pixel)
        {
            Uim.UpdateMousePosition(pixel);
            Uim.InventoryUI.ReportGamepadUse();
        }

        // ---- Off the panel: the trigger is the gamepad's "move" at the frame

        private void FrameTake(InventoryUI ui, bool left)
        {
            var item = ui.NavigationItemHovered;
            if (item == null) return;
            ui.NavigateSubmit();
            if (ui.draggingItem == item) { InventoryFeedback.Take(left); Log($"take {Name(item)} at the gamepad frame."); }
        }

        private void FrameDrop(InventoryUI ui, bool left)
        {
            var item = ui.draggingItem;
            if (ui.NavigatingPaperdoll && ui.NavigationPointerPaperdoll != null && !Fits(item, ui.NavigationPointerPaperdoll))
            {
                Refuse("Wrong slot", Center(ui.NavigationPointerPaperdoll.RectTransform), left);
                Log($"{Name(item)} does not go in {ui.NavigationPointerPaperdoll.exactSlot}.");
                return;
            }
            ui.NavigateSubmit();
            forceSync = true;
            if (ui.draggingItem != item) { InventoryFeedback.Place(left); Log($"place {Name(item)} at the gamepad frame: {Where(item)}."); }
        }

        // ---- Holding

        private void BeginHold(InventoryUI ui, Target t, InventoryItem item, LaserInput input, string by = null)
        {
            if (item.paperdollSlot != null && item.paperdollSlot.lockedSlot)
            {
                Refuse("Locked", input.Pixel, input.Left);
                return;
            }
            string from = Describe(t);
            // The frame lets go of the item, so the game's gamepad buttons cannot act on it while it is held.
            if (ui.NavigatedCurrentItem != null) { ui.NavigatedCurrentItem.OnNavigateExit(); ui.NavigatedCurrentItem = null; }
            ui.NavigationItemHovered = null;
            ui.NavigatingPaperdoll = false;
            ui.NavigationPointerPaperdoll = null;

            // A grid item keeps where the laser holds it; a slot's item (drawn at another size there) comes centred.
            Vector2 start = item.paperdollSlot != null ? input.Pixel : Center(item.RectTransform);
            FeedMouse(start);
            ExecuteEvents.Execute(item.gameObject, Ped(start, Vector2.zero), ExecuteEvents.beginDragHandler);
            if (ui.draggingItem != item || !item.isBeingDragged)
            {
                // The game refused (or failed half-way): make sure the item is back home.
                if (ui.draggingItem == item || item.transform.parent == ui.topLayer) item.DroppedOnInvalid();
                Refuse("Can't take", input.Pixel, input.Left);
                Log($"could not take {Name(item)} from {from}.");
                return;
            }
            held = item;
            heldLeft = input.Left;
            sticky = false; dropPending = false;
            heldRotated = item.IsRotated;
            pressTime = Time.unscaledTime;
            pressPixel = input.Pixel;
            lastSent = start;
            grabOffset = start - input.Pixel;
            heldTarget = default; heldValid = true; lastGrid = null;
            originSlot = item.draggedFromPaperdollSlot;
            originGrid = item.ContainingGrid;
            originCell = item.gridPosition;
            originSize = item.InventorySize;
            ui.IsNavigating = false;
            ui.UpdateNavigationIndicator();
            InventoryFeedback.Take(input.Left);
            Log($"take {Name(item)} from {from}{(by != null ? " " + by : "")}.");
        }

        private LaserView TickHeld(InventoryUI ui, LaserInput input, bool l1Pressed)
        {
            var view = new LaserView { Active = true, Holding = true, ConsumedPress = input.Pressed, OnTarget = true };
            ui.IsNavigating = false;
            ui.NavigationItemHovered = null;

            if (dropPending)
            {
                // The game decides from what it saw last frame (the grid the item is over, the hovered cell or slot).
                // Wait until that matches where the item was aimed; if it never does, the item goes home.
                if (Time.frameCount > dropFrame && (GameSees(ui, heldTarget) || Time.frameCount > dropFrame + 6)) Drop(ui);
                view.HasSnap = true; view.SnapPixel = lastSent; view.RingPixels = 22f;
                view.RingColor = heldValid ? InventoryFeedback.Good : InventoryFeedback.Bad;
                return view;
            }

            if (held.IsRotated != heldRotated)
            {
                // R1 turned it (the game centred it on the pointer): hold it by its middle from now on.
                heldRotated = held.IsRotated;
                grabOffset = Vector2.zero;
                InventoryFeedback.Turn(heldLeft);
                Log($"turn {Name(held)} ({held.InventorySize.x}x{held.InventorySize.y}).");
            }

            Vector2 laser = input.HasPixel ? input.Pixel : lastLaser;
            Target t = HeldTarget(laser, out Vector2 to);
            bool valid = Valid(t);
            if (!t.Same(heldTarget))
            {
                if (t.Kind != Kind.None) InventoryFeedback.Cell(heldLeft);
                if (Dev.TestMode.Active) Log($"{Name(held)} over {Describe(t)} ({(valid ? "fits" : "does not fit")}).");
            }
            heldTarget = t; heldValid = valid;

            if (to != lastSent)
            {
                ExecuteEvents.Execute(held.gameObject, Ped(to, to - lastSent), ExecuteEvents.dragHandler);
                lastSent = to;
            }
            FeedMouse(to);

            if (l1Pressed) { QuickSlot(held, heldLeft); return view; }

            if (!sticky)
            {
                if (!input.Held)
                {
                    // A short tap without moving keeps the item on the laser; otherwise it is placed. A hand lets go
                    // where it opens.
                    bool tap = !byHand && Time.unscaledTime - pressTime < 0.3f && (laser - pressPixel).magnitude < 24f;
                    if (tap) { sticky = true; Log($"{Name(held)} stays on the laser (tap): press again to place it."); }
                    else RequestDrop("release");
                }
            }
            else if (input.Pressed) RequestDrop("press");

            view.HasSnap = true;
            view.SnapPixel = t.Kind != Kind.None ? to : laser;
            view.RingPixels = 22f;
            view.RingColor = t.Kind == Kind.None || !valid ? InventoryFeedback.Bad : InventoryFeedback.Good;
            return view;
        }

        // Where the held item would land, and where the game's pointer goes for that (the item's middle).
        private Target HeldTarget(Vector2 laser, out Vector2 to)
        {
            var slot = SlotAt(laser);
            if (slot != null)
            {
                to = Center(slot.RectTransform);
                lastGrid = null;
                return new Target { Kind = Kind.Slot, Slot = slot };
            }
            Vector2 free = laser + grabOffset;
            // The grid under the laser first; then one only the item's middle is over (held by a corner).
            ItemGrid g = grids.FirstOrDefault(x => x != null && x.isActiveAndEnabled && OnGrid(x, laser, false, out _))
                         ?? grids.FirstOrDefault(x => x != null && x.isActiveAndEnabled && !(x is SingleItemPerSlotGrid) && OnGrid(x, free, false, out _));
            if (g != null)
            {
                if (g is SingleItemPerSlotGrid)
                {
                    var c = SingleCell(g, laser);
                    to = TargetCenter(new Target { Kind = Kind.Cell, Grid = g, Cell = c });
                    lastGrid = g;
                    return new Target { Kind = Kind.Cell, Grid = g, Cell = c };
                }
                // The item's bottom-left cell, from where its middle would be without snapping.
                Vector2 size = new Vector2(held.InventorySize.x, held.InventorySize.y);
                Vector2 cont = Local(g, free) / g.tileSize - size * 0.5f;
                var b = new Vector2Int(Mathf.FloorToInt(cont.x + 0.5f), Mathf.FloorToInt(cont.y + 0.5f));
                if (g == lastGrid)
                {
                    // A little stickiness, so the item does not flicker between two cells under a shaking hand.
                    if (Mathf.Abs(cont.x - lastBottomLeft.x) < 0.5f + Hysteresis) b.x = lastBottomLeft.x;
                    if (Mathf.Abs(cont.y - lastBottomLeft.y) < 0.5f + Hysteresis) b.y = lastBottomLeft.y;
                }
                b.x = Mathf.Clamp(b.x, 0, Mathf.Max(0, g.gridSize.x - held.InventorySize.x));
                b.y = Mathf.Clamp(b.y, 0, Mathf.Max(0, g.gridSize.y - held.InventorySize.y));
                lastGrid = g; lastBottomLeft = b;
                to = Pixel(g, (new Vector2(b.x, b.y) + size * 0.5f) * g.tileSize);
                return new Target { Kind = Kind.Cell, Grid = g, Cell = b };
            }
            lastGrid = null;
            to = new Vector2(Mathf.Clamp(free.x, 0f, VRUI.Width), Mathf.Clamp(free.y, 0f, VRUI.Height));
            return default;
        }

        // Would the game take the held item there? Only shown, except on the player's own grids, where "no room"
        // puts the item back instead of letting the game pick another spot.
        private bool Valid(Target t)
        {
            if (t.Kind == Kind.None) return false;
            if (t.Kind == Kind.Slot) return Fits(held, t.Slot);
            var g = t.Grid;
            if (!PlayerGrid(g)) return true; // a shop's: buying and selling are the game's call
            if (g is SingleItemPerSlotGrid single) return single.PassesFilter(held) && g.HasRoomFor(t.Cell, held.InventorySize, held);
            return g.HasRoomFor(t.Cell, held.InventorySize, held) || UpgradeTarget(g, t.Cell) != null;
        }

        // The item an oil, a repair kit or a chamber chisel would be used on (the one under the held item's middle).
        private InventoryItem UpgradeTarget(ItemGrid g, Vector2Int bottomLeft)
        {
            var under = g.GetSlotAt(bottomLeft + held.InventorySize / 2)?.ItemInSlot;
            if (under == null || under == held) return null;
            if (held.IsCaliberModifier && under.CanRecieveCaliberMod(held.itemDefinition.modifiesCaliber)) return under;
            if (held.IsRepairKit && under.IsRepairable) return under;
            if (held.IsEnchantment && under.IsEnchantmentCompatible(held.itemDefinition)) return under;
            return null;
        }

        private static bool PlayerGrid(ItemGrid g) => g.owner != null && g.owner.isPlayer;

        // The game's rules for a paperdoll slot (InventoryItem.HandleDropOnPaperdollSlot), for the ring's colour.
        private static bool Fits(InventoryItem item, PaperdollSlot slot)
        {
            // A locked slot (the melee blade's, the amulet's) only keeps its item from being taken out: the game never looks
            // at the lock on a drop, a blade dropped there trades places with the one in it.
            if (item == null || slot == null) return false;
            var def = item.itemDefinition;
            if (slot.slotType == def.slotType || (slot.slotType == SlotType.Gadget && def.useType == UseType.Consumable)) return true;
            if (!item.OwnedByPlayer) return false;
            // Used on the weapon in the slot (an oil, a scroll, an attachment, a chisel, a kit): only if the game
            // would take it (Refusal says why not).
            if (UsedOnSlot(item, slot)) return Refusal(item, slot) == null;
            return false;
        }

        // An item the game uses on what is in a paperdoll slot (InventoryItem.HandleDropOnPaperdollSlot) rather than
        // putting it there.
        private static bool UsedOnSlot(InventoryItem item, PaperdollSlot slot)
        {
            if (item == null || slot == null || !item.OwnedByPlayer) return false;
            var def = item.itemDefinition;
            if (slot.slotType == def.slotType || (slot.slotType == SlotType.Gadget && def.useType == UseType.Consumable)) return false;
            return (item.IsWeaponUpgrade && slot.slotType == SlotType.Weapon)
                   || (def.id == ItemIds.Attachment_Insurance && slot.slotType == SlotType.BasicMelee)
                   || item.IsRepairKit;
        }

        private void RequestDrop(string how)
        {
            if (held == null || dropPending) return;
            dropPending = true;
            dropFrame = Time.frameCount;
            if (Dev.TestMode.Active) Log($"drop {Name(held)} ({how}).");
        }

        private void Drop(InventoryUI ui)
        {
            var item = held;
            var t = heldTarget;
            bool left = heldLeft;
            string to = Describe(t);
            dropPending = false;
            string why = t.Kind == Kind.None ? "nothing there"
                : !heldValid && t.Kind == Kind.Slot ? "wrong slot"
                : !heldValid && PlayerGrid(t.Grid) ? "no room"
                : !GameSees(ui, t) ? "the game did not see it there" : null;
            if (why != null)
            {
                // On a weapon's slot, the reason the game would give (no free slot, rank too low...).
                string refusal = why == "wrong slot" && UsedOnSlot(item, t.Slot) ? Refusal(item, t.Slot) : null;
                item.DroppedOnInvalid();
                EndHold();
                string word = t.Kind == Kind.None ? "Put back" : why == "wrong slot" ? refusal ?? "Wrong slot" : why == "no room" ? "No room" : "Try again";
                Refuse(word, OnPanel(lastSent) ? lastSent : Center(item.RectTransform), left, false); // the game voices the return
                Log($"place {Name(item)} on {to}: {why}{(refusal != null ? " (" + refusal + ")" : "")}, put back ({Where(item)}).");
                return;
            }
            string done = DoneWord(item);
            // The game's own drop, with the hovered cell and slot it saw last frame.
            var under = t.Kind == Kind.Cell && PlayerGrid(t.Grid) && !(t.Grid is SingleItemPerSlotGrid) && !t.Grid.HasRoomFor(t.Cell, item.InventorySize, item)
                ? UpgradeTarget(t.Grid, t.Cell) : null;
            Vector2 usedAt = under != null ? Center(under.RectTransform) : t.Kind == Kind.Slot ? Center(t.Slot.RectTransform) : lastSent;
            ExecuteEvents.Execute(item.gameObject, Ped(lastSent, Vector2.zero), ExecuteEvents.endDragHandler);
            EndHold();
            bool used = Gone(item);   // an oil or a kit is used up on the item under it
            // Placed: it is where it was aimed (the game may shift it within a grid, a shop sorts its own). Sent back:
            // it is home again although it was aimed elsewhere.
            bool landed = !used && (t.Kind == Kind.Slot ? item.paperdollSlot == t.Slot : item.paperdollSlot == null && item.ContainingGrid == t.Grid);
            bool home = !used && (item.paperdollSlot != null ? item.paperdollSlot == originSlot
                                                             : originSlot == null && item.ContainingGrid == originGrid && item.gridPosition == originCell);
            bool aimedHome = t.Kind == Kind.Slot ? t.Slot == originSlot : originSlot == null && t.Grid == originGrid && t.Cell == originCell;
            bool ok = used || (landed && (!home || aimedHome));
            if (ok)
            {
                InventoryFeedback.Place(left);
                if (used) InventoryFeedback.Say(done, usedAt, InventoryFeedback.Good, 28f);
                Log($"place {(used ? "(used up)" : Name(item))} on {to}: done{(used ? " (" + done + ")" : " (" + Where(item) + ")")}.");
            }
            else
            {
                Refuse(t.Kind == Kind.Slot ? "Wrong slot" : "Can't go there", lastSent, left, false);
                Log($"place {Name(item)} on {to}: refused by the game ({Where(item)}).");
            }
        }

        // Does the game's own drop see the held item where it was aimed? Its grid hover and the item's grid are
        // updated in the game's Update, in an order of their own.
        private bool GameSees(InventoryUI ui, Target t)
        {
            if (t.Kind == Kind.Slot) return ui.paperdoll != null && ui.paperdoll.hoveredSlot == t.Slot;
            if (t.Kind != Kind.Cell) return true;
            var g = t.Grid;
            if (held.ContainingGrid != g || g.draggingItem != held) return false;
            if (ui.paperdoll != null && ui.paperdoll.hoveredSlot != null) return false; // the game would drop on that slot
            if (g is SingleItemPerSlotGrid) return g.HoveredSlot != null && g.HoveredSlot.GridPosition == t.Cell;
            var middle = g.GetSlotAt(t.Cell + held.InventorySize / 2)?.ItemInSlot;
            return middle != null ? g.HoveredItem == middle : g.HoveredSlot != null && g.HoveredSlot.GridPosition == t.Cell;
        }

        private void PutBack(string why)
        {
            var item = held;
            Vector2 at = lastSent;
            bool left = heldLeft, wasOut = outside;
            item.DroppedOnInvalid();
            EndHold();
            // Out of the panel in the hand: the card flies back to where the item is again, the word shows there.
            if (wasOut || !OnPanel(at)) at = Center(item.RectTransform);
            if (wasOut) HeldCard.Instance?.FlyTo(VRUI.PixelToWorld(at));
            InventoryFeedback.Place(left);
            Log($"{Name(item)} {why}: put back ({Where(item)}).");
            InventoryFeedback.Say("Put back", at, InventoryFeedback.Gold, 26f);
        }

        private static bool OnPanel(Vector2 px) => px.x >= 0f && px.y >= 0f && px.x <= VRUI.Width && px.y <= VRUI.Height;

        private void ThrowAway()
        {
            var item = held;
            bool left = heldLeft;
            var station = Uim.InventoryUI.CurrentServiceStation;
            if (!item.OwnedByPlayer || (station != null && station.DisableItemDrop)) { PutBack("cannot be thrown away here"); return; }
            string name = Name(item);
            item.DropFromPlayer();
            if (item != null && item.isBeingDragged) item.GenericDragEnd();
            EndHold();
            InventoryFeedback.Place(left);
            Log($"{name} thrown away (Triangle).");
        }

        private void EndHold()
        {
            held = null;
            byHand = false; outside = false; gunNear = false; gunSlot = null; handLostAt = -1f;
            HeldCard.Instance?.Hide();
            sticky = false; dropPending = false;
            lastGrid = null;
            heldTarget = default;
            forceSync = true;
            hover = default; hoverItem = null;
            quietUntil = Time.unscaledTime + 0.2f; // the place pulse, not a hover tick on top of it
        }

        // Taken out of the inventory (used up on another item, thrown away): its destruction waits for the frame's end.
        private static bool Gone(InventoryItem item) =>
            item == null || (item.paperdollSlot == null && !item.isBeingDragged
                             && (item.ContainingGrid == null || item.ContainingGrid.GetSlotAt(item.gridPosition)?.ItemInSlot != item));

        // ---- The rosary's five quick slots

        private static readonly InventorySlot[] WeaponSlots = { InventorySlot.Weapon0, InventorySlot.Weapon1 };
        private static readonly InventorySlot[] GadgetSlots = { InventorySlot.Gadget0, InventorySlot.Gadget1, InventorySlot.Gadget2 };

        /// <summary>The number the rosary shows for a quick slot (1-2 weapons, 3-5 gadgets), or 0.</summary>
        public static int QuickNumber(InventorySlot s)
        {
            int w = System.Array.IndexOf(WeaponSlots, s);
            if (w >= 0) return w + 1;
            int g = System.Array.IndexOf(GadgetSlots, s);
            return g >= 0 ? g + 3 : 0;
        }

        private void QuickSlot(InventoryItem item, bool left)
        {
            var ui = Uim.InventoryUI;
            var doll = ui.paperdoll;
            Vector2 at = WordPixel(item);
            var def = item.itemDefinition;
            InventorySlot[] kinds = def.slotType == SlotType.Weapon ? WeaponSlots
                : def.slotType == SlotType.Gadget || def.useType == UseType.Consumable ? GadgetSlots : null;
            if (kinds == null) { Refuse("Not for the rosary", at, left); Log($"L1: {Name(item)} is not a weapon, gadget or food."); return; }
            if (!item.OwnedByPlayer) { Refuse("Buy it first", at, left); Log($"L1: {Name(item)} is not the player's."); return; }

            // Not on the rosary yet: the first free slot of its kind (or the first one). On it: the next one along.
            var slots = kinds.Select(k => doll.GetSlot(k)).Where(s => s != null && s.isActiveAndEnabled && !s.lockedSlot).ToList();
            // (A held item has left its slot already: the game remembers which one.)
            var from = item.paperdollSlot != null ? item.paperdollSlot : item.draggedFromPaperdollSlot;
            int current = from != null ? slots.IndexOf(from) : -1;
            PaperdollSlot target = current >= 0 ? slots[(current + 1) % slots.Count]
                : slots.FirstOrDefault(s => s.itemInSlot == null) ?? slots.FirstOrDefault();
            if (target == null || target == item.paperdollSlot)
            {
                Refuse("No quick slot", at, left);
                Log($"L1: no other quick slot for {Name(item)}.");
                return;
            }
            if (item.paperdollSlot != null && item.paperdollSlot.lockedSlot) { Refuse("Locked", at, left); return; }

            string name = Name(item);
            var before = target.itemInSlot;
            bool fromHand = held == item && byHand && outside; // its card is in the hand: it flies to the slot or home
            if (held == item || ui.draggingItem == item)
            {
                // Held (on the laser or at the frame): the game's drop onto that slot, as if carried there.
                doll.SetHoveredSlot(target);
                item.HandleDropOnPaperdollSlot();
                if (ui.draggingItem == item) item.GenericDragEnd();
                if (held == item) EndHold();
                forceSync = true;
            }
            else if (ui.draggingItem == null)
            {
                // Taken and dropped at once, the way the game's gamepad move takes items.
                if (ui.NavigatedCurrentItem != null) { ui.NavigatedCurrentItem.OnNavigateExit(); ui.NavigatedCurrentItem = null; }
                ui.SetDraggingItem(item);
                item.OnNavigateBeginDrag();
                if (item.paperdollSlot != null) item.UnregisterAtPaperdollSlot();
                else item.UnregisterAtItemGrid();
                doll.SetHoveredSlot(target);
                item.HandleDropOnPaperdollSlot();
                if (item != null && ui.draggingItem == item) item.OnNavigateEndDrag();
                forceSync = true;
            }
            else
            {
                Refuse("Busy", at, left);
                return;
            }

            int n = QuickNumber(target.exactSlot);
            if (item != null && item.paperdollSlot == target)
            {
                InventoryFeedback.Assign(left);
                InventoryFeedback.Say(n.ToString(), Center(target.RectTransform), InventoryFeedback.Gold, 64f);
                if (fromHand) HeldCard.Instance?.FlyTo(VRUI.PixelToWorld(Center(target.RectTransform)));
                Log($"assign {name} -> quick slot {n} ({target.exactSlot}){(before != null && before != item ? ", " + Name(before) + " moved to " + Where(before) : "")}.");
            }
            else
            {
                Vector2 home = item != null ? Center(item.RectTransform) : at;
                if (fromHand && OnPanel(home)) { at = home; HeldCard.Instance?.FlyTo(VRUI.PixelToWorld(at)); }
                Refuse("No room", at, left);
                Log($"assign {name} -> quick slot {n}: refused by the game ({(item == null ? "-" : Where(item))}).");
            }
        }

        // Where a word about an item shows: on it, or, while it is out of the panel in a hand (parked off the texture),
        // on the panel in front of that hand's card.
        private Vector2 WordPixel(InventoryItem item)
        {
            Vector2 at = Center(item.RectTransform);
            if (OnPanel(at)) return at;
            if (byHand && held == item)
            {
                Vector2 r = reach[heldHand].Raw;
                return new Vector2(Mathf.Clamp(r.x, 120f, VRUI.Width - 120f), Mathf.Clamp(r.y, 40f, VRUI.Height - 40f));
            }
            return new Vector2(VRUI.Width * 0.5f, VRUI.Height * 0.5f);
        }

        // ---- Finding cells and slots under the laser

        private Target FindTarget(Vector2 px, Target previous, bool onButton)
        {
            // Over one of the game's buttons, the magnets give way: only an exact hit on a slot or cell counts.
            var slot = SlotAt(px, onButton);
            if (slot != null) return new Target { Kind = Kind.Slot, Slot = slot };
            foreach (var g in grids)
            {
                if (g == null || !g.isActiveAndEnabled || !OnGrid(g, px, onButton, out Vector2 cont)) continue;
                Vector2Int c;
                if (g is SingleItemPerSlotGrid) { c = SingleCell(g, px, onButton); if (c.x < 0) continue; }
                else
                {
                    c = new Vector2Int(Mathf.Clamp(Mathf.FloorToInt(cont.x), 0, g.gridSize.x - 1), Mathf.Clamp(Mathf.FloorToInt(cont.y), 0, g.gridSize.y - 1));
                    // Stay on the previous cell until the laser is well into the new one.
                    if (previous.Kind == Kind.Cell && previous.Grid == g && c != previous.Cell
                        && Mathf.Abs(cont.x - (previous.Cell.x + 0.5f)) < 0.5f + Hysteresis
                        && Mathf.Abs(cont.y - (previous.Cell.y + 0.5f)) < 0.5f + Hysteresis)
                        c = previous.Cell;
                    // A multi-cell item is one target, whichever of its cells the laser is on.
                    var item = g.GetSlotAt(c)?.ItemInSlot;
                    if (item != null && previous.Kind == Kind.Cell && previous.Grid == g && g.GetSlotAt(previous.Cell)?.ItemInSlot == item) c = previous.Cell;
                }
                if (g.GetSlotAt(c) == null) continue;
                return new Target { Kind = Kind.Cell, Grid = g, Cell = c };
            }
            return default;
        }

        // The paperdoll slot under (or just next to) a pixel, the nearest one.
        private static PaperdollSlot SlotAt(Vector2 px, bool exact = false)
        {
            var doll = Uim?.InventoryUI?.paperdoll;
            if (doll == null || !doll.isActiveAndEnabled) return null;
            PaperdollSlot best = null;
            float bestD = exact ? 0f : SlotMagnet;
            foreach (var s in doll.GetSlots())
            {
                if (s == null || !s.isActiveAndEnabled || s.RectTransform == null) continue;
                float d = Distance(VRUI.PixelRect(s.RectTransform), px);
                if (d <= bestD) { bestD = d; best = s; }
            }
            return best;
        }

        // Is a pixel on a grid (or within the magnet around it)? Also gives it in cells (regular grids).
        private static bool OnGrid(ItemGrid g, Vector2 px, bool exact, out Vector2 cont)
        {
            cont = default;
            if (g is SingleItemPerSlotGrid) return SingleCell(g, px, exact).x >= 0;
            if (g.tileSize.x <= 0f || g.tileSize.y <= 0f) return false;
            cont = Local(g, px) / g.tileSize;
            float m = exact ? 0f : GridMagnet;
            return cont.x >= -m && cont.y >= -m && cont.x <= g.gridSize.x + m && cont.y <= g.gridSize.y + m;
        }

        // A one-item-per-slot grid (crafting, sacrifice) has slots spread out: the nearest one around the pixel.
        private static Vector2Int SingleCell(ItemGrid g, Vector2 px, bool exact = false)
        {
            var best = new Vector2Int(-1, -1);
            float bestD = exact ? 0f : SlotMagnet;
            for (int x = 0; x < g.gridSize.x; x++)
                for (int y = 0; y < g.gridSize.y; y++)
                {
                    var v = g.GetSlotAt(x, y)?.visual;
                    if (v == null) continue;
                    float d = Distance(VRUI.PixelRect((RectTransform)v.transform), px);
                    if (d <= bestD) { bestD = d; best = new Vector2Int(x, y); }
                }
            return best;
        }

        private static float Distance(Rect r, Vector2 p)
        {
            float dx = Mathf.Max(r.xMin - p.x, 0f, p.x - r.xMax);
            float dy = Mathf.Max(r.yMin - p.y, 0f, p.y - r.yMax);
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        private static Vector2 Local(ItemGrid g, Vector2 px)
        {
            RectTransformUtility.ScreenPointToLocalPointInRectangle(g.RectTransform, px, VRUI.UiCamera, out Vector2 local);
            return local;
        }

        private static Vector2 Pixel(ItemGrid g, Vector2 local) => VRUI.UiCamera.WorldToScreenPoint(g.RectTransform.TransformPoint(local));

        private static Vector2 Center(RectTransform rt) => VRUI.PixelRect(rt).center;

        private static Vector2 TargetCenter(Target t)
        {
            if (t.Kind == Kind.Slot) return Center(t.Slot.RectTransform);
            if (t.Kind != Kind.Cell) return default;
            var v = t.Grid.GetSlotAt(t.Cell)?.visual;
            if (v != null) return Center((RectTransform)v.transform);
            return Pixel(t.Grid, (new Vector2(t.Cell.x, t.Cell.y) + Vector2.one * 0.5f) * t.Grid.tileSize);
        }

        private static PointerEventData Ped(Vector2 position, Vector2 delta) => new PointerEventData(EventSystem.current)
        {
            button = PointerEventData.InputButton.Left,
            position = position,
            delta = delta,
            pressPosition = position,
            dragging = true,
        };

        // ---- Words for the log and the panel

        // "No": two heavy pulses, the word in red, and the game's "back" blip unless the game already made a sound
        // (its "sweep" when an item goes home).
        private static void Refuse(string word, Vector2 at, bool left, bool sound = true)
        {
            InventoryFeedback.Invalid(left);
            if (sound) InventoryFeedback.InvalidSound();
            InventoryFeedback.Say(word, at, InventoryFeedback.Bad, 28f);
        }

        private static void Log(string msg) => Plugin.Log.LogInfo("[inv] " + msg);

        private static string Name(InventoryItem item) => item == null ? "-" : item.itemDefinition != null ? item.itemDefinition.name : item.name;

        private static string Describe(Target t)
        {
            switch (t.Kind)
            {
                case Kind.Slot:
                    int n = QuickNumber(t.Slot.exactSlot);
                    return $"slot {t.Slot.exactSlot}{(n > 0 ? " (quick " + n + ")" : "")}";
                case Kind.Cell: return $"cell {t.Cell.x},{t.Cell.y} of {t.Grid.name}";
                default: return "nothing";
            }
        }

        private static string Where(InventoryItem item)
        {
            if (Gone(item)) return "gone";
            if (item.paperdollSlot != null) return "in slot " + item.paperdollSlot.exactSlot;
            if (item.ContainingGrid != null && item.gridPosition.x >= 0) return $"at {item.gridPosition.x},{item.gridPosition.y} of {item.ContainingGrid.name}";
            return item.isBeingDragged ? "still held" : "nowhere";
        }

        // ---- Test hooks

        /// <summary>A pixel to point the laser at, for the test commands: "cell:x,y[,grid]", "cell:free", "slot:Gadget0",
        /// "item:Weapon_Dirk", "px:x,y".</summary>
        public bool Resolve(string spec, out Vector2 px, out string what)
        {
            px = default; what = spec;
            if (!Open(out var ui)) { what = "the inventory is closed"; return false; }
            if (Time.unscaledTime >= nextScan) { nextScan = Time.unscaledTime + 0.5f; ScanGrids(); }
            int colon = spec.IndexOf(':');
            string kind = colon > 0 ? spec.Substring(0, colon).ToLowerInvariant() : spec.ToLowerInvariant();
            string arg = colon > 0 ? spec.Substring(colon + 1) : "";
            string[] parts = arg.Split(',');
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            switch (kind)
            {
                case "px":
                    px = new Vector2(float.Parse(parts[0], inv), float.Parse(parts[1], inv));
                    return true;
                case "slot":
                {
                    if (!System.Enum.TryParse(arg, true, out InventorySlot s)) { what = "no slot " + arg; return false; }
                    var slot = ui.paperdoll?.GetSlot(s);
                    if (slot == null) { what = "no slot " + arg; return false; }
                    px = Center(slot.RectTransform);
                    return true;
                }
                case "item":
                {
                    var items = AllItems(ui).Where(i => i.itemDefinition != null).ToList();
                    var item = items.FirstOrDefault(i => string.Equals(i.itemDefinition.name, arg, System.StringComparison.OrdinalIgnoreCase))
                               ?? items.FirstOrDefault(i => i.itemDefinition.name.IndexOf(arg, System.StringComparison.OrdinalIgnoreCase) >= 0);
                    if (item == null) { what = "no item " + arg; return false; }
                    px = Center(item.RectTransform);
                    what = Name(item) + " " + Where(item);
                    return true;
                }
                case "cell":
                {
                    ItemGrid g = parts.Length > 2 ? GridNamed(ui, parts[2]) : parts[0] == "free" && parts.Length > 1 ? GridNamed(ui, parts[1]) : ui.bagSpaceItemGrid;
                    if (g == null) { what = "no such grid"; return false; }
                    if (parts[0] == "free")
                    {
                        // A free spot for the held item (or one cell): its middle.
                        var size = held != null ? held.InventorySize : Vector2Int.one;
                        var b = FreeSpot(g, size);
                        if (b.x < 0) { what = "no free spot in " + g.name; return false; }
                        px = Pixel(g, (new Vector2(b.x, b.y) + new Vector2(size.x, size.y) * 0.5f) * g.tileSize);
                        what = $"free spot {b.x},{b.y} of {g.name}";
                        return true;
                    }
                    var c = new Vector2Int(int.Parse(parts[0]), int.Parse(parts[1]));
                    if (g.GetSlotAt(c) == null) { what = $"no cell {c} in {g.name} ({g.gridSize.x}x{g.gridSize.y})"; return false; }
                    px = TargetCenter(new Target { Kind = Kind.Cell, Grid = g, Cell = c });
                    what = $"cell {c.x},{c.y} of {g.name}";
                    return true;
                }
            }
            what = "unknown target " + spec + " (cell:x,y / cell:free / slot:Name / item:Id / px:x,y)";
            return false;
        }

        // A free spot for an item of that size, from the top left, never where the held item came from (its cells
        // are free while it is held, and a test carrying it there would test nothing).
        private Vector2Int FreeSpot(ItemGrid g, Vector2Int size)
        {
            var home = held != null && originSlot == null && originGrid == g
                ? new RectInt(originCell, originSize) : new RectInt(-100, -100, 0, 0);
            for (int y = g.gridSize.y - size.y; y >= 0; y--)
                for (int x = 0; x + size.x <= g.gridSize.x; x++)
                    if (!home.Overlaps(new RectInt(x, y, size.x, size.y)) && g.HasRoomFor(new Vector2Int(x, y), size, held))
                        return new Vector2Int(x, y);
            return new Vector2Int(-1, -1);
        }

        private ItemGrid GridNamed(InventoryUI ui, string name)
        {
            switch (name.ToLowerInvariant())
            {
                case "bag": case "backpack": return ui.bagSpaceItemGrid;
                case "service": case "shop": case "craft": return ui.CurrentServiceStation?.Grid;
                case "stash": return ui.InStashUI ? ui.StashInventoryItemGrid : ui.CurrentServiceStation?.Grid;
            }
            return grids.FirstOrDefault(g => g != null && g.name.IndexOf(name, System.StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private IEnumerable<InventoryItem> AllItems(InventoryUI ui)
        {
            foreach (var g in grids)
                if (g != null)
                    foreach (var i in g.AllItemsInGridOnly()) if (i != null) yield return i;
            if (ui.paperdoll != null)
                foreach (var s in ui.paperdoll.GetSlots()) if (s != null && s.itemInSlot != null) yield return s.itemInSlot;
        }

        private string QuickSlotCommand()
        {
            if (!Open(out var ui)) return "the inventory is closed";
            var item = held != null ? held : hover.Kind != Kind.None ? hover.Item : null;
            if (item == null) return "nothing pointed at or held";
            QuickSlot(item, heldLeft);
            return "quick slot asked for " + Name(item) + ": " + Where(item);
        }

        // Issue #4 (a blade cannot replace the wakizashi): which paperdoll slots the game marks locked. The game
        // only refuses taking an item out of one, a drop on it is allowed (HandleDropOnPaperdollSlot, and Fits here).
        private string Locks()
        {
            if (!Open(out var ui) || ui.paperdoll == null) return "inventory closed";
            var sb = new StringBuilder("paperdoll slots:");
            foreach (InventorySlot k in System.Enum.GetValues(typeof(InventorySlot)))
            {
                PaperdollSlot s = null;
                try { s = ui.paperdoll.GetSlot(k); } catch { }
                if (s != null) sb.Append($" {k}={(s.lockedSlot ? "LOCKED" : "open")}/{s.slotType}/{Name(s.itemInSlot)}");
            }
            Log(sb.ToString());
            return sb.ToString();
        }

        private string State()
        {
            if (!Open(out var ui)) return "inventory closed";
            var sb = new StringBuilder();
            sb.Append($"pointing at {Describe(hover)} ({Name(hover.Kind != Kind.None ? hover.Item : null)}); ");
            sb.Append(held != null ? $"holding {Name(held)}{(sticky ? " (tap)" : "")} over {Describe(heldTarget)} ({(heldValid ? "fits" : "does not fit")}); " : "holding nothing; ");
            sb.Append($"game drag {Name(ui.draggingItem)}; frame {(ui.IsNavigating ? (ui.NavigatingPaperdoll ? "slot " + ui.NavigationPointerPaperdoll?.exactSlot : $"cell {ui.NavigationPointerGrid.x},{ui.NavigationPointerGrid.y} of {ui.NavigationCurrentGrid?.name}") : "off")}, frame item {Name(ui.NavigationItemHovered)}; ");
            sb.Append("quick slots:");
            foreach (var k in WeaponSlots.Concat(GadgetSlots))
            {
                var s = ui.paperdoll?.GetSlot(k);
                sb.Append($" {QuickNumber(k)}={(s == null ? "?" : Name(s.itemInSlot))}");
            }
            sb.Append($"; grids: {string.Join(", ", grids.Where(g => g != null).Select(g => $"{g.name} {g.gridSize.x}x{g.gridSize.y}"))}");
            return sb.ToString();
        }
    }
}
