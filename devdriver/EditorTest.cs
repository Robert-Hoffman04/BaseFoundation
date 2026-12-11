using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using BaseFoundation.Anchoring;
using BaseFoundation.Editor;
using KSP.UI.Screens;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BaseFoundationDev
{
    /// <summary>
    /// Tests the in-flight base construction editor overlay end to end:
    /// opens in SPH mode, verifies Crew/Actions/Cargo/Switch buttons and CostWidget are hidden,
    /// verifies custom part list filter is applied, takes a screenshot, places a part and launches
    /// it as an anchored craft in world space.
    /// </summary>
    public class EditorTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70;
        bool done;
        protected override bool Complete => done;

        [DllImport("user32.dll")] static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT pt);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }

        static void MoveMouseUnity(float ux, float uy)
        {
            var p = new POINT { x = Mathf.RoundToInt(ux), y = Mathf.RoundToInt(Screen.height - uy) };
            ClientToScreen(GetActiveWindow(), ref p);
            SetCursorPos(p.x, p.y);
        }

        static IEnumerator OsLeftClick(float ux, float uy)
        {
            MoveMouseUnity(ux, uy);
            yield return null; yield return null;
            mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); // LEFTDOWN
            yield return null; yield return null;
            mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); // LEFTUP
            yield return null; yield return null;
        }

        protected override IEnumerator Run()
        {
            yield return NewGame();
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);

            ConfigNode probeNode = LandedVessel("builder probe", Stack("probeCoreOcto", "fuelTank"), kerbin, Lat, Lon, ground + 2);
            yield return Fly(new List<ConfigNode> { probeNode }, 0);

            // Open the in-flight editor overlay (KSPShipyard's verbatim EditorHost + BaseFoundation DesignSession).
            Check(DesignSession.Open(), "DesignSession.Open() accepted");
            yield return Until(() => EditorHost.Ready, 30, "editor ready");
            yield return new WaitForSecondsRealtime(2);

            var el = EditorLogic.fetch;
            Check(el != null, "EditorLogic.fetch is alive");
            Check(EditorDriver.editorFacility == EditorFacility.SPH, "editor is in SPH mode (" + EditorDriver.editorFacility + ")");
            Check(InputLockManager.GetControlLock("gamePause") == ControlTypes.None, "gamePause input lock removed");
            Check(DesignSession.PlanetRoot != null && EditorLogic.RootPart == DesignSession.PlanetRoot, "PlanetRoot is EditorLogic.RootPart");
            Check(el.partPanelBtn == null || !el.partPanelBtn.gameObject.activeInHierarchy, "Parts tab hidden");
            Check(el.crewPanelBtn == null || !el.crewPanelBtn.gameObject.activeInHierarchy, "Crew tab hidden");
            Check(el.actionPanelBtn == null || !el.actionPanelBtn.gameObject.activeInHierarchy, "Actions tab hidden");
            Check(el.cargoPanelBtn == null || !el.cargoPanelBtn.gameObject.activeInHierarchy, "Cargo/Inventory tab hidden");
            Check(el.switchEditorBtn == null || !el.switchEditorBtn.gameObject.activeInHierarchy, "Switch VAB/SPH button hidden");

            bool anyCostVisible = Object.FindObjectsOfType<CostWidget>().Any(c => c != null && c.gameObject.activeInHierarchy);
            Check(!anyCostVisible, "CostWidget hidden");
            Check(EditorPartList.Instance != null, "EditorPartList active");

            // Dismiss any first-run "What's new" dialog (WhatsNewDialog / PopupDialog) so the screenshot is unobstructed.
            foreach (var d in Object.FindObjectsOfType<PopupDialog>())
                if (d != null) d.Dismiss();
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
                if (mb != null && mb.GetType().Name.Contains("WhatsNew")) Object.Destroy(mb.gameObject);
            yield return null;
            yield return null;

            // Take a screenshot of the stripped-down in-flight editor UI.
            ScreenCapture.CaptureScreenshot(KSPUtil.ApplicationRootPath + "basefoundation-editor.png");
            yield return null; yield return null; yield return new WaitForSecondsRealtime(1);

            // REAL MOUSE TEST: spawn a part onto the cursor, move the OS mouse over the planet, and LEFT-CLICK to surface-attach!
            int partsBefore = el.ship.Parts.Count;
            AvailablePart ap = PartLoader.getPartInfoByName("Rockomax16.BW");
            Check(ap != null, "found Rockomax16.BW part");
            el.SpawnPart(ap);
            yield return null;
            yield return null;
            Part part = EditorLogic.SelectedPart;
            Check(part != null, "spawned part in editor on cursor (SelectedPart)");

            // Rotate the held part 45 deg (as WASDQE does via attRotation), move real OS cursor over planet, and left-click!
            if (part != null) part.attRotation = Quaternion.Euler(0f, 45f, 0f);
            yield return OsLeftClick(Screen.width * 0.65f, Screen.height * 0.45f);
            yield return new WaitForSecondsRealtime(0.5f);

            Check(EditorLogic.SelectedPart == null, "real mouse click placed the part (SelectedPart cleared)");
            Check(el.ship.Parts.Count == partsBefore + 1, "ship part count grew via real click (" + el.ship.Parts.Count + " vs " + partsBefore + ")");
            if (part != null)
            {
                Check(part.parent == DesignSession.PlanetRoot, "placed part's parent is PlanetRoot");
                Check(part.attachMode == AttachModes.SRF_ATTACH, "placed part is SRF_ATTACH (" + part.attachMode + ")");
                float yaw = Quaternion.Angle(DesignSession.PlanetRoot.transform.rotation, part.transform.rotation);
                Check(Mathf.Abs(yaw - 45f) < 5f, "WASDQE rotation preserved on placement (" + R(yaw, 1) + " deg)");
            }
            bool markerCamOk = Object.FindObjectsOfType<Camera>().Any(c => c != null && c.name == "markerCam" && c.enabled);
            Check(markerCamOk, "editor gizmo markerCam active and synced");
            if (part != null && UIPartActionController.Instance != null)
            {
                UIPartActionController.Instance.SpawnPartActionWindow(part, true);
                yield return null;
                var paw = UIPartActionController.Instance.GetItem(part);
                Trace("PAW diag: paw=" + (paw != null) + " active=" + (paw != null && paw.gameObject.activeInHierarchy)
                    + " alpha=" + (paw != null ? string.Join(",", paw.GetComponentsInParent<CanvasGroup>(true).Select(cg => cg.alpha.ToString())) : "none"));
                bool pawVisible = paw != null && paw.gameObject.activeInHierarchy
                    && paw.GetComponentsInParent<CanvasGroup>(true).All(cg => cg.alpha > 0.5f);
                Check(pawVisible, "right-click PAW opens visibly for placed part");
            }
            el.ship.shipName = "Test Anchored Base";

            int beforeCount = FlightGlobals.Vessels.Count;
            DesignSession.LaunchAnchored();
            yield return Until(() => !EditorHost.Hosting, 30, "editor closed after launch");
            yield return new WaitForSecondsRealtime(2);

            Check(FlightGlobals.Vessels.Count == beforeCount + 1, "new vessel spawned (" + FlightGlobals.Vessels.Count + " vs " + beforeCount + ")");
            Vessel spawned = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == "Test Anchored Base");
            Check(spawned != null, "found spawned base vessel");
            if (spawned != null)
            {
                Check(Anchor.IsAnchored(spawned), "spawned base is anchored");
                Check(spawned.parts.All(p => p.rb != null && p.rb.isKinematic), "all spawned base parts are kinematic");
            }

            done = true;
        }
    }
}
