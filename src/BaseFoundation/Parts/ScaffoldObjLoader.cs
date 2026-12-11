using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace BaseFoundation.Parts
{
    /// <summary>
    /// Minimal Wavefront .obj loader for BaseFoundation's modular scaffold pillar meshes.
    /// Normalized to a unit cube [−0.5..0.5] in X/Z and [0..1] in Y so pillars stack seamlessly at any scale.
    /// </summary>
    internal static class ScaffoldObjLoader
    {
        internal struct Piece
        {
            public Vector3[] verts;
            public Vector3[] normals;
            public int[] tris;
        }

        private static bool loaded;
        internal static Piece Top, Middle, Bottom, TopBottom;

        internal static bool EnsureLoaded()
        {
            if (loaded) return Top.verts != null;
            loaded = true;
            string dir = Path.Combine(KSPUtil.ApplicationRootPath, "GameData", "BaseFoundation", "Scaffold");
            Top = Load(Path.Combine(dir, "scaffold_top.obj"));
            Middle = Load(Path.Combine(dir, "scaffold_middle.obj"));
            Bottom = Load(Path.Combine(dir, "scaffold_bottom.obj"));
            TopBottom = Load(Path.Combine(dir, "scaffold_top_bottom.obj"));
            bool ok = Top.verts != null && Middle.verts != null && Bottom.verts != null && TopBottom.verts != null;
            Debug.Log("[BaseFoundation] scaffold OBJs loaded: " + ok);
            return ok;
        }

        private static Piece Load(string path)
        {
            if (!File.Exists(path)) return default;
            var rawV = new List<Vector3>();
            var rawN = new List<Vector3>();
            var outV = new List<Vector3>();
            var outN = new List<Vector3>();
            var tris = new List<int>();
            var ci = CultureInfo.InvariantCulture;

            foreach (var rawLine in File.ReadLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length < 3 || line[0] == '#') continue;
                if (line.StartsWith("v "))
                {
                    var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 4)
                        rawV.Add(new Vector3(float.Parse(p[1], ci), float.Parse(p[2], ci), float.Parse(p[3], ci)));
                }
                else if (line.StartsWith("vn "))
                {
                    var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 4)
                        rawN.Add(new Vector3(float.Parse(p[1], ci), float.Parse(p[2], ci), float.Parse(p[3], ci)));
                }
                else if (line.StartsWith("f "))
                {
                    var p = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 4) continue;
                    int first = AddVert(p[1], rawV, rawN, outV, outN);
                    int prev = AddVert(p[2], rawV, rawN, outV, outN);
                    for (int i = 3; i < p.Length; i++)
                    {
                        int cur = AddVert(p[i], rawV, rawN, outV, outN);
                        tris.Add(first); tris.Add(prev); tris.Add(cur);
                        prev = cur;
                    }
                }
            }

            if (outV.Count == 0) return default;

            // Normalize bounding box to X,Z in [-0.5, 0.5] and Y in [0, 1].
            Vector3 lo = outV[0], hi = outV[0];
            for (int i = 1; i < outV.Count; i++) { lo = Vector3.Min(lo, outV[i]); hi = Vector3.Max(hi, outV[i]); }
            Vector3 size = hi - lo;
            float sx = size.x > 1e-5f ? 1f / size.x : 1f;
            float sy = size.y > 1e-5f ? 1f / size.y : 1f;
            float sz = size.z > 1e-5f ? 1f / size.z : 1f;
            float cx = (lo.x + hi.x) * 0.5f, cz = (lo.z + hi.z) * 0.5f;
            for (int i = 0; i < outV.Count; i++)
            {
                var v = outV[i];
                outV[i] = new Vector3((v.x - cx) * sx, (v.y - lo.y) * sy, (v.z - cz) * sz);
            }

            return new Piece { verts = outV.ToArray(), normals = outN.ToArray(), tris = tris.ToArray() };
        }

        private static int AddVert(string token, List<Vector3> rawV, List<Vector3> rawN, List<Vector3> outV, List<Vector3> outN)
        {
            var idx = token.Split('/');
            int vi = int.Parse(idx[0], CultureInfo.InvariantCulture);
            vi = vi < 0 ? rawV.Count + vi : vi - 1;
            Vector3 v = (vi >= 0 && vi < rawV.Count) ? rawV[vi] : Vector3.zero;
            Vector3 n = Vector3.up;
            if (idx.Length >= 3 && idx[2].Length > 0)
            {
                int ni = int.Parse(idx[2], CultureInfo.InvariantCulture);
                ni = ni < 0 ? rawN.Count + ni : ni - 1;
                if (ni >= 0 && ni < rawN.Count) n = rawN[ni];
            }
            int res = outV.Count;
            outV.Add(v);
            outN.Add(n);
            return res;
        }
    }
}
