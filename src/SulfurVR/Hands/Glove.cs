using System.Collections.Generic;
using UnityEngine;

namespace SulfurVR.Hands
{
    // One gloved hand of the game's first-person rig: bones UpperArm/ForeArm/Wrist and the fingers (.L or .R), and
    // the "Hand.L"/"Hand.R" mesh. That mesh carries the glove, but also the shirt's yellow sleeve and the coat's black
    // sleeve up to the shoulder; in VR only the glove and its cuff are wanted.
    internal sealed class Glove
    {
        public readonly bool ModelLeft;
        public Transform Wrist, Fore, Upper, Index1, Middle1, Middle2, Little1;
        public readonly Transform[][] Fingers = new Transform[5][]; // thumb, index, middle, ring, little; base first
        public SkinnedMeshRenderer Renderer;
        private bool cut;

        private Glove(bool left) { ModelLeft = left; }

        public bool Complete => Wrist != null && Index1 != null && Middle1 != null && Little1 != null;

        public static Glove Find(Transform root, bool left, SkinnedMeshRenderer renderer)
        {
            string x = left ? ".L" : ".R";
            var g = new Glove(left) { Renderer = renderer };
            var byName = new Dictionary<string, Transform>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.name.EndsWith(x) && !byName.ContainsKey(t.name)) byName[t.name] = t;
            Transform B(string n) => byName.TryGetValue(n + x, out var t) ? t : null;
            g.Wrist = B("Wrist"); g.Fore = B("ForeArm"); g.Upper = B("UpperArm");
            g.Index1 = B("Index.01"); g.Middle1 = B("Middle.01"); g.Middle2 = B("Middle.02"); g.Little1 = B("Little.01");
            g.Fingers[0] = Chain(B("Thumb.01"), B("Thumb.02"), B("Thumb.03"));
            g.Fingers[1] = Chain(B("Index.01"), B("Index.02"), B("Index.03"));
            g.Fingers[2] = Chain(B("Middle.01"), B("Middle.02"), B("Middle.03"));
            g.Fingers[3] = Chain(B("Ring.01"), B("Ring.02"), B("Ring.03"));
            g.Fingers[4] = Chain(B("Little.01"), B("Little.02"), B("Little.03"));
            return g;
        }

        private static Transform[] Chain(params Transform[] t)
        {
            var l = new List<Transform>();
            foreach (var b in t) if (b != null) l.Add(b);
            return l.ToArray();
        }

        /// <summary>
        /// The hand's frame where it is seen: f from the wrist to the middle knuckle, s toward the index, n out of the
        /// back of the hand; L the wrist-to-knuckle length. visualLeft: the hand looks like a left hand (a left glove,
        /// or a right glove under a mirrored root).
        /// </summary>
        public bool Frame(bool visualLeft, out Vector3 f, out Vector3 s, out Vector3 n, out float L)
        {
            f = s = n = Vector3.zero; L = 0f;
            if (!Complete) return false;
            Vector3 w = Wrist.position;
            f = Middle1.position - w;
            L = f.magnitude;
            if (L < 1e-5f) return false;
            f /= L;
            s = (Index1.position - Little1.position).normalized;
            n = (visualLeft ? Vector3.Cross(f, s) : Vector3.Cross(s, f)).normalized;
            s = Vector3.Cross(n, f) * (visualLeft ? 1f : -1f);
            return true;
        }

