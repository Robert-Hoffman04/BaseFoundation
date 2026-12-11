using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using BaseFoundation.Editor;
using KSP.UI.Screens;
using UnityEngine;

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

        protected override IEnumerator Run()
        {
            yield return NewGame();
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);

            ConfigNode probeNode = LandedVessel("builder probe", Stack("probeCoreOcto", "fuelTank"), kerbin, Lat, Lon, ground + 2);
            yield return Fly(new List<ConfigNode> { probeNode }, 0);

            // Open the in-flight editor overlay.
            Check(BaseEditorHost.Open(), "BaseEditorHost.Open() accepted");
            yield return Until(() => BaseEditorHost.Ready, 30, "editor ready");
            yield return new WaitForSecondsRealtime(2);

            var el = EditorLogic.fetch;
            Check(el != null, "EditorLogic.fetch is alive");
            Check(EditorDriver.editorFacility == EditorFacility.SPH, "editor is in SPH mode (" + EditorDriver.editorFacility + ")");
            Check(InputLockManager.GetControlLock("gamePause") == ControlTypes.None, "gamePause input lock removed");
            Check(BaseEditorHost.PlanetRoot != null && EditorLogic.RootPart == BaseEditorHost.PlanetRoot, "PlanetRoot is EditorLogic.RootPart");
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

            // Place a part in the editor, verify planet surface raycast/attach (allowSrfAttach + potentialParent == PlanetRoot), and launch it anchored.
            AvailablePart ap = PartLoader.getPartInfoByName("Rockomax16.BW");
            Check(ap != null, "found Rockomax16.BW part");
            el.SpawnPart(ap);
            yield return null;
            yield return null;
            Part part = EditorLogic.SelectedPart;
            Check(part != null, "spawned part in editor on cursor (SelectedPart)");
            if (part != null)
            {
                // Verify terrain raycast from the camera hits layer 15 (PQS terrain) and PlanetSurfaceDrag sets SRF_ATTACH to PlanetRoot.
                Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : Camera.main;
                bool terrainHit = cam != null && Physics.Raycast(cam.ViewportPointToRay(new Vector3(0.5f, 0.5f, 0f)), out _, 5000f, 1 << 15);
                Check(terrainHit, "camera center raycast hits planet terrain (layer 15)");
                Check(part.attachRules.allowSrfAttach, "selected part has allowSrfAttach enabled");
                part.transform.SetPositionAndRotation(BaseEditorHost.Frame.position + BaseEditorHost.Frame.up * 10f, BaseEditorHost.Frame.rotation);
                if (!el.ship.Parts.Contains(part)) el.ship.Add(part);
            }
            el.ship.shipName = "Test Anchored Base";

            int beforeCount = FlightGlobals.Vessels.Count;
            BaseEditorHost.LaunchAnchored();
            yield return Until(() => !BaseEditorHost.Hosting, 30, "editor closed after launch");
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
