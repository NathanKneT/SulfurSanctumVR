using System.Collections.Generic;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The rosary put away: a bracelet of small gold beads around the weapon wrist, its cross on the thumb side, the side
    // the eyes see when holding a gun (mock-up board 3: the rosary lives on the wrist and unrolls from it). It shows
    // where the weapons are before the rosary is ever opened, and gives the medallions a place to come from and to go
    // back to. It sits just behind the glove's cuff (over the cut sleeve), so it does not cover the gun or the hand.
    // While the rosary is out its beads are the strands, so it hides; it comes back bead by bead, from the cross round
    // the wrist, when the rosary rolls back in.
    //
    // It is on all session long, so it costs little: at rest the beads are one combined mesh in a frame that rides the
    // wrist (one draw, and only that frame is placed each frame); the separate beads only show while they come back.
    internal sealed class RosaryBracelet
    {
        /// <summary>Test hook (rosarybracelet on|off).</summary>
        public static bool Enabled = true;

        private const int Count = 22;          // beads round the wrist (the cross takes the first place)
        private const float BeadScale = 0.75f; // the rosary's bead model (9 mm) made 7 mm
        private const float CrossScale = 0.8f; // the cross model (2.5 cm) made 2 cm
        // The ring for a 9.8 cm hand (the frame is scaled by the hand size setting): a wrist is wider than thick.
        private const float RS = 0.36f * 0.098f, RN = 0.29f * 0.098f;

        // The frame: centred in the wrist, up (Y) toward the thumb side, forward (Z) out of the back of the hand;
        // the ring lies in its YZ plane, so it is the same for either hand.
        private readonly Transform root, cross, singles;
        private readonly GameObject combined;
        private readonly Transform[] beads = new Transform[Count];
        private readonly List<GameObject> parts = new List<GameObject>();
        private float appear = 1f;
        private int layer = -1, crossHand = -1;
        private float unit = -1f;

        public bool Shown { get; private set; }

        /// <summary>The bead and the cross in metres (the Blender models), with their materials.</summary>
        public RosaryBracelet(Mesh bead, Material beadMat, IEnumerable<KeyValuePair<string, Mesh>> crossParts, Material crossMat, Quaternion crossFlip)
        {
            var go = new GameObject("SulfurVR Rosary Bracelet");
            Object.DontDestroyOnLoad(go);
            root = go.transform;

            singles = new GameObject("Beads appearing").transform;
            singles.SetParent(root, false);
            var combine = new CombineInstance[Count - 1];
            for (int k = 1; k < Count; k++)
            {
                float a = k * Mathf.PI * 2f / Count;
                var pos = new Vector3(0f, Mathf.Cos(a) * RS, Mathf.Sin(a) * RN);
                var tangent = new Vector3(0f, -Mathf.Sin(a) * RS, Mathf.Cos(a) * RN).normalized;
                var rot = Quaternion.FromToRotation(Vector3.right, tangent); // the bead's hole along the ring
                var b = Part("Bead", bead, beadMat, singles);
                b.localPosition = pos;
                b.localRotation = rot;
                b.localScale = Vector3.one * BeadScale;
                beads[k] = b;
                combine[k - 1] = new CombineInstance { mesh = bead, transform = Matrix4x4.TRS(pos, rot, Vector3.one * BeadScale) };
            }
            var all = new Mesh { name = "SulfurVR Bracelet Beads" };
            all.CombineMeshes(combine, true, true);
            all.RecalculateBounds();
            all.hideFlags = HideFlags.DontUnloadUnusedAsset;
            combined = Part("Beads", all, beadMat, root).gameObject;

            cross = new GameObject("Cross").transform;
            cross.SetParent(root, false);
            cross.localPosition = new Vector3(0f, RS + 0.02f * 0.098f, 0f);
            var holder = new GameObject("Model").transform;
            holder.SetParent(cross, false);
            holder.localRotation = crossFlip; // the model's front toward the outside of the wrist
            foreach (var kv in crossParts) Part(kv.Key, kv.Value, crossMat, holder);
            Settle();
            go.SetActive(false);
        }

        private Transform Part(string name, Mesh mesh, Material mat, Transform parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            parts.Add(go);
            return go.transform;
        }

        /// <summary>The rosary just rolled back in: the beads come back one after the other.</summary>
        public void RollIn()
        {
            appear = 0f;
            combined.SetActive(false);
            singles.gameObject.SetActive(true);
        }

        // All the beads back: the one combined mesh again.
        private void Settle()
        {
            appear = 1f;
            singles.gameObject.SetActive(false);
            combined.SetActive(true);
            cross.localScale = Vector3.one * CrossScale;
        }

        /// <summary>Each frame: on the weapon wrist when wanted, on the hands' layer.</summary>
        public void Place(bool want, int handLayer, float dt)
        {
            Vector3 palm = Vector3.zero, f = Vector3.forward, n = Vector3.up;
            float len = 0.098f;
            bool show = want && Enabled && HandRig.WeaponPalm(out palm, out f, out n, out len);
            Shown = show;
            if (root.gameObject.activeSelf != show) root.gameObject.SetActive(show);
            if (!show) return; // a ripple under way carries on when it shows again
            if (handLayer != layer && handLayer >= 0)
            {
                layer = handLayer;
                foreach (var p in parts) if (p != null) p.layer = layer;
            }

            // The wrist from the palm (HandRig.WeaponPalm), its thumb side s (index side, up on a held gun).
            bool lh = VRConfig.LeftHanded;
            Vector3 s = (lh ? Vector3.Cross(n, f) : Vector3.Cross(f, n)).normalized;
            Vector3 wrist = palm - f * (0.5f * len) + n * (0.15f * len);
            root.SetPositionAndRotation(wrist - f * (0.07f * len), Quaternion.LookRotation(n, s)); // just behind the cuff
            float u = len / 0.098f; // the hand size setting
            if (!Mathf.Approximately(u, unit)) { unit = u; root.localScale = Vector3.one * u; }
            // The cross flat on the thumb side, its head toward the hand: the frame's X is -f for a right hand, +f
            // for a left one.
            int hand = lh ? 1 : 0;
            if (hand != crossHand)
            {
                crossHand = hand;
                cross.localRotation = Quaternion.LookRotation(Vector3.down, new Vector3(lh ? 1f : -1f, 0f, 0f));
            }

            if (appear >= 1f) return;
            appear = Mathf.MoveTowards(appear, 1f, dt / 0.22f);
            if (appear >= 1f) { Settle(); return; }
            for (int k = 1; k < Count; k++)
            {
                float pop = Mathf.Clamp01((appear * 1.5f - k / (float)Count) * 5f); // from the cross round the wrist
                beads[k].localScale = Vector3.one * (BeadScale * pop);
            }
            cross.localScale = Vector3.one * (CrossScale * Mathf.Clamp01(appear * 4f));
        }
    }
}
