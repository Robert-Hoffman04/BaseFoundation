using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BaseFoundation.Anchoring;
using HarmonyLib;
using KSP.UI;
using KSP.UI.Screens;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Hosts KSP's stock editor scene additively in Flight, locked to SPH camera mode,
    /// with stripped UI (no Crew/Inventory/Actions tabs, no Cost widget, no Staging menu),
    /// a custom part-list filter, planet-surface attachment, and Launch -> anchored craft.
    /// </summary>
    public static class BaseEditorHost
    {
        public const string LockId = "BaseFoundation_hostedEditor";

        public const ControlTypes FlightLock = (ControlTypes.ALL_SHIP_CONTROLS | ControlTypes.ACTIONS_ALL | ControlTypes.STAGING
            | ControlTypes.TIMEWARP | ControlTypes.QUICKSAVE | ControlTypes.QUICKLOAD | ControlTypes.VESSEL_SWITCHING
            | ControlTypes.CAMERAMODES | ControlTypes.MAP | ControlTypes.TARGETING | ControlTypes.EVA_INPUT | ControlTypes.FLIGHTUIMODE
            | ControlTypes.WARPTO_LOCK | ControlTypes.MANNODE_ADDEDIT | ControlTypes.MANNODE_DELETE)
            & ~(ControlTypes.TWEAKABLES | ControlTypes.TWEAKABLES_FULLONLY | ControlTypes.TWEAKABLES_ANYCONTROL)
            & ~(ControlTypes.EDITOR_SOFT_LOCK | ControlTypes.EDITOR_GIZMO_TOOLS | ControlTypes.EDITOR_ROOT_REFLOW
                | ControlTypes.EDITOR_SYM_SNAP_UI | ControlTypes.EDITOR_MODE_SWITCH | ControlTypes.EDITOR_TAB_SWITCH
                | ControlTypes.EDITOR_EDIT_STAGES | ControlTypes.EDITOR_UI | ControlTypes.EDITOR_PAD_PICK_PLACE
                | ControlTypes.EDITOR_PAD_PICK_COPY | ControlTypes.EDITOR_EDIT_NAME_FIELDS | ControlTypes.EDITOR_UNDO_REDO
                | ControlTypes.EDITOR_NEW | ControlTypes.EDITOR_SAVE | ControlTypes.EDITOR_LOAD | ControlTypes.EDITOR_LAUNCH
                | ControlTypes.EDITOR_EXIT | ControlTypes.CAMERACONTROLS);

        public static bool Hosting { get; private set; }
        public static bool Opening { get; private set; }
        public static bool Ready { get; private set; }
        public static Scene EditorScene { get; private set; }
        public static Transform Frame { get; private set; }
        /// <summary>Invisible proxy root part representing the planet surface so separate parts can surface-attach to the planet as one craft.</summary>
        public static Part PlanetRoot { get; private set; }

        /// <summary>
        /// Predicate returning true for parts that should appear in the base construction part list.
        /// Defaults to parts tagged "basefoundation" (or all structural/utility parts if none are tagged yet).
        /// </summary>
        public static Func<AvailablePart, bool> PartFilter { get; set; }

        /// <summary>Guarded Time.timeScale setter used by the EditorLogic.Start transpiler.</summary>
        internal static float SetTimeScaleGuard { set { if (!Hosting) Time.timeScale = value; } }

        internal static Vector3 ToEditor(Vector3 worldPos) => Frame != null ? Frame.InverseTransformPoint(worldPos) : worldPos;
        internal static Quaternion ToEditor(Quaternion worldRot) => Frame != null ? Quaternion.Inverse(Frame.rotation) * worldRot : worldRot;
        internal static Vector3 ToWorld(Vector3 editorPos) => Frame != null ? Frame.TransformPoint(editorPos) : editorPos;
        internal static Quaternion ToWorld(Quaternion editorRot) => Frame != null ? Frame.rotation * editorRot : editorRot;

        private static HostRunner runner;
        private static FlightState saved;
        private static GameObject frameGo;
        private static EditorPartListFilter<AvailablePart> activePartFilter;

        private static void Log(string s) => Debug.Log("[BaseFoundation] editor: " + s);

        public static bool Open()
        {
            if (Hosting) return false;
            if (!HighLogic.LoadedSceneIsFlight || FlightGlobals.ActiveVessel == null) return false;

            var v = FlightGlobals.ActiveVessel;
            var body = v.mainBody;
            Vector3d worldPos = v.rootPart != null ? (Vector3d)v.rootPart.transform.position : v.GetWorldPos3D();
            double lat = body.GetLatitude(worldPos), lon = body.GetLongitude(worldPos);
            double ground = body.TerrainAltitude(lat, lon, true);
            Vector3 origin = body.GetWorldSurfacePosition(lat, lon, ground);

            frameGo = new GameObject("BaseFoundation_EditorFrame");
            frameGo.transform.SetPositionAndRotation(origin, Anchor.SurfaceFrame(body, origin));
            Frame = frameGo.transform;

            var go = new GameObject("BaseFoundation_EditorHost");
            UnityEngine.Object.DontDestroyOnLoad(go);
            runner = go.AddComponent<HostRunner>();
            runner.StartCoroutine(runner.OpenRoutine());
            return true;
        }

        public static void Close(Action then = null)
        {
            if (!Hosting || runner == null) { then?.Invoke(); return; }
            runner.StartCoroutine(runner.CloseRoutine(then));
        }

        public static void Toggle()
        {
            if (Hosting) Close();
            else Open();
        }

        internal static void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            EditorScene = scene;
            // Disable editor scene cameras, lights and audio listeners so Flight's remain active.
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var al in root.GetComponentsInChildren<AudioListener>(true)) al.enabled = false;
                foreach (var l in root.GetComponentsInChildren<Light>(true))
                    if (l.name != "PartList Light") l.enabled = false;
                foreach (var cam in root.GetComponentsInChildren<Camera>(true))
                {
                    // Keep UI and gizmo cameras; disable main editor scene cameras (flight cameras render the world).
                    if (cam.name.Contains("UI") || cam.name.Contains("Gizmo") || cam.name.Contains("Part")) continue;
                    cam.enabled = false;
                }
            }
        }

        /// <summary>Called when the user clicks Launch in the hosted editor: spawns an anchored craft at the design's world pose.</summary>
        public static void LaunchAnchored()
        {
            var el = EditorLogic.fetch;
            if (el == null || el.ship == null || el.ship.Parts.Count == 0)
            {
                Log("LaunchAnchored: no parts to launch");
                return;
            }

            Part root = el.ship.Parts[0];
            Vector3 worldPos = root.transform.position;
            Quaternion worldRot = root.transform.rotation;
            string shipName = string.IsNullOrEmpty(el.ship.shipName) ? "Base Structure" : el.ship.shipName;
            ConfigNode shipNode = el.ship.SaveShip();
            CelestialBody body = FlightGlobals.ActiveVessel != null ? FlightGlobals.ActiveVessel.mainBody : FlightGlobals.currentMainBody;

            Log($"LaunchAnchored: '{shipName}' ({el.ship.Parts.Count} part(s)) at {worldPos}");
            Close(() => BaseSpawner.SpawnAnchored(shipNode, shipName, body, worldPos, worldRot));
        }

        private class HiddenUi
        {
            public GameObject go;
            public CanvasGroup group;
            public bool addedGroup;
            public float alpha;
            public bool blocks, interactable;
        }

        private class FlightState
        {
            public Scene activeScene;
            public GameScenes loadedScene;
            public EditorFacility editorFacility;
            public Vector3 camPos;
            public Quaternion camRot;
            public readonly List<GameObject> flightUiObjects = new List<GameObject>();
            public readonly List<HiddenUi> hiddenUi = new List<HiddenUi>();
            public readonly List<Canvas> flightRootCanvases = new List<Canvas>();
            public readonly List<Canvas> hiddenRootCanvases = new List<Canvas>();
        }

        private static bool IsUiMasterCanvas(Canvas c)
        {
            var ui = UIMasterController.Instance;
            if (ui == null || c == null) return false;
            return c == ui.mainCanvas || c == ui.appCanvas || c == ui.actionCanvas
                || c == ui.dialogCanvas || c == ui.tooltipCanvas;
        }

        private static void CaptureFlightUi(FlightState s)
        {
            var ui = UIMasterController.Instance;
            if (ui != null)
            {
                foreach (var c in new[] { ui.mainCanvas, ui.appCanvas, ui.actionCanvas })
                {
                    if (c == null) continue;
                    for (int i = 0; i < c.transform.childCount; i++)
                        s.flightUiObjects.Add(c.transform.GetChild(i).gameObject);
                }
            }
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                if (c.isRootCanvas && !IsUiMasterCanvas(c)) s.flightRootCanvases.Add(c);
        }

        private static void HideFlightUi(FlightState s)
        {
            foreach (var g in s.flightUiObjects)
            {
                if (g == null) continue;
                HiddenUi h = s.hiddenUi.Find(x => x.go == g);
                if (h == null)
                {
                    h = new HiddenUi { go = g, group = g.GetComponent<CanvasGroup>() };
                    if (h.group == null)
                    {
                        h.group = g.AddComponent<CanvasGroup>();
                        h.addedGroup = true;
                        h.alpha = 1; h.blocks = true; h.interactable = true;
                    }
                    else
                    {
                        h.alpha = h.group.alpha;
                        h.blocks = h.group.blocksRaycasts;
                        h.interactable = h.group.interactable;
                    }
                    s.hiddenUi.Add(h);
                }
                h.group.alpha = 0;
                h.group.blocksRaycasts = false;
                h.group.interactable = false;
            }
            foreach (var c in s.flightRootCanvases)
                if (c != null && c.enabled) { c.enabled = false; if (!s.hiddenRootCanvases.Contains(c)) s.hiddenRootCanvases.Add(c); }
            // Also hide Flight's StageManager / NavBall / Altimeter root if on a separate canvas.
            if (FlightUIModeController.Instance != null)
                FlightUIModeController.Instance.gameObject.SetActive(false);
        }

        private static void ShowFlightUi(FlightState s)
        {
            if (FlightUIModeController.Instance != null)
                FlightUIModeController.Instance.gameObject.SetActive(true);
            foreach (var h in s.hiddenUi)
            {
                if (h.group == null) continue;
                h.group.alpha = h.alpha;
                h.group.blocksRaycasts = h.blocks;
                h.group.interactable = h.interactable;
                if (h.addedGroup) UnityEngine.Object.Destroy(h.group);
                if (h.go != null) h.go.BroadcastMessage("OnCanvasGroupChanged", SendMessageOptions.DontRequireReceiver);
            }
            foreach (var c in s.hiddenRootCanvases)
                if (c != null) c.enabled = true;
        }

        /// <summary>
        /// Strips stock editor UI elements that don't make sense for planetary base building:
        /// Crew/Inventory/Actions tabs, Funds/Cost widget, Staging panel, and VAB/SPH switch button.
        /// </summary>
        private static void CustomizeEditorUi()
        {
            var el = EditorLogic.fetch;
            if (el != null)
            {
                // Hide all mode tabs (Parts is always active; Crew, Actions, Cargo/Inventory are unused) and VAB/SPH switch.
                HideButton(el.partPanelBtn);
                HideButton(el.crewPanelBtn);
                HideButton(el.actionPanelBtn);
                HideButton(el.cargoPanelBtn);
                HideButton(el.switchEditorBtn);
                // Wire Exit button to close our overlay instead of returning to Space Center.
                if (el.exitBtn != null)
                {
                    el.exitBtn.onClick.RemoveAllListeners();
                    el.exitBtn.onClick.AddListener(() => Close());
                }
            }

            // Hide CostWidget (funds/dollars) and its surrounding dark-grey panel container if separate.
            foreach (var cw in UnityEngine.Object.FindObjectsOfType<CostWidget>())
            {
                if (cw == null) continue;
                cw.gameObject.SetActive(false);
                if (cw.transform.parent != null && cw.transform.parent.name.IndexOf("Cost", StringComparison.OrdinalIgnoreCase) >= 0)
                    cw.transform.parent.gameObject.SetActive(false);
            }

            // Hide CoM / CoT / CoL overlay toggle buttons (bottom-left).
            if (UIMasterController.Instance != null)
            {
                foreach (var t in UIMasterController.Instance.GetComponentsInChildren<Transform>(true))
                {
                    string n = t.name;
                    if (n == "ToggleCoM" || n == "ToggleCoT" || n == "ToggleCoL"
                        || n == "ButtonCoM" || n == "ButtonCoT" || n == "ButtonCoL"
                        || n == "CoMButton" || n == "CoTButton" || n == "CoLButton"
                        || n == "CostBackground" || n == "PanelFunds" || n == "FundsPanel")
                        t.gameObject.SetActive(false);
                }
            }
            foreach (var m in new Component[] { UnityEngine.Object.FindObjectOfType<EditorMarker_CoM>(),
                UnityEngine.Object.FindObjectOfType<EditorMarker_CoT>(),
                UnityEngine.Object.FindObjectOfType<EditorMarker_CoL>() })
            {
                if (m != null) m.gameObject.SetActive(false);
            }
            if (el != null)
            {
                // EditorLogic holds direct Button/Toggle refs for CoM/CoT/CoL via reflection if named differently.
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

            // Hide any StageManager / DeltaV / Reset UI panel in the editor scene.
            if (EditorScene.IsValid())
            {
                foreach (var root in EditorScene.GetRootGameObjects())
                {
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                    {
                        if (t.name == "Staging" || t.name == "StageManager" || t.name == "PanelStaging"
                            || t.name == "StageReset" || t.name == "DeltaV" || t.name.Contains("Staging"))
                            t.gameObject.SetActive(false);
                    }
                }
            }

            // Hide the editor's StageManagerEditor(Clone) (bottom-right 0m/s / RESET widget), which lives under UIMasterController.
            if (UIMasterController.Instance != null)
            {
                foreach (var t in UIMasterController.Instance.GetComponentsInChildren<Transform>(true))
                {
                    if (t.name.StartsWith("StageManagerEditor"))
                        t.gameObject.SetActive(false);
                }
            }

            // Re-hide flight UI in case SetPause or scene load re-enabled any flight canvas/group (navball, altimeter).
            if (saved != null) HideFlightUi(saved);

            ApplyPartFilter();
        }

        private static void HideButton(UnityEngine.UI.Button btn)
        {
            if (btn != null) btn.gameObject.SetActive(false);
        }

        private static void HideButton(UnityEngine.UI.Toggle toggle)
        {
            if (toggle != null) toggle.gameObject.SetActive(false);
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

            Func<AvailablePart, bool> allow = PartFilter;
            if (allow == null)
            {
                // Default: parts tagged "basefoundation"; if none exist yet, show structural/utility parts so the list isn't empty.
                bool hasTagged = false;
                foreach (var ap in PartLoader.LoadedPartsList)
                    if (ap.tags != null && ap.tags.IndexOf("basefoundation", StringComparison.OrdinalIgnoreCase) >= 0)
                    { hasTagged = true; break; }

                allow = hasTagged
                    ? (Func<AvailablePart, bool>)(ap => ap.tags != null && ap.tags.IndexOf("basefoundation", StringComparison.OrdinalIgnoreCase) >= 0)
                    : (ap => ap.category == PartCategories.Structural || ap.category == PartCategories.Utility);
            }

            activePartFilter = new EditorPartListFilter<AvailablePart>("BaseFoundation_PartFilter", allow);
            list.ExcludeFilters.AddFilter(activePartFilter);
            list.Refresh();
        }

        private class HostRunner : MonoBehaviour
        {
            private Camera editorCam;
            private SPHCamera sphCam;
            private float nextGuiScan;

            public IEnumerator OpenRoutine()
            {
                Hosting = true;
                Opening = true;
                Ready = false;

                saved = new FlightState
                {
                    activeScene = SceneManager.GetActiveScene(),
                    loadedScene = HighLogic.LoadedScene,
                    editorFacility = EditorDriver.editorFacility,
                };
                if (FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null)
                {
                    saved.camPos = FlightCamera.fetch.mainCamera.transform.position;
                    saved.camRot = FlightCamera.fetch.mainCamera.transform.rotation;
                }

                CaptureFlightUi(saved);
                FlightGui.Scan();

                FlightDriver.SetPause(true, false);
                // FlightDriver.SetPause adds the "gamePause" lock which blocks all editor UI and camera mouse input; swap it for FlightLock.
                InputLockManager.RemoveControlLock("gamePause");
                InputLockManager.SetControlLock(FlightLock, LockId);
                Time.timeScale = 1f;
                WorldFreeze.Freeze();
                HideFlightUi(saved);

                // Always SPH mode.
                EditorDriver.editorFacility = EditorFacility.SPH;

                bool launcherWasReady = ApplicationLauncher.Ready;
                ApplicationLauncher.Ready = false;

                var op = SceneManager.LoadSceneAsync((int)GameScenes.EDITOR, LoadSceneMode.Additive);
                while (!op.isDone) yield return null;

                // Let EditorLogic.Start and SPHCamera.Start run.
                yield return null;
                yield return null;

                if (ApplicationLauncher.Ready == false && launcherWasReady)
                    ApplicationLauncher.Ready = true;

                SetUpSphCamera();
                SpawnPlanetRoot();
                CustomizeEditorUi();

                Opening = false;
                Ready = EditorLogic.fetch != null;
                Log($"ready={Ready}, SPH={EditorDriver.editorFacility == EditorFacility.SPH}, partList={EditorPartList.Instance != null}, planetRoot={PlanetRoot != null}");
            }

            private void SpawnPlanetRoot()
            {
                var el = EditorLogic.fetch;
                if (el == null || Frame == null) return;
                AvailablePart ap = PartLoader.getPartInfoByName("strutOcto") ?? PartLoader.LoadedPartsList.Find(p => p != null && p.partPrefab != null);
                if (ap == null) return;
                Part root = UnityEngine.Object.Instantiate(ap.partPrefab);
                root.partInfo = ap;
                root.name = "BaseFoundation_PlanetRoot";
                root.gameObject.SetActive(true);
                root.transform.SetPositionAndRotation(Frame.position, Frame.rotation);
                foreach (var r in root.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
                foreach (var c in root.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                el.ship.Clear();
                el.ship.Add(root);
                el.ship.shipName = "Planetary Base";
                PlanetRoot = root;
            }

            private void SetUpSphCamera()
            {
                var ec = EditorCamera.Instance;
                editorCam = EditorLogic.fetch != null ? EditorLogic.fetch.editorCamera : (ec != null ? ec.cam : null);
                if (editorCam != null)
                {
                    var off = editorCam.GetComponent<CameraOffCenter>();
                    if (off != null) off.enabled = false;
                    editorCam.rect = new Rect(0, 0, 1, 1);
                    editorCam.ResetProjectionMatrix();
                    editorCam.enabled = false;
                }
                if (FlightCamera.fetch != null) FlightCamera.fetch.enabled = false;
                if (ec != null)
                {
                    var vab = ec.GetComponent<VABCamera>();
                    if (vab != null) vab.enabled = false;
                    sphCam = ec.GetComponent<SPHCamera>();
                    if (sphCam != null)
                    {
                        sphCam.enabled = true;
                        // Remove stock hangar bounds so the camera can roam freely over the planet surface.
                        sphCam.maxDisplaceX = 1e6f;
                        sphCam.maxDisplaceZ = 1e6f;
                        sphCam.minHeight = -1e6f;
                        sphCam.maxHeight = 1e6f;
                        sphCam.minDistance = 2f;
                        sphCam.maxDistance = 5000f;
                        sphCam.PlaceCamera(Vector3.up * 5f, 25f);
                    }
                }
            }

            private static readonly AccessTools.FieldRef<SPHCamera, Vector3> sphOffset =
                AccessTools.FieldRefAccess<SPHCamera, Vector3>("offset");

            private void Update()
            {
                if (!Hosting || !Ready || sphCam == null || editorCam == null) return;
                // Arrow keys: pan forward/back/left/right in the plane of the terrain (no elevation change).
                float fwdInput = (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
                float rightInput = (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
                if (fwdInput != 0f || rightInput != 0f)
                {
                    float speed = 25f * Time.unscaledDeltaTime;
                    Vector3 off = sphOffset(sphCam);
                    Vector3 fwd = Vector3.ProjectOnPlane(ToEditor(editorCam.transform.forward), Vector3.up);
                    Vector3 right = Vector3.ProjectOnPlane(ToEditor(editorCam.transform.right), Vector3.up);
                    if (fwdInput != 0f && fwd.sqrMagnitude > 1e-6f) off += fwd.normalized * (fwdInput * speed);
                    if (rightInput != 0f && right.sqrMagnitude > 1e-6f) off += right.normalized * (rightInput * speed);
                    sphOffset(sphCam) = off;
                }
            }

            private void LateUpdate()
            {
                if (!Hosting || !Ready) return;
                WorldFreeze.Reassert();
                if (Time.realtimeSinceStartup >= nextGuiScan)
                {
                    FlightGui.Scan();
                    nextGuiScan = Time.realtimeSinceStartup + 2f;
                }
                // Pose FlightCamera from the SPH editor camera so the live planet renders from the editor's viewpoint.
                if (editorCam != null && FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null)
                {
                    var fc = FlightCamera.fetch;
                    fc.mainCamera.transform.SetPositionAndRotation(editorCam.transform.position, editorCam.transform.rotation);
                    fc.mainCamera.fieldOfView = editorCam.fieldOfView;
                }
            }

            public IEnumerator CloseRoutine(Action then)
            {
                Ready = false;
                if (EditorPartList.Instance != null && activePartFilter != null)
                {
                    EditorPartList.Instance.ExcludeFilters.RemoveFilter(activePartFilter);
                    activePartFilter = null;
                }

                // Destroy any unlaunched design parts still in the editor.
                if (EditorLogic.fetch != null && EditorLogic.fetch.ship != null)
                {
                    foreach (var p in EditorLogic.fetch.ship.Parts.ToArray())
                        if (p != null) UnityEngine.Object.Destroy(p.gameObject);
                    EditorLogic.fetch.ship.Clear();
                }

                if (EditorScene.IsValid())
                {
                    var op = SceneManager.UnloadSceneAsync(EditorScene);
                    if (op != null) while (!op.isDone) yield return null;
                }

                if (saved != null)
                {
                    EditorDriver.editorFacility = saved.editorFacility;
                    ShowFlightUi(saved);
                    if (FlightCamera.fetch != null)
                    {
                        FlightCamera.fetch.enabled = true;
                        if (FlightCamera.fetch.mainCamera != null)
                            FlightCamera.fetch.mainCamera.transform.SetPositionAndRotation(saved.camPos, saved.camRot);
                    }
                    saved = null;
                }
                PlanetRoot = null;

                WorldFreeze.Thaw();
                Hosting = false;
                FlightDriver.SetPause(false, false);
                InputLockManager.RemoveControlLock(LockId);

                if (frameGo != null) { UnityEngine.Object.Destroy(frameGo); frameGo = null; Frame = null; }
                runner = null;
                Log("closed");
                then?.Invoke();
                UnityEngine.Object.Destroy(gameObject);
            }
        }
    }
}
