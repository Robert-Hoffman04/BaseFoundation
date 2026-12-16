using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Hosts KSP's own editor inside the frozen flight scene (PLAN §3, milestone M4a).
    ///
    /// The editor Unity scene is loaded additively into flight. Everything in it that isn't the build tool is kept from
    /// starting (see <see cref="EditorHostPatches"/>): EditorDriver's startup (save reload, scenery, launch sites), the
    /// addons KSP would start for the scene, duplicate singletons, the editor's own cameras, audio listener and lights.
    /// The game stays paused (FlightDriver.Pause) and the flight world held still (WorldFreeze) throughout, while the editor runs on normal time as in the VAB. The flight cameras keep rendering the
    /// live world (so every visual mod sees an unchanged flight scene); they are posed from the editor camera, which
    /// orbits the build port in a frame at the port. Closing unloads the scene and restores every global captured here.
    /// </summary>
    public static class EditorHost
    {
        public const string LockId = "BaseFoundation_hostedEditor";
        public const string EditorSceneName = "editor";

        /// <summary>Flight controls locked while the editor is open; the editor's own controls (EDITOR_*, camera, UI) stay free,
        /// and so do tweakables (the editor's part menus check TWEAKABLES before a button or slider acts; flight's part menus
        /// can't open while hosted: only design parts open part menus, see EditorHostPatches).</summary>
        public const ControlTypes FlightLock = (ControlTypes.ALL_SHIP_CONTROLS | ControlTypes.ACTIONS_ALL | ControlTypes.STAGING
            | ControlTypes.TIMEWARP | ControlTypes.QUICKSAVE | ControlTypes.QUICKLOAD | ControlTypes.VESSEL_SWITCHING
            | ControlTypes.CAMERAMODES | ControlTypes.MAP | ControlTypes.TARGETING | ControlTypes.EVA_INPUT | ControlTypes.FLIGHTUIMODE
            | ControlTypes.WARPTO_LOCK | ControlTypes.MANNODE_ADDEDIT | ControlTypes.MANNODE_DELETE)
            & ~(ControlTypes.TWEAKABLES | ControlTypes.TWEAKABLES_FULLONLY | ControlTypes.TWEAKABLES_ANYCONTROL) & ~EditorControls;

        /// <summary>ALL_SHIP_CONTROLS includes every EDITOR_* bit and APPLAUNCHER_BUTTONS: those stay free while hosted. (Locking
        /// EDITOR_ICON_PICK made the part list's icons ignore clicks: EditorPartIcon.MouseInput_SpawnPart checks it.)</summary>
        public const ControlTypes EditorControls = ControlTypes.EDITOR_ICON_HOVER | ControlTypes.EDITOR_ICON_PICK | ControlTypes.EDITOR_TAB_SWITCH
            | ControlTypes.EDITOR_SAVE | ControlTypes.EDITOR_LOAD | ControlTypes.EDITOR_EXIT | ControlTypes.EDITOR_NEW | ControlTypes.EDITOR_LAUNCH
            | ControlTypes.EDITOR_PAD_PICK_PLACE | ControlTypes.EDITOR_PAD_PICK_COPY | ControlTypes.EDITOR_GIZMO_TOOLS | ControlTypes.EDITOR_ROOT_REFLOW
            | ControlTypes.EDITOR_SYM_SNAP_UI | ControlTypes.EDITOR_EDIT_STAGES | ControlTypes.EDITOR_EDIT_NAME_FIELDS | ControlTypes.EDITOR_UNDO_REDO
            | ControlTypes.EDITOR_MODE_SWITCH | ControlTypes.APPLAUNCHER_BUTTONS | ControlTypes.PAUSE;

        /// <summary>From the moment the editor scene is requested until it is fully unloaded.</summary>
        public static bool Hosting { get; private set; }
        /// <summary>The editor is up and usable.</summary>
        /// <summary>
        /// Career and science games: the part list filters the stock editor gets from ResearchAndDevelopment.Start, which runs
        /// only when R&amp;D starts in the editor scene (in the hosted editor it started in flight). The same filters, from R&amp;D's
        /// own predicates: unresearched parts hidden, unpurchased parts greyed out.
        /// </summary>
        private static void TechFilters()
        {
            var rd = ResearchAndDevelopment.Instance;
            var list = KSP.UI.Screens.EditorPartList.Instance;
            if (rd == null || list == null) return;
            var tech = HarmonyLib.AccessTools.Method(typeof(ResearchAndDevelopment), "partTechAvailable");
            var bought = HarmonyLib.AccessTools.Method(typeof(ResearchAndDevelopment), "partModelPurchased");
            if (tech == null || bought == null) { Log("tech filters: R&D predicates not found"); return; }
            var t = (System.Func<AvailablePart, bool>)System.Delegate.CreateDelegate(typeof(System.Func<AvailablePart, bool>), rd, tech);
            var b = (System.Func<AvailablePart, bool>)System.Delegate.CreateDelegate(typeof(System.Func<AvailablePart, bool>), rd, bought);
            list.ExcludeFilters.AddFilter(new EditorPartListFilter<AvailablePart>("unresearchedPartTech", t));
            list.GreyoutFilters.AddFilter(new EditorPartListFilter<AvailablePart>("unpurchasedParts", b, KSP.Localization.Localizer.Format("#autoLOC_6002378")));
            list.Refresh();
            Log("tech filters: unresearched parts hidden, unpurchased parts greyed (as the stock editor in " + HighLogic.CurrentGame.Mode + ")");
        }

        public static bool Ready { get; private set; }
        /// <summary>The flight world is frozen (for checks): paused, physics off, UT held, loaded vessels' scripts off.</summary>
        public static bool WorldFrozen => FlightDriver.Pause && WorldFreeze.Holding;
        /// <summary>Closing: our own restore calls (unpause etc.) are let through the guards.</summary>
        internal static bool Restoring { get; private set; }

        public static ModuleShipyardPort Port { get; private set; }
        public static Scene Scene { get; private set; }
        public static EditorFacility Facility { get; private set; }
        /// <summary>The editor's world frame: origin at the build port, up along the port's outward axis.</summary>
        public static Transform Frame { get; private set; }

        /// <summary>Lines logged while hosting that look like duplicate-instance or scene trouble (for the dev driver's check).</summary>
        public static readonly List<string> Problems = new List<string>();
        public static readonly List<string> Suppressed = new List<string>();

        private static FlightState saved;

        /// <summary>Last open's camera pose change (for checks): flight camera before, editor camera after, in world space.</summary>
        public static Vector3 OpenCamBefore, OpenCamAfter;
        public static Quaternion OpenCamRotBefore, OpenCamRotAfter;
        private static Runner runner;
        private static ConfigNode startDesign;
        /// <summary>The design this open started from (null: the port alone).</summary>
        internal static ConfigNode StartDesign => startDesign;
        private static System.Action afterClose;

        /// <summary>Set by the reopen after loading a save (it paused the game itself): closing then unpauses.</summary>
        internal static bool PausedForReopen;
        /// <summary>Set for a close that reopens at once: the game stays frozen in between.</summary>
        internal static bool KeepPausedOnClose;
        /// <summary>Flight's StageManager while the editor's own one is the instance (PLAN §3: the editor's staging list).</summary>
        public static KSP.UI.Screens.StageManager FlightStageManager { get; internal set; }

        private static void Log(string s) => Debug.Log($"[{"BaseFoundation"}] hosted editor: {s}");

        public static bool Open(ModuleShipyardPort port, ConfigNode design = null)
        {
            if (Hosting) { Log("already open"); return false; }
            startDesign = design;
            var go = new GameObject("KSPShipyard hosted editor");
            runner = go.AddComponent<Runner>();
            Port = port;
            Facility = port.DesignInSPH ? EditorFacility.SPH : EditorFacility.VAB;
            runner.StartCoroutine(runner.OpenRoutine());
            return true;
        }

        public static void Close(string why, System.Action then = null)
        {
            if (!Hosting || runner == null) return;
            if (runner.closing) return;
            afterClose = then;
            runner.closing = true;
            runner.StartCoroutine(runner.CloseRoutine(why));
        }

        // ---------------------------------------------------------------- captured flight state

        private sealed class FlightState
        {
            /// <summary>Flight UI hidden (from the frame the editor UI exists until the frame it goes).</summary>
            public bool uiHidden;
            public float timeScale;
            public bool pause;
            public bool weePaused;
            public ulong gamePauseMask;
            public bool hadGamePauseLock;
            public Dictionary<string, ulong> locks;
            public bool flightCamEnabled;
            public Transform flightCamParent;
            public Vector3 flightCamLocalPos;
            public Quaternion flightCamLocalRot;
            public Vector3 flightCamWorldPos;
            public Quaternion flightCamWorldRot;
            public UnityEngine.Rendering.AmbientMode ambientMode;
            public Color ambientLight, ambientSky, ambientEquator, ambientGround;
            public float ambientIntensity, reflectionIntensity;
            public UnityEngine.Rendering.DefaultReflectionMode reflMode;
            public Texture customReflection;
            public Material skybox;
            public bool fog;
            public Color fogColor;
            public Light sun;
            public float shadowDistance; public int shadowCascades;
            public EditorDriver.StartupBehaviours editorStartup;
            public EditorFacility editorFacility;
            public string editorFile;
            public Scene activeScene;
            public HashSet<int> flightRoots;
            public HashSet<string> canvases;
            public HashSet<int> flightUi = new HashSet<int>();
            public List<GameObject> flightUiObjects = new List<GameObject>();
            public List<HiddenUi> hiddenUi = new List<HiddenUi>();
            public List<Renderer> hiddenRenderers = new List<Renderer>();
            public List<Canvas> flightRootCanvases = new List<Canvas>();
            public List<Canvas> hiddenRootCanvases = new List<Canvas>();
            public List<UIPartActionFieldItem> fieldPrefabs;
            public List<Collider> disabledColliders = new List<Collider>();
            public HashSet<uint> vesselIds, partIds;
            public Game game;
            public StockEditorState stock;
        }

        private static FieldInfo canvasesField = AccessTools.Field(typeof(KSP.UI.UIMasterController), "canvases");

        private static IEnumerable<KSP.UI.UIMasterController.CanvasWrapper> Canvases()
        {
            var ui = KSP.UI.UIMasterController.Instance;
            if (ui == null || canvasesField == null) yield break;
            if (canvasesField.GetValue(ui) is List<KSP.UI.UIMasterController.CanvasWrapper> l)
                foreach (var w in l.ToArray()) yield return w;
        }

        private static FlightState Capture()
        {
            var s = new FlightState
            {
                timeScale = Time.timeScale,
                pause = FlightDriver.Pause,
                locks = new Dictionary<string, ulong>(InputLockManager.lockStack),
                ambientMode = RenderSettings.ambientMode,
                ambientLight = RenderSettings.ambientLight,
                ambientSky = RenderSettings.ambientSkyColor,
                ambientEquator = RenderSettings.ambientEquatorColor,
                ambientGround = RenderSettings.ambientGroundColor,
                ambientIntensity = RenderSettings.ambientIntensity,
                reflectionIntensity = RenderSettings.reflectionIntensity,
                reflMode = RenderSettings.defaultReflectionMode,
                customReflection = ReflectionTexture.Current,
                skybox = RenderSettings.skybox,
                fog = RenderSettings.fog,
                fogColor = RenderSettings.fogColor,
                sun = RenderSettings.sun,
                shadowDistance = QualitySettings.shadowDistance,
                shadowCascades = QualitySettings.shadowCascades,
                editorStartup = EditorDriver.StartupBehaviour,
                editorFacility = EditorDriver.editorFacility,
                editorFile = EditorDriver.filePathToLoad,
                activeScene = SceneManager.GetActiveScene(),
                flightRoots = new HashSet<int>(),
                canvases = new HashSet<string>(),
                vesselIds = new HashSet<uint>(FlightGlobals.PersistentVesselIds.Keys),
                partIds = new HashSet<uint>(FlightGlobals.PersistentLoadedPartIds.Keys),
                game = HighLogic.CurrentGame,
                stock = StockEditorState.Capture(),
            };
            var fc = FlightCamera.fetch;
            if (fc != null)
            {
                s.flightCamEnabled = fc.enabled;
                s.flightCamParent = fc.transform.parent;
                s.flightCamLocalPos = fc.transform.localPosition;
                s.flightCamLocalRot = fc.transform.localRotation;
                s.flightCamWorldPos = fc.transform.position;
                s.flightCamWorldRot = fc.transform.rotation;
            }
            foreach (var g in s.activeScene.GetRootGameObjects()) s.flightRoots.Add(g.GetInstanceID());
            foreach (var w in Canvases()) s.canvases.Add(w.name);
            foreach (var t in UiParents())
                foreach (Transform c in t)
                {
                    s.flightUi.Add(c.gameObject.GetInstanceID());
                    // The app launcher stays: it switches to its editor layout and buttons (HostedLauncher).
                    if (!HostedLauncher.IsLauncherUi(c.gameObject)) s.flightUiObjects.Add(c.gameObject);
                }
            foreach (var c in UnityEngine.Object.FindObjectsOfType<Canvas>())
                if (c.isRootCanvas && !IsUiMasterCanvas(c)) s.flightRootCanvases.Add(c);
            return s;
        }

        // ---------------------------------------------------------------- flight UI (hidden while hosted)

        /// <summary>The UI layers flight HUD and the editor UI are both parented under (navball, altimeter, staging, app launcher, PAWs...).</summary>
        public static IEnumerable<Transform> UiParents()
        {
            var ui = KSP.UI.UIMasterController.Instance;
            if (ui == null) yield break;
            foreach (var c in new[] { ui.mainCanvas, ui.appCanvas, ui.actionCanvas })
                if (c != null) yield return c.transform;
        }

        public static bool IsUiMasterCanvas(Canvas c)
        {
            var ui = KSP.UI.UIMasterController.Instance;
            return ui != null && c.transform.IsChildOf(ui.transform);
        }

        private sealed class HiddenUi
        {
            public GameObject go;
            public CanvasGroup group;
            public bool addedGroup;
            public float alpha;
            public bool blocks, interactable;
        }

        /// <summary>
        /// Every UI object that existed before the editor scene loaded belongs to flight (navball, altimeter, staging, app
        /// launcher, vessel labels, ...): while hosted each one is made invisible and click-through (a CanvasGroup at alpha 0,
        /// and its non-UI renderers such as the navball ball off), as is every other root canvas flight or a mod had. Nothing
        /// is deactivated, so flight's UI scripts keep running normally. Only what the editor scene creates shows, plus the
        /// transient layers (screen messages, dialogs, tooltips). Restored exactly on close.
        /// </summary>
        private static void HideFlightUi(FlightState s, bool log)
        {
            s.uiHidden = true;
            int before = s.hiddenUi.Count + s.hiddenRenderers.Count + s.hiddenRootCanvases.Count;
            foreach (var g in s.flightUiObjects)
            {
                if (g == null) continue;
                var h = s.hiddenUi.Find(x => x.go == g);
                if (h == null)
                {
                    h = new HiddenUi { go = g, group = g.GetComponent<CanvasGroup>() };
                    if (h.group == null) { h.group = g.AddComponent<CanvasGroup>(); h.addedGroup = true; h.alpha = 1; h.blocks = true; h.interactable = true; }
                    else { h.alpha = h.group.alpha; h.blocks = h.group.blocksRaycasts; h.interactable = h.group.interactable; }
                    s.hiddenUi.Add(h);
                }
                if (h.group != null) { h.group.alpha = 0; h.group.blocksRaycasts = false; h.group.interactable = false; }
                foreach (var r in g.GetComponentsInChildren<Renderer>(true))
                    if (r.enabled) { r.enabled = false; s.hiddenRenderers.Add(r); }
            }
            foreach (var c in s.flightRootCanvases)
                if (c != null && c.enabled) { c.enabled = false; s.hiddenRootCanvases.Add(c); }
            int now = s.hiddenUi.Count + s.hiddenRenderers.Count + s.hiddenRootCanvases.Count;
            if (log || now != before)
                Log($"flight UI hidden: {s.hiddenUi.Count} object(s) [{string.Join(", ", s.hiddenUi.ConvertAll(h => h.go != null ? h.go.name : "-").ToArray())}], "
                    + $"{s.hiddenRenderers.Count} renderer(s), {s.hiddenRootCanvases.Count} root canvas(es) [{string.Join(", ", s.hiddenRootCanvases.ConvertAll(c => c != null ? c.name : "-").ToArray())}]");
        }

        private static void ShowFlightUi(FlightState s, StringBuilder report)
        {
            if (!s.uiHidden) return;
            s.uiHidden = false;
            foreach (var h in s.hiddenUi)
            {
                if (h.group == null) continue;
                // The values go back first, also on a group we added: setting them tells every Selectable below that its
                // groups allow interaction again (Selectable caches that, and only a CanvasGroup change updates the cache;
                // destroying the group does not). Destroying it with interactable still false left every flight button
                // (SAS, RCS, action groups, warp to sunrise) unclickable for the rest of the session.
                h.group.alpha = h.alpha; h.group.blocksRaycasts = h.blocks; h.group.interactable = h.interactable;
                if (h.addedGroup)
                {
                    UnityEngine.Object.DestroyImmediate(h.group);
                    // And once more without the group: each Selectable re-reads its groups (UGUI's own message).
                    if (h.go != null) h.go.BroadcastMessage("OnCanvasGroupChanged", SendMessageOptions.DontRequireReceiver);
                }
            }
            foreach (var r in s.hiddenRenderers) if (r != null) r.enabled = true;
            foreach (var c in s.hiddenRootCanvases) if (c != null) c.enabled = true;
            report.Append("re-shown ").Append(s.hiddenUi.Count).Append(" flight UI object(s), ").Append(s.hiddenRenderers.Count).Append(" renderer(s) and ")
                  .Append(s.hiddenRootCanvases.Count).Append(" root canvas(es); ");
        }

        /// <summary>The proxy root's own meshes are hidden: the real build port renders in the same place.</summary>
        internal static void HideProxyMeshes(Part root)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                if (r.enabled && r.GetComponentInParent<Part>() == root) r.enabled = false;
        }

        /// <summary>
        /// Only the build port's docking node takes parts in the design view: the proxy root's other stack nodes (the side that
        /// is attached to the construction craft in flight) are removed and nothing can surface-attach to it. A node that
        /// already holds a design part (a design from before this rule) is kept, so the design stays as it was.
        /// </summary>
        internal static void RestrictProxyNodes(Part root, string dockingNodeId, bool log)
        {
            if (root == null || string.IsNullOrEmpty(dockingNodeId)) return;
            var removed = new List<string>();
            for (int i = root.attachNodes.Count - 1; i >= 0; i--)
            {
                var n = root.attachNodes[i];
                if (n == null || n.id == dockingNodeId || n.attachedPart != null) continue;
                if (n.icon != null) { UnityEngine.Object.Destroy(n.icon); n.icon = null; }
                root.attachNodes.RemoveAt(i);
                removed.Add(n.id);
            }
            bool srf = root.attachRules.allowSrfAttach;
            if (srf)
            {
                // A copy: the rules object may be shared with the part prefab (the real port and the part list).
                var rules = AttachRules.Parse(root.attachRules.String());
                rules.allowSrfAttach = false;
                root.attachRules = rules;
            }
            if (root.srfAttachNode != null && root.srfAttachNode.icon != null) { UnityEngine.Object.Destroy(root.srfAttachNode.icon); root.srfAttachNode.icon = null; }
            if (log || removed.Count > 0 || srf)
                Log($"build port proxy: only its docking node '{dockingNodeId}' takes parts" + (removed.Count > 0 ? "; removed node(s) [" + string.Join(", ", removed.ToArray()) + "]" : "")
                    + (srf ? "; surface attach off" : "") + "; nodes now [" + string.Join(", ", root.attachNodes.ConvertAll(a => a.id).ToArray()) + "]");
        }

        // ---------------------------------------------------------------- runner

        [DefaultExecutionOrder(30000)]
        private class Runner : MonoBehaviour
        {
            public bool closing;
            private Camera editorCam;
            private float nextFreezeLog, nextUiHide;

            public IEnumerator OpenRoutine()
            {
                openedAt = Time.unscaledTime;
                saved = Capture();
                HostedLauncher.Capture();
                Problems.Clear();
                Suppressed.Clear();
                OpeningPanelMoves.Clear();
                readyFrame = int.MaxValue - 100;
                Hosting = true;
                Ready = false;
                FlightGui.Scan();
                Application.logMessageReceived += OnLog;
                Log($"opening ({Facility}) on port {Port.part.partInfo.name} of '{Port.vessel.vesselName}'; timeScale {saved.timeScale} pause {saved.pause}; "
                    + $"{saved.locks.Count} input lock(s), {saved.flightRoots.Count} flight scene root(s), {saved.canvases.Count} UI canvas(es)");

                // Freeze: the game is paused for the whole time (PLAN §3). The pause lock blocks every control, editor ones
                // included, so it's swapped for one that locks only flight controls; FlightDriver.Pause and timeScale 0 stay.
                if (!FlightDriver.Pause) { FlightDriver.SetPause(true, false); saved.weePaused = true; }
                else if (PausedForReopen) saved.weePaused = true;
                PausedForReopen = false;
                saved.hadGamePauseLock = InputLockManager.lockStack.TryGetValue("gamePause", out saved.gamePauseMask);
                InputLockManager.RemoveControlLock("gamePause");
                InputLockManager.SetControlLock(FlightLock, LockId);
                // An uncontrollable active vessel (a base without a command part) holds 'vessel_noControl_*', which also blocks
                // the editor's part picking and buttons: set aside while hosted (put back on close). A stale 'Saving' soft lock
                // (stock SavingBtnSoftLock, left when a Launch click closes the editor under the pointer) is dropped for good.
                saved.locks.Remove("Saving");
                InputLockManager.RemoveControlLock("Saving");
                foreach (var key in saved.locks.Keys.Where(k => k.StartsWith("vessel_noControl")).ToList())
                    InputLockManager.RemoveControlLock(key);
                // The editor runs on normal time, as in the VAB (animations, coroutines, FixedUpdate, tweens); the flight world
                // is held still by WorldFreeze instead of timeScale 0.
                WorldFreeze.Freeze();
                Time.timeScale = 1f;
                Log($"frozen: FlightDriver.Pause {FlightDriver.Pause}, world held (physics off, UT held, vessels' scripts off), editor timeScale {Time.timeScale}; 'gamePause' lock swapped for '{LockId}'");
                // KSP's loading screen covers the open (the editor scene's load and first frames hitch), as between scenes. Shown
                // after the pause: pausing shows the UI again (UIMasterController), which would end it.
                LoadingCover.Show("opening the editor");

                // The frame the editor works in.
                var frameGo = new GameObject("KSPShipyard editor frame");
                Frame = frameGo.transform;
                Port.GetDesignFrame(out var fp, out var fr);
                Frame.SetPositionAndRotation(fp, fr);
                Log("design frame: " + (Port.buildSideways ? "sideways (the port's axis horizontal)" : "along the port's axis") + $", up {Frame.up}");

                // EditorDriver's statics: the editor starts from a craft file, KSP's own load path. It holds the design root (a copy
                // of the port part) and, when reopening, the design; the root is then placed exactly on the real port.
                EditorDriver.StartupBehaviour = EditorDriver.StartupBehaviours.LOAD_FROM_FILE;
                EditorDriver.filePathToLoad = DesignSession.WriteStartCraft(Port, startDesign);
                EditorDriver.editorFacility = Facility;
                Log("editor starts from " + EditorDriver.filePathToLoad + (startDesign != null ? " (design with " + startDesign.GetNodes("PART").Length + " part(s))" : " (port root only)"));

                if (UIPartActionController.Instance != null) UIPartActionController.Instance.Deselect(true);
                // Flight UI stays until the editor scene's UI exists (SceneLoaded hides it in that same frame): no frame without UI.

                // The loading screen is drawn before the hitch starts.
                yield return null;
                yield return null;
                Log("render state before open: " + RenderDump());

                // The real vessels' colliders are off while hosted (nothing moves, physics is frozen): the editor's picking and
                // surface attachment only find design parts, never the real port under the proxy root or the construction craft.
                foreach (var v in FlightGlobals.VesselsLoaded)
                    foreach (var p in v.parts)
                        foreach (var c in p.GetComponentsInChildren<Collider>(true))
                            if (c.enabled) { c.enabled = false; saved.disabledColliders.Add(c); }
                Log($"{saved.disabledColliders.Count} vessel collider(s) disabled while hosted");

                var op = SceneManager.LoadSceneAsync((int)GameScenes.EDITOR, LoadSceneMode.Additive);
                float t0 = Time.realtimeSinceStartup;
                while (!op.isDone)
                {
                    if (Time.realtimeSinceStartup - t0 > 60) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: the editor scene did not load in 60 s"); break; }
                    yield return null;
                }
                Log($"editor scene loaded in {Time.realtimeSinceStartup - t0:F1} s; scenes now {SceneManager.sceneCount}, active scene '{SceneManager.GetActiveScene().name}'");
                if (SceneManager.GetActiveScene() != saved.activeScene) SceneManager.SetActiveScene(saved.activeScene);
                if (!saved.uiHidden) HideFlightUi(saved, true);

                var upac = UIPartActionController.Instance;
                saved.fieldPrefabs = upac != null ? new List<UIPartActionFieldItem>(upac.fieldPrefabs) : null;
                // On a real scene change the launcher is unready (hidden) from the old scene's end until its StartupSequence for
                // the new scene: addons starting meanwhile wait for onGUIApplicationLauncherReady instead of adding their button
                // at Start and then again on the event (Dynamic Battery Storage's toolbar panel throws when set up twice).
                bool launcherWasReady = KSP.UI.Screens.ApplicationLauncher.Ready;
                KSP.UI.Screens.ApplicationLauncher.Ready = false;
                StartEditorAddons();

                // Let Start run (EditorLogic.Start, VABCamera.Start) before the camera is taken over.
                yield return null;
                yield return null;
                SetupPawControls(upac, "editor addons");
                SetUpCamera();
                PlaceRoot();
                // VABCamera/SPHCamera.Start yields one frame before placing the camera.
                yield return null;
                yield return null;
                Ready = EditorLogic.fetch != null && EditorLogic.RootPart != null;
                if (Ready)
                {
                    readyFrame = Time.frameCount;
                    TechFilters();
                    PlaceRoot();
                    PoseFromFlightCamera();
                    var session = new GameObject("KSPShipyard design session");
                    session.transform.SetParent(transform, false);
                    session.AddComponent<DesignSession>().Init(Port);
                    FitCameraToDesign("area");
                    HostedLauncher.SpawnEditorApps(Scene, saved.activeScene);
                    ShipyardApp.Create(Scene);   // the design panel, a launcher app like Engineer's Report
                    HostedLauncher.EnterEditor(saved.activeScene);
                }
                if (!KSP.UI.Screens.ApplicationLauncher.Ready && launcherWasReady) KSP.UI.Screens.ApplicationLauncher.Ready = true;
                if (Ready) LoadingCover.HideWhenSettled(); else LoadingCover.HideNow();
                Log($"ready {Ready}: EditorLogic {(EditorLogic.fetch != null)} fsm {(EditorLogic.fetch != null ? EditorLogic.fetch.EditorConstructionMode.ToString() : "-")} "
                    + $"part list {(KSP.UI.Screens.EditorPartList.Instance != null)}; LoadedScene {HighLogic.LoadedScene} timeScale {Time.timeScale} pause {FlightDriver.Pause}; "
                    + $"suppressed: {string.Join(", ", Suppressed.ToArray())}");
                LogCameras("open");
                Log("render state at open: " + RenderDump());
            }

            /// <summary>Editor cameras don't render (the flight cameras do); the editor camera script only steers.</summary>
            private void SetUpCamera()
            {
                var ec = EditorCamera.Instance;
                editorCam = EditorLogic.fetch != null ? EditorLogic.fetch.editorCamera : (ec != null ? ec.cam : null);
                if (Scene.IsValid()) foreach (var root in Scene.GetRootGameObjects()) Neutralise(root);
                if (ec != null) Neutralise(ec.gameObject);
                if (editorCam != null)
                {
                    var off = editorCam.GetComponent<CameraOffCenter>();
                    if (off != null) off.enabled = false;
                    editorCam.rect = new Rect(0, 0, 1, 1);
                    editorCam.ResetProjectionMatrix();
                }
                var vab = ec != null ? ec.GetComponent<VABCamera>() : null;
                var sph = ec != null ? ec.GetComponent<SPHCamera>() : null;
                if (vab != null) { vab.minHeight = -40f; vab.maxHeight = 60f; }
                if (sph != null) { sph.minHeight = -40f; sph.maxHeight = 60f; }
                FitCameraToDesign("open");
                if (FlightCamera.fetch != null) FlightCamera.fetch.enabled = false;
                // The editor's gizmo camera (markerCam: the offset/rotate gizmos' layer, drawn over the scene with a depth clear,
                // and the camera Unity's mouse events reach the gizmo handles through) keeps rendering, as in the VAB.
                markerCam = null;
                foreach (var c in FindObjectsOfType<Camera>())
                    if (c.name == "markerCam" && c.gameObject.scene == Scene) markerCam = c;
                if (markerCam == null && ec != null)
                    foreach (var c in ec.GetComponentsInChildren<Camera>(true)) if (c.name == "markerCam") markerCam = c;
                // Flight's own gizmo camera (EVA construction's markerCam, same layers) would draw the gizmo layer a second time
                // from its own pose: it is off while the editor's renders in its place, so the camera set matches flight's.
                hiddenMarkerCams.Clear();
                foreach (var c in FindObjectsOfType<Camera>())
                    if (c.enabled && c.name == "markerCam" && c.gameObject.scene != Scene && c != markerCam) { c.enabled = false; hiddenMarkerCams.Add(c); }
                if (markerCam != null)
                {
                    markerCam.enabled = true;
                    Suppressed.Remove("camera markerCam");
                    // In the VAB the gizmo camera shares the editor camera's off-centre projection (CameraOffCenter: the view's centre
                    // shifted right of the parts list). The world is drawn here by the flight cameras with a centred projection, so
                    // an off-centre gizmo camera draws the gizmo shifted sideways off its part: it takes the world camera's projection.
                    var off = markerCam.GetComponent<CameraOffCenter>();
                    markerOffCenter = off != null ? $"off-centre projection x {off.x:F3} y {off.y:F3} {(off.enabled ? "on" : "off")}" : "no off-centre projection";
                    if (off != null) off.enabled = false;
                    markerCam.rect = new Rect(0, 0, 1, 1);
                    markerCam.ResetProjectionMatrix();
                    SyncMarkerCam();
                    float top = float.MinValue;
                    if (FlightCamera.fetch != null) foreach (var c in FlightCamera.fetch.cameras) if (c != null) top = Mathf.Max(top, c.depth);
                    if (top != float.MinValue && markerCam.depth <= top) markerCam.depth = top + 1;
                    Log($"editor gizmo camera '{markerCam.name}' renders (layers 0x{markerCam.cullingMask:X}, depth {markerCam.depth}, {markerOffCenter} -> the world camera's projection, parent {(markerCam.transform.parent != null ? markerCam.transform.parent.name : "-")})");
                }
                else Debug.LogWarning($"[{"BaseFoundation"}] hosted editor: the editor's gizmo camera (markerCam) was not found");
            }
            private Camera markerCam;
            private string markerOffCenter = "";

            /// <summary>The gizmo camera sees exactly what the world camera sees: same pose, field of view and aspect.</summary>
            private void SyncMarkerCam()
            {
                if (markerCam == null || FlightCamera.fetch == null || FlightCamera.fetch.mainCamera == null) return;
                var wc = FlightCamera.fetch.mainCamera;
                markerCam.transform.SetPositionAndRotation(wc.transform.position, wc.transform.rotation);
                markerCam.fieldOfView = wc.fieldOfView;
                markerCam.aspect = wc.aspect;
            }

            /// <summary>
            /// After every Update (VABCamera/SPHCamera move the editor camera in theirs, in no fixed order with ours): the world
            /// cameras and the gizmo camera take this frame's editor camera pose, so the gizmo never trails its part by a frame.
            /// </summary>
            private void LateUpdate()
            {
                if (!Hosting || !Ready || editorCam == null || FlightCamera.fetch == null) return;
                FlightCamera.fetch.transform.SetPositionAndRotation(editorCam.transform.position, editorCam.transform.rotation);
                SyncMarkerCam();
            }
            internal static readonly List<Camera> hiddenMarkerCams = new List<Camera>();

            private static readonly FieldInfo vabDistance = AccessTools.Field(typeof(VABCamera), "distance");
            private static readonly FieldInfo sphDistance = AccessTools.Field(typeof(SPHCamera), "distance");
            private static readonly FieldInfo sphOffset = AccessTools.Field(typeof(SPHCamera), "offset");
            private static readonly FieldInfo vabPivotF = AccessTools.Field(typeof(VABCamera), "pivot");
            private static readonly FieldInfo sphPivotF = AccessTools.Field(typeof(SPHCamera), "pivot");


            /// <summary>
            /// The editor camera starts where the flight camera was: same view direction and about the same distance, orbiting a
            /// pivot on the port's axis (the point of that axis nearest the flight view ray), within the editor camera's limits.
            /// VABCamera/SPHCamera's own state (heading, pitch, height, distance) is set and their pivot placed without smoothing.
            /// </summary>
            private void PoseFromFlightCamera()
            {
                var ec = EditorCamera.Instance;
                if (ec == null || editorCam == null || Frame == null || saved == null) return;
                var vab = ec.GetComponent<VABCamera>();
                var sph = ec.GetComponent<SPHCamera>();
                bool useVab = vab != null && vab.enabled;
                if (!useVab && (sph == null || !sph.enabled)) return;
                var b = EditorBounds.Instance;
                Vector3 c = ToEditor(saved.flightCamWorldPos);
                Vector3 f = ToEditor(saved.flightCamWorldRot) * Vector3.forward;
                // Nearest point of the port axis (x = z = 0) to the view ray c + t f.
                var fh = new Vector2(f.x, f.z);
                float h = 0f;
                if (fh.sqrMagnitude > 1e-4f)
                {
                    float t = -Vector2.Dot(new Vector2(c.x, c.z), fh) / fh.sqrMagnitude;
                    h = c.y + Mathf.Max(0f, t) * f.y;
                }
                float minH = useVab ? vab.minHeight : sph.minHeight, maxH = useVab ? vab.maxHeight : sph.maxHeight;
                h = Mathf.Clamp(h, minH, maxH);
                var pivotE = new Vector3(0, h, 0);
                float minD = b != null ? b.cameraMinDistance : 2f, maxD = b != null ? b.cameraMaxDistance : 60f;
                float d = Mathf.Clamp(Mathf.Max(Vector3.Dot(pivotE - c, f), (pivotE - c).magnitude * 0.5f), minD, maxD);
                float hdg = Mathf.Atan2(f.x, f.z);
                float pitch = Mathf.Asin(Mathf.Clamp(-f.y, -1f, 1f));
                float minP = useVab ? vab.minPitch : sph.minPitch, maxP = useVab ? vab.maxPitch : sph.maxPitch;
                pitch = Mathf.Clamp(pitch, Mathf.Max(minP, Mathf.Atan2(minH - h, d)), maxP);
                var rotE = Quaternion.AngleAxis(hdg * Mathf.Rad2Deg, Vector3.up) * Quaternion.AngleAxis(pitch * Mathf.Rad2Deg, Vector3.right);
                GameObject pivot;
                if (useVab)
                {
                    vab.camHdg = hdg; vab.camPitch = pitch; vab.scrollHeight = h; vabDistance.SetValue(vab, d);
                    pivot = vabPivotF.GetValue(vab) as GameObject;
                }
                else
                {
                    sph.camHdg = hdg; sph.camPitch = pitch; sph.scrollHeight = h; sphDistance.SetValue(sph, d); sphOffset.SetValue(sph, Vector3.zero);
                    pivot = sphPivotF.GetValue(sph) as GameObject;
                }
                if (pivot != null) pivot.transform.SetPositionAndRotation(ToWorld(pivotE), ToWorld(rotE));
                ec.transform.localPosition = Vector3.back * d;
                ec.transform.localRotation = Quaternion.identity;
                OpenCamBefore = saved.flightCamWorldPos; OpenCamRotBefore = saved.flightCamWorldRot;
                OpenCamAfter = editorCam.transform.position; OpenCamRotAfter = editorCam.transform.rotation;
                if (FlightCamera.fetch != null) FlightCamera.fetch.transform.SetPositionAndRotation(OpenCamAfter, OpenCamRotAfter);
                Log($"editor camera posed from the flight camera: pivot height {h:F1} m, distance {d:F1} m, heading {hdg * Mathf.Rad2Deg:F0}°, pitch {pitch * Mathf.Rad2Deg:F0}°; "
                    + $"moved {(OpenCamAfter - OpenCamBefore).magnitude:F1} m, turned {Quaternion.Angle(OpenCamRotBefore, OpenCamRotAfter):F1}°");
            }

            internal static void Neutralise(GameObject root)
            {
                foreach (var c in root.GetComponentsInChildren<Camera>(true))
                    if (c.enabled) { c.enabled = false; Suppressed.Add("camera " + c.name); }
                foreach (var l in root.GetComponentsInChildren<AudioListener>(true))
                    if (l.enabled) { l.enabled = false; Suppressed.Add("audio listener " + l.name); }
                foreach (var l in root.GetComponentsInChildren<Light>(true))
                    if (l.enabled) { l.enabled = false; Suppressed.Add("light " + l.name); }
            }

            /// <summary>The design root (proxy) exactly on the real build port part; the design follows it (editor parts are parented).</summary>
            private void PlaceRoot()
            {
                var root = EditorLogic.RootPart;
                if (root == null || Port == null) return;
                var t = Port.part.transform;
                root.transform.SetPositionAndRotation(t.position, t.rotation);
                HideProxyMeshes(root);
                EditorLogic.fetch.SetBackup();
                Log($"design root {root.partInfo.name} placed on the real port at {t.position} rot {t.rotation.eulerAngles}; ship parts {EditorLogic.fetch.ship.parts.Count}");
            }

            private float nextFlightGuiScan, openedAt;
            private void Update()
            {
                if (!Hosting) return;
                // New flight addons are rare once the editor is up: every second at first, then every 5 s (the scan walks every
                // behaviour in the scene, design parts' modules included).
                if (!Restoring && Time.unscaledTime >= nextFlightGuiScan) { nextFlightGuiScan = Time.unscaledTime + (Time.unscaledTime - openedAt < 5f ? 1f : 5f); FlightGui.Scan(); }
                if (!Restoring && !closing && saved != null && saved.uiHidden && Time.unscaledTime >= nextUiHide) { nextUiHide = Time.unscaledTime + 0.2f; HideFlightUi(saved, false); }
                // Freeze guard: nothing may unfreeze the game while the editor is hosted.
                if (!Restoring)
                {
                    string broken = WorldFreeze.Reassert();
                    if (!FlightDriver.Pause) { broken += "pause was off; "; AccessTools.Field(typeof(FlightDriver), "pause")?.SetValue(null, true); }
                    // The editor's clock: something pausing the stock way again (timeScale 0) would stop the editor's animations.
                    if (Time.timeScale != 1f) { Log($"timeScale {Time.timeScale} -> 1 (the editor runs on normal time; the world stays held)"); Time.timeScale = 1f; }
                    if (broken != null && Time.realtimeSinceStartup > nextFreezeLog)
                    {
                        nextFreezeLog = Time.realtimeSinceStartup + 5;
                        Debug.LogError($"[{"BaseFoundation"}] hosted editor: freeze broken ({broken}); re-frozen");
                    }
                }
                // The flight cameras render; they take the editor camera's pose (after VABCamera/SPHCamera.Update).
                if (Ready && editorCam != null && FlightCamera.fetch != null)
                {
                    var fc = FlightCamera.fetch;
                    fc.transform.SetPositionAndRotation(editorCam.transform.position, editorCam.transform.rotation);
                    editorCam.fieldOfView = fc.mainCamera.fieldOfView;
                    editorCam.nearClipPlane = fc.mainCamera.nearClipPlane;
                    editorCam.farClipPlane = fc.mainCamera.farClipPlane;
                    SyncMarkerCam();
                }
            }

            public IEnumerator CloseRoutine(string why)
            {
                Log($"closing ({why})");
                closing = true;
                // KSP's loading screen covers the close (the editor scene's unload hitches); it is drawn before the work starts.
                LoadingCover.Show("closing the editor");
                yield return null;
                yield return null;
                HostedMods.Stop();
                Ready = false;
                var report = new StringBuilder();
                // The UI swaps back in one frame: the editor's UI goes invisible and flight's comes back together (no frame without UI).
                int editorUi = 0;
                foreach (var t in UiParents())
                    foreach (Transform c in t)
                    {
                        if (saved.flightUi.Contains(c.gameObject.GetInstanceID())) continue;
                        var g = c.GetComponent<CanvasGroup>() ?? c.gameObject.AddComponent<CanvasGroup>();
                        g.alpha = 0; g.blocksRaycasts = false; g.interactable = false;
                        editorUi++;
                    }
                ShowFlightUi(saved, report);
                report.Append("editor UI hidden (").Append(editorUi).Append(" object(s)) in the same frame; ");

                // Parts the editor made are roots in the flight scene; they go with the other new roots below.
                var el = EditorLogic.fetch;
                int parts = el != null && el.ship != null ? el.ship.parts.Count : 0;

                // Editor UI canvases.
                var removed = new List<string>();
                var ui = KSP.UI.UIMasterController.Instance;
                foreach (var w in Canvases())
                    if (!saved.canvases.Contains(w.name)) { ui.RemoveCanvas(w.name); removed.Add(w.name); }
                report.Append("removed UI canvases [").Append(string.Join(", ", removed.ToArray())).Append("]; ");
                // The design session (area drawing, highlights, context) goes before the scene.
                var ds = GetComponentInChildren<DesignSession>();
                if (ds != null) DestroyImmediate(ds.gameObject);

                // Flight's StageManager is the instance again before the editor's goes with the scene (flight UI keeps reading it).
                if (FlightStageManager != null)
                {
                    AccessTools.Property(typeof(KSP.UI.Screens.StageManager), "Instance").SetValue(null, FlightStageManager, null);
                    FlightStageManager = null;
                    report.Append("flight StageManager is the instance again; ");
                }
                if (Scene.IsValid() && Scene.isLoaded)
                {
                    var op = SceneManager.UnloadSceneAsync(Scene);
                    float t0 = Time.realtimeSinceStartup;
                    while (op != null && !op.isDone && Time.realtimeSinceStartup - t0 < 60) yield return null;
                    report.Append("editor scene unloaded in ").Append((Time.realtimeSinceStartup - t0).ToString("F1")).Append(" s; ");
                }
                yield return null;

                // Objects the editor created in the flight scene (camera pivot, parts, ...).
                var gone = new List<string>();
                foreach (var g in saved.activeScene.GetRootGameObjects())
                    if (!saved.flightRoots.Contains(g.GetInstanceID()) && g != gameObject)
                    {
                        gone.Add(g.name);
                        Destroy(g);
                    }
                report.Append("destroyed ").Append(gone.Count).Append(" new flight-scene root(s) [").Append(string.Join(", ", gone.ToArray())).Append("] (editor ship had ").Append(parts).Append(" part(s)); ");
                yield return null;

                var upac = UIPartActionController.Instance;
                if (upac != null && saved.fieldPrefabs != null && !SamePrefabs(upac.fieldPrefabs, saved.fieldPrefabs))
                {
                    upac.fieldPrefabs.Clear();
                    upac.fieldPrefabs.AddRange(saved.fieldPrefabs);
                    SetupPawControls(upac, "flight");
                    report.Append("part menu field prefabs restored; ");
                }
                HostedLauncher.BackToFlight();
                report.Append("app launcher back in its flight layout; ");
                Restoring = true;
                try { Restore(report); }
                finally { Restoring = false; KeepPausedOnClose = false; }
                Application.logMessageReceived -= OnLog;
                Hosting = false;
                Port = null;
                Log("closed; restored: " + report);
                if (Problems.Count > 0) Log(Problems.Count + " problem line(s) while hosted: " + string.Join(" | ", Problems.ToArray()));
                LoadingCover.HideWhenSettled();
                var then = afterClose;
                afterClose = null;
                Destroy(gameObject);
                if (then != null)
                {
                    try { then(); }
                    catch (Exception e) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: after-close action failed: {e}"); }
                }
            }

            private void Restore(StringBuilder report)
            {
                var s = saved;
                IconLighting.Disable();
                ShowFlightUi(s, report);   // no-op when the close already swapped the UI
                int cols = 0;
                foreach (var c in s.disabledColliders) if (c != null) { c.enabled = true; cols++; }
                // A disabled collider loses its Physics.IgnoreCollision pairs: without a refresh, parts of the same vessel that
                // overlap (clipped in the VAB) would collide with each other until the next unpack. The stock CollisionManager
                // sets them all again on its next FixedUpdate.
                if (cols > 0) GameEvents.OnCollisionIgnoreUpdate.Fire();
                report.Append("re-enabled ").Append(cols).Append(" vessel collider(s), same-vessel collision ignores refreshed; ");
                if (FlightStageManager != null)
                {
                    AccessTools.Property(typeof(KSP.UI.Screens.StageManager), "Instance").SetValue(null, FlightStageManager, null);
                    report.Append("flight StageManager is the instance again; ");
                    FlightStageManager = null;
                }
                if (Frame != null) { Destroy(Frame.gameObject); Frame = null; }

                var fc = FlightCamera.fetch;
                if (fc != null)
                {
                    if (fc.transform.parent != s.flightCamParent) fc.transform.SetParent(s.flightCamParent, false);
                    fc.transform.localPosition = s.flightCamLocalPos;
                    fc.transform.localRotation = s.flightCamLocalRot;
                    fc.enabled = s.flightCamEnabled;
                    report.Append("flight camera pose and enabled=").Append(s.flightCamEnabled).Append("; ");
                }

                RenderSettings.ambientMode = s.ambientMode;
                RenderSettings.ambientLight = s.ambientLight;
                RenderSettings.ambientSkyColor = s.ambientSky;
                RenderSettings.ambientEquatorColor = s.ambientEquator;
                RenderSettings.ambientGroundColor = s.ambientGround;
                RenderSettings.ambientIntensity = s.ambientIntensity;
                RenderSettings.reflectionIntensity = s.reflectionIntensity;
                RenderSettings.defaultReflectionMode = s.reflMode;
                ReflectionTexture.Current = s.customReflection;
                RenderSettings.skybox = s.skybox;
                RenderSettings.fog = s.fog;
                RenderSettings.fogColor = s.fogColor;
                RenderSettings.sun = s.sun;
                if (QualitySettings.shadowDistance != s.shadowDistance) report.Append("shadow distance ").Append(QualitySettings.shadowDistance).Append(" -> ").Append(s.shadowDistance).Append("; ");
                QualitySettings.shadowDistance = s.shadowDistance;
                QualitySettings.shadowCascades = s.shadowCascades;
                report.Append("RenderSettings and shadow settings; ");

                EditorDriver.StartupBehaviour = s.editorStartup;
                EditorDriver.editorFacility = s.editorFacility;
                EditorDriver.filePathToLoad = s.editorFile;
                report.Append("EditorDriver statics; stock editor/revert statics ").Append(s.stock.Restore()).Append("; ");

                int vIds = 0, pIds = 0;
                foreach (var id in new List<uint>(FlightGlobals.PersistentVesselIds.Keys))
                    if (!s.vesselIds.Contains(id)) { FlightGlobals.PersistentVesselIds.Remove(id); vIds++; }
                foreach (var id in new List<uint>(FlightGlobals.PersistentLoadedPartIds.Keys))
                    if (!s.partIds.Contains(id)) { FlightGlobals.PersistentLoadedPartIds.Remove(id); pIds++; }
                report.Append("dropped ").Append(vIds).Append(" vessel id(s) and ").Append(pIds).Append(" part id(s) the editor registered; ");

                // Input locks: exactly the set from before (the editor's own are removed, any it removed are put back).
                InputLockManager.RemoveControlLock(LockId);
                var extra = new List<string>();
                foreach (var key in new List<string>(InputLockManager.lockStack.Keys))
                    if (!s.locks.ContainsKey(key) && key != "gamePause") { InputLockManager.RemoveControlLock(key); extra.Add(key); }
                var back = new List<string>();
                foreach (var kv in s.locks)
                    if (!InputLockManager.lockStack.ContainsKey(kv.Key) && kv.Key != "gamePause") { InputLockManager.SetControlLock((ControlTypes)kv.Value, kv.Key); back.Add(kv.Key); }
                report.Append("input locks removed [").Append(string.Join(", ", extra.ToArray())).Append("] re-added [").Append(string.Join(", ", back.ToArray())).Append("]; ");

                report.Append(WorldFreeze.Thaw()).Append("; ");
                foreach (var c in Runner.hiddenMarkerCams) if (c != null) c.enabled = true;
                Runner.hiddenMarkerCams.Clear();
                Time.timeScale = 0f;   // paused the stock way again before the pause state goes back to how it was
                // Pause: as it was. If we paused, unpausing restores timeScale through TimeWarp; otherwise the pause lock comes back.
                if (s.weePaused && KeepPausedOnClose)
                {
                    // Reopening right away (style switch): stay frozen; the next session unpauses when it closes.
                    PausedForReopen = true;
                    if (s.hadGamePauseLock) InputLockManager.SetControlLock((ControlTypes)s.gamePauseMask, "gamePause");
                    report.Append("stayed paused for the reopen");
                }
                else if (s.weePaused)
                {
                    FlightDriver.SetPause(false, false);
                    report.Append("unpaused (the game was running before)");
                }
                else
                {
                    if (s.hadGamePauseLock) InputLockManager.SetControlLock((ControlTypes)s.gamePauseMask, "gamePause");
                    Time.timeScale = s.timeScale;
                    report.Append("stayed paused (the game was paused before), 'gamePause' lock restored");
                }
                report.Append("; timeScale ").Append(Time.timeScale).Append(" pause ").Append(FlightDriver.Pause);
                if (!ReferenceEquals(HighLogic.CurrentGame, s.game))
                    Debug.LogError($"[{"BaseFoundation"}] hosted editor: HighLogic.CurrentGame was replaced while hosted");
            }

            private void OnDestroy()
            {
                // Only the current runner: after a close-then-reopen (style switch) the old runner is destroyed while the new one hosts.
                if (Hosting && runner == this)
                {
                    // Flight torn down while hosted (scene change): drop everything; the next scene starts clean anyway.
                    Application.logMessageReceived -= OnLog;
                    IconLighting.Disable();
                    Hosting = false; Ready = false; Port = null;
                    WorldFreeze.Thaw();
                    if (saved != null)
                    {
                        EditorDriver.StartupBehaviour = saved.editorStartup;
                        EditorDriver.editorFacility = saved.editorFacility;
                        EditorDriver.filePathToLoad = saved.editorFile;
                        saved.stock?.Restore();
                    }
                    InputLockManager.RemoveControlLock(LockId);
                    FlightStageManager = null;
                }
                if (runner == this) runner = null;
            }

            private static void LogCameras(string tag)
            {
                var sb = new StringBuilder();
                foreach (var c in Camera.allCameras) sb.Append(c.name).Append('@').Append(c.depth).Append(", ");
                int listeners = 0;
                foreach (var l in FindObjectsOfType<AudioListener>()) if (l.enabled) listeners++;
                Log($"{tag}: rendering cameras [{sb}] enabled audio listeners {listeners}");
            }
        }

        /// <summary>The editor addons started for the hosted editor (type names; see <see cref="HostedMods"/>).</summary>
        public static readonly List<string> StartedAddons = new List<string>();

        private static readonly MethodInfo setupItemControls = AccessTools.Method(typeof(UIPartActionController), "SetupItemControls");

        private static bool SamePrefabs(List<UIPartActionFieldItem> a, List<UIPartActionFieldItem> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>
        /// Editor addons add part menu controls (B9PartSwitch's subtype selector) to flight's UIPartActionController after its
        /// Start already indexed them; KSP's own SetupItemControls indexes the list again (as the controller's Start would have).
        /// </summary>
        private static void SetupPawControls(UIPartActionController upac, string why)
        {
            if (upac == null || setupItemControls == null || saved?.fieldPrefabs == null) return;
            if (why != "flight" && SamePrefabs(upac.fieldPrefabs, saved.fieldPrefabs)) return;
            try { setupItemControls.Invoke(upac, null); Log($"part menu controls indexed again ({why}): {upac.fieldPrefabs.Count} field prefab(s)"); }
            catch (Exception e) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: SetupItemControls failed: {e}"); }
        }

        /// <summary>
        /// KSP's AddonLoader is muted for the additive editor scene (it would start a second Scatterer, Kopernicus, EVE,
        /// Parallax...). The editor addons (KSPAddon EditorAny: B9PartSwitch's subtype selector prefab, TweakScale's editor
        /// features, Kerbal Engineer's build window and button, ...) are started here as KSP would start them for the editor,
        /// for the time the editor is hosted (PLAN §3: mods show their editor forms). See <see cref="HostedMods"/>.
        /// </summary>
        private static void StartEditorAddons()
        {
            StartedAddons.Clear();
            var already = new List<string>();
            HostedMods.Start(StartedAddons, already);
            Log($"editor addons started: [{string.Join(", ", StartedAddons.ToArray())}]; already running: [{string.Join(", ", already.ToArray())}]; "
                + $"skipped (rendering): [{string.Join(", ", HostedMods.SkippedAddons.ToArray())}]");
        }

        /// <summary>Everything that decides how the world looks (for the tint investigation and check).</summary>
        public static string RenderDump()
        {
            var sb = new StringBuilder();
            sb.Append("ambient ").Append(RenderSettings.ambientMode).Append(' ').Append(RenderSettings.ambientLight).Append(" sky ").Append(RenderSettings.ambientSkyColor)
              .Append(" eq ").Append(RenderSettings.ambientEquatorColor).Append(" gnd ").Append(RenderSettings.ambientGroundColor).Append(" int ").Append(RenderSettings.ambientIntensity)
              .Append(" fog ").Append(RenderSettings.fog).Append(' ').Append(RenderSettings.fogColor).Append(" sun ").Append(RenderSettings.sun != null ? RenderSettings.sun.name : "none")
              .Append(" boost ").Append(Shader.GetGlobalFloat("_SpecularAmbientBoostDiffuse")).Append('/').Append(Shader.GetGlobalFloat("_SpecularAmbientBoostEmissive")).Append("; lights: ");
            foreach (var l in UnityEngine.Object.FindObjectsOfType<Light>())
                if (l.enabled && l.gameObject.activeInHierarchy)
                    sb.Append(l.name).Append('[').Append(l.gameObject.scene.name).Append(' ').Append(l.type).Append(' ').Append(l.color).Append(" x").Append(l.intensity).Append(" mask 0x").Append(l.cullingMask.ToString("X")).Append("] ");
            sb.Append("; cameras: ");
            foreach (var c in Camera.allCameras)
            {
                sb.Append(c.name).Append('{');
                foreach (var b in c.GetComponents<Behaviour>()) if (b.enabled && !(b is Camera)) sb.Append(b.GetType().Name).Append(' ');
                sb.Append("} ");
            }
            return sb.ToString();
        }

        private static readonly string[] problemMarks = { "Only one instance", "already exist", "Instance exists", "duplicate", "usurper", "Can only have one" };

        private static void OnLog(string msg, string st, LogType type)
        {
            if (msg == null || msg.StartsWith("[" + "BaseFoundation")) return;
            bool mark = false;
            foreach (var m in problemMarks) if (msg.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) { mark = true; break; }
            if (mark || type == LogType.Exception || type == LogType.Error)
                if (Problems.Count < 200) Problems.Add(type + ": " + msg.Split('\n')[0] + (type == LogType.Exception && st != null ? " @ " + st.Split('\n')[0] : ""));
        }

        internal static void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!Hosting || mode != LoadSceneMode.Additive || scene.name != EditorSceneName) return;
            Scene = scene;
            var sb = new StringBuilder();
            foreach (var g in scene.GetRootGameObjects())
            {
                sb.Append(g.name).Append(g.activeSelf ? "" : "(off)").Append(" {");
                var types = new HashSet<string>();
                foreach (var c in g.GetComponentsInChildren<Component>(true)) if (c != null) types.Add(c.GetType().Name);
                sb.Append(string.Join(" ", new List<string>(types).ToArray())).Append("} ");
            }
            Log("editor scene roots: " + sb);
            // Before the first frame renders: the editor's cameras, audio listener and lights never run in flight.
            foreach (var g in scene.GetRootGameObjects()) Runner.Neutralise(g);
            CreateBounds();
            IconLighting.Capture(scene);
            IconLighting.Enable();
            // The editor's UI now exists (its spawners ran in Awake): flight's UI goes in this same frame.
            if (saved != null && !saved.uiHidden) HideFlightUi(saved, true);
        }

        // ---------------------------------------------------------------- part icon lighting

        /// <summary>
        /// The parts list's icons are 3D part models on the UIAdditional layer, drawn by the UI camera. In stock they're lit by the
        /// editor scene: its lighting settings (ambient), the VAB/SPH reflection cubemap and the editor's "PartList Light". Hosted,
        /// the active scene is flight's, so they'd get flight's ambient, its reflection probes (the blue sky) and every flight light
        /// whose mask includes UIAdditional (sun, vessel lights). For the cameras that draw that layer (and no world layers) the
        /// editor scene's lighting is swapped in for the duration of their render, and restored right after; the world is unchanged.
        /// </summary>
        public static class IconLighting
        {
            /// <summary>Checks only: the swap is skipped (to measure that it leaves the world's look alone).</summary>
            public static bool Suspended;
            public static int Layer = -1;
            private static bool have;
            private static UnityEngine.Rendering.AmbientMode mode;
            private static Color amb, sky, eq, gnd;
            private static float ambInt, reflInt;
            private static Cubemap refl;
            private static UnityEngine.Rendering.SphericalHarmonicsL2 probe;
            // during a render
            private static bool active;
            private static UnityEngine.Rendering.AmbientMode sMode;
            private static Color sAmb, sSky, sEq, sGnd;
            private static float sAmbInt, sReflInt;
            private static UnityEngine.Rendering.DefaultReflectionMode sReflMode;
            private static Texture sRefl;
            private static UnityEngine.Rendering.SphericalHarmonicsL2 sProbe;
            private static readonly List<Light> lights = new List<Light>();
            private static readonly List<int> lightMasks = new List<int>();
            private static Light[] allLights = new Light[0];
            private static readonly List<Renderer> iconRenderers = new List<Renderer>(), rendererScratch = new List<Renderer>();
            private static float nextScan;
            public static readonly HashSet<string> Cameras = new HashSet<string>();
            public static string Summary = "";

            /// <summary>Reads the editor scene's own lighting settings (active for a moment) and the facility's reflection cubemap.</summary>
            public static void Capture(Scene editor)
            {
                Layer = LayerMask.NameToLayer("UIAdditional");
                var prev = SceneManager.GetActiveScene();
                if (!editor.IsValid() || !SceneManager.SetActiveScene(editor)) { have = false; return; }
                mode = RenderSettings.ambientMode; amb = RenderSettings.ambientLight; sky = RenderSettings.ambientSkyColor;
                eq = RenderSettings.ambientEquatorColor; gnd = RenderSettings.ambientGroundColor; ambInt = RenderSettings.ambientIntensity;
                reflInt = RenderSettings.reflectionIntensity; probe = RenderSettings.ambientProbe;
                SceneManager.SetActiveScene(prev);
                refl = null;
                foreach (var g in editor.GetRootGameObjects())
                {
                    var vab = g.GetComponentInChildren<VABCamera>(true);
                    var sph = g.GetComponentInChildren<SPHCamera>(true);
                    if (Facility == EditorFacility.SPH && sph != null) refl = sph.SPHReflection;
                    else if (vab != null) refl = vab.VABReflection;
                    if (refl != null) break;
                }
                have = true;
                Summary = $"editor ambient {mode} {amb} int {ambInt}, reflection {(refl != null ? refl.name : "none")} x{reflInt}";
                Log("part icon lighting: " + Summary);
            }

            public static void Enable() { Camera.onPreCull -= PreCull; Camera.onPostRender -= PostRender; Camera.onPreCull += PreCull; Camera.onPostRender += PostRender; Cameras.Clear(); }
            public static void Disable() { Camera.onPreCull -= PreCull; Camera.onPostRender -= PostRender; Restore(); have = false; }

            private static bool IsIconCamera(Camera c) =>
                c != null && Layer >= 0 && (c.cullingMask & (1 << Layer)) != 0 && (c.cullingMask & 1) == 0;

            private static void PreCull(Camera c)
            {
                if (!have || active || !Hosting || Suspended || !IsIconCamera(c)) return;
                if (Time.unscaledTime >= nextScan)
                {
                    nextScan = Time.unscaledTime + 1f;
                    allLights = UnityEngine.Object.FindObjectsOfType<Light>();
                    // The icons use the editor's reflection (the default reflection set below) instead of flight's reflection
                    // probes: their renderers stop sampling probes. The probes themselves are never toggled: switching a realtime
                    // probe off and on every frame leaves it without its cubemap, and flight's parts and buildings lost their
                    // reflections in the hosted view.
                    // The icons are UI: under the UI master's canvases or in the editor scene. Only those are searched (every
                    // renderer in the scene, the design's and the flight world's included, made a GC spike every second).
                    iconRenderers.Clear();
                    var ui = KSP.UI.UIMasterController.Instance;
                    if (ui != null) ui.GetComponentsInChildren(true, iconRenderers);
                    if (Scene.IsValid() && Scene.isLoaded)
                        foreach (var g in Scene.GetRootGameObjects()) { g.GetComponentsInChildren(true, rendererScratch); iconRenderers.AddRange(rendererScratch); }
                    foreach (var r in iconRenderers)
                        if (r != null && r.gameObject.layer == Layer && r.reflectionProbeUsage != UnityEngine.Rendering.ReflectionProbeUsage.Off) r.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                    iconRenderers.Clear(); rendererScratch.Clear();
                }
                Cameras.Add(c.name);
                active = true;
                sMode = RenderSettings.ambientMode; sAmb = RenderSettings.ambientLight; sSky = RenderSettings.ambientSkyColor;
                sEq = RenderSettings.ambientEquatorColor; sGnd = RenderSettings.ambientGroundColor; sAmbInt = RenderSettings.ambientIntensity;
                sReflInt = RenderSettings.reflectionIntensity; sReflMode = RenderSettings.defaultReflectionMode; sRefl = ReflectionTexture.Current;
                sProbe = RenderSettings.ambientProbe;
                RenderSettings.ambientMode = mode; RenderSettings.ambientLight = amb; RenderSettings.ambientSkyColor = sky;
                RenderSettings.ambientEquatorColor = eq; RenderSettings.ambientGroundColor = gnd; RenderSettings.ambientIntensity = ambInt;
                RenderSettings.ambientProbe = probe;
                RenderSettings.reflectionIntensity = reflInt;
                if (refl != null) { RenderSettings.defaultReflectionMode = UnityEngine.Rendering.DefaultReflectionMode.Custom; ReflectionTexture.Current = refl; }
                int bit = 1 << Layer;
                // Only the editor's own icon light ("PartList Light") lights the icons.
                foreach (var l in allLights)
                    if (l != null && l.enabled && (l.cullingMask & bit) != 0 && l.name != "PartList Light")
                    { lights.Add(l); lightMasks.Add(l.cullingMask); l.cullingMask &= ~bit; }
            }

            private static void PostRender(Camera c)
            {
                if (active && IsIconCamera(c)) Restore();
            }

            private static void Restore()
            {
                if (!active) return;
                active = false;
                RenderSettings.ambientMode = sMode; RenderSettings.ambientLight = sAmb; RenderSettings.ambientSkyColor = sSky;
                RenderSettings.ambientEquatorColor = sEq; RenderSettings.ambientGroundColor = sGnd; RenderSettings.ambientIntensity = sAmbInt;
                RenderSettings.ambientProbe = sProbe;
                RenderSettings.reflectionIntensity = sReflInt; RenderSettings.defaultReflectionMode = sReflMode; ReflectionTexture.Current = sRefl;
                for (int i = 0; i < lights.Count; i++) if (lights[i] != null) lights[i].cullingMask = lightMasks[i];
                lights.Clear(); lightMasks.Clear();
            }
        }

        /// <summary>Editor space (where VABCamera/SPHCamera work: up = +Y, origin at the floor centre) to world, through the port frame.</summary>
        internal static Vector3 ToWorld(Vector3 p) => Frame != null ? Frame.TransformPoint(p) : p;
        internal static Quaternion ToWorld(Quaternion q) => Frame != null ? Frame.rotation * q : q;
        internal static Vector3 ToEditor(Vector3 p) => Frame != null ? Frame.InverseTransformPoint(p) : p;
        internal static Quaternion ToEditor(Quaternion q) => Frame != null ? Quaternion.Inverse(Frame.rotation) * q : q;

        /// <summary>
        /// The editor camera's own limits (VABCamera/SPHCamera max distance and height range, EditorBounds camera distance and
        /// offset box) grown to the design's bounds plus a margin, frozen parts and grabbed asteroids included, the way a bigger
        /// hangar gives the stock camera bigger limits. Never shrunk below the hosted defaults.
        /// </summary>
        /// <summary>The build area's bounds in editor space (its displayed mesh): the camera's framing and limits come from
        /// it only, never from the design (a grabbed 1 km asteroid would zoom the camera far out).</summary>
        internal static bool AreaBounds(out Vector3 lo, out Vector3 hi, out float reach)
        {
            lo = hi = Vector3.zero; reach = 0f;
            var s = DesignSession.Instance;
            if (s == null || s.Volume == null || s.Port == null) return false;
            s.Port.GetFrame(out var fp, out var fr);
            var m = Matrix4x4.TRS(fp, fr, Vector3.one);
            bool any = false;
            foreach (var v in s.Volume.GetMesh(BuildAreaVisual.GroundDisplayHeight).Vertices)
            {
                var c = ToEditor(m.MultiplyPoint3x4(BuildAreaCollector.ToVector3(v)));
                if (!any) { lo = hi = c; any = true; }
                lo = Vector3.Min(lo, c); hi = Vector3.Max(hi, c);
                reach = Mathf.Max(reach, c.magnitude);
            }
            return any;
        }

        internal static void FitCameraToDesign(string why)
        {
            var el = EditorLogic.fetch;
            var ec = EditorCamera.Instance;
            if (!Hosting || el == null || ec == null || el.ship == null || el.ship.Parts.Count == 0) return;
            if (!AreaBounds(out var lo, out var hi, out float reach)) return;
            const float margin = 10f;
            float size = (hi - lo).magnitude;
            var cam = ec.GetComponent<Camera>();
            float fit = KSPCameraUtil.GetDistanceToFit(Vector3.one * size, (cam != null ? cam.fieldOfView : 60f) * 0.4f);
            float maxD = Mathf.Max(reach + size * 0.5f, fit) + margin;
            float minH = Mathf.Min(-40f, lo.y - margin), maxH = Mathf.Max(60f, hi.y + margin);
            var vab = ec.GetComponent<VABCamera>();
            var sph = ec.GetComponent<SPHCamera>();
            if (vab != null) { vab.maxDistance = Mathf.Max(vab.maxDistance, maxD); vab.minHeight = Mathf.Min(vab.minHeight, minH); vab.maxHeight = Mathf.Max(vab.maxHeight, maxH); }
            if (sph != null) { sph.maxDistance = Mathf.Max(sph.maxDistance, maxD); sph.minHeight = Mathf.Min(sph.minHeight, minH); sph.maxHeight = Mathf.Max(sph.maxHeight, maxH); }
            var b = EditorBounds.Instance;
            if (b != null)
            {
                b.cameraMaxDistance = Mathf.Max(b.cameraMaxDistance, maxD);
                float ext = Mathf.Max(Mathf.Abs(lo.x), Mathf.Abs(hi.x), Mathf.Abs(lo.z), Mathf.Abs(hi.z)) + margin;
                var e = b.cameraOffsetBounds.extents;
                b.cameraOffsetBounds = new Bounds(b.cameraOffsetBounds.center, new Vector3(Mathf.Max(e.x, ext), Mathf.Max(e.y, (hi.y - lo.y) * 0.5f + margin), Mathf.Max(e.z, ext)) * 2f);
            }
            Log($"camera limits fitted to the build area ({why}): bounds {lo:F1}..{hi:F1}, max distance {(vab != null ? vab.maxDistance : sph != null ? sph.maxDistance : 0f):F1} m, "
                + $"height {(vab != null ? vab.minHeight : sph.minHeight):F1}..{(vab != null ? vab.maxHeight : sph.maxHeight):F1}, bounds distance {(b != null ? b.cameraMaxDistance : 0f):F1}");
        }

        /// <summary>EditorBounds for the hosted editor, in editor space around the port (the building normally provides it).</summary>
        internal static void CreateBounds()
        {
            if (EditorBounds.Instance != null || !Scene.IsValid()) return;
            var go = new GameObject("KSPShipyard editor bounds");
            SceneManager.MoveGameObjectToScene(go, Scene);
            var center = new GameObject("KSPShipyard scenery center");
            SceneManager.MoveGameObjectToScene(center, Scene);
            center.transform.SetParent(go.transform, false);
            var b = go.AddComponent<EditorBounds>();
            b.sceneryCenter = center.transform;
            // EditorLogic tests dragged parts against constructionBounds in world space: centred on the port. The camera fields
            // are used by VABCamera/SPHCamera in editor space (around the frame origin, see EditorHostPatches.CameraFrame).
            b.constructionBounds = new Bounds(Frame != null ? Frame.position : Vector3.zero, new Vector3(400, 400, 400));
            b.cameraOffsetBounds = new Bounds(Vector3.zero, new Vector3(60, 60, 60));
            b.cameraMaxDistance = 60f;
            b.cameraMinDistance = 2f;
            b.cameraStartDistance = 15f;
            b.rootPartSpawnPoint = new Vector3(0, 2, 0);
            Log("EditorBounds created around the port");
        }

        internal static float SetTimeScaleGuard
        {
            set
            {
                if (Hosting && !Restoring)
                {
                    if (value != Time.timeScale) Debug.Log($"[{"BaseFoundation"}] hosted editor: blocked Time.timeScale = {value} (stays {Time.timeScale})");
                    return;
                }
                Time.timeScale = value;
            }
        }


        /// <summary>The hosted editor is opening: from the request until a few frames after it is ready.</summary>
        public static bool Opening => Hosting && runner != null && !runner.closing && (!Ready || Time.frameCount <= readyFrame + 5);
        private static int readyFrame = int.MaxValue - 100;
        /// <summary>Panel transitions started while opening (for checks).</summary>
        public static readonly List<string> OpeningPanelMoves = new List<string>();

    }
}
