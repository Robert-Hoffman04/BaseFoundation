using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BaseFoundation.Parts
{
    /// <summary>
    /// Automatically extends modular truss scaffolding pillars from the underside sockets of a
    /// foundation platform down into the planet terrain (layer 15), live in the in-flight editor
    /// and in flight. Includes PAW toggles to enable/disable or tune pillar width and max depth.
    /// </summary>
    public class ModuleFoundationScaffold : PartModule
    {
        /// <summary>Semicolon-separated local socket coords "x,y,z; x,y,z; ..." configured in the part .cfg.</summary>
        [KSPField]
        public string pillarPositions = "";

        [KSPField(isPersistant = true, guiActive = true, guiActiveEditor = true, guiName = "Under-Scaffolding")]
        [UI_Toggle(disabledText = "Off", enabledText = "Auto")]
        public bool autoScaffold = true;

        [KSPField(isPersistant = true, guiActive = true, guiActiveEditor = true, guiName = "Pillar Width", guiUnits = "m")]
        [UI_FloatRange(minValue = 1.0f, maxValue = 4.0f, stepIncrement = 0.5f)]
        public float pillarWidth = 2.0f;

        [KSPField(isPersistant = true, guiActive = true, guiActiveEditor = true, guiName = "Max Pillar Depth", guiUnits = "m")]
        [UI_FloatRange(minValue = 5f, maxValue = 80f, stepIncrement = 5f)]
        public float maxDepth = 40f;

        public int BuiltPillarCount { get; private set; }
        public int BuiltCellCount { get; private set; }

        private Vector3[] sockets;
        private GameObject meshGo;
        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;
        private static Material sharedMat;

        private Vector3 lastPos;
        private Quaternion lastRot;
        private bool lastAuto;
        private float lastWidth, lastMaxDepth;
        private float nextCheck;

        public override void OnStart(StartState state)
        {
            ParseSockets();
            EnsureMeshObject();
            Rebuild();
        }

        private void OnDestroy()
        {
            if (meshFilter != null && meshFilter.sharedMesh != null)
                Destroy(meshFilter.sharedMesh);
            if (meshGo != null) Destroy(meshGo);
        }

        private void LateUpdate()
        {
            if (sockets == null || sockets.Length == 0) return;
            bool settingsChanged = autoScaffold != lastAuto || Math.Abs(pillarWidth - lastWidth) > 0.01f || Math.Abs(maxDepth - lastMaxDepth) > 0.1f;
            bool moved = (transform.position - lastPos).sqrMagnitude > 0.0025f || Quaternion.Angle(transform.rotation, lastRot) > 0.25f;
            if (!settingsChanged && (!moved || Time.realtimeSinceStartup < nextCheck)) return;
            nextCheck = Time.realtimeSinceStartup + 0.1f;
            Rebuild();
        }

        private void ParseSockets()
        {
            var list = new List<Vector3>();
            if (!string.IsNullOrEmpty(pillarPositions))
            {
                var ci = CultureInfo.InvariantCulture;
                foreach (var entry in pillarPositions.Split(';'))
                {
                    var p = entry.Trim().Split(',');
                    if (p.Length == 3
                        && float.TryParse(p[0].Trim(), NumberStyles.Float, ci, out float x)
                        && float.TryParse(p[1].Trim(), NumberStyles.Float, ci, out float y)
                        && float.TryParse(p[2].Trim(), NumberStyles.Float, ci, out float z))
                    {
                        list.Add(new Vector3(x, y, z));
                    }
                }
            }
            sockets = list.ToArray();
        }

        private void EnsureMeshObject()
        {
            if (meshGo != null) return;
            meshGo = new GameObject("BF_ScaffoldMesh");
            meshGo.transform.SetParent(transform, false);
            meshFilter = meshGo.AddComponent<MeshFilter>();
            meshRenderer = meshGo.AddComponent<MeshRenderer>();
            if (sharedMat == null)
            {
                var shader = Shader.Find("KSP/Diffuse") ?? Shader.Find("Standard");
                sharedMat = new Material(shader) { color = new Color(0.62f, 0.65f, 0.68f, 1f) };
            }
            meshRenderer.sharedMaterial = sharedMat;
        }

        public void Rebuild()
        {
            lastPos = transform.position;
            lastRot = transform.rotation;
            lastAuto = autoScaffold;
            lastWidth = pillarWidth;
            lastMaxDepth = maxDepth;
            BuiltPillarCount = 0;
            BuiltCellCount = 0;

            EnsureMeshObject();
            if (!autoScaffold || sockets == null || sockets.Length == 0 || !ScaffoldObjLoader.EnsureLoaded())
            {
                if (meshRenderer != null) meshRenderer.enabled = false;
                return;
            }

            // Determine world "down" direction: toward body center in Flight (including hosted in-flight editor), else -part.up.
            CelestialBody body = vessel != null ? vessel.mainBody : FlightGlobals.currentMainBody;
            bool hasTerrain = HighLogic.LoadedSceneIsFlight && body != null;

            var verts = new List<Vector3>(1024);
            var norms = new List<Vector3>(1024);
            var tris = new List<int>(2048);

            float cellH = Mathf.Max(1.0f, pillarWidth);

            foreach (var localSock in sockets)
            {
                Vector3 sockWorld = transform.TransformPoint(localSock);
                Vector3 downWorld = hasTerrain ? (body.position - (Vector3d)sockWorld).normalized : -transform.up;

                float depth = 0f;
                if (hasTerrain)
                {
                    // Start ray slightly above socket in case socket is just below a slope; raycast down to PQS terrain (layer 15).
                    if (Physics.Raycast(sockWorld - downWorld * 0.5f, downWorld, out RaycastHit hit, maxDepth + 0.5f, 1 << 15))
                        depth = Mathf.Max(0f, hit.distance - 0.5f) + 0.6f; // embed 0.6 m into terrain so footpads sit firmly
                }
                else
                {
                    // In stock VAB/SPH preview: show a neat 2-cell preview stub underneath.
                    depth = cellH * 2f;
                }

                if (depth < 0.25f) continue;

                int cells = Mathf.Clamp(Mathf.CeilToInt(depth / cellH), 1, 40);
                float actualCellH = depth / cells;
                BuiltPillarCount++;
                BuiltCellCount += cells;

                // Orient pillar along local down in part-local space.
                Vector3 downLocal = transform.InverseTransformDirection(downWorld).normalized;
                Vector3 upLocal = -downLocal;
                Vector3 fwdLocal = Vector3.ProjectOnPlane(Vector3.forward, upLocal);
                if (fwdLocal.sqrMagnitude < 1e-4f) fwdLocal = Vector3.ProjectOnPlane(Vector3.right, upLocal);
                Quaternion cellRot = Quaternion.LookRotation(fwdLocal.normalized, upLocal);

                for (int c = 0; c < cells; c++)
                {
                    ScaffoldObjLoader.Piece piece = cells == 1
                        ? ScaffoldObjLoader.TopBottom
                        : (c == 0 ? ScaffoldObjLoader.Top : (c == cells - 1 ? ScaffoldObjLoader.Bottom : ScaffoldObjLoader.Middle));

                    // c = 0 is immediately below the socket; bottom of cell c is at localSock + downLocal * ((c + 1) * actualCellH).
                    Vector3 cellOrigin = localSock + downLocal * ((c + 1) * actualCellH);
                    Vector3 scale = new Vector3(pillarWidth, actualCellH, pillarWidth);
                    AppendPiece(piece, cellOrigin, cellRot, scale, verts, norms, tris);
                }
            }

            if (verts.Count == 0)
            {
                meshRenderer.enabled = false;
                return;
            }

            Mesh mesh = meshFilter.sharedMesh;
            if (mesh == null) { mesh = new Mesh { name = "BF_ScaffoldCombined" }; meshFilter.sharedMesh = mesh; }
            else mesh.Clear();

            if (verts.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(verts);
            mesh.SetNormals(norms);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            meshRenderer.enabled = true;
        }

        private static void AppendPiece(ScaffoldObjLoader.Piece p, Vector3 origin, Quaternion rot, Vector3 scale,
            List<Vector3> verts, List<Vector3> norms, List<int> tris)
        {
            int baseIdx = verts.Count;
            for (int i = 0; i < p.verts.Length; i++)
            {
                Vector3 v = p.verts[i];
                v.x *= scale.x; v.y *= scale.y; v.z *= scale.z;
                verts.Add(origin + rot * v);
                norms.Add((rot * p.normals[i]).normalized);
            }
            for (int i = 0; i < p.tris.Length; i++)
                tris.Add(baseIdx + p.tris[i]);
        }
    }
}
