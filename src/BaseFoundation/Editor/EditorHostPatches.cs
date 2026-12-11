using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using EditorGizmos;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Patches that keep everything in the additively loaded editor scene that isn't the build tool from starting or from
    /// mattering (PLAN §3, M4a). Each does nothing unless <see cref="EditorHost.Hosting"/>.
    /// </summary>
    internal static class EditorHostPatches
    {
        private static bool Hosting => EditorHost.Hosting;
        private static void Log(string s) => Debug.Log($"[{"BaseFoundation"}] hosted editor: {s}");

        private static void Suppress(Component c, string what)
        {
            EditorHost.Suppressed.Add(what);
            Log("suppressed " + what + " (flight already has one)");
            UnityEngine.Object.Destroy(c);
        }

        /// <summary>KSP's AddonLoader starts the addons for the scene's startup on every scene load, additive ones included:
        /// for the editor scene that would start a second Scatterer, Kopernicus, EVE, Parallax and the editor addons in flight.</summary>
        [HarmonyPatch(typeof(AddonLoader), "OnSceneLoaded")]
        private static class NoAddonsForEditorScene
        {
            private static bool Prefix(Scene scene, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive) return true;
                Log($"AddonLoader skipped for additive scene '{scene.name}'");
                return false;
            }
        }

        /// <summary>
        /// Every SceneManager.sceneLoaded subscriber would react to the editor scene as if the game had changed scene: KSP's
        /// AddonLoader (starts a second Scatterer, Kopernicus, EVE...), FlightCamera (turns the flight cameras off), Parallax
        /// (disables its terrain on every body), PlanetariumCamera, UIMasterController and others. While hosting, an additive
        /// load notifies only the host.
        /// </summary>
        [HarmonyPatch(typeof(SceneManager), "Internal_SceneLoaded")]
        private static class MuteSceneLoaded
        {
            private static bool Prefix(Scene scene, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive) return true;
                Log($"scene '{scene.name}' loaded additively: other sceneLoaded listeners not notified");
                EditorHost.SceneLoaded(scene, mode);
                return false;
            }
        }

        /// <summary>EditorDriver.Awake switches RenderSettings to the building's custom reflection mode: flight's stays.</summary>
        [HarmonyPatch(typeof(EditorDriver), "Awake")]
        private static class DriverAwake
        {
            private static void Prefix(out UnityEngine.Rendering.DefaultReflectionMode __state) => __state = RenderSettings.defaultReflectionMode;

            private static void Postfix(UnityEngine.Rendering.DefaultReflectionMode __state)
            {
                if (!Hosting) return;
                RenderSettings.defaultReflectionMode = __state;
                Log("EditorDriver.Awake ran (scenery load skipped, reflection mode kept at " + __state + ")");
            }
        }

        /// <summary>EditorDriver.Start reloads "persistent", sets up launch sites, waits for the building and sets its reflection.
        /// None of that is the build tool: only the facility's symmetry and part orientation are applied.</summary>
        [HarmonyPatch(typeof(EditorDriver), "Start")]
        private static class DriverStart
        {
            private static bool Prefix(ref IEnumerator __result)
            {
                if (!Hosting) return true;
                var el = EditorLogic.fetch;
                if (el != null)
                {
                    bool sph = EditorDriver.editorFacility == EditorFacility.SPH;
                    el.symmetryMethod = sph ? SymmetryMethod.Mirror : SymmetryMethod.Radial;
                    // The editor's world axes are the port frame's (up = the port's outward axis): new parts' default orientation and
                    // the WASDQE rotation axes (EditorLogicBase.partRotationInputUpdate, relative to vesselRotation) are the VAB's/SPH's,
                    // relative to the build port.
                    var stock = sph ? Quaternion.Euler(90f, 0f, 0f) : Quaternion.identity;
                    el.vesselRotation = EditorHost.Frame != null ? EditorHost.Frame.rotation * stock : stock;
                }
                Log("EditorDriver.Start skipped (no save reload, no launch-site setup, no scenery wait)");
                __result = Empty();
                return false;
            }

            private static IEnumerator Empty() { yield break; }
        }

        /// <summary>Calls to Time.timeScale's setter in EditorLogic.Start go through the freeze guard.</summary>
        [HarmonyPatch]
        private static class LogicStartTimeScale
        {
            private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(EditorLogic), "Start"));

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var setter = AccessTools.PropertySetter(typeof(Time), nameof(Time.timeScale));
                var guard = AccessTools.PropertySetter(typeof(EditorHost), nameof(EditorHost.SetTimeScaleGuard));
                foreach (var ci in code)
                {
                    if (ci.Calls(setter)) ci.operand = guard;
                    yield return ci;
                }
            }
        }

        /// <summary>
        /// In stock the editor UI's opening panel moves (the cargo panel going out, the parts list coming in) happen behind the
        /// loading screen, so the first frame you see has every panel in its end state. While the hosted editor opens (no loading
        /// screen: the live world shows), a panel transition shows its end position at once (its slide then has nowhere to go and
        /// finishes with all of its completion effects).
        /// </summary>
        [HarmonyPatch(typeof(KSP.UI.UIPanelTransition), nameof(KSP.UI.UIPanelTransition.Transition), new[] { typeof(string), typeof(System.Action) })]
        private static class PanelsStartInEndState
        {
            private static readonly AccessTools.FieldRef<KSP.UI.UIPanelTransition, Vector2> panelPosition =
                AccessTools.FieldRefAccess<KSP.UI.UIPanelTransition, Vector2>("panelPosition");

            private static void Postfix(KSP.UI.UIPanelTransition __instance, string stateName)
            {
                if (!EditorHost.Opening || __instance.panelTransform == null || __instance.states == null) return;
                foreach (var st in __instance.states)
                    if (st != null && st.name == stateName)
                    {
                        __instance.panelTransform.anchoredPosition = st.position;
                        panelPosition(__instance) = st.position;
                        EditorHost.OpeningPanelMoves.Add(__instance.name + "→" + stateName);
                        return;
                    }
            }
        }

        /// <summary>
        /// VABCamera/SPHCamera work in "editor space" (up = +Y, around the origin). While hosted their pivot is kept in editor
        /// space for the duration of UpdateCamera and placed in the world through the port frame afterwards.
        /// </summary>
        private static class CameraFrame
        {
            internal static readonly AccessTools.FieldRef<VABCamera, GameObject> vabPivot = AccessTools.FieldRefAccess<VABCamera, GameObject>("pivot");
            internal static readonly AccessTools.FieldRef<SPHCamera, GameObject> sphPivot = AccessTools.FieldRefAccess<SPHCamera, GameObject>("pivot");

            internal static void Before(GameObject pivot)
            {
                if (!Hosting || pivot == null || EditorHost.Frame == null) return;
                var t = pivot.transform;
                t.SetPositionAndRotation(EditorHost.ToEditor(t.position), EditorHost.ToEditor(t.rotation));
            }

            internal static void After(GameObject pivot)
            {
                if (!Hosting || pivot == null || EditorHost.Frame == null) return;
                var t = pivot.transform;
                t.SetPositionAndRotation(EditorHost.ToWorld(t.position), EditorHost.ToWorld(t.rotation));
            }
        }

        [HarmonyPatch(typeof(VABCamera), "UpdateCamera")]
        private static class VabFrame
        {
            private static void Prefix(VABCamera __instance) => CameraFrame.Before(CameraFrame.vabPivot(__instance));
            private static void Postfix(VABCamera __instance) => CameraFrame.After(CameraFrame.vabPivot(__instance));
        }

        [HarmonyPatch(typeof(SPHCamera), "Update")]  // SPHCamera updates its pivot inline in Update
        private static class SphFrame
        {
            private static void Prefix(SPHCamera __instance, out Vector3 __state)
            {
                __state = new Vector3(__instance.camHdg, __instance.camPitch, __instance.scrollHeight);
                CameraFrame.Before(CameraFrame.sphPivot(__instance));
            }

            private static void Postfix(SPHCamera __instance, Vector3 __state)
            {
                // Arrow keys pan in the terrain plane (DesignSession.Update), so don't let SPHCamera rotate or change height on arrow keys.
                if (Hosting && (Input.GetKey(KeyCode.UpArrow) || Input.GetKey(KeyCode.DownArrow)
                    || Input.GetKey(KeyCode.LeftArrow) || Input.GetKey(KeyCode.RightArrow)))
                {
                    __instance.camHdg = __state.x;
                    __instance.camPitch = __state.y;
                    __instance.scrollHeight = __state.z;
                }
                CameraFrame.After(CameraFrame.sphPivot(__instance));
            }
        }

        /// <summary>
        /// The held part's drag plane (EditorLogic.dragOverPlane, CenterDragPlane) is worked out in the VAB's world, up = +Y and
        /// the floor at y = 0. While hosted its centre is kept in editor space and the plane found there, so a part from the
        /// list or a merged craft follows the cursor as in the VAB. In flight's world coordinates the plane fell anywhere: a
        /// merged craft was left off screen, where its craft file put it.
        /// </summary>
        private static class DragPlaneFrame
        {
            private static readonly AccessTools.FieldRef<EditorLogic, Vector3> center = AccessTools.FieldRefAccess<EditorLogic, Vector3>("dragPlaneCenter");
            private static readonly AccessTools.FieldRef<EditorLogic, Vector3> grabOffset = AccessTools.FieldRefAccess<EditorLogic, Vector3>("selPartGrabOffset");
            private static readonly AccessTools.FieldRef<EditorLogic, Ray> ray = AccessTools.FieldRefAccess<EditorLogic, Ray>("ray");

            [HarmonyPatch(typeof(EditorLogic), "CenterDragPlane")]
            private static class Center
            {
                private static bool Prefix(EditorLogic __instance, Vector3 pos)
                {
                    if (!Hosting || EditorHost.Frame == null) return true;
                    var e = EditorHost.ToEditor(pos);
                    center(__instance) = new Vector3(e.x, 0f, e.z);
                    return false;
                }
            }

            /// <summary>Stock dragOverPlane with the camera, the ray and the plane centre in editor space.</summary>
            [HarmonyPatch(typeof(EditorLogic), "dragOverPlane")]
            private static class Drag
            {
                private static bool Prefix(EditorLogic __instance, out Vector3 position, ref bool __result)
                {
                    position = Vector3.zero;
                    if (!Hosting || EditorHost.Frame == null || __instance.editorCamera == null) return true;
                    var cam = __instance.editorCamera.transform;
                    var r = __instance.editorCamera.ScreenPointToRay(Input.mousePosition);
                    ray(__instance) = r;
                    Vector3 c = center(__instance), camE = EditorHost.ToEditor(cam.position), dir = EditorHost.ToEditor(Quaternion.identity) * r.direction;
                    float dist = Vector3.Distance(camE, c);
                    Vector3 toC = (c - camE).normalized;
                    var hdg = Quaternion.Euler(0f, Mathf.Atan2(c.x - camE.x, c.z - camE.z) * Mathf.Rad2Deg, 0f) * Vector3.forward;
                    float elev = Mathf.PI / 2f - Mathf.Acos(Vector3.Dot(toC, hdg));
                    float h = dist * Mathf.Sin(elev);
                    float along = h * Mathf.Tan(Mathf.Acos(Vector3.Dot(dir, hdg)));
                    float d = Mathf.Sqrt(h * h + along * along);
                    position = cam.position + r.direction * d - grabOffset(__instance);
                    __result = __instance.editorBounds.Contains(position);
                    return false;
                }
            }
        }

        /// <summary>
        /// On a load or merge (onEditorLoad) VABCamera/SPHCamera set their height to the ship's centre: ShipConstruction.FindCraftCenter
        /// is in world coordinates, which are the VAB's own in the stock editor. While hosted the centre is taken in editor space
        /// (the camera's), as in the VAB; the flight world's y threw the camera to an unrelated height.
        /// </summary>
        [HarmonyPatch]
        private static class CameraOnLoad
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(VABCamera), "SetInitialCameraPosition");
                yield return AccessTools.Method(typeof(SPHCamera), "SetInitialCameraPosition");
            }

            private static bool Prefix(Component __instance)
            {
                var el = EditorLogic.fetch;
                if (!Hosting || EditorHost.Frame == null || el == null || el.ship == null || el.ship.Parts.Count == 0) return true;
                EditorHost.FitCameraToDesign("load");
                // framed on the build area, not the craft (a grabbed asteroid can be a kilometre across)
                if (!EditorHost.AreaBounds(out var lo, out var hi, out _)) return true;
                var c = (lo + hi) * 0.5f;
                float fit = KSPCameraUtil.GetDistanceToFit(hi - lo, __instance.GetComponent<Camera>().fieldOfView * 0.4f);
                if (__instance is VABCamera vab) vab.PlaceCamera(Vector3.up * c.y, Mathf.Max(fit, vab.camInitialMinDistance));
                else if (__instance is SPHCamera sph) sph.PlaceCamera(Vector3.up * c.y, fit);
                Log($"camera placed on the build area's centre in editor space (height {c.y:F1} m) after a load or merge");
                return false;
            }
        }

        // ---- duplicate singletons from the editor scene: flight already has them ----

        /// <summary>
        /// The editor's own StageManager (its staging list) runs while hosted: flight's stays alive but is set aside (its UI is
        /// hidden with the rest of flight's) and is the instance again on close (PLAN §3: the editor's staging editor).
        /// </summary>
        [HarmonyPatch(typeof(KSP.UI.Screens.StageManager), "Awake")]
        private static class EditorStageManager
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(KSP.UI.Screens.StageManager __instance)
            {
                var cur = KSP.UI.Screens.StageManager.Instance;
                if (!Hosting || cur == null || cur == __instance || EditorHost.FlightStageManager != null) return;
                EditorHost.FlightStageManager = cur;
                AccessTools.Property(typeof(KSP.UI.Screens.StageManager), "Instance").SetValue(null, null, null);
                Log("editor StageManager takes over while hosted (flight's set aside)");
            }
        }

        [HarmonyPatch(typeof(Expansions.Serenity.RoboticControllerManager), "Awake")]
        private static class DupRoboticControllerManager
        {
            private static bool Prefix(Expansions.Serenity.RoboticControllerManager __instance)
            {
                if (!Hosting || Expansions.Serenity.RoboticControllerManager.Instance == null || Expansions.Serenity.RoboticControllerManager.Instance == __instance) return true;
                Suppress(__instance, "RoboticControllerManager");
                return false;
            }
        }

        [HarmonyPatch(typeof(UIPartActionControllerInventory), "Awake")]
        private static class DupPawInventory
        {
            private static bool Prefix(UIPartActionControllerInventory __instance)
            {
                if (!Hosting || UIPartActionControllerInventory.Instance == null || UIPartActionControllerInventory.Instance == __instance) return true;
                Suppress(__instance, "UIPartActionControllerInventory");
                return false;
            }
        }

        [HarmonyPatch(typeof(UIPartActionControllerInventory), "UpdateCursorOverPAWs")]
        private static class SafePawInventoryUpdate
        {
            // Cargo/Inventory is unused in BaseFoundation; avoid NRE inside UIPartActionController.Update that breaks PAW right-clicks.
            private static bool Prefix() => !Hosting;
        }

        [HarmonyPatch(typeof(UIPartActionControllerSpawner), "Start")]
        private static class DupPawController
        {
            private static bool Prefix(UIPartActionControllerSpawner __instance)
            {
                if (!Hosting || UIPartActionController.Instance == null) return true;
                Suppress(__instance, "UIPartActionController (spawner)");
                return false;
            }
        }

        /// <summary>The flight StageManager listens to editor events too: while hosted they must not touch flight staging.</summary>
        [HarmonyPatch]
        private static class FlightStagingIgnoresEditor
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { "OnEditorStarted", "OnEditorPodSelected", "OnEditorPartPicked", "OnEditorPartPlaced", "OnEditorPodDeleted",
                    "OnEditorPartDeleted", "OnEditorRestoreState", "OnEditorLoad" })
                {
                    var m = AccessTools.Method(typeof(KSP.UI.Screens.StageManager), n);
                    if (m != null) yield return m;
                }
            }

            private static bool Prefix(KSP.UI.Screens.StageManager __instance) => !Hosting || __instance != EditorHost.FlightStageManager;
        }

        /// <summary>EditorDriver.Awake loads the VAB/SPH building additively: never while hosted.</summary>
        [HarmonyPatch(typeof(SceneManager), nameof(SceneManager.LoadScene), new[] { typeof(string), typeof(LoadSceneMode) })]
        private static class SkipScenery
        {
            private static bool Prefix(string sceneName, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive || (sceneName != "VABscenery" && sceneName != "SPHscenery")) return true;
                Log($"SKIPPED scenery scene '{sceneName}' (no building in flight)");
                return false;
            }
        }

        // ---- the design root is the build port (PLAN §8): it can't be picked up, deleted or re-rooted ----

        private static bool IsRoot(Part p) => Hosting && p != null && p == EditorLogic.RootPart;

        /// <summary>Picking never returns the root, nor anything that isn't a design part.</summary>
        [HarmonyPatch(typeof(EditorLogic), "pickPart")]
        private static class LockRootPick
        {
            private static void Postfix(ref Part __result)
            {
                if (!Hosting || __result == null) return;
                if (!IsDesignPart(__result)) __result = null;
                else if (RefitState.FrozenNow(__result))
                {
                    // pickPart also runs for hover; stock picks on the button's release (or press while holding), so a click
                    // is either edge of the left button in this frame.
                    if (Input.GetMouseButtonDown(0) || Input.GetMouseButtonUp(0)) FrozenRefused(__result, "pick");
                    __result = null;
                }
            }
        }

        private static float frozenMsgAt = -1f;

        /// <summary>A change to a frozen part was refused: says so on screen, at most every 2 s (PLAN §14).</summary>
        private static void FrozenRefused(Part p, string what)
        {
            if (Time.unscaledTime < frozenMsgAt) return;
            frozenMsgAt = Time.unscaledTime + 2f;
            ScreenMessages.PostScreenMessage(Loc.T("#KSPShipyard_PartFrozen"), 3f, ScreenMessageStyle.UPPER_CENTER);
            Log($"{what} of frozen part {p?.partInfo?.name} refused");
        }

        /// <summary>The prefix result for a refusable action on <paramref name="p"/>; a frozen part also gets the message.</summary>
        private static bool AllowOrTell(Part p, bool allowed, string what)
        {
            if (!allowed && RefitState.FrozenNow(p)) FrozenRefused(p, what);
            return allowed;
        }

        /// <summary>Not changeable in the hosted editor: the root, and a refit's frozen parts (PLAN §14).</summary>
        private static bool Locked(Part p) => IsRoot(p) || RefitState.FrozenNow(p);

        private static bool Editable(Part p) => !Hosting || (IsDesignPart(p) && !RefitState.FrozenNow(p));

        /// <summary>A design part (not the root, which is the real build port, and never a flight part). Loose parts dropped
        /// unattached count too: in stock they aren't in the ship but stay pickable (and open part menus).</summary>
        internal static bool IsDesignPart(Part p)
        {
            var el = EditorLogic.fetch;
            if (p == null || p == EditorLogic.RootPart || el == null || el.ship == null) return false;
            if (el.ship.parts.Contains(p)) return true;
            // Flight parts belong to a loaded vessel; editor parts have none.
            return p.vessel == null || !FlightGlobals.VesselsLoaded.Contains(p.vessel);
        }

        /// <summary>While hosted only design parts open part menus: the build port (the proxy root on it) and the construction
        /// craft are flight parts and don't respond to clicks.</summary>
        [HarmonyPatch(typeof(UIPartActionController), "SelectPart", new[] { typeof(Part), typeof(bool), typeof(bool) })]
        private static class NoFlightPartMenuSelect
        {
            private static bool Prefix(Part part) => AllowOrTell(part, Editable(part), "part menu");
        }

        [HarmonyPatch(typeof(UIPartActionController), nameof(UIPartActionController.SpawnPartActionWindow), new[] { typeof(Part) })]
        private static class NoFlightPartMenuSpawn
        {
            private static bool Prefix(Part part) => Editable(part);
        }

        [HarmonyPatch(typeof(UIPartActionController), nameof(UIPartActionController.SpawnPartActionWindow), new[] { typeof(Part), typeof(bool) })]
        private static class NoFlightPartMenuSpawn2
        {
            private static bool Prefix(Part part) => Editable(part);
        }

        [HarmonyPatch(typeof(EditorLogic), "deletePart")]
        private static class LockRootDelete
        {
            private static bool Prefix(Part part) => AllowOrTell(part, !Locked(part), "delete");
        }

        [HarmonyPatch(typeof(EditorLogic), "deletePartAndSymmetryParts")]
        private static class LockRootDeleteSym
        {
            private static bool Prefix(Part part) => AllowOrTell(part, !Locked(part) && (part == null || !part.symmetryCounterparts.Any(Locked)), "delete");
        }

        /// <summary>
        /// Only the attached design keeps the port proxy as its root. A detached or held subassembly (a merged craft or
        /// subassembly not yet placed, a dropped loose part with children, a selected part) is re-rooted as in stock.
        /// </summary>
        [HarmonyPatch(typeof(EditorReRootUtil), nameof(EditorReRootUtil.MakeRoot))]
        private static class LockReRoot
        {
            private static bool Prefix(Part newRoot, Part oldRoot, ref bool __result)
            {
                if (!Hosting || !ReRootsAttachedDesign(newRoot, oldRoot)) return true;
                ScreenMessages.PostScreenMessage(Loc.T("#KSPShipyard_PortStaysRoot"), 4f, ScreenMessageStyle.UPPER_CENTER);
                Log($"re-root of the attached design refused ({(newRoot != null ? newRoot.partInfo.name : "-")}): the build port stays its root");
                __result = false;
                return false;
            }
        }

        /// <summary>The re-root would change the root of the ship on the port (not of a detached or held subassembly).</summary>
        internal static bool ReRootsAttachedDesign(Part newRoot, Part oldRoot)
        {
            var el = EditorLogic.fetch;
            var root = EditorLogic.RootPart;
            if (oldRoot != null && oldRoot == root) return true;
            if (el == null || el.ship == null) return false;
            return newRoot != null && newRoot != root && el.ship.parts.Contains(newRoot) && newRoot.localRoot == root;
        }

        /// <summary>
        /// Load asks to save unsaved changes when the ship has parts (stock: ship.parts.Count &gt; 0). Hosted, the ship always
        /// holds the port proxy: with nothing else on the port it counts as empty and Load opens the craft browser at once.
        /// </summary>
        [HarmonyPatch(typeof(EditorLogic), "loadShip")]
        private static class LoadOnEmptyPortNoPrompt
        {
            private static readonly AccessTools.FieldRef<EditorLogic, int> savedAt = AccessTools.FieldRefAccess<EditorLogic, int>("undoIndexAtLastSave");
            private static readonly AccessTools.FieldRef<EditorLogic, int> level = AccessTools.FieldRefAccess<EditorLogic, int>("undoLevel");

            private static void Prefix(EditorLogic __instance)
            {
                if (!Hosting || __instance == null || __instance.ship == null) return;
                var root = EditorLogic.RootPart;
                if (__instance.ship.parts.Any(p => p != null && p != root)) return;
                if (savedAt(__instance) != level(__instance))
                {
                    Log("Load: nothing on the port besides the proxy root; no unsaved-changes prompt");
                    savedAt(__instance) = level(__instance);
                }
            }
        }

        [HarmonyPatch(typeof(EditorLogic), "NewShip")]
        private static class BlockNew
        {
            private static bool Prefix() => !Hosting;
        }

        /// <summary>Load would replace the port root; merging (onto the port) stays allowed (loading craft is M4c).</summary>
        [HarmonyPatch(typeof(EditorLogic), "ShipToLoadSelected", new[] { typeof(string), typeof(KSP.UI.Screens.CraftBrowserDialog.LoadType) })]
        private static class BlockLoadPath
        {
            private static bool Prefix(KSP.UI.Screens.CraftBrowserDialog.LoadType loadType) => AllowLoad(loadType);
        }

        [HarmonyPatch(typeof(EditorLogic), "ShipToLoadSelected", new[] { typeof(ConfigNode), typeof(KSP.UI.Screens.CraftBrowserDialog.LoadType) })]
        private static class BlockLoadNode
        {
            private static bool Prefix(KSP.UI.Screens.CraftBrowserDialog.LoadType loadType) => AllowLoad(loadType);
        }

        private static bool AllowLoad(KSP.UI.Screens.CraftBrowserDialog.LoadType loadType)
        {
            if (!Hosting || loadType != KSP.UI.Screens.CraftBrowserDialog.LoadType.Normal) return true;
            InputLockManager.RemoveControlLock("EditorLogic_dialog_softLock");
            EditorLogic.fetch.Unlock("EditorLogic_loadDialog");
            ScreenMessages.PostScreenMessage(Loc.T("#KSPShipyard_UseMerge"), 5f, ScreenMessageStyle.UPPER_CENTER);
            return false;
        }

        /// <summary>VAB/SPH style is per port (PLAN §6): switching keeps the design and reopens in the other style.</summary>
        /// <summary>
        /// Building sideways (PLAN §6.3): stock orients new parts from the list (SpawnPart, SetIconAsPart, SpawnConstruct) by the
        /// root part's rotation and makes mirror and world-axis radial symmetry around the root's axes. The root is the build port,
        /// whose axis is the editor's up only when building along it; while the frame is turned, these reads of the root's
        /// transform get a stand-in with the root's position and the root's rotation turned the same way as the frame, so new
        /// parts and symmetry follow the design frame as they follow the port frame when building along the port.
        /// </summary>
        [HarmonyPatch]
        private static class RootFrameReads
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { "SpawnPart", "SetIconAsPart", "SpawnConstruct", "UpdateSymmetry", "UpdateChildMirrorSymmetry" })
                {
                    var m = AccessTools.Method(typeof(EditorLogic), n);
                    if (m != null) yield return m;
                }
            }

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                var root = AccessTools.Field(typeof(EditorLogic), "rootPart");
                var getT = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
                var helper = AccessTools.Method(typeof(RootFrameReads), nameof(RootTransform));
                var list = code.ToList();
                int n = 0;
                for (int i = 1; i < list.Count; i++)
                    if (list[i - 1].LoadsField(root) && list[i].Calls(getT)) { list[i] = new CodeInstruction(OpCodes.Call, helper).MoveLabelsFrom(list[i]); n++; }
                Debug.Log($"[{"BaseFoundation"}] design frame: {n} root transform read(s) in EditorLogic.{original.Name} follow the frame");
                return list;
            }

            private static GameObject standIn;

            internal static Transform RootTransform(Part root)
            {
                var t = root.transform;
                var port = EditorHost.Port;
                if (!Hosting || port == null || !port.buildSideways || EditorHost.Frame == null) return t;
                if (standIn == null) { standIn = new GameObject("KSPShipyard root frame") { hideFlags = HideFlags.HideAndDontSave }; UnityEngine.Object.DontDestroyOnLoad(standIn); }
                port.GetFrame(out _, out var fr);
                standIn.transform.SetPositionAndRotation(t.position, EditorHost.Frame.rotation * Quaternion.Inverse(fr) * t.rotation);
                return standIn.transform;
            }
        }

        [HarmonyPatch(typeof(EditorLogic), nameof(EditorLogic.SwitchEditor))]
        private static class SwitchStyle
        {
            private static bool Prefix()
            {
                if (!Hosting) return true;
                DesignSession.Instance?.SwitchStyle();
                return false;
            }
        }

        // ---- editor-scene context (HighLogic scene flags) for the build tool's own code while hosted ----

        /// <summary>
        /// Editor parts (no vessel), the part action windows and the editor's staging list run in the editor's scene context
        /// while hosted: KSP's code there branches on HighLogic.LoadedSceneIsEditor (part module start state, editor-mode
        /// part menu entries, staging). Flight's code and every visual mod keep seeing the flight scene.
        /// </summary>
        internal static class EditorScope
        {
            private static int depth;
            private static GameScenes scene;
            private static bool isEditor, isFlight;

            public static bool Active => depth > 0;

            public static void Enter()
            {
                if (depth++ > 0) return;
                scene = HighLogic.LoadedScene; isEditor = HighLogic.LoadedSceneIsEditor; isFlight = HighLogic.LoadedSceneIsFlight;
                HighLogic.LoadedScene = GameScenes.EDITOR;
                HighLogic.LoadedSceneIsEditor = true;
                HighLogic.LoadedSceneIsFlight = false;
                // Not paused, as in the VAB (Part.Update and other editor paths return at once while FlightDriver.Pause); the
                // flight world itself stays paused and held (WorldFreeze).
                paused = FlightDriver.Pause;
                if (paused) SetPause(false);
            }

            private static bool paused;
            private static readonly FieldInfo pauseField = AccessTools.Field(typeof(FlightDriver), "pause");
            /// <summary>FlightDriver.pause set directly: the scope is entered and left around every design part module's Update,
            /// FixedUpdate and LateUpdate, and FieldInfo.SetValue boxed and allocated on each (GC stutter with many parts).</summary>
            private static readonly Action<bool> setPause = StaticSetter(pauseField);

            private static Action<bool> StaticSetter(FieldInfo f)
            {
                if (f == null) return null;
                var dm = new DynamicMethod("KSPShipyard_set_" + f.Name, null, new[] { typeof(bool) }, typeof(EditorHostPatches).Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stsfld, f);
                il.Emit(OpCodes.Ret);
                return (Action<bool>)dm.CreateDelegate(typeof(Action<bool>));
            }

            private static void SetPause(bool on) { if (setPause != null) setPause(on); else pauseField?.SetValue(null, on); }

            public static void Exit()
            {
                if (depth == 0 || --depth > 0) return;
                HighLogic.LoadedScene = scene;
                HighLogic.LoadedSceneIsEditor = isEditor;
                HighLogic.LoadedSceneIsFlight = isFlight;
                if (paused) SetPause(true);
            }

            // Prefix/finalizer pairs; __state says whether this call entered the scope.
            internal static void PartPrefix(Part __instance, out bool __state)
            {
                __state = Hosting && __instance != null && __instance.vessel == null;
                if (__state) Enter();
            }

            internal static void AlwaysPrefix(out bool __state)
            {
                __state = Hosting;
                if (__state) Enter();
            }

            internal static void StagePrefix(object __instance, out bool __state)
            {
                __state = Hosting && EditorHost.FlightStageManager != null && !ReferenceEquals(__instance, EditorHost.FlightStageManager);
                if (__state) Enter();
            }

            internal static void Finalizer(bool __state) { if (__state) Exit(); }

            internal static void ModuleMessagePrefix(PartModule __instance, out bool __state)
            {
                __state = Hosting && __instance != null && __instance.part != null && __instance.part.vessel == null;
                if (__state) Enter();
            }

            internal static void PauseMenuPrefix(out bool __state)
            {
                __state = Hosting && depth == 0 && FlightDriver.Pause && !PauseMenu.isOpen;
                if (__state) SetPause(false);
            }

            internal static void PauseMenuFinalizer(bool __state)
            {
                // Display() paused the stock way inside (pause stays on); otherwise the pause flag goes back on.
                if (__state && !FlightDriver.Pause) SetPause(true);
            }

            internal static void PartStartMoveNextPrefix(object __instance, out bool __state)
            {
                var p = partStartThis != null ? partStartThis.GetValue(__instance) as Part : null;
                __state = Hosting && p != null && p.vessel == null;
                if (__state) Enter();
            }

            private static FieldInfo partStartThis, hoverThis;

            internal static void HoverMoveNextPrefix(object __instance, out bool __state)
            {
                var p = hoverThis != null ? hoverThis.GetValue(__instance) as Part : null;
                __state = Hosting && p != null && p.vessel == null;
                if (__state) Enter();
            }

            private static readonly Dictionary<System.Type, FieldInfo> appCoroutineThis = new Dictionary<System.Type, FieldInfo>();

            private static bool InEditorScene(Component c) => c != null && EditorHost.Scene.IsValid() && c.gameObject.scene == EditorHost.Scene;

            private static readonly Dictionary<System.Type, FieldInfo> dvRef = new Dictionary<System.Type, FieldInfo>();
            private static readonly Dictionary<System.Type, FieldInfo> dvCoroutineThis = new Dictionary<System.Type, FieldInfo>();

            private static readonly FieldInfo dvVessel = AccessTools.Field(typeof(VesselDeltaV), "_vessel");
            private static readonly FieldInfo dvShip = AccessTools.Field(typeof(VesselDeltaV), "_ship");

            private static bool DesignDeltaV(object o)
            {
                if (o == null || !dvRef.TryGetValue(o.GetType(), out var f)) return false;
                var v = f == null ? o as VesselDeltaV : f.GetValue(o) as VesselDeltaV;
                // The private fields, not the (patched) Vessel/Ship getters: those would come back here.
                return v != null && dvVessel.GetValue(v) == null && dvShip.GetValue(v) != null;
            }

            internal static void DeltaVPrefix(object __instance, out bool __state)
            {
                __state = Hosting && DesignDeltaV(__instance);
                if (__state) Enter();
            }

            internal static void DeltaVCoroutinePrefix(object __instance, out bool __state)
            {
                __state = Hosting && dvCoroutineThis.TryGetValue(__instance.GetType(), out var f) && DesignDeltaV(f.GetValue(__instance));
                if (__state) Enter();
            }

            internal static void AppPrefix(Component __instance, out bool __state)
            {
                __state = Hosting && InEditorScene(__instance);
                if (__state) Enter();
            }

            internal static void AppCoroutinePrefix(object __instance, out bool __state)
            {
                __state = false;
                if (!Hosting || !appCoroutineThis.TryGetValue(__instance.GetType(), out var f)) return;
                __state = InEditorScene(f.GetValue(__instance) as Component);
                if (__state) Enter();
            }

            /// <summary>New design parts' modules wake in the editor context (TweakScale sets itself up in OnAwake only in the editor).</summary>
            internal static void ModuleAwakePrefix(PartModule __instance, out bool __state)
            {
                var p = Hosting && __instance != null ? __instance.GetComponent<Part>() : null;
                __state = p != null && p.vessel == null;
                if (__state) Enter();
            }

            internal static void Patch(Harmony harmony)
            {
                var fin = new HarmonyMethod(typeof(EditorScope), nameof(Finalizer));
                var names = new List<string>();
                void PatchAll(System.Type t, string prefix, System.Func<MethodInfo, bool> filter)
                {
                    int n = 0;
                    foreach (var m in AccessTools.GetDeclaredMethods(t))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null || !filter(m)) continue;
                        if (m.IsStatic && prefix != nameof(AlwaysPrefix)) continue;
                        try { harmony.Patch(m, prefix: new HarmonyMethod(typeof(EditorScope), prefix), finalizer: fin); n++; }
                        catch (System.Exception e) { Debug.LogWarning($"[{"BaseFoundation"}] editor scope: {t.Name}.{m.Name} not patched: {e.Message}"); }
                    }
                    names.Add(t.Name + " (" + n + ")");
                }
                // Part: its lifecycle (module start state, per-frame module updates) for design parts.
                var partNames = new HashSet<string> { "Awake", "ModulesOnStart", "ModulesOnStartFinished", "Update", "FixedUpdate", "LateUpdate" };
                PatchAll(typeof(Part), nameof(PartPrefix), m => partNames.Contains(m.Name));
                var start = AccessTools.Method(typeof(Part), "Start");
                var moveNext = start != null ? AccessTools.EnumeratorMoveNext(start) : null;
                if (moveNext != null)
                {
                    partStartThis = AccessTools.GetDeclaredFields(moveNext.DeclaringType).FirstOrDefault(f => f.FieldType == typeof(Part));
                    harmony.Patch(moveNext, prefix: new HarmonyMethod(typeof(EditorScope), nameof(PartStartMoveNextPrefix)), finalizer: fin);
                    names.Add("Part.Start");
                }
                // Hover highlight: Part.Update (not paused in the scope) runs the stock UpdateMouseOver for design parts; its
                // HandleMouseOver coroutine (the editor's highlight after end of frame) resumes in the editor context too.
                var hmo = AccessTools.Method(typeof(Part), "HandleMouseOver");
                var hmoNext = hmo != null ? AccessTools.EnumeratorMoveNext(hmo) : null;
                if (hmoNext != null)
                {
                    hoverThis = AccessTools.GetDeclaredFields(hmoNext.DeclaringType).FirstOrDefault(f => f.FieldType == typeof(Part));
                    harmony.Patch(hmoNext, prefix: new HarmonyMethod(typeof(EditorScope), nameof(HoverMoveNextPrefix)), finalizer: fin);
                    names.Add("Part.HandleMouseOver");
                }
                PatchAll(typeof(PartModule), nameof(ModuleAwakePrefix), m => m.Name == "Awake");
                // Every part module's own Unity messages (Update, FixedUpdate, LateUpdate: Unity calls them, not Part) on design
                // parts run in the editor context, not paused, as in the VAB (deploy animations finish their state machines
                // there: solar panels, legs, antennas, ModuleAnimateGeneric, mods' modules alike).
                var unityMsgs = new HashSet<string> { "Start", "OnDestroy", "Update", "FixedUpdate", "LateUpdate" };
                int modTypes = 0;
                foreach (var la in AssemblyLoader.loadedAssemblies)
                {
                    System.Type[] ts;
                    try { ts = la.assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); } catch { continue; }
                    foreach (var t in ts)
                    {
                        if (t == null || !typeof(PartModule).IsAssignableFrom(t) || t.ContainsGenericParameters) continue;
                        foreach (var m in AccessTools.GetDeclaredMethods(t))
                        {
                            if (m.IsStatic || m.IsAbstract || m.GetParameters().Length != 0 || !unityMsgs.Contains(m.Name) || m.GetMethodBody() == null) continue;
                            try { harmony.Patch(m, prefix: new HarmonyMethod(typeof(EditorScope), nameof(ModuleMessagePrefix)), finalizer: fin); modTypes++; }
                            catch (System.Exception e) { Debug.LogWarning($"[{"BaseFoundation"}] editor scope: {t.Name}.{m.Name} not patched: {e.Message}"); }
                        }
                    }
                }
                names.Add("part module Update/FixedUpdate/LateUpdate (" + modTypes + ")");
                // The pause menu (Escape) reads FlightDriver.Pause to decide whether Escape opens it: while hosted it opens as from
                // the stock editor (the world stays paused and held either way).
                harmony.Patch(AccessTools.Method(typeof(PauseMenu), "Update"), prefix: new HarmonyMethod(typeof(EditorScope), nameof(PauseMenuPrefix)), finalizer: new HarmonyMethod(typeof(EditorScope), nameof(PauseMenuFinalizer)));
                // Part action windows: everything they do while hosted is for design parts (flight is locked). That includes every
                // menu item type (stock and mods: variant selector, B9 subtype selector, TweakScale's scale edit, buttons...), so
                // field and event callbacks run with the editor context the modules expect.
                PatchAll(typeof(UIPartActionController), nameof(AlwaysPrefix), m => true);
                PatchAll(typeof(UIPartActionWindow), nameof(AlwaysPrefix), m => true);
                foreach (var la in AssemblyLoader.loadedAssemblies)
                {
                    System.Type[] ts;
                    try { ts = la.assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); } catch { continue; }
                    foreach (var t in ts)
                        if (t != null && typeof(UIPartActionItem).IsAssignableFrom(t) && !t.ContainsGenericParameters)
                        {
                            PatchAll(t, nameof(AlwaysPrefix), m => !m.IsStatic);
                        }
                }
                // The editor's own logic: everything EditorLogic does (spawning parts, attaching, loading and merging craft,
                // subassemblies) is the build tool and in stock only ever runs in the editor scene.
                PatchAll(typeof(EditorLogic), nameof(AlwaysPrefix), m => !m.IsStatic);
                // The editor's StageManager (instance methods on it; flight's stays in flight context).
                PatchAll(typeof(KSP.UI.Screens.StageManager), nameof(StagePrefix), m => !m.IsStatic);
                // The editor's launcher apps (Engineer's Report, Delta-V, ...; HostedLauncher spawns them into the editor scene):
                // what they show and test depends on the scene. Flight's instances of the same types stay in flight context.
                foreach (var t in typeof(KSP.UI.Screens.UIApp).Assembly.GetTypes())
                    if (typeof(KSP.UI.Screens.UIApp).IsAssignableFrom(t) && !t.ContainsGenericParameters)
                    {
                        PatchAll(t, nameof(AppPrefix), m => !m.IsStatic);
                        foreach (var m in AccessTools.GetDeclaredMethods(t))
                        {
                            if (m.ReturnType != typeof(System.Collections.IEnumerator)) continue;
                            var mn = AccessTools.EnumeratorMoveNext(m);
                            var self = mn != null ? AccessTools.GetDeclaredFields(mn.DeclaringType).FirstOrDefault(f => typeof(KSP.UI.Screens.UIApp).IsAssignableFrom(f.FieldType)) : null;
                            if (self == null) continue;
                            appCoroutineThis[mn.DeclaringType] = self;
                            harmony.Patch(mn, prefix: new HarmonyMethod(typeof(EditorScope), nameof(AppCoroutinePrefix)), finalizer: fin);
                        }
                    }
                // The design's delta-V calculation (VesselDeltaV for the editor's ShipConstruct and its stage/engine/part infos):
                // in stock it runs in the editor and branches on the scene throughout. Flight vessels' own stay in flight context.
                foreach (var t in typeof(VesselDeltaV).Assembly.GetTypes())
                {
                    if (t.ContainsGenericParameters || t.Namespace != null && t.Namespace.Length > 0 && t != typeof(VesselDeltaV)) continue;
                    if (t != typeof(VesselDeltaV) && !t.Name.StartsWith("DeltaV")) continue;
                    if (typeof(UnityEngine.Component).IsAssignableFrom(t) && t != typeof(VesselDeltaV) || t.IsValueType) continue;   // UI (apps are scoped above), structs
                    var vf = t == typeof(VesselDeltaV) ? null : AccessTools.GetDeclaredFields(t).FirstOrDefault(f => !f.IsStatic && f.FieldType == typeof(VesselDeltaV));
                    if (t != typeof(VesselDeltaV) && vf == null) continue;
                    dvRef[t] = vf;
                    PatchAll(t, nameof(DeltaVPrefix), m => !m.IsStatic);
                    foreach (var m in AccessTools.GetDeclaredMethods(t))
                    {
                        if (m.IsStatic || m.ReturnType != typeof(System.Collections.IEnumerator)) continue;
                        var mn = AccessTools.EnumeratorMoveNext(m);
                        var self = mn != null ? AccessTools.GetDeclaredFields(mn.DeclaringType).FirstOrDefault(f => f.FieldType == t) : null;
                        if (self == null) continue;
                        dvCoroutineThis[mn.DeclaringType] = self;
                        harmony.Patch(mn, prefix: new HarmonyMethod(typeof(EditorScope), nameof(DeltaVCoroutinePrefix)), finalizer: fin);
                    }
                }
                Debug.Log($"[{"BaseFoundation"}] editor scope patched: {string.Join(", ", names.ToArray())}");
            }
        }

        /// <summary>
        /// Absolute (world) gizmo mode: the editor's world axes are the port frame while hosted (the same frame WASDQE and the
        /// camera use), so the gizmo's axes follow it instead of the flight scene's world axes. Local mode follows the part.
        /// </summary>
        internal static void AlignWorldGizmo(Component g, Space space)
        {
            if (Hosting && g != null && space == Space.World && EditorHost.Frame != null && g.transform.rotation != EditorHost.Frame.rotation)
                g.transform.rotation = EditorHost.Frame.rotation;
        }

        [HarmonyPatch(typeof(GizmoOffset), nameof(GizmoOffset.Attach))]
        private static class OffsetAttach { private static void Postfix(GizmoOffset __result) => AlignWorldGizmo(__result, __result != null ? __result.CoordSpace : Space.Self); }

        [HarmonyPatch(typeof(GizmoOffset), nameof(GizmoOffset.SetCoordSystem))]
        private static class OffsetCoord { private static void Postfix(GizmoOffset __instance) => AlignWorldGizmo(__instance, __instance.CoordSpace); }

        /// <summary>
        /// The gizmos' Update is EVA construction's (it runs only when the loaded scene is flight): it moves the gizmo onto the
        /// part's transform every frame and turns it to the EVA vessel's root. In the editor it does nothing, so the gizmo stays
        /// on the point EditorLogic attached it to (the rotate gizmo on the attach node, not the part's origin). While hosted the
        /// scene is flight, so it is skipped: the gizmos behave as in the VAB.
        /// </summary>
        private static bool GizmoUpdatePrefix() => !Hosting;

        [HarmonyPatch(typeof(GizmoOffset), "Update")]
        private static class OffsetUpdate { private static bool Prefix() => GizmoUpdatePrefix(); }

        /// <summary>
        /// Children of PlanetRoot are placed anywhere on the planet surface (far from PlanetRoot's origin at 0,0,0).
        /// Stock EditorLogic.onOffsetGizmoUpdate clamps offsets to within ~2.5 m of the parent part's bounds, which
        /// snaps PlanetRoot children back toward (0,0,0) the instant you drag a GizmoOffset handle. Bypass the parent-bounds
        /// clamp for PlanetRoot children so they translate smoothly 1:1 with the gizmo handle.
        /// </summary>
        [HarmonyPatch(typeof(EditorLogic), "onOffsetGizmoUpdate")]
        private static class UnclampedPlanetRootOffset
        {
            private static readonly FieldInfo gizmoOffsetField = AccessTools.Field(typeof(EditorLogic), "gizmoOffset");

            private static bool Prefix(EditorLogic __instance, Vector3 dPos)
            {
                if (!Hosting || __instance == null) return true;
                Part sel = EditorLogic.SelectedPart;
                if (sel == null || DesignSession.PlanetRoot == null || sel.parent != DesignSession.PlanetRoot) return true;
                var gizmo = gizmoOffsetField?.GetValue(__instance) as GizmoOffset;
                if (gizmo == null) return true;
                sel.transform.position = gizmo.transform.position;
                sel.orgPos = DesignSession.PlanetRoot.transform.InverseTransformPoint(sel.transform.position);
                sel.attPos0 = sel.orgPos;
                sel.attPos = Vector3.zero;
                return false;
            }
        }

        [HarmonyPatch(typeof(GizmoRotate), nameof(GizmoRotate.Attach))]
        private static class RotateAttach { private static void Postfix(GizmoRotate __result) => AlignWorldGizmo(__result, __result != null ? __result.CoordSpace : Space.Self); }

        [HarmonyPatch(typeof(GizmoRotate), nameof(GizmoRotate.SetCoordSystem))]
        private static class RotateCoord { private static void Postfix(GizmoRotate __instance) => AlignWorldGizmo(__instance, __instance.CoordSpace); }

        [HarmonyPatch(typeof(GizmoRotate), "Update")]
        private static class RotateUpdate { private static bool Prefix() => GizmoUpdatePrefix(); }

        /// <summary>
        /// Kopernicus's asteroid spawner runs on real time (WaitForSecondsRealtime), so it would keep spawning and removing
        /// asteroids while the game is frozen, and a vessel created while hosted would lose its persistent id when the host
        /// restores flight's id table on close. It waits while the editor is hosted (its next round runs as usual).
        /// </summary>
        internal static void PatchAsteroidSpawner(Harmony harmony)
        {
            var t = AccessTools.TypeByName("Kopernicus.RuntimeUtility.DiscoverableObjects");
            var m = t != null ? AccessTools.Method(t, "UpdateAsteroid") : null;
            if (m == null) { Debug.Log($"[{"BaseFoundation"}] Kopernicus asteroid spawner not present"); return; }
            harmony.Patch(m, prefix: new HarmonyMethod(typeof(EditorHostPatches), nameof(NoAsteroidsWhileHosted)));
            Debug.Log($"[{"BaseFoundation"}] Kopernicus asteroid spawner held while the editor is hosted");
        }

        private static bool NoAsteroidsWhileHosted()
        {
            if (!Hosting) return true;
            Log("Kopernicus asteroid spawner round skipped (game frozen)");
            return false;
        }

        /// <summary>Nothing but closing may unpause while hosted (the pause menu, a mod, ...).</summary>
        [HarmonyPatch(typeof(FlightDriver), nameof(FlightDriver.SetPause))]
        private static class KeepPaused
        {
            private static bool Prefix(bool pauseState)
            {
                if (!Hosting || EditorHost.Restoring || pauseState) return true;
                // The pause menu closing: the world stays paused, but the stock pause lock its Display() set goes again, or the
                // editor's controls would stay locked.
                InputLockManager.RemoveControlLock("gamePause");
                Debug.LogWarning($"[{"BaseFoundation"}] hosted editor: blocked FlightDriver.SetPause(false) while the editor is open");
                return false;
            }
        }

        /// <summary>A save reload while hosted would replace the game under flight (the spike's failure).</summary>
        [HarmonyPatch(typeof(GamePersistence), nameof(GamePersistence.LoadGame), new[] { typeof(string), typeof(string), typeof(bool), typeof(bool) })]
        private static class NoLoadGame
        {
            private static bool Prefix(string filename, ref Game __result)
            {
                if (!Hosting) return true;
                Debug.LogWarning($"[{"BaseFoundation"}] hosted editor: blocked GamePersistence.LoadGame('{filename}') while the editor is open");
                __result = null;
                return false;
            }
        }
    }
}
