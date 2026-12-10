using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using EditorGizmos;
using HarmonyLib;
using KSP.UI.Screens;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Harmony patches for hosting KSP's editor scene additively in Flight, locked to SPH mode,
    /// with planet-surface raycasting for root/part placement.
    /// </summary>
    internal static class BaseEditorPatches
    {
        private static bool Hosting => BaseEditorHost.Hosting;
        private static void Log(string s) => Debug.Log("[BaseFoundation] editor: " + s);

        private static void Suppress(Component c, string what)
        {
            Log("suppressed " + what);
            UnityEngine.Object.Destroy(c);
        }

        [HarmonyPatch(typeof(AddonLoader), "OnSceneLoaded")]
        private static class NoAddonsForEditorScene
        {
            private static bool Prefix(Scene scene, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive) return true;
                return false;
            }
        }

        [HarmonyPatch(typeof(SceneManager), "Internal_SceneLoaded")]
        private static class MuteSceneLoaded
        {
            private static bool Prefix(Scene scene, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive) return true;
                BaseEditorHost.SceneLoaded(scene, mode);
                return false;
            }
        }

        [HarmonyPatch(typeof(EditorDriver), "Awake")]
        private static class DriverAwake
        {
            private static void Prefix(out UnityEngine.Rendering.DefaultReflectionMode __state)
                => __state = RenderSettings.defaultReflectionMode;

            private static void Postfix(UnityEngine.Rendering.DefaultReflectionMode __state)
            {
                if (!Hosting) return;
                RenderSettings.defaultReflectionMode = __state;
            }
        }

        [HarmonyPatch(typeof(EditorDriver), "Start")]
        private static class DriverStart
        {
            private static bool Prefix(ref IEnumerator __result)
            {
                if (!Hosting) return true;
                var el = EditorLogic.fetch;
                if (el != null)
                {
                    el.symmetryMethod = SymmetryMethod.Mirror;
                    // Upright in the local surface frame (+Y = up, +Z = north).
                    el.vesselRotation = BaseEditorHost.Frame != null ? BaseEditorHost.Frame.rotation : Quaternion.identity;
                }
                __result = Empty();
                return false;
            }

            private static IEnumerator Empty() { yield break; }
        }

        [HarmonyPatch]
        private static class LogicStartTimeScale
        {
            private static MethodBase TargetMethod()
                => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(EditorLogic), "Start"));

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var setter = AccessTools.PropertySetter(typeof(Time), nameof(Time.timeScale));
                var guard = AccessTools.PropertySetter(typeof(BaseEditorHost), nameof(BaseEditorHost.SetTimeScaleGuard));
                foreach (var ci in code)
                {
                    if (ci.Calls(setter)) ci.operand = guard;
                    yield return ci;
                }
            }
        }

        [HarmonyPatch(typeof(KSP.UI.UIPanelTransition), nameof(KSP.UI.UIPanelTransition.Transition), new[] { typeof(string), typeof(Action) })]
        private static class PanelsStartInEndState
        {
            private static readonly AccessTools.FieldRef<KSP.UI.UIPanelTransition, Vector2> panelPosition =
                AccessTools.FieldRefAccess<KSP.UI.UIPanelTransition, Vector2>("panelPosition");

            private static void Postfix(KSP.UI.UIPanelTransition __instance, string stateName)
            {
                if (!BaseEditorHost.Opening || __instance.panelTransform == null || __instance.states == null) return;
                foreach (var st in __instance.states)
                    if (st != null && st.name == stateName)
                    {
                        __instance.panelTransform.anchoredPosition = st.position;
                        panelPosition(__instance) = st.position;
                        return;
                    }
            }
        }

        [HarmonyPatch(typeof(SPHCamera), "Update")]
        private static class SphFrame
        {
            internal static readonly AccessTools.FieldRef<SPHCamera, GameObject> sphPivot =
                AccessTools.FieldRefAccess<SPHCamera, GameObject>("pivot");

            private static void Prefix(SPHCamera __instance)
            {
                if (!Hosting || BaseEditorHost.Frame == null) return;
                var pivot = sphPivot(__instance);
                if (pivot == null) return;
                var t = pivot.transform;
                t.SetPositionAndRotation(BaseEditorHost.ToEditor(t.position), BaseEditorHost.ToEditor(t.rotation));
            }

            private static void Postfix(SPHCamera __instance)
            {
                if (!Hosting || BaseEditorHost.Frame == null) return;
                var pivot = sphPivot(__instance);
                if (pivot == null) return;
                var t = pivot.transform;
                t.SetPositionAndRotation(BaseEditorHost.ToWorld(t.position), BaseEditorHost.ToWorld(t.rotation));
            }
        }

        // Suppress duplicate singletons from the additive editor scene.
        [HarmonyPatch(typeof(StageManager), "Awake")]
        private static class EditorStageManager
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(StageManager __instance)
            {
                if (!Hosting) return true;
                // We don't want the editor's staging menu at all; keep Flight's StageManager untouched.
                if (StageManager.Instance != null && StageManager.Instance != __instance)
                {
                    Suppress(__instance, "StageManager");
                    return false;
                }
                return true;
            }
        }

        [HarmonyPatch]
        private static class FlightStagingIgnoresEditor
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                foreach (var n in new[] { "OnEditorStarted", "OnEditorPodSelected", "OnEditorPartPicked", "OnEditorPartPlaced",
                    "OnEditorPodDeleted", "OnEditorPartDeleted", "OnEditorRestoreState", "OnEditorLoad" })
                {
                    var m = AccessTools.Method(typeof(StageManager), n);
                    if (m != null) yield return m;
                }
            }

            private static bool Prefix() => !Hosting;
        }

        [HarmonyPatch(typeof(Expansions.Serenity.RoboticControllerManager), "Awake")]
        private static class DupRoboticControllerManager
        {
            private static bool Prefix(Expansions.Serenity.RoboticControllerManager __instance)
            {
                if (!Hosting || Expansions.Serenity.RoboticControllerManager.Instance == null ||
                    Expansions.Serenity.RoboticControllerManager.Instance == __instance) return true;
                Suppress(__instance, "RoboticControllerManager");
                return false;
            }
        }

        [HarmonyPatch(typeof(UIPartActionControllerInventory), "Awake")]
        private static class DupPawInventory
        {
            private static bool Prefix(UIPartActionControllerInventory __instance)
            {
                if (!Hosting || UIPartActionControllerInventory.Instance == null ||
                    UIPartActionControllerInventory.Instance == __instance) return true;
                Suppress(__instance, "UIPartActionControllerInventory");
                return false;
            }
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

        [HarmonyPatch(typeof(SceneManager), nameof(SceneManager.LoadScene), new[] { typeof(string), typeof(LoadSceneMode) })]
        private static class SkipScenery
        {
            private static bool Prefix(string sceneName, LoadSceneMode mode)
            {
                if (!Hosting || mode != LoadSceneMode.Additive || (sceneName != "VABscenery" && sceneName != "SPHscenery")) return true;
                return false;
            }
        }

        // Prevent clicking flight craft from opening flight PAWs.
        [HarmonyPatch(typeof(UIPartActionController), "SelectPart", new[] { typeof(Part), typeof(bool), typeof(bool) })]
        private static class NoFlightPartMenuSelect
        {
            private static bool Prefix(Part part) => !Hosting || part == null || part.vessel == null;
        }

        [HarmonyPatch(typeof(UIPartActionController), nameof(UIPartActionController.SpawnPartActionWindow), new[] { typeof(Part) })]
        private static class NoFlightPartMenuSpawn
        {
            private static bool Prefix(Part part) => !Hosting || part == null || part.vessel == null;
        }

        [HarmonyPatch(typeof(UIPartActionController), nameof(UIPartActionController.SpawnPartActionWindow), new[] { typeof(Part), typeof(bool) })]
        private static class NoFlightPartMenuSpawn2
        {
            private static bool Prefix(Part part) => !Hosting || part == null || part.vessel == null;
        }

        // Always stay in SPH mode.
        [HarmonyPatch(typeof(EditorLogic), nameof(EditorLogic.SwitchEditor))]
        private static class BlockSwitchEditor
        {
            private static bool Prefix() => !Hosting;
        }

        // Intercept Launch so it spawns an anchored craft in world space instead of loading the runway.
        [HarmonyPatch(typeof(EditorLogic), nameof(EditorLogic.launchVessel), new Type[0])]
        private static class InterceptLaunch
        {
            private static bool Prefix()
            {
                if (!Hosting) return true;
                BaseEditorHost.LaunchAnchored();
                return false;
            }
        }

        [HarmonyPatch(typeof(FlightDriver), nameof(FlightDriver.SetPause))]
        private static class KeepPaused
        {
            private static bool Prefix(bool pauseState) => !Hosting || pauseState;
        }

        [HarmonyPatch(typeof(GamePersistence), nameof(GamePersistence.LoadGame), new[] { typeof(string), typeof(string), typeof(bool), typeof(bool) })]
        private static class NoLoadGame
        {
            private static bool Prefix() => !Hosting;
        }

        // Align world-space gizmos to the local surface frame.
        private static void AlignWorldGizmo(Component g, Space space)
        {
            if (!Hosting || g == null || BaseEditorHost.Frame == null || space != Space.World) return;
            g.transform.rotation = BaseEditorHost.Frame.rotation;
        }

        [HarmonyPatch(typeof(GizmoOffset), nameof(GizmoOffset.Attach))]
        private static class OffsetAttach { private static void Postfix(GizmoOffset __result) => AlignWorldGizmo(__result, __result != null ? __result.CoordSpace : Space.Self); }

        [HarmonyPatch(typeof(GizmoOffset), nameof(GizmoOffset.SetCoordSystem))]
        private static class OffsetCoord { private static void Postfix(GizmoOffset __instance) => AlignWorldGizmo(__instance, __instance.CoordSpace); }

        [HarmonyPatch(typeof(GizmoRotate), nameof(GizmoRotate.Attach))]
        private static class RotateAttach { private static void Postfix(GizmoRotate __result) => AlignWorldGizmo(__result, __result != null ? __result.CoordSpace : Space.Self); }

        [HarmonyPatch(typeof(GizmoRotate), nameof(GizmoRotate.SetCoordSystem))]
        private static class RotateCoord { private static void Postfix(GizmoRotate __instance) => AlignWorldGizmo(__instance, __instance.CoordSpace); }

        // Protect the invisible PlanetRoot proxy from being picked up, deleted, or re-rooted.
        [HarmonyPatch(typeof(EditorLogic), "pickPart")]
        private static class LockPlanetRootPick
        {
            private static bool Prefix(Part p) => !Hosting || p == null || p != BaseEditorHost.PlanetRoot;
        }

        [HarmonyPatch(typeof(EditorLogic), "deletePart")]
        private static class LockPlanetRootDelete
        {
            private static bool Prefix(Part p) => !Hosting || p == null || p != BaseEditorHost.PlanetRoot;
        }

        /// <summary>
        /// Planet surface attachment: every part gets surface-attach capability in this mode, and when not snapped to
        /// another placed part, raycasting against the planet's PQS terrain (layer 15) sets PlanetRoot as its potentialParent
        /// (SRF_ATTACH) so separate buildings can be surface-attached to the planet as part of the same craft.
        /// </summary>
        [HarmonyPatch(typeof(EditorLogic), "dragOverPlane")]
        private static class PlanetSurfaceDrag
        {
            private const int TerrainMask = 1 << 15;

            private static void Postfix(EditorLogic __instance)
            {
                if (!Hosting || __instance == null) return;
                Part sel = EditorLogic.SelectedPart;
                if (sel == null || sel == BaseEditorHost.PlanetRoot) return;

                // Every part can surface-attach while in base construction mode.
                sel.attachRules.allowSrfAttach = true;

                // If stock EditorLogic already snapped this part to another placed part (not PlanetRoot), keep that snap.
                if (sel.potentialParent != null && sel.potentialParent != BaseEditorHost.PlanetRoot) return;

                Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : Camera.main;
                if (cam == null) return;
                Ray ray = cam.ScreenPointToRay(Input.mousePosition);
                if (!Physics.Raycast(ray, out RaycastHit hit, 5000f, TerrainMask)) return;

                // Align part's up (+Y) to the terrain normal (or local radial-up if Shift is held).
                Vector3 up = (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) && BaseEditorHost.Frame != null
                    ? BaseEditorHost.Frame.up
                    : hit.normal;
                Vector3 fwd = Vector3.ProjectOnPlane(sel.transform.forward, up);
                if (fwd.sqrMagnitude < 1e-6f && BaseEditorHost.Frame != null)
                    fwd = Vector3.ProjectOnPlane(BaseEditorHost.Frame.forward, up);
                if (fwd.sqrMagnitude < 1e-6f)
                    fwd = Vector3.ProjectOnPlane(Vector3.forward, up);
                Quaternion rot = Quaternion.LookRotation(fwd.normalized, up);

                // Offset along up by the part's bottom extent so its base sits on the terrain.
                float bottomOffset = PartBottomExtent(sel);
                sel.transform.SetPositionAndRotation(hit.point + up * bottomOffset, rot);

                // Surface-attach to the invisible PlanetRoot so left-clicking places it as part of the same craft.
                if (BaseEditorHost.PlanetRoot != null)
                {
                    sel.potentialParent = BaseEditorHost.PlanetRoot;
                    sel.attachMode = AttachModes.SRF_ATTACH;
                }
            }

            private static float PartBottomExtent(Part p)
            {
                if (p == null) return 0f;
                var bottom = p.FindAttachNode("bottom");
                if (bottom != null) return Mathf.Max(0f, -bottom.position.y);
                var bounds = PartGeometryUtil.GetPartRendererBound(p);
                return bounds.extents.y;
            }
        }
    }
}
