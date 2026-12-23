using System;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The melee weapons whose mesh is not on a glove's wrist. Only the wakizashi's is; the others are skinned, each to a
    // weapon bone of its own beside the arms, and their meshes cannot be read at runtime. In FreeSwing the hand rig puts
    // that bone in the player's hand (HandRig.PlaceBoneBlade) and the swings are followed on it (BladeHits).
    //
    // Measured on the prefabs' meshes (game 1.1.1; every vertex follows one bone): metres in the bone's own axes at the
    // prefab's scale. Unit is the bone's scale in the prefab: metres / Unit = the bone's local units, whatever the scale
    // the weapon is drawn at. Reach is in real metres: what the flat attack's box covers ahead of the eyes, less 0.3 m
    // for the hand in front of them.
    internal sealed class BoneBlade
    {
        public string Item, Bone;
        public float Unit, Reach;
        public float Radius = 0.2f;     // as the sweep the game sets on the wakizashi and the katana
        public Vector3 Grip, Root, Tip; // where the palm holds it; the line that hits, the hand's side first
        public Vector3 Along;           // out of the thumb side of the fist
        public Vector3 Edge;            // toward the knuckles
        public bool GloveLeft;          // the game holds it with its left glove: that one gives the weapon's scale (HandRig.Bind)

        private static readonly BoneBlade[] All =
        {
            // Its line is the game's own sweep line; this one only if that is gone. The edge is on the outside of the curve.
            new BoneBlade { Item = "Weapon_Melee_Katana", Bone = "KatanaRootBone", Unit = 49.44f, Reach = 3.3f,
                            Grip = Y(0.015f), Root = Y(0.16f), Tip = Y(0.93f), Along = Vector3.up, Edge = Vector3.left },
            // The side prongs in the plane of the swing.
            new BoneBlade { Item = "Weapon_Melee_Sai", Bone = "SaiRootBone", Unit = 60.23f, Reach = 1.95f,
                            Grip = Y(-0.005f), Root = Y(0.047f), Tip = Y(0.301f), Along = Vector3.up, Edge = Vector3.left, GloveLeft = true },
            // The first stick; the chain and the second one hang from it, moved by the game. Round: any side will do.
            new BoneBlade { Item = "Weapon_Melee_Nunchaku", Bone = "NunchakuRootBone", Unit = 93.91f, Reach = 2f,
                            Grip = Vector3.zero, Root = new Vector3(0.049f, 0f, 0f), Tip = new Vector3(-0.244f, 0f, 0f),
                            Along = Vector3.left, Edge = Vector3.up, GloveLeft = true },
            // Held by the middle: both ends hit.
            new BoneBlade { Item = "Weapon_Melee_Bo", Bone = "BoRootBone", Unit = 69.06f, Reach = 3.3f,
                            Grip = Vector3.zero, Root = Y(-0.47f), Tip = Y(0.47f), Along = Vector3.up, Edge = Vector3.left },
            // The head is wide in X: its flat side to the front, as one hits with a shovel.
            new BoneBlade { Item = "Weapon_Melee_SouthBendSlayerShovel", Bone = "StickPivotBone", Unit = 60.23f, Reach = 3f,
                            Grip = Y(-0.25f), Root = Y(-0.15f), Tip = Y(0.554f), Along = Vector3.up, Edge = Vector3.forward },
        };

        private static Vector3 Y(float y) => new Vector3(0f, y, 0f);

        /// <summary>A point of the table in the bone's local units.</summary>
        public Vector3 Local(Vector3 metres) => metres / Unit;

        /// <summary>This item's blade (its name, with or without "(Clone)"), or null.</summary>
        public static BoneBlade Of(string item)
        {
            string name = item.Replace("(Clone)", "").Trim();
            foreach (var b in All) if (b.Item == name) return b;
            return null;
        }

        /// <summary>The bone in the held item, or null (renamed by a game update).</summary>
        public Transform Find(Transform item)
        {
            foreach (var t in item.GetComponentsInChildren<Transform>(true)) if (t.name == Bone) return t;
            return null;
        }

        /// <summary>The renderer is a mesh skinned to this bone.</summary>
        public static bool Moves(Transform bone, Renderer r) => r is SkinnedMeshRenderer s && Array.IndexOf(s.bones, bone) >= 0;
    }
}