        /// <summary>
        /// The sleeves out of the glove's mesh: the vertices skinned to the upper arm and forearm collapse into a point
        /// inside the wrist (their bones are swapped for a near-zero-scale bone there); the cuff, shared with the wrist,
        /// tapers in. The real bones are left alone, so the game's animation and the held item are untouched.
        /// </summary>
        // Any bone above the wrist in the rig, or named like an arm part (the dual-pistol guns' gloves are rigged with
        // other names, which left a bare yellow/black arm in the view).
        private bool IsSleeveBone(Transform b)
        {
            if (b == Wrist || b.IsChildOf(Wrist)) return false;
            if (Wrist.IsChildOf(b)) return true;
            string n = b.name;
            if (n.StartsWith("Wrist") || n.StartsWith("Thumb") || n.StartsWith("Index") || n.StartsWith("Middle") || n.StartsWith("Ring") || n.StartsWith("Little")) return false;
            return n.IndexOf("arm", System.StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("shoulder", System.StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("clav", System.StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("elbow", System.StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("sleeve", System.StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("bicep", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }
        public void CutSleeve()
        {
            if (cut || Renderer == null || Wrist == null) return;
            cut = true;
            var pin = new GameObject("SulfurVR sleeve pin").transform;
            pin.SetParent(Wrist, false);
            pin.localPosition = Vector3.zero;
            pin.localRotation = Quaternion.identity;
            pin.localScale = Vector3.one * 1e-5f;
            var bones = Renderer.bones;
            int n = 0;
            for (int i = 0; i < bones.Length; i++)
            {
                var b = bones[i];
                if (b == null) continue;
                if (IsSleeveBone(b))
                {
                    bones[i] = pin;
                    n++;
                }
            }
            Renderer.bones = bones;
            Plugin.Log.LogInfo($"Sleeve cut on {Renderer.name} ({n} arm bone(s) pinned into the wrist).");
        }
    }

    // Finger curls on a glove the mod poses itself (the player's own hands): each finger bends toward the palm by its
    // curl (0 open, 1 fist), from straight, whatever pose the rig was saved in.
    internal sealed class FingerRig
    {
        private readonly Glove g;
        private readonly Vector3[] axis = new Vector3[5];             // bend axis, wrist space
        private readonly Quaternion[][] rest = new Quaternion[5][];  // each phalanx relative to the wrist
        private readonly float[][] restAngle = new float[5][];       // each phalanx's bend from straight
        private static readonly float[][] MaxBend =
        {
            new[] { 25f, 40f, 30f },   // thumb
            new[] { 72f, 95f, 60f }, new[] { 75f, 98f, 62f }, new[] { 75f, 98f, 62f }, new[] { 72f, 95f, 60f }
        };

        public FingerRig(Glove glove, bool visualLeft)
        {
            g = glove;
            if (!g.Frame(visualLeft, out Vector3 f, out _, out Vector3 n, out _)) return;
            Quaternion inv = Quaternion.Inverse(g.Wrist.rotation);
            Vector3 fl = inv * f, palm = inv * -n;
            for (int k = 0; k < 5; k++)
            {
                var chain = g.Fingers[k];
                rest[k] = new Quaternion[chain.Length];
                restAngle[k] = new float[chain.Length];
                if (chain.Length == 0) continue;
                // The direction of each phalanx, wrist space (the last one keeps its parent's local axis).
                var dirs = new Vector3[chain.Length];
                for (int j = 0; j < chain.Length; j++)
                {
                    if (j + 1 < chain.Length) dirs[j] = inv * (chain[j + 1].position - chain[j].position).normalized;
                    else if (j > 0) dirs[j] = inv * (chain[j].rotation * (Quaternion.Inverse(chain[j - 1].rotation) * (g.Wrist.rotation * dirs[j - 1])));
                    else dirs[j] = fl;
                    rest[k][j] = inv * chain[j].rotation;
                }
                Vector3 baseDir = k == 0 ? dirs[0] : fl;
                Vector3 a = Vector3.Cross(baseDir, palm).normalized;
                if (Vector3.Dot(Quaternion.AngleAxis(10f, a) * baseDir, palm) < Vector3.Dot(baseDir, palm)) a = -a;
                axis[k] = a;
                for (int j = 0; j < chain.Length; j++)
                    restAngle[k][j] = k == 0 ? 0f : Vector3.SignedAngle(Vector3.ProjectOnPlane(fl, a), Vector3.ProjectOnPlane(dirs[j], a), a);
            }
        }

        /// <summary>Poses the fingers for the curls (thumb..little), with the wrist where it is now.</summary>
        public void Apply(float[] curls)
        {
            Quaternion w = g.Wrist.rotation;
            for (int k = 0; k < 5; k++)
            {
                var chain = g.Fingers[k];
                if (chain.Length == 0 || rest[k] == null) continue;
                float c = Mathf.Clamp01(curls[k]);
                float target = 0f;
                for (int j = 0; j < chain.Length && j < 3; j++)
                {
                    target += Mathf.Lerp(k == 0 ? 0f : 8f, MaxBend[k][j], c); // a relaxed hand is never flat
                    float delta = target - restAngle[k][j];
                    chain[j].rotation = w * (Quaternion.AngleAxis(delta, axis[k]) * rest[k][j]);
                }
            }
        }
    }
}
