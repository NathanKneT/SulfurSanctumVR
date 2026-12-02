using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The player's own two gloved hands, always there: the game only has hands as part of each held item, so with
    // nothing held (or one hand free) there would be no hand at all. They are a copy of the game's own glove meshes
    // and rig (from a loaded item that has both gloves), sleeves cut, at human size, posed by the mod: the wrist on the
    // controller, the fingers from the controller's finger tracking.
    internal sealed class OwnHands
    {
        public Glove Left, Right;
        private FingerRig leftFingers, rightFingers;
        private Transform rig;
        public float Length; // wrist to middle knuckle, world

        public static OwnHands TryBuild(float targetLength)
        {
            // An item asset (not an instance in a scene) with both gloves.
            var gloves = Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>()
                .Where(r => r != null && r.sharedMesh != null && (r.name == "Hand.L" || r.name == "Hand.R"))
                .GroupBy(r => r.transform.root)
                .Where(g => g.Any(r => r.name == "Hand.L") && g.Any(r => r.name == "Hand.R"))
                .OrderBy(g => g.Key.gameObject.scene.IsValid() ? 1 : 0)
                .FirstOrDefault();
            if (gloves == null) return null;
            var srcL = gloves.First(r => r.name == "Hand.L");
            var srcR = gloves.First(r => r.name == "Hand.R");
            Transform top = RigTop(srcR);
            if (top == null || RigTop(srcL) != top) return null;

            var h = new OwnHands();
            h.rig = Object.Instantiate(top.gameObject).transform;
            h.rig.name = "SulfurVR Hands";
            Object.DontDestroyOnLoad(h.rig.gameObject);
            foreach (var c in h.rig.GetComponentsInChildren<Component>(true))
                if (!(c is Transform)) Object.Destroy(c);
            h.rig.position = new Vector3(0f, -9000f, 0f);
            h.rig.rotation = Quaternion.identity;
            h.Left = Glove.Find(h.rig, true, Copy(srcL, top, h.rig));
            h.Right = Glove.Find(h.rig, false, Copy(srcR, top, h.rig));
            if (!h.Left.Complete || !h.Right.Complete) { Object.Destroy(h.rig.gameObject); return null; }
            h.Left.CutSleeve();
            h.Right.CutSleeve();

            // Human size.
            h.Left.Frame(true, out _, out _, out _, out float L);
            h.rig.localScale *= targetLength / Mathf.Max(L, 1e-4f);
            h.Length = targetLength;
            h.leftFingers = new FingerRig(h.Left, true);
            h.rightFingers = new FingerRig(h.Right, false);
            Plugin.Log.LogInfo($"Own hands built from {gloves.Key.name} (glove {L:0.000} m wrist to knuckles, scaled to {targetLength:0.000}).");
            return h;
        }

        private static Transform RigTop(SkinnedMeshRenderer r)
        {
            Transform b = r.rootBone != null ? r.rootBone : r.bones.FirstOrDefault(x => x != null);
            if (b == null) return null;
            Transform root = r.transform.root;
            while (b.parent != null && b.parent != root) b = b.parent;
            return b;
        }

        private static SkinnedMeshRenderer Copy(SkinnedMeshRenderer src, Transform srcTop, Transform dstTop)
        {
            var go = new GameObject(src.name);
            go.transform.SetParent(dstTop, false);
            var r = go.AddComponent<SkinnedMeshRenderer>();
            r.sharedMesh = src.sharedMesh;
            r.sharedMaterials = src.sharedMaterials;
            r.bones = src.bones.Select(b => Map(b, srcTop, dstTop)).ToArray();
            r.rootBone = Map(src.rootBone, srcTop, dstTop);
            r.updateWhenOffscreen = true;
            r.quality = src.quality;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            go.layer = src.gameObject.layer;
            return r;
        }

        private static Transform Map(Transform b, Transform srcTop, Transform dstTop)
        {
            if (b == null) return null;
            if (b == srcTop) return dstTop;
            var path = new List<string>();
            for (Transform t = b; t != null && t != srcTop; t = t.parent) path.Insert(0, t.name);
            return dstTop.Find(string.Join("/", path));
        }

        public void SetLayer(int layer)
        {
            if (Left.Renderer.gameObject.layer == layer) return;
            Left.Renderer.gameObject.layer = layer;
            Right.Renderer.gameObject.layer = layer;
        }

        public void Show(bool left, bool right)
        {
            if (Left.Renderer.enabled != left) Left.Renderer.enabled = left;
            if (Right.Renderer.enabled != right) Right.Renderer.enabled = right;
        }

        /// <summary>Moves the whole rig near the hands before they are placed (the wrists are then set in world space).
        /// It used to stay parked 9 km under the level with only the wrists brought to the hands: the glove is skinned
        /// relative to the rig, so its vertices were computed 9 km away, at about a millimetre of float precision, and the
        /// free hand shimmered all the time while the held item's glove (skinned next to it) was steady (fifth headset
        /// test).</summary>
        public void Near(Vector3 p)
        {
            if ((rig.position - p).sqrMagnitude > 0.01f) rig.position = p;
        }

        /// <summary>The wrist at a pose (its frame: f to the knuckles, n out of the back of the hand), then the fingers.</summary>
        public void Place(bool left, Vector3 wrist, Vector3 f, Vector3 n, float[] curls)
        {
            Glove g = left ? Left : Right;
            FingerRig fingers = left ? leftFingers : rightFingers;
            // The glove's frame in its wrist's own space is fixed: turn the wrist so that frame matches.
            if (!g.Frame(left, out Vector3 gf, out _, out Vector3 gn, out _)) return;
            Quaternion inv = Quaternion.Inverse(g.Wrist.rotation);
            Quaternion local = Quaternion.LookRotation(inv * gn, inv * gf);
            g.Wrist.SetPositionAndRotation(wrist, Quaternion.LookRotation(n, f) * Quaternion.Inverse(local));
            fingers.Apply(curls);
        }
    }
}
