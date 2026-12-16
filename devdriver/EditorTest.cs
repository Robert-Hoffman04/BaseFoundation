using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using BaseFoundation.Anchoring;
using BaseFoundation.Editor;
using EditorGizmos;
using KSP.UI.Screens;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BaseFoundationDev
{
    /// <summary>
    /// Extensive real-OS-input test suite for the in-flight base construction editor:
    /// - Real OS arrow-key terrain-plane panning relative to camera facing (no elevation/pitch/yaw change)
    /// - Real OS right-click drag camera orbit
    /// - Real OS Q-key rotation + left-click surface-attach of 2 separate parts onto PlanetRoot
    /// - Real OS '2' key (Offset gizmo) + real click on placed part + gizmo handle drag (without picking up part)
    /// - Real OS '3' key (Rotate gizmo) + real click on placed part
    /// - Real OS '1' key + real right-click PAW opening
    /// - Launch -> anchored vessel with all parts kinematic
    /// </summary>
    public class EditorTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70;
        bool done;
        protected override bool Complete => done;

        [DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT pt);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
        [DllImport("user32.dll")] internal static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }

        const uint MOUSE_LEFTDOWN = 0x0002, MOUSE_LEFTUP = 0x0004, MOUSE_RIGHTDOWN = 0x0008, MOUSE_RIGHTUP = 0x0010;
        const uint KEYUP = 0x0002;
        const byte VK_UP = 0x26, VK_RIGHT = 0x27, VK_1 = 0x31, VK_2 = 0x32, VK_3 = 0x33, VK_Q = 0x51;

        internal static void MoveMouseUnity(float ux, float uy)
        {
            var p = new POINT { x = Mathf.RoundToInt(ux), y = Mathf.RoundToInt(Screen.height - uy) };
            ClientToScreen(GetActiveWindow(), ref p);
            SetCursorPos(p.x, p.y);
        }

        internal static IEnumerator OsClick(float ux, float uy, bool right = false)
        {
            MoveMouseUnity(ux, uy);
            yield return null; yield return null;
            mouse_event(right ? MOUSE_RIGHTDOWN : MOUSE_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
            mouse_event(right ? MOUSE_RIGHTUP : MOUSE_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
        }

        /// <summary>The "No Construction Office" popup, if shown.</summary>
        internal static PopupDialog NoOfficePopup() => Object.FindObjectsOfType<PopupDialog>().FirstOrDefault(d => d != null && d.dialogToDisplay != null && d.dialogToDisplay.name == "BaseFoundation_NoOfficeWarning");

        /// <summary>Screen point of a popup button by label (Unity coords), or null.</summary>
        internal static Vector2? PopupButtonAt(PopupDialog d, string label)
        {
            var b = d?.dialogToDisplay?.Options?.OfType<DialogGUIButton>().FirstOrDefault(o => o.OptionText == label);
            var rt = b?.uiItem != null ? b.uiItem.transform as RectTransform : null;
            if (rt == null) return null;
            var cam = KSP.UI.UIMasterController.Instance != null ? KSP.UI.UIMasterController.Instance.uiCamera : null;
            return RectTransformUtility.WorldToScreenPoint(cam, rt.TransformPoint(rt.rect.center));
        }

        /// <summary>Real OS click on a button of the "No Construction Office" popup.</summary>
        internal static IEnumerator RealPopupClick(string label)
        {
            Vector2? at = PopupButtonAt(NoOfficePopup(), label);
            Trace("popup button '" + label + "' at " + (at?.ToString() ?? "none"));
            if (at == null) yield break;
            yield return OsClick(at.Value.x, at.Value.y);
            yield return new WaitForSecondsRealtime(1.0f);
        }

        internal static IEnumerator OsDrag(float x0, float y0, float x1, float y1, bool right = false, int steps = 16)
        {
            MoveMouseUnity(x0, y0);
            yield return null; yield return null;
            mouse_event(right ? MOUSE_RIGHTDOWN : MOUSE_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            yield return null;
            int dx = Mathf.RoundToInt((x1 - x0) / steps);
            int dy = Mathf.RoundToInt(-(y1 - y0) / steps);
            for (int i = 1; i <= steps; i++)
            {
                mouse_event(0x0001, (uint)dx, (uint)dy, 0, UIntPtr.Zero); // MOUSEEVENTF_MOVE (relative delta for Input.GetAxis)
                yield return null;
            }
            mouse_event(right ? MOUSE_RIGHTUP : MOUSE_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
        }

        internal static IEnumerator OsKeyTap(byte vk)
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
            keybd_event(vk, 0, KEYUP, UIntPtr.Zero);
            yield return null; yield return null;
        }

        internal static IEnumerator OsKeyHold(byte vk, float seconds)
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            float t0 = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t0 < seconds) yield return null;
            keybd_event(vk, 0, KEYUP, UIntPtr.Zero);
            yield return null; yield return null;
        }

        protected override IEnumerator Run()
        {
            yield return NewGame();
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);

            ConfigNode probeNode = LandedVessel("builder probe", Stack("probeCoreOcto", "fuelTank"), kerbin, Lat, Lon, ground + 2);
            yield return Fly(new List<ConfigNode> { probeNode }, 0);

            // ---- 1. Open editor & verify stripped UI ----
            Check(DesignSession.Open(), "DesignSession.Open() accepted");
            yield return Until(() => EditorHost.Ready, 30, "editor ready");
            yield return new WaitForSecondsRealtime(1.5f);

            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
                if (mb != null && mb.GetType().Name.Contains("WhatsNew")) Object.Destroy(mb.gameObject);
            yield return null;

            var el = EditorLogic.fetch;
            Check(el != null && EditorDriver.editorFacility == EditorFacility.SPH, "EditorLogic alive in SPH mode");
            Check(InputLockManager.GetControlLock("gamePause") == ControlTypes.None, "gamePause lock removed");
            Check(DesignSession.PlanetRoot != null && EditorLogic.RootPart == DesignSession.PlanetRoot, "PlanetRoot is RootPart");
            Check(el.partPanelBtn == null || !el.partPanelBtn.gameObject.activeInHierarchy, "Parts tab hidden");
            Check(el.crewPanelBtn == null || !el.crewPanelBtn.gameObject.activeInHierarchy, "Crew tab hidden");
            Check(el.actionPanelBtn == null || !el.actionPanelBtn.gameObject.activeInHierarchy, "Actions tab hidden");
            Check(el.cargoPanelBtn == null || !el.cargoPanelBtn.gameObject.activeInHierarchy, "Cargo tab hidden");
            Check(!Object.FindObjectsOfType<CostWidget>().Any(c => c != null && c.gameObject.activeInHierarchy), "CostWidget hidden");

            // ---- 2. Real OS right-click drag camera orbit ----
            var sph = EditorCamera.Instance != null ? EditorCamera.Instance.GetComponent<SPHCamera>() : null;
            Check(sph != null, "SPHCamera present");
            float hdg0 = sph != null ? sph.camHdg : 0f;
            yield return OsDrag(Screen.width * 0.55f, Screen.height * 0.5f, Screen.width * 0.72f, Screen.height * 0.5f, right: true);
            yield return new WaitForSecondsRealtime(0.5f);
            float hdg1 = sph != null ? sph.camHdg : 0f;
            Check(Mathf.Abs(hdg1 - hdg0) > 0.05f, "real right-drag orbited camera (hdg " + R(hdg0, 3) + " -> " + R(hdg1, 3) + ")");

            // ---- 3. Real OS arrow-key panning relative to camera facing (must STAY moved after release, no snap-back!) ----
            var cam = FlightCamera.fetch.mainCamera;
            Vector3 camPos0 = EditorHost.Frame.InverseTransformPoint(cam.transform.position);
            Vector3 camFwd0 = Vector3.ProjectOnPlane(EditorHost.Frame.InverseTransformDirection(cam.transform.forward), Vector3.up).normalized;
            Vector3 camRight0 = Vector3.ProjectOnPlane(EditorHost.Frame.InverseTransformDirection(cam.transform.right), Vector3.up).normalized;
            float hdgBeforeKey = sph != null ? sph.camHdg : 0f;
            float pitchBeforeKey = sph != null ? sph.camPitch : 0f;
            yield return OsKeyHold(VK_UP, 0.4f);
            yield return new WaitForSecondsRealtime(0.6f); // MUST stay at new position, not snap back!
            Vector3 camPos1 = EditorHost.Frame.InverseTransformPoint(cam.transform.position);
            Vector3 deltaUp = camPos1 - camPos0;
            float fwdDot = Vector3.Dot(deltaUp, camFwd0);
            Check(fwdDot > 2.0f, "real UpArrow moved camera forward AND stayed after release (" + R(fwdDot, 2) + " m)");
            Check(Mathf.Abs(deltaUp.y) < 0.25f, "real UpArrow kept elevation constant (dy=" + R(deltaUp.y, 3) + " m)");
            Check(sph == null || (Mathf.Abs(sph.camHdg - hdgBeforeKey) < 0.01f && Mathf.Abs(sph.camPitch - pitchBeforeKey) < 0.01f),
                "real UpArrow did not rotate camera");

            yield return OsKeyHold(VK_RIGHT, 0.4f);
            yield return new WaitForSecondsRealtime(0.6f); // MUST stay moved sideways!
            Vector3 camPos2 = EditorHost.Frame.InverseTransformPoint(cam.transform.position);
            Vector3 deltaRight = camPos2 - camPos1;
            float rightDot = Vector3.Dot(deltaRight, camRight0);
            Check(rightDot > 2.0f, "real RightArrow moved camera right along facing AND stayed (" + R(rightDot, 2) + " m)");

            // ---- 4. Real OS Q-key rotation + real left-click placement of 2 separate parts onto PlanetRoot ----
            AvailablePart ap = PartLoader.getPartInfoByName("Rockomax16.BW");
            Check(ap != null, "found Rockomax16.BW part");
            el.SpawnPart(ap);
            yield return null; yield return null;
            Part p1 = EditorLogic.SelectedPart;
            Check(p1 != null, "part 1 spawned on cursor");
            Quaternion attBefore = p1 != null ? p1.attRotation : Quaternion.identity;
            yield return OsKeyTap(VK_Q);
            yield return null;
            float qAngle = p1 != null ? Quaternion.Angle(attBefore, p1.attRotation) : 0f;
            Check(qAngle > 10f, "real Q key rotated held part (" + R(qAngle, 1) + " deg)");

            yield return OsClick(Screen.width * 0.60f, Screen.height * 0.45f, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            Check(EditorLogic.SelectedPart == null && p1 != null && p1.parent == DesignSession.PlanetRoot, "real click placed part 1 on PlanetRoot");

            // Place a second separate part on the planet
            el.SpawnPart(ap);
            yield return null; yield return null;
            Part p2 = EditorLogic.SelectedPart;
            yield return OsClick(Screen.width * 0.72f, Screen.height * 0.45f, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            Check(EditorLogic.SelectedPart == null && p2 != null && p2.parent == DesignSession.PlanetRoot, "real click placed part 2 separately on PlanetRoot");

            // ---- 4b. Real stack-node snapping: snap upright part 3 onto upright part 2's top stack node! ----
            el.SpawnPart(ap);
            yield return null; yield return null;
            Part p3 = EditorLogic.SelectedPart;
            var topNode = p2.FindAttachNode("top");
            Vector3 topWorld = p2.transform.TransformPoint(topNode != null ? topNode.position : Vector3.up * 0.94f);
            // Offset cursor up by p3's half-height so p3's bottom node aligns with p2's top node.
            var botNode = p3.FindAttachNode("bottom");
            float halfH = botNode != null ? Mathf.Abs(botNode.position.y) : 0.94f;
            Vector3 targetCenter = topWorld + p2.transform.up * halfH;
            Vector3 topScreen = cam.WorldToScreenPoint(targetCenter);
            MoveMouseUnity(topScreen.x, topScreen.y);
            yield return new WaitForSecondsRealtime(0.25f);
            yield return OsClick(topScreen.x, topScreen.y, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            Check(EditorLogic.SelectedPart == null && p3 != null && p3.parent == p2, "real click snapped part 3 onto part 2 (parent=" + (p3?.parent?.name ?? "null") + ")");
            Check(p3 != null && p3.attachMode == AttachModes.STACK, "part 3 attached via STACK node (" + (p3 != null ? p3.attachMode.ToString() : "null") + ")");
            Check(el.ship.Parts.Count == 4, "craft has PlanetRoot + 3 parts (" + el.ship.Parts.Count + ")");

            // ---- 4c. Real mega-platform ground height + edge-to-edge node snapping test! ----
            AvailablePart ap20 = PartLoader.getPartInfoByName("BF.Platform.20m");
            AvailablePart apPad = PartLoader.getPartInfoByName("BF.LandingPad.30m");
            Check(ap20 != null && apPad != null, "found BF.Platform.20m and BF.LandingPad.30m");
            el.SpawnPart(ap20);
            yield return null; yield return null;
            Part plat = EditorLogic.SelectedPart;
            yield return OsClick(Screen.width * 0.50f, Screen.height * 0.35f, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            Check(EditorLogic.SelectedPart == null && plat != null && plat.parent == DesignSession.PlanetRoot, "real click placed BF_Platform_20m on PlanetRoot");
            if (plat != null)
            {
                // Measure height above the actual ground/runway collider directly underneath plat (layer 15)
                float hAboveSurface = 99f;
                Vector3 downDir = (kerbin.position - (Vector3d)plat.transform.position).normalized;
                if (Physics.Raycast(plat.transform.position, downDir, out RaycastHit gHit, 50f, 1 << 15))
                    hAboveSurface = gHit.distance;
                Check(hAboveSurface > 0.2f && hAboveSurface < 1.2f, "BF_Platform_20m sits flush on ground/runway (" + R(hAboveSurface, 2) + " m center height)");

                // Now spawn BF_LandingPad_30m and point the real OS mouse directly at BF_Platform_20m's east edge node!
                el.SpawnPart(apPad);
                yield return null; yield return null;
                Part pad = EditorLogic.SelectedPart;
                var eastNode = plat.FindAttachNode("east");
                Vector3 eastWorld = plat.transform.TransformPoint(eastNode.position);
                Vector3 eastScreen = cam.WorldToScreenPoint(eastWorld);
                MoveMouseUnity(eastScreen.x, eastScreen.y);
                yield return new WaitForSecondsRealtime(0.25f);
                yield return OsClick(eastScreen.x, eastScreen.y, right: false);
                yield return new WaitForSecondsRealtime(0.3f);
                float edgeDist = pad != null ? Vector3.Distance(plat.transform.position, pad.transform.position) : 0f;
                Check(EditorLogic.SelectedPart == null && pad != null && pad.parent == plat && pad.attachMode == AttachModes.STACK,
                    "real click snapped BF_LandingPad_30m edge-to-edge onto BF_Platform_20m (parent=" + (pad?.parent?.name ?? "null") + ", mode=" + (pad != null ? pad.attachMode.ToString() : "null") + ")");
                Check(Mathf.Abs(edgeDist - 25f) < 0.25f, "snapped 20m platform + 30m pad flush at 25.0 m center-to-center (" + R(edgeDist, 2) + " m)");
            }

            // ---- 5. Real OS '2' key (Offset gizmo) + click on part 1 + REAL DRAG on gizmo handle! ----
            yield return OsKeyTap(VK_2);
            yield return new WaitForSecondsRealtime(0.2f);
            Vector3 p1PosBeforeOffset = p1.transform.position;
            Vector3 p1Screen = cam.WorldToScreenPoint(p1.transform.position);
            yield return OsClick(p1Screen.x, p1Screen.y, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            var offsetGizmo = Object.FindObjectOfType<GizmoOffset>();
            Check(offsetGizmo != null, "real '2' + click attached GizmoOffset");
            Check((p1.transform.position - p1PosBeforeOffset).magnitude < 0.05f, "clicking part in Offset mode did NOT teleport/pick it up");
            if (offsetGizmo != null)
            {
                var handle = offsetGizmo.GetComponentsInChildren<GizmoOffsetHandle>(true).FirstOrDefault(h => h != null && h.gameObject.activeInHierarchy);
                if (handle != null)
                {
                    Vector3 axisWorld = handle.transform.forward.normalized;
                    Vector3 hScr = cam.WorldToScreenPoint(handle.transform.position);
                    Vector3 hTip = cam.WorldToScreenPoint(handle.transform.position + axisWorld * 2f);
                    Vector2 dir = new Vector2(hTip.x - hScr.x, hTip.y - hScr.y);
                    if (dir.sqrMagnitude < 4f) dir = new Vector2(80f, 0f);
                    else dir = dir.normalized * 100f;
                    yield return OsDrag(hScr.x, hScr.y, hScr.x + dir.x, hScr.y + dir.y, right: false, steps: 16);
                    yield return new WaitForSecondsRealtime(0.4f);
                    Vector3 moveVec = p1.transform.position - p1PosBeforeOffset;
                    float moved = moveVec.magnitude;
                    float axisAlign = moved > 1e-4f ? Mathf.Abs(Vector3.Dot(moveVec.normalized, axisWorld)) : 0f;
                    Check(moved > 0.3f && moved < 6.0f, "real drag on GizmoOffset moved smoothly without snapping to origin (" + R(moved, 2) + " m)");
                    Check(axisAlign > 0.7f, "GizmoOffset moved along dragged arrow axis (align=" + R(axisAlign, 2) + ")");
                    p1Screen = cam.WorldToScreenPoint(p1.transform.position);
                }
            }

            // ---- 6. Real OS '3' key (Rotate gizmo) + click on part 1 ----
            yield return OsKeyTap(VK_3);
            yield return new WaitForSecondsRealtime(0.2f);
            Vector3 p1PosBeforeRot = p1.transform.position;
            yield return OsClick(p1Screen.x, p1Screen.y, right: false);
            yield return new WaitForSecondsRealtime(0.3f);
            var rotGizmo = Object.FindObjectOfType<GizmoRotate>();
            Check(rotGizmo != null, "real '3' + click attached GizmoRotate");
            Check((p1.transform.position - p1PosBeforeRot).magnitude < 0.05f, "clicking part in Rotate mode did NOT teleport/pick it up");

            // ---- 7. Real OS '1' key + real right-click PAW on part 1 ----
            yield return OsKeyTap(VK_1);
            yield return new WaitForSecondsRealtime(0.2f);
            yield return OsClick(p1Screen.x, p1Screen.y, right: true);
            yield return new WaitForSecondsRealtime(0.3f);
            var paw = UIPartActionController.Instance != null ? UIPartActionController.Instance.GetItem(p1) : null;
            Check(paw != null && paw.gameObject.activeInHierarchy, "real right-click opened PAW on part 1");

            // ---- 8. Launch -> anchored craft ----
            el.ship.shipName = "Test Anchored Base";
            int beforeCount = FlightGlobals.Vessels.Count;
            DesignSession.LaunchAnchored();
            yield return Until(() => NoOfficePopup() != null, 10, "no-office popup");
            Check(NoOfficePopup() != null && EditorHost.Hosting, "Launch without an office shows the 'No Construction Office' popup");
            yield return RealPopupClick("Build anyway");
            yield return Until(() => !EditorHost.Hosting, 30, "editor closed after launch");
            yield return new WaitForSecondsRealtime(2);

            Vessel spawned = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == "Test Anchored Base");
            Check(spawned != null && FlightGlobals.Vessels.Count == beforeCount + 1, "launched new base vessel");
            if (spawned != null)
            {
                Check(spawned.parts.Count == 6, "spawned base has all 6 parts (" + spawned.parts.Count + ")");
                Check(Anchor.IsAnchored(spawned), "spawned base is anchored");
                Check(spawned.parts.All(p => p.rb != null && p.rb.isKinematic), "all spawned parts kinematic");
            }

            done = true;
        }
    }
}
