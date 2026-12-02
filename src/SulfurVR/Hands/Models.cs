using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SulfurVR.Hands
{
    // The mod's own low-poly props (the amulet, the rosary's medallions and beads, the bracer), made in Blender by the
    // scripts in tools/blender (previews in docs/captures/modeles). Each model is an OBJ file in models/ next to the
    // mod, one named object per part, coloured by one shared palette texture (palette.png: an 8 x 8 grid of flat
    // colours, every face's UVs on one colour). They are drawn with a copy of the game's own material (the glove's), the
    // palette as its albedo, so the game's lighting and shading apply. No Unity editor, no asset bundle.
    // Blender's front (-Y) becomes Unity's -Z (toward the viewer); the OBJ's right-handed X is mirrored.
    internal static class Models
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly Dictionary<string, Dictionary<string, Mesh>> cache = new Dictionary<string, Dictionary<string, Mesh>>();
        private static Texture2D palette;
        private static bool paletteTried;
        private static string json;

        public static string Dir => Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? ".", "models");

        /// <summary>A model's parts by name, or null when the file is not there (the mod then draws its own shapes).</summary>
        public static Dictionary<string, Mesh> Load(string name)
        {
            if (cache.TryGetValue(name, out var parts)) return parts;
            parts = null;
            string path = Path.Combine(Dir, name + ".obj");
            try
            {
                if (File.Exists(path))
                {
                    parts = ParseObj(File.ReadAllLines(path), name);
                    int tris = 0;
                    foreach (var m in parts.Values) tris += m.triangles.Length / 3;
                    Plugin.Log.LogInfo($"Model {name}: {parts.Count} parts ({string.Join(", ", parts.Keys)}), {tris} triangles.");
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Model {name} could not be read: {e.Message}"); parts = null; }
            cache[name] = parts;
            return parts;
        }

        /// <summary>The shared palette, point-filtered (flat colours).</summary>
        public static Texture2D Palette()
        {
            if (palette != null || paletteTried) return palette;
            paletteTried = true;
            string path = Path.Combine(Dir, "palette.png");
            if (!File.Exists(path)) return null;
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false) { name = "SulfurVR palette", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            if (!ImageConversion.LoadImage(t, File.ReadAllBytes(path), false)) { Plugin.Log.LogWarning("palette.png could not be read."); return null; }
            t.filterMode = FilterMode.Point;
            t.hideFlags = HideFlags.DontUnloadUnusedAsset;
            palette = t;
            return palette;
        }

        /// <summary>A named point of a model from models.json (e.g. the amulet's "ChainLeft"), in Unity's frame.</summary>
        public static bool Point(string model, string name, out Vector3 p)
        {
            p = Vector3.zero;
            if (json == null)
            {
                string path = Path.Combine(Dir, "models.json");
                json = File.Exists(path) ? File.ReadAllText(path) : "";
            }
            int at = json.IndexOf("\"" + model + "\"", System.StringComparison.Ordinal);
            if (at < 0) return false;
            var m = new Regex("\"" + Regex.Escape(name) + "\"\\s*:\\s*\\[\\s*([-0-9.eE+]+)\\s*,\\s*([-0-9.eE+]+)\\s*,\\s*([-0-9.eE+]+)\\s*\\]").Match(json, at);
            if (!m.Success) return false;
            p = new Vector3(-float.Parse(m.Groups[1].Value, Inv), float.Parse(m.Groups[2].Value, Inv), float.Parse(m.Groups[3].Value, Inv));
            return true;
        }

        private static Dictionary<string, Mesh> ParseObj(string[] lines, string model)
        {
            var pos = new List<Vector3>(); var uv = new List<Vector2>(); var nrm = new List<Vector3>();
            var parts = new Dictionary<string, Mesh>();
            string current = model;
            var verts = new List<Vector3>(); var uvs = new List<Vector2>(); var norms = new List<Vector3>(); var tris = new List<int>();
            var index = new Dictionary<(int, int, int), int>();

            void Flush()
            {
                if (tris.Count == 0) return;
                var mesh = new Mesh { name = "SulfurVR " + model + " " + current };
                if (verts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                mesh.SetVertices(verts); mesh.SetUVs(0, uvs); mesh.SetNormals(norms); mesh.SetTriangles(tris, 0);
                mesh.RecalculateBounds();
                mesh.hideFlags = HideFlags.DontUnloadUnusedAsset;
                parts[current] = mesh;
                verts = new List<Vector3>(); uvs = new List<Vector2>(); norms = new List<Vector3>(); tris = new List<int>();
                index.Clear();
            }

            int Vertex(string token)
            {
                string[] k = token.Split('/');
                int vi = int.Parse(k[0], Inv);
                int ti = k.Length > 1 && k[1].Length > 0 ? int.Parse(k[1], Inv) : 0;
                int ni = k.Length > 2 && k[2].Length > 0 ? int.Parse(k[2], Inv) : 0;
                if (vi < 0) vi = pos.Count + 1 + vi;
                if (ti < 0) ti = uv.Count + 1 + ti;
                if (ni < 0) ni = nrm.Count + 1 + ni;
                var key = (vi, ti, ni);
                if (index.TryGetValue(key, out int i)) return i;
                i = verts.Count;
                Vector3 p = pos[vi - 1];
                verts.Add(new Vector3(-p.x, p.y, p.z));
                uvs.Add(ti > 0 ? uv[ti - 1] : Vector2.zero);
                Vector3 n = ni > 0 ? nrm[ni - 1] : Vector3.up;
                norms.Add(new Vector3(-n.x, n.y, n.z));
                index[key] = i;
                return i;
            }

            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length < 2 || line[0] == '#') continue;
                string[] t = line.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries);
                switch (t[0])
                {
                    case "o":
                    case "g":
                        Flush();
                        current = t.Length > 1 ? t[1] : model;
                        break;
                    case "v": pos.Add(new Vector3(F(t[1]), F(t[2]), F(t[3]))); break;
                    case "vt": uv.Add(new Vector2(F(t[1]), F(t[2]))); break;
                    case "vn": nrm.Add(new Vector3(F(t[1]), F(t[2]), F(t[3]))); break;
                    case "f":
                        int a = Vertex(t[1]);
                        for (int j = 2; j + 1 < t.Length; j++)
                        {
                            int b = Vertex(t[j]), c = Vertex(t[j + 1]);
                            tris.Add(a); tris.Add(c); tris.Add(b); // the mirrored X turns the winding over
                        }
                        break;
                }
            }
            Flush();
            return parts;
        }

        private static float F(string s) => float.Parse(s, Inv);
    }
}
