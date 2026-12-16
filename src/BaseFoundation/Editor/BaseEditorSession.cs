using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BaseFoundation.Anchoring;
using HarmonyLib;
using KSP.UI;
using KSP.UI.Screens;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Minimal surface-site adapter so KSPShipyard's proven in-flight EditorHost / EditorHostPatches
    /// work verbatim in BaseFoundation without needing a shipyard port part.
    /// </summary>
    public class ModuleShipyardPort
    {
        public Vessel vessel;
        public Part part;
        public bool DesignInSPH => true;
        public bool buildSideways => false;
        public string dockingNodeId => "";

        private Vector3 origin;
        private Quaternion rotation;

        public ModuleShipyardPort(Vessel v, Part anchor = null)
        {
            vessel = v;
            part = anchor != null ? anchor : (v != null ? v.rootPart : null);
            if (v != null && v.mainBody != null)
            {
                var body = v.mainBody;
                Vector3d wp = part != null ? (Vector3d)part.transform.position : v.GetWorldPos3D();
                double lat = body.GetLatitude(wp), lon = body.GetLongitude(wp);
                double ground = body.TerrainAltitude(lat, lon, true);
                origin = body.GetWorldSurfacePosition(lat, lon, ground);
                rotation = Anchor.SurfaceFrame(body, origin);
            }
            else
            {
                origin = Vector3.zero;
                rotation = Quaternion.identity;
            }
        }

        /// <summary>A frame at an exact world pose (editing an existing base: its anchored root's pose).</summary>
        public ModuleShipyardPort(Vessel v, Part anchor, Vector3 pos, Quaternion rot)
        {
            vessel = v;
            part = anchor;
            origin = pos;
            rotation = rot;
        }

        public void GetFrame(out Vector3 pos, out Quaternion rot) { pos = origin; rot = rotation; }
        public void GetDesignFrame(out Vector3 pos, out Quaternion rot) { pos = origin; rot = rotation; }
        public bool TryBuildArea(out Vector3 lo, out Vector3 hi) { lo = new Vector3(-20, 0, -20); hi = new Vector3(20, 20, 20); return true; }
    }

    /// <summary>No-op cover (BaseFoundation opens directly into the live world).</summary>
    internal static class LoadingCover
    {
        public static void Show(string why) { }
        public static void HideWhenSettled() { }
        public static void HideNow() { }
    }

    /// <summary>
    /// BaseFoundation's session behaviour attached by EditorHost when the in-flight SPH editor opens.
    /// Handles:
    /// - Invisible PlanetRoot proxy craft (so separate buildings surface-attach to the planet as one craft)
    /// - Stripped UI (hide Parts/Crew/Actions/Cargo/Switch tabs, CostWidget, CoM/CoT/CoL, StageManagerEditor)
    /// - BaseParts.cfg ("basefoundation" tag) part filter
    /// - Unbounded SPHCamera + arrow-key terrain-plane panning relative to camera facing
    /// - LateUpdate ghost terrain snapping preserving WASDQE attRotation + left-click surface-attach to PlanetRoot
    /// - Launch -> BaseSpawner.SpawnAnchored
    /// </summary>
    public class DesignSession : MonoBehaviour
    {
        public static DesignSession Instance { get; private set; }
        public static Part PlanetRoot { get; private set; }
        public static Func<AvailablePart, bool> PartFilter { get; set; }

        public ModuleShipyardPort Port { get; private set; }
        internal DummyVolume Volume => null;
        public void SwitchStyle() { }
        public bool TryAreaBounds(out Vector3 lo, out Vector3 hi) { lo = new Vector3(-20, 0, -20); hi = new Vector3(20, 20, 20); return true; }
        public void RefreshAfterSwitch() { }
        public void BeforeClose()
        {
            if (EditorPartList.Instance != null && activePartFilter != null)
            {
                EditorPartList.Instance.ExcludeFilters.RemoveFilter(activePartFilter);
                activePartFilter = null;
            }
            PlanetRoot = null;
        }

        private static EditorPartListFilter<AvailablePart> activePartFilter;
        private static readonly AccessTools.FieldRef<SPHCamera, Vector3> sphOffset =
            AccessTools.FieldRefAccess<SPHCamera, Vector3>("offset");
        private static readonly AccessTools.FieldRef<SPHCamera, Vector3> sphEndPos =
            AccessTools.FieldRefAccess<SPHCamera, Vector3>("endPos");
        private static readonly AccessTools.FieldRef<SPHCamera, GameObject> sphPivot =
            AccessTools.FieldRefAccess<SPHCamera, GameObject>("pivot");
        private static readonly FieldInfo elSelectedPart = AccessTools.Field(typeof(EditorLogic), "selectedPart");
        private static readonly FieldInfo elFsm = AccessTools.Field(typeof(EditorLogic), "fsm");
        private static readonly FieldInfo elAttachment = AccessTools.Field(typeof(EditorLogic), "attachment");
        private static readonly MethodInfo elCenterDragPlane = AccessTools.Method(typeof(EditorLogic), "CenterDragPlane", new[] { typeof(Vector3) });
        private static readonly Type attType = AccessTools.TypeByName("Attachment");
        private static readonly FieldInfo attPotentialParent = attType != null ? AccessTools.Field(attType, "potentialParent") : null;
        private static readonly FieldInfo attPossible = attType != null ? AccessTools.Field(attType, "possible") : null;

        private static bool StockHasPartSnap(EditorLogic el, Part sel)
        {
            if (sel != null && sel.potentialParent != null && sel.potentialParent != PlanetRoot) return true;
            if (el != null && elAttachment != null)
            {
                object att = elAttachment.GetValue(el);
                if (att != null)
                {
                    var pp = attPotentialParent?.GetValue(att) as Part;
                    if (pp != null && pp != PlanetRoot) return true;
                    if (attPossible != null && (bool)attPossible.GetValue(att)) return true;
                }
            }
            return false;
        }

        private bool hasTerrainSnap;
        private Vector3 terrainSnapPos;
        private Quaternion terrainSnapRot;
        private bool hasEdgeSnap;
        private Part edgeSnapTarget;
        private AttachNode edgeSnapTargetNode, edgeSnapSelNode;
        private Vector3 edgeSnapPos;
        private Quaternion edgeSnapRot;
        private Vector3 rightDownPos;
        private bool rightDown;

        public void Init(ModuleShipyardPort port)
        {
            Instance = this;
            Port = port;
            HidePlanetRoot();
            UnbindSphCamera();
            CustomizeUi();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        /// <summary>Opens the BaseFoundation in-flight SPH editor at the active vessel's surface position.</summary>
        public static bool Open()
        {
            if (EditorHost.Hosting) return false;
            if (!HighLogic.LoadedSceneIsFlight || FlightGlobals.ActiveVessel == null) return false;
            LimitBody = null;
            return EditorHost.Open(new ModuleShipyardPort(FlightGlobals.ActiveVessel));
        }

        /// <summary>
        /// Opens the editor centred on <paramref name="anchor"/>'s ground position. Parts may only be launched within
        /// <paramref name="radius"/> metres (horizontal) of that point; radius &lt;= 0 means unlimited.
        /// </summary>
        public static bool Open(Part anchor, double radius)
        {
            if (EditorHost.Hosting) return false;
            if (!HighLogic.LoadedSceneIsFlight || anchor == null || anchor.vessel == null) return false;
            var body = anchor.vessel.mainBody;
            Vector3d wp = anchor.transform.position;
            LimitBody = radius > 0 ? body : null;
            LimitLat = body.GetLatitude(wp);
            LimitLon = body.GetLongitude(wp);
            LimitRadius = radius;
            if (EditorHost.Open(new ModuleShipyardPort(anchor.vessel, anchor))) return true;
            LimitBody = null;
            return false;
        }

        public static void Toggle()
        {
            if (EditorHost.Hosting) EditorHost.Close("toggle");
            else Open();
        }

        // Placement limit for the current session (set by Open(Part, double); cleared by the parameterless Open).
        private static CelestialBody LimitBody;
        private static double LimitLat, LimitLon, LimitRadius;

        /// <summary>Largest horizontal distance (m) from the limit centre over all placed design parts, or 0.</summary>
        private static double FarthestPart(ShipConstruct ship)
        {
            if (LimitBody == null) return 0;
            Vector3d c = LimitBody.GetWorldSurfacePosition(LimitLat, LimitLon, LimitBody.TerrainAltitude(LimitLat, LimitLon, true));
            Vector3d up = (c - LimitBody.position).normalized;
            double worst = 0;
            foreach (var p in ship.Parts)
            {
                if (p == null || p == PlanetRoot) continue;
                Vector3d d = (Vector3d)p.transform.position - c; // editor parts live in world space (see LaunchAnchored)
                d -= up * Vector3d.Dot(d, up);
                worst = Math.Max(worst, d.magnitude);
            }
            return worst;
        }

        public static string WriteStartCraft(ModuleShipyardPort port, ConfigNode existing)
        {
            string path = Path.Combine(Path.GetTempPath(), "BaseFoundation_PlanetRoot.craft");
            if (existing != null)
            {
                // Editing a base (KSPShipyard's reopen path): the design, proxy root first, is the start craft.
                existing.CreateCopy().Save(path);
                return path;
            }
            string craft =
                "ship = Planetary Base\n" +
                "version = 1.12.5\n" +
                "description = \n" +
                "type = SPH\n" +
                "size = 1,1,1\n" +
                "PART\n{\n" +
                "\tpart = strutOcto_4294000001\n" +
                "\tpartName = Part\n" +
                "\tpos = 0,0,0\n" +
                "\tattPos = 0,0,0\n" +
                "\tattPos0 = 0,0,0\n" +
                "\trot = 0,0,0,1\n" +
                "\tattRot = 0,0,0,1\n" +
                "\tattRot0 = 0,0,0,1\n" +
                "\tmir = 1,1,1\n" +
                "\tsymMethod = Mirror\n" +
                "\tistg = -1\n" +
                "\tresPri = 0\n" +
                "\tdst = 0\n" +
                "\tsqor = -1\n" +
                "\tsepI = -1\n" +
                "\tsidx = 0\n" +
                "\tattm = 0\n" +
                "\tsameVesselCollision = False\n" +
                "\tmodCost = 0\n" +
                "\tmodMass = 0\n" +
                "\tmodSize = 0,0,0\n" +
                "}\n";
            File.WriteAllText(path, craft);
            return path;
        }

        private static void HidePlanetRoot()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.ship == null || el.ship.Parts.Count == 0) return;
            Part root = el.ship.Parts[0];
            root.name = "BaseFoundation_PlanetRoot";
            if (EditorHost.Frame != null)
                root.transform.SetPositionAndRotation(EditorHost.Frame.position, EditorHost.Frame.rotation);
            // Only the root's own meshes: an edited base's parts are the root's transform children in the editor.
            foreach (var r in root.GetComponentsInChildren<Renderer>(true)) if (r.GetComponentInParent<Part>() == root) r.enabled = false;
            foreach (var c in root.GetComponentsInChildren<Collider>(true)) if (c.GetComponentInParent<Part>() == root) c.enabled = false;
            PlanetRoot = root;
        }

        private static void UnbindSphCamera()
        {
            var ec = EditorCamera.Instance;
            var sph = ec != null ? ec.GetComponent<SPHCamera>() : null;
            if (sph != null)
            {
                sph.maxDisplaceX = 1e6f;
                sph.maxDisplaceZ = 1e6f;
                sph.minHeight = -1e6f;
                sph.maxHeight = 1e6f;
                sph.minDistance = 2f;
                sph.maxDistance = 5000f;
            }
        }

        private static void CustomizeUi()
        {
            var el = EditorLogic.fetch;
            if (el != null)
            {
                if (el.partPanelBtn != null) el.partPanelBtn.gameObject.SetActive(false);
                if (el.crewPanelBtn != null) el.crewPanelBtn.gameObject.SetActive(false);
                if (el.actionPanelBtn != null) el.actionPanelBtn.gameObject.SetActive(false);
                if (el.cargoPanelBtn != null) el.cargoPanelBtn.gameObject.SetActive(false);
                if (el.switchEditorBtn != null) el.switchEditorBtn.gameObject.SetActive(false);

                if (el.exitBtn != null)
                {
                    el.exitBtn.onClick.RemoveAllListeners();
                    el.exitBtn.onClick.AddListener(() => EditorHost.Close("exit button", BaseEdit.Current != null ? (Action)BaseEdit.AfterExit : null));
                }
                if (el.launchBtn != null)
                {
                    el.launchBtn.onClick.RemoveAllListeners();
                    el.launchBtn.onClick.AddListener(LaunchAnchored);
                }

                // Hide CoM / CoT / CoL toggle buttons.
                foreach (var f in typeof(EditorLogic).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (f.Name.IndexOf("CoM", StringComparison.OrdinalIgnoreCase) >= 0
                        || f.Name.IndexOf("CoT", StringComparison.OrdinalIgnoreCase) >= 0
                        || f.Name.IndexOf("CoL", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (f.GetValue(el) is Component c && c != null) c.gameObject.SetActive(false);
                    }
                }
            }

            foreach (var cw in UnityEngine.Object.FindObjectsOfType<CostWidget>())
                if (cw != null) cw.gameObject.SetActive(false);

            if (UIMasterController.Instance != null)
            {
                foreach (var t in UIMasterController.Instance.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name.StartsWith("StageManagerEditor"))
                        t.gameObject.SetActive(false);
                }
            }

            ApplyPartFilter();
        }

        private static void ApplyPartFilter()
        {
            var list = EditorPartList.Instance;
            if (list == null) return;
            if (activePartFilter != null)
            {
                list.ExcludeFilters.RemoveFilter(activePartFilter);
                activePartFilter = null;
            }

            Func<AvailablePart, bool> allow = PartFilter
                ?? (ap => ap != null && ap.name != null && ap.name.StartsWith("BF.", StringComparison.OrdinalIgnoreCase)
                    && !Parts.ModuleBaseConstructionRig.IsRig(ap));

            activePartFilter = new EditorPartListFilter<AvailablePart>("BaseFoundation_PartFilter", allow);
            list.ExcludeFilters.AddFilter(activePartFilter);
            list.Refresh();
        }

        /// <summary>Opens the editor on an existing anchored base at its exact pose (editor root = the base's root).</summary>
        internal static bool OpenEdit(ModuleShipyardPort port, ConfigNode design)
        {
            if (EditorHost.Hosting) return false;
            LimitBody = null;
            return EditorHost.Open(port, design);
        }

        public static void LaunchAnchored()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.ship == null || el.ship.Parts.Count == 0) return;
            if (BaseEdit.Current != null) { BaseEdit.Current.Launch(el); return; }
            double far = FarthestPart(el.ship);
            if (far > LimitRadius && LimitBody != null)
            {
                ScreenMessages.PostScreenMessage(
                    $"Base parts must stay within {LimitRadius:0} m of the construction rig (farthest is {far:0} m). Move them closer to launch.",
                    6f, ScreenMessageStyle.UPPER_CENTER);
                return;
            }

            bool hasOffice = el.ship.Parts.Exists(p => p != null && p.FindModuleImplementing<BaseFoundation.Parts.ModuleBaseConstructionOffice>() != null);
            if (!hasOffice)
            {
                PopupDialog.SpawnPopupDialog(new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                    new MultiOptionDialog("BaseFoundation_NoOfficeWarning",
                        "This base has no Construction Office. Without one you won't be able to edit it after it is built.\n\nBuild it anyway?",
                        "No Construction Office", HighLogic.UISkin,
                        new DialogGUIButton("Build anyway", FinalizeLaunch),
                        new DialogGUIButton("Go back", () => { })),
                    false, HighLogic.UISkin);
                return;
            }
            FinalizeLaunch();
        }

        private static void FinalizeLaunch()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.ship == null || el.ship.Parts.Count == 0) return;
            Part root = el.ship.Parts[0];
            Vector3 worldPos = root.transform.position;
            Quaternion worldRot = root.transform.rotation;
            string shipName = string.IsNullOrEmpty(el.ship.shipName) ? "Planetary Base" : el.ship.shipName;
            ConfigNode shipNode = el.ship.SaveShip();
            CelestialBody body = FlightGlobals.ActiveVessel != null ? FlightGlobals.ActiveVessel.mainBody : FlightGlobals.currentMainBody;

            EditorHost.Close("launch anchored", () => BaseSpawner.SpawnAnchored(shipNode, shipName, body, worldPos, worldRot));
        }

        private void Update()
        {
            if (!EditorHost.Hosting || !EditorHost.Ready) return;

            // Arrow keys: pan forward/back/left/right in the terrain plane relative to camera facing (no elevation change).
            var ec = EditorCamera.Instance;
            var sph = ec != null ? ec.GetComponent<SPHCamera>() : null;
            var cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : Camera.main;
            if (sph != null && cam != null)
            {
                // Keep hangar bounds permanently lifted (FitCameraToDesign / EditorBounds may clamp to 60 m).
                sph.maxDisplaceX = 1e6f;
                sph.maxDisplaceZ = 1e6f;
                sph.minHeight = -1e6f;
                sph.maxHeight = 1e6f;
                sph.maxDistance = 5000f;
                var eb = EditorBounds.Instance;
                if (eb != null)
                {
                    eb.cameraOffsetBounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
                    eb.constructionBounds = new Bounds(Vector3.zero, Vector3.one * 1e6f);
                    eb.cameraMaxDistance = 5000f;
                    eb.cameraMinDistance = 2f;
                }

                float fwdInput = (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
                float rightInput = (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
                if (fwdInput != 0f || rightInput != 0f)
                {
                    Vector3 fwd = Vector3.ProjectOnPlane(EditorHost.ToEditor(cam.transform.forward), Vector3.up);
                    Vector3 right = Vector3.ProjectOnPlane(EditorHost.ToEditor(cam.transform.right), Vector3.up);
                    float speed = 25f * Time.unscaledDeltaTime;
                    Vector3 delta = Vector3.zero;
                    if (fwdInput != 0f && fwd.sqrMagnitude > 1e-6f) delta += fwd.normalized * (fwdInput * speed);
                    if (rightInput != 0f && right.sqrMagnitude > 1e-6f) delta += right.normalized * (rightInput * speed);
                    delta.y = 0f;
                    sphEndPos(sph) += delta;
                    sphOffset(sph) += delta;
                    var pv = sphPivot(sph);
                    if (pv != null)
                    {
                        Vector3 ep = EditorHost.ToEditor(pv.transform.position) + delta;
                        pv.transform.position = EditorHost.ToWorld(ep);
                    }
                }
            }

            bool overUi = UnityEngine.EventSystems.EventSystem.current != null
                && UnityEngine.EventSystems.EventSystem.current.IsPointerOverGameObject();

            // Short right-click on a placed design part opens its PAW (without interfering with right-drag orbit).
            if (Input.GetMouseButtonDown(1) && !overUi) { rightDown = true; rightDownPos = Input.mousePosition; }
            if (Input.GetMouseButtonUp(1))
            {
                if (rightDown && !overUi && (Input.mousePosition - rightDownPos).sqrMagnitude < 25f)
                    TryOpenPartActionWindow(cam);
                rightDown = false;
            }

            if (!overUi && Input.GetMouseButtonUp(0))
            {
                if (hasEdgeSnap) CommitEdgeNodePlacement();
                else if (hasTerrainSnap) CommitPlanetSurfacePlacement();
            }
        }

        private static readonly MethodInfo pawSelectPart = AccessTools.Method(typeof(UIPartActionController), "SelectPart",
            new[] { typeof(Part), typeof(bool), typeof(bool) });

        private static void TryOpenPartActionWindow(Camera cam)
        {
            if (cam == null || UIPartActionController.Instance == null || pawSelectPart == null) return;
            if (!Physics.Raycast(cam.ScreenPointToRay(Input.mousePosition), out RaycastHit hit, 5000f, 1 << 0)) return;
            Part p = hit.collider.GetComponentInParent<Part>();
            if (p != null && p != PlanetRoot && p.vessel == null)
                pawSelectPart.Invoke(UIPartActionController.Instance, new object[] { p, false, true });
        }

        private void LateUpdate()
        {
            if (!EditorHost.Hosting || !EditorHost.Ready) return;
            PositionGhostOnTerrain();
        }

        private void PositionGhostOnTerrain()
        {
            hasTerrainSnap = false;
            hasEdgeSnap = false;
            var el = EditorLogic.fetch;
            if (el == null || el.EditorConstructionMode != ConstructionMode.Place) return;
            Part sel = EditorLogic.SelectedPart;
            if (sel == null || sel == PlanetRoot || PlanetRoot == null) return;

            sel.attachRules.allowSrfAttach = true;
            if (StockHasPartSnap(el, sel)) return;
            bool overUi = UnityEngine.EventSystems.EventSystem.current != null
                && UnityEngine.EventSystems.EventSystem.current.IsPointerOverGameObject();
            if (overUi) return;

            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : Camera.main;
            if (cam == null) return;

            // Check if the mouse cursor is near any open AttachNode on a placed part.
            // For large foundation pieces (20m-80m), aligning the held part's matching opposite node directly onto the
            // target node and centering EditorLogic's drag plane on the snapped center makes edge-to-edge snapping effortless!
            Vector2 mouse = Input.mousePosition;
            float bestNodePx = 80f;
            Part bestTarget = null;
            AttachNode bestTargetNode = null;
            Vector3 bestNodeWorld = Vector3.zero;
            foreach (var target in el.ship.Parts)
            {
                if (target == null || target == PlanetRoot || target == sel || target.attachNodes == null) continue;
                foreach (var node in target.attachNodes)
                {
                    if (node == null || node.attachedPart != null) continue;
                    Vector3 nw = target.transform.TransformPoint(node.position);
                    Vector3 sp = cam.WorldToScreenPoint(nw);
                    if (sp.z <= 0f) continue;
                    float px = Vector2.Distance(mouse, new Vector2(sp.x, sp.y));
                    if (px < bestNodePx)
                    {
                        bestNodePx = px;
                        bestTarget = target;
                        bestTargetNode = node;
                        bestNodeWorld = nw;
                    }
                }
            }
            if (bestTarget != null && bestTargetNode != null)
            {
                // Find the open node on sel whose world orientation is most anti-parallel to bestTargetNode.
                Vector3 targetDirWorld = bestTarget.transform.TransformDirection(bestTargetNode.orientation).normalized;
                AttachNode bestSelNode = null;
                float bestDot = -0.5f;
                if (sel.attachNodes != null)
                {
                    foreach (var sn in sel.attachNodes)
                    {
                        if (sn == null || sn.attachedPart != null) continue;
                        Vector3 sd = sel.transform.TransformDirection(sn.orientation).normalized;
                        float dot = Vector3.Dot(sd, targetDirWorld);
                        if (dot < bestDot) { bestDot = dot; bestSelNode = sn; }
                    }
                }
                if (bestSelNode != null)
                {
                    // Align sel's up-axis to bestTarget's up-axis so connected top decks are 100% coplanar even on slopes!
                    Quaternion alignUp = Quaternion.FromToRotation(sel.transform.up, bestTarget.transform.up);
                    Quaternion snappedRot = alignUp * sel.transform.rotation;
                    sel.transform.rotation = snappedRot;
                    Vector3 selNodeWorldOffset = sel.transform.TransformVector(bestSelNode.position);
                    Vector3 snappedCenter = bestNodeWorld - selNodeWorldOffset;
                    sel.transform.position = snappedCenter;
                    elCenterDragPlane?.Invoke(el, new object[] { snappedCenter });
                    edgeSnapTarget = bestTarget;
                    edgeSnapTargetNode = bestTargetNode;
                    edgeSnapSelNode = bestSelNode;
                    edgeSnapPos = snappedCenter;
                    edgeSnapRot = snappedRot;
                    hasEdgeSnap = true;
                }
                else
                {
                    elCenterDragPlane?.Invoke(el, new object[] { bestNodeWorld });
                }
                return;
            }

            Ray ray = cam.ScreenPointToRay(Input.mousePosition);
            // If the cursor is over any placed design part, center drag plane on it and let stock EditorLogic handle stack/surface snapping.
            if (Physics.Raycast(ray, out RaycastHit partHit, 5000f, 1 << 0))
            {
                Part hitPart = partHit.collider.GetComponentInParent<Part>();
                if (hitPart != null && hitPart != sel && hitPart != PlanetRoot && hitPart.vessel == null)
                {
                    elCenterDragPlane?.Invoke(el, new object[] { hitPart.transform.position });
                    return;
                }
            }
            if (!Physics.Raycast(ray, out RaycastHit hit, 5000f, 1 << 15)) return;

            Vector3 up = (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) && EditorHost.Frame != null
                ? EditorHost.Frame.up
                : hit.normal;
            Vector3 refFwd = EditorHost.Frame != null ? EditorHost.Frame.forward : Vector3.forward;
            Vector3 fwd = Vector3.ProjectOnPlane(refFwd, up);
            if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.ProjectOnPlane(Vector3.right, up);
            Quaternion surfaceBase = Quaternion.LookRotation(fwd.normalized, up);
            Quaternion rot = surfaceBase * sel.attRotation;

            // Compute deck half-thickness WITHOUT including ModuleFoundationScaffold's dynamic pillar mesh!
            float bottomOffset = 0f;
            var bottom = sel.FindAttachNode("bottom");
            if (bottom != null && bottom.position.y < 0f)
                bottomOffset = -bottom.position.y;
            else if (sel.srfAttachNode != null && sel.srfAttachNode.position.y < 0f)
                bottomOffset = -sel.srfAttachNode.position.y;
            else
            {
                bool hasB = false;
                Bounds b = default;
                foreach (var r in sel.GetComponentsInChildren<Renderer>(false))
                {
                    if (r.gameObject.name == "BF_ScaffoldMesh") continue;
                    if (!hasB) { b = r.bounds; hasB = true; } else b.Encapsulate(r.bounds);
                }
                if (hasB) bottomOffset = b.extents.y;
            }

            Vector3 pos = hit.point + up * bottomOffset;
            sel.transform.SetPositionAndRotation(pos, rot);
            terrainSnapPos = pos;
            terrainSnapRot = rot;
            hasTerrainSnap = true;
        }

        private void CommitEdgeNodePlacement()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.EditorConstructionMode != ConstructionMode.Place) return;
            Part sel = EditorLogic.SelectedPart;
            if (sel == null || edgeSnapTarget == null || edgeSnapTargetNode == null || edgeSnapSelNode == null) return;
            if (StockHasPartSnap(el, sel)) return; // let stock finish if it already snapped

            sel.transform.SetPositionAndRotation(edgeSnapPos, edgeSnapRot);
            sel.transform.SetParent(edgeSnapTarget.transform, true);
            sel.parent = edgeSnapTarget;
            sel.isAttached = true;
            sel.attachMode = AttachModes.STACK;
            edgeSnapTargetNode.attachedPart = sel;
            edgeSnapSelNode.attachedPart = edgeSnapTarget;
            sel.orgPos = edgeSnapTarget.transform.InverseTransformPoint(edgeSnapPos);
            sel.orgRot = Quaternion.Inverse(edgeSnapTarget.transform.rotation) * edgeSnapRot;
            sel.attPos = Vector3.zero;
            sel.attPos0 = sel.orgPos;
            sel.attRotation0 = sel.orgRot;
            if (!edgeSnapTarget.children.Contains(sel)) edgeSnapTarget.children.Add(sel);
            if (!el.ship.Parts.Contains(sel)) el.ship.Add(sel);
            if (sel.gameObject.layer == 2) sel.gameObject.layer = 0;
            foreach (var c in sel.GetComponentsInChildren<Collider>(true))
            {
                c.enabled = true;
                if (c.gameObject.layer == 2) c.gameObject.layer = 0;
            }
            sel.SetHighlightDefault();
            sel.SetOpacity(1f);
            elSelectedPart?.SetValue(el, null);
            if (elFsm?.GetValue(el) is KerbalFSM fsm) fsm.StartFSM("st_idle");
            el.SetBackup();
            GameEvents.onEditorPartPlaced.Fire(sel);
            GameEvents.onEditorShipModified.Fire(el.ship);
            hasEdgeSnap = false;
        }

        private void CommitPlanetSurfacePlacement()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.EditorConstructionMode != ConstructionMode.Place) return;
            Part sel = EditorLogic.SelectedPart;
            if (sel == null || sel == PlanetRoot || PlanetRoot == null) return;
            if (StockHasPartSnap(el, sel)) return;

            sel.transform.SetPositionAndRotation(terrainSnapPos, terrainSnapRot);
            sel.transform.SetParent(PlanetRoot.transform, true);
            sel.parent = PlanetRoot;
            sel.isAttached = true;
            sel.attachMode = AttachModes.SRF_ATTACH;
            if (sel.srfAttachNode != null) sel.srfAttachNode.attachedPart = PlanetRoot;
            sel.orgPos = PlanetRoot.transform.InverseTransformPoint(terrainSnapPos);
            sel.orgRot = Quaternion.Inverse(PlanetRoot.transform.rotation) * terrainSnapRot;
            sel.attPos = Vector3.zero;
            sel.attPos0 = sel.orgPos;
            sel.attRotation0 = sel.orgRot;
            if (!PlanetRoot.children.Contains(sel)) PlanetRoot.children.Add(sel);
            if (!el.ship.Parts.Contains(sel)) el.ship.Add(sel);
            if (sel.gameObject.layer == 2) sel.gameObject.layer = 0;
            foreach (var c in sel.GetComponentsInChildren<Collider>(true))
            {
                c.enabled = true;
                if (c.gameObject.layer == 2) c.gameObject.layer = 0;
            }
            sel.SetHighlightDefault();
            sel.SetOpacity(1f);
            elSelectedPart?.SetValue(el, null);
            if (elFsm?.GetValue(el) is KerbalFSM fsm) fsm.StartFSM("st_idle");
            el.SetBackup();
            GameEvents.onEditorPartPlaced.Fire(sel);
            GameEvents.onEditorShipModified.Fire(el.ship);
            hasTerrainSnap = false;
        }
    }

    // Minimal no-op stubs so KSPShipyard's verbatim EditorHost / EditorHostPatches compile cleanly without Shipyard's job/refit/area features.
    internal class DummyVolume { public DummyMesh GetMesh(float h) => new DummyMesh(); }
    internal class DummyMesh { public Vector3[] Vertices => Array.Empty<Vector3>(); }
    internal static class Loc { public static string T(string k, params object[] a) => k; }
    internal static class ShipyardConfig { public static bool AlwaysImmersive => false; public const string NodeName = "BASEFOUNDATION"; }
    internal static class ShipyardApp { public static bool IsOurs(object o) => false; public static void Create(object a = null, object b = null) { } }
    internal static class BuildAreaVisual { public static void SetVisible(bool v) { } public const float GroundDisplayHeight = 20f; }
    internal static class BuildAreaCollector { public static bool HasBuildArea(object p) => false; public static Vector3 ToVector3(Vector3 v) => v; }
    internal static class RefitState { public static bool Active => false; public static bool IsFrozen(Part p) => false; public static bool FrozenNow(Part p) => false; }
}
