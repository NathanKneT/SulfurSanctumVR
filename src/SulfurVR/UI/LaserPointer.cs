using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SulfurVR.Input;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SulfurVR.UI
{
    // A laser from the hand that last pulled its trigger, shown while a menu is open. It points at the UI panel; the
    // hit becomes a pixel of the UI camera, the game's own GraphicRaycasters find what is under it, and the trigger
    // clicks it (pointer enter/exit, down/up/click), so every game button works without a mouse.
    // In the inventory, InventoryPointer takes over the cells and slots (taking, carrying and placing items) and tells
    // the laser where its ring goes: snapped onto the cell or slot, green or red while an item is carried. With the
    // hand grab, the laser hand's fingers in the panel point instead of its beam (its trigger clicks the button under
    // them), and the other hand in the panel has a ring of its own.
    internal sealed class LaserPointer : MonoBehaviour
    {
        private LineRenderer line, ring, handRing;
        private bool leftActive;
        private GameObject hovered;
        private readonly List<RaycastResult> results = new List<RaycastResult>();
        private static readonly List<RaycastResult> probe = new List<RaycastResult>();
        private Vector2 smooth;
        private bool haveSmooth;

        private static readonly Color Beam = new Color(0.98f, 0.66f, 0.25f, 0.85f); // the game's UI gold

        // Test hooks (the null headset has no controllers): a laser pinned to a pixel, and its trigger.
        private Vector2? fakePixel;
        private bool simHeld, simPress;
        private Coroutine script;

        private void Awake()
        {
            line = NewLine("SulfurVR Laser", 32002);
            line.startColor = Beam;
            line.endColor = new Color(Beam.r, Beam.g, Beam.b, 0.2f);
            line.startWidth = 0.004f; line.endWidth = 0.002f;
            line.positionCount = 2;
            ring = NewLine("SulfurVR Laser Ring", 32003);
            ring.loop = true;
            ring.positionCount = 24;
            ring.startWidth = ring.endWidth = 0.0016f;
            handRing = NewLine("SulfurVR Hand Ring", 32003);
            handRing.loop = true;
            handRing.positionCount = 24;
            handRing.startWidth = handRing.endWidth = 0.0016f;
            Dev.DevCommands.Register("uiclick", a => ClickByName(string.Join(" ", a)));
            Dev.DevCommands.Register("uibuttons", a => string.Join(" | ", ActiveButtons().Select(b => b.name)));
            Dev.DevCommands.Register("laser", Command);
        }

        private static LineRenderer NewLine(string name, int order)
        {
            var go = new GameObject(name);
            DontDestroyOnLoad(go);
            go.layer = VRUI.PanelLayer;
            var lr = go.AddComponent<LineRenderer>();
            lr.material = new Material(Shader.Find("UI/Default"));
            // Depth-tested as the panel is (the UI shader takes it from this property; outside a canvas nothing sets
            // it, it would be whatever the last canvas left): a hand or a wall in front hides the beam and the rings.
            lr.material.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.LessEqual);
            lr.sortingOrder = order; // over the panel (32000), which does not write depth
            lr.useWorldSpace = true;
            lr.enabled = false;
            return lr;
        }

        private void LateUpdate()
        {
            var inventory = InventoryPointer.Instance;
            if (!VRUI.MenuOpen || VRUI.Panel == null || EventSystem.current == null) { Hide(); inventory?.Tick(default); return; }
            bool wasLeft = leftActive;
            if (SteamVRInput.ClickLeft.Pressed) leftActive = true;
            if (SteamVRInput.ClickRight.Pressed) leftActive = false;
            if (leftActive != wasLeft) haveSmooth = false; // the other hand's point: no blend with the first one's
            var hand = leftActive ? SteamVRInput.LeftHand : SteamVRInput.RightHand;
            bool fake = fakePixel.HasValue;
            if (!hand.Valid && !fake)
            {
                // No laser hand (or the null headset): the inventory still runs, a hand may reach into it and point.
                line.enabled = false;
                var v = inventory != null ? inventory.Tick(new LaserInput { NoLaser = true, Left = leftActive }) : default;
                if (v.HideBeam) FingerPointer(v, false);
                else { Hover(null, false); ring.enabled = false; DrawHandRing(v); }
                return;
            }

            Vector3 origin, end;
            bool hasPixel = false;
            Vector2 px = default;
            if (fake)
            {
                // Drawn from below the head, so test captures show where it points.
                px = fakePixel.Value;
                hasPixel = true;
                end = VRUI.PixelToWorld(px);
                Quaternion yaw = Quaternion.Euler(0f, VR.HeadRig.HeadWorldRotation.eulerAngles.y, 0f);
                origin = VR.HeadRig.HeadWorldPosition + yaw * new Vector3(0.18f, -0.35f, 0.2f);
            }
            else
            {
                VR.HeadRig.TrackingToWorld(hand.Position, hand.Rotation, out origin, out Quaternion rot);
                Vector3 dir = rot * Quaternion.Euler(30f, 0f, 0f) * Vector3.forward; // controllers point a little down from their body axis
                var plane = new Plane(-VRUI.Panel.forward, VRUI.Panel.position);
                end = origin + dir * 2f;
                if (plane.Raycast(new Ray(origin, dir), out float dist) && dist < 5f)
                {
                    end = origin + dir * dist;
                    hasPixel = VRUI.WorldToPixel(end, out px);
                }
                // A light smoothing of the pointed pixel: a cell is about 4 cm at arm's length, and a hand shakes.
                if (hasPixel)
                {
                    float k = 1f - Mathf.Exp(-Mathf.Max(Time.unscaledDeltaTime, 1e-4f) / 0.025f);
                    smooth = haveSmooth ? Vector2.Lerp(smooth, px, k) : px;
                    haveSmooth = true;
                    px = smooth;
                }
                else haveSmooth = false;
            }

            // The trigger: its click starts, and a trigger still half pulled keeps holding (a relaxed finger should not
            // drop the item).
            bool pressed = (leftActive ? SteamVRInput.ClickLeft.Pressed : SteamVRInput.ClickRight.Pressed) || simPress;
            float pull = leftActive ? SteamVRInput.Aim : SteamVRInput.Fire;
            bool held = (leftActive ? SteamVRInput.ClickLeft.Down : SteamVRInput.ClickRight.Down) || pull > 0.35f || simHeld;
            simPress = false;

            GameObject target = hasPixel ? Pick(px, out _) : null;
            bool onButton = target != null && target.GetComponentInParent<Selectable>() != null;
            var view = inventory != null
                ? inventory.Tick(new LaserInput { HasPixel = hasPixel, Pixel = px, Pressed = pressed, Held = held, Left = leftActive, OnButton = onButton })
                : default;
            if (view.HideBeam)
            {
                // The laser's own hand reaches into the inventory: its fingers point, its trigger clicks there.
                FingerPointer(view, pressed);
                return;
            }
            Hover(target, !view.OnTarget && !view.Holding);
            if (pressed && !view.ConsumedPress && target != null) Click(target);

            // The beam bends onto the snapped cell when it is close: the magnet is seen, not only felt.
            if (view.HasSnap && hasPixel && (view.SnapPixel - px).magnitude < 60f) end = VRUI.PixelToWorld(view.SnapPixel);
            line.enabled = true;
            line.startWidth = view.Holding ? 0.005f : 0.004f;
            line.SetPosition(0, origin);
            line.SetPosition(1, end);
            // The other hand pointing (the laser is off the panel): the main ring follows its fingers.
            if (view.FingerPoints) DrawRing(view, true, view.FingerPixel); else DrawRing(view, hasPixel, px);
            DrawHandRing(view);
        }

        // A hand's fingers in the panel are the pointer, without a beam: the game's button under them is hovered (with
        // a tick) and the trigger clicks it; the inventory keeps cells and items (ConsumedPress), which the grip takes.
        private void FingerPointer(LaserView view, bool pressed)
        {
            line.enabled = false;
            GameObject target = view.FingerPoints ? Pick(view.FingerPixel, out _) : null;
            Hover(target, !view.OnTarget && !view.Holding);
            if (pressed && !view.ConsumedPress && target != null) Click(target);
            if (view.FingerPoints) DrawRing(view, true, view.FingerPixel);
            else if (view.HasSnap) DrawRing(view, false, default);
            else ring.enabled = false;
            DrawHandRing(view);
        }

        /// <summary>Whether a game button is under that pixel (the inventory's magnets give way to it).</summary>
        internal static bool ButtonAt(Vector2 px)
        {
            if (EventSystem.current == null) return false;
            probe.Clear();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = px }, probe);
            bool hit = probe.Count > 0 && probe[0].gameObject != null && probe[0].gameObject.GetComponentInParent<Selectable>() != null;
            probe.Clear();
            return hit;
        }

        private void DrawRing(LaserView view, bool hasPixel, Vector2 px)
        {
            if (!hasPixel && !view.HasSnap) { ring.enabled = false; return; }
            Vector2 at = view.HasSnap ? view.SnapPixel : px;
            float radius = view.HasSnap ? view.RingPixels : 8f;
            Color c = view.HasSnap ? view.RingColor : new Color(Beam.r, Beam.g, Beam.b, 0.5f);
            Circle(ring, at, radius, c);
        }

        private void DrawHandRing(LaserView view)
        {
            if (!view.HandRing) { handRing.enabled = false; return; }
            Circle(handRing, view.HandRingPixel, view.HandRingPixels, view.HandRingColor);
        }

        private static void Circle(LineRenderer lr, Vector2 at, float radius, Color c)
        {
            lr.startColor = lr.endColor = c;
            Transform p = VRUI.Panel;
            float scale = p.lossyScale.x;
            Vector3 center = VRUI.PixelToWorld(at) - p.forward * 0.002f; // just in front of the panel
            for (int i = 0; i < lr.positionCount; i++)
            {
                float a = i * Mathf.PI * 2f / lr.positionCount;
                lr.SetPosition(i, center + (p.right * Mathf.Cos(a) + p.up * Mathf.Sin(a)) * radius * scale);
            }
            lr.enabled = true;
        }

        private void Hide()
        {
            if (line != null) line.enabled = false;
            if (ring != null) ring.enabled = false;
            if (handRing != null) handRing.enabled = false;
            Hover(null, false);
        }

        private GameObject Pick(Vector2 pixel, out PointerEventData ped)
        {
            ped = new PointerEventData(EventSystem.current) { position = pixel };
            results.Clear();
            EventSystem.current.RaycastAll(ped, results);
            if (results.Count == 0) return null;
            ped.pointerCurrentRaycast = results[0];
            return results[0].gameObject;
        }

        private void Hover(GameObject target, bool tick)
        {
            if (target == hovered) return;
            var ped = new PointerEventData(EventSystem.current);
            if (hovered != null) ExecuteEvents.ExecuteHierarchy(hovered, ped, ExecuteEvents.pointerExitHandler);
            hovered = target;
            if (hovered != null)
            {
                ExecuteEvents.ExecuteHierarchy(hovered, ped, ExecuteEvents.pointerEnterHandler);
                if (tick) SteamVRInput.Haptic(leftActive, 0.01f, 0.15f);
            }
        }

        private static void Click(GameObject target)
        {
            var ped = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            GameObject down = ExecuteEvents.ExecuteHierarchy(target, ped, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.ExecuteHierarchy(target, ped, ExecuteEvents.pointerUpHandler);
            GameObject clickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(target);
            if (clickHandler != null) ExecuteEvents.Execute(clickHandler, ped, ExecuteEvents.pointerClickHandler);
            ExecuteEvents.ExecuteHierarchy(target, ped, ExecuteEvents.submitHandler);
        }

        private static IEnumerable<Selectable> ActiveButtons() =>
            Selectable.allSelectablesArray.Where(s => s != null && s.isActiveAndEnabled && s.interactable);

        // Test: click a visible button by name through the same raycast as the laser (proves pixel mapping + click).
        private string ClickByName(string name)
        {
            var b = ActiveButtons().FirstOrDefault(s => s.name.IndexOf(name, System.StringComparison.OrdinalIgnoreCase) >= 0);
            if (b == null) return "no active button named " + name;
            var rt = (RectTransform)b.transform;
            Vector2 px = RectTransformUtility.WorldToScreenPoint(VRUI.UiCamera, rt.TransformPoint(rt.rect.center));
            GameObject hit = Pick(px, out _);
            if (hit == null) return $"nothing under {b.name} at {px}";
            Click(hit);
            return $"clicked {hit.name} (button {b.name}) at {px}";
        }

        // ---- Test commands (the null headset has no controllers)
        //   laser <target>            pin the laser on cell:x,y[,grid] / cell:free[,grid] / slot:Gadget0 / item:Id /
        //                             px:x,y / ui:ButtonName
        //   laser press | release     the trigger down (and held) / up
        //   laser tap                 a short press and release (keeps an item on the laser)
        //   laser drag <from> <to>    press on one target, carry, let go on the other
        //   laser off                 back to the controllers
        private string Command(string[] a)
        {
            if (a.Length == 0) return $"laser {(fakePixel.HasValue ? "pinned at " + fakePixel.Value : "on the controllers")}, trigger {(simHeld ? "down" : "up")}";
            switch (a[0])
            {
                case "off": fakePixel = null; simHeld = false; StopScript(); return "laser back on the controllers";
                case "press": simPress = true; simHeld = true; return "trigger down";
                case "release": simHeld = false; return "trigger up";
                case "tap": StopScript(); script = StartCoroutine(Tap()); return "trigger tapped";
                case "drag":
                    if (a.Length < 3) return "laser drag <from> <to>";
                    if (!Resolve(a[1], out _, out string f)) return f;
                    StopScript();
                    script = StartCoroutine(Drag(a[1], a[2]));
                    return $"dragging from {f} to {a[2]}";
            }
            string spec = string.Join(" ", a);
            if (!Resolve(spec, out Vector2 px, out string what)) return what;
            fakePixel = px;
            return $"laser on {what} at {px.x:0},{px.y:0}";
        }

        private bool Resolve(string spec, out Vector2 px, out string what)
        {
            if (spec.StartsWith("ui:"))
            {
                px = default;
                var b = ActiveButtons().FirstOrDefault(s => s.name.IndexOf(spec.Substring(3), System.StringComparison.OrdinalIgnoreCase) >= 0);
                if (b == null) { what = "no active button named " + spec.Substring(3); return false; }
                px = VRUI.PixelRect((RectTransform)b.transform).center;
                what = "button " + b.name;
                return true;
            }
            if (spec.StartsWith("px:"))
            {
                var p = spec.Substring(3).Split(',');
                px = new Vector2(float.Parse(p[0], CultureInfo.InvariantCulture), float.Parse(p[1], CultureInfo.InvariantCulture));
                what = "pixel";
                return true;
            }
            if (InventoryPointer.Instance == null) { px = default; what = "no inventory pointer"; return false; }
            return InventoryPointer.Instance.Resolve(spec, out px, out what);
        }

        private void StopScript()
        {
            if (script != null) StopCoroutine(script);
            script = null;
        }

        private IEnumerator Tap()
        {
            simPress = true; simHeld = true;
            yield return null;
            yield return null;
            simHeld = false;
            script = null;
        }

        // Press on one target, carry over a few frames, wait so the game sees the last place, let go. It lasts more
        // than a tap (0.3 s), so the item is never left on the laser.
        private IEnumerator Drag(string from, string to)
        {
            if (!Resolve(from, out Vector2 a, out string fw)) { Plugin.Log.LogWarning("[laser] drag: " + fw); yield break; }
            fakePixel = a;
            yield return null;
            yield return null;
            simPress = true; simHeld = true;
            float pressed = Time.unscaledTime;
            for (int i = 0; i < 6; i++) yield return null;
            // The end is resolved once the item is held (cell:free looks for room for the held item).
            if (!Resolve(to, out Vector2 b, out string tw)) { Plugin.Log.LogWarning("[laser] drag: " + tw); simHeld = false; yield break; }
            for (int i = 1; i <= 12; i++)
            {
                fakePixel = Vector2.Lerp(a, b, i / 12f);
                yield return null;
            }
            for (int i = 0; i < 4 || Time.unscaledTime - pressed < 0.45f; i++) yield return null;
            simHeld = false;
            Plugin.Log.LogInfo($"[laser] dragged from {fw} to {tw}.");
            script = null;
        }
    }
}
