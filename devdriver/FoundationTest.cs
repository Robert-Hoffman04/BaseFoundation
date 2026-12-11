using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using BaseFoundation.Parts;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BaseFoundationDev
{
    /// <summary>
    /// Verifies the 4 mega-grid foundation parts (BF_Platform_20m, BF_Platform_40m, BF_LandingPad_30m, BF_Ramp_20m)
    /// and ModuleFoundationScaffold's automatic terrain-adapting truss pillars underneath + PAW toggle.
    /// </summary>
    public class FoundationTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70;
        bool done;
        protected override bool Complete => done;

        protected override IEnumerator Run()
        {
            yield return NewGame();

            // 1. Verify all 11 mega & triangle parts loaded and are tagged "basefoundation"
            foreach (var name in new[] {
                "BF.Platform.20m", "BF.Platform.40m", "BF.Platform.80m",
                "BF.LandingPad.30m", "BF.LandingPad.60m",
                "BF.Ramp.20m", "BF.Ramp.40m",
                "BF.Triangle.20m", "BF.Triangle.40m",
                "BF.EquiTriangle.20m", "BF.EquiTriangle.40m" })
            {
                var ap = PartLoader.getPartInfoByName(name);
                Check(ap != null, "loaded part " + name);
                if (ap != null)
                    Check(ap.tags != null && ap.tags.IndexOf("basefoundation", StringComparison.OrdinalIgnoreCase) >= 0, name + " has basefoundation tag");
            }

            // 2. Spawn an anchored double-size mega colony deck + triangles 12m above the runway
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);
            double rootAlt = ground + 12.0;

            var p80 = ProtoVessel.CreatePartNode("BF.Platform.80m", NewPartId());
            var ppad60 = ProtoVessel.CreatePartNode("BF.LandingPad.60m", NewPartId());
            ppad60.SetValue("parent", 0);
            ppad60.SetValue("position", KSPUtil.WriteVector(new Vector3(70f, 0f, 0f))); // east edge (40m + 30m)
            var ptri40 = ProtoVessel.CreatePartNode("BF.Triangle.40m", NewPartId());
            ptri40.SetValue("parent", 0);
            ptri40.SetValue("position", KSPUtil.WriteVector(new Vector3(60f, 0f, 40f))); // corner wing
            var pequi40 = ProtoVessel.CreatePartNode("BF.EquiTriangle.40m", NewPartId());
            pequi40.SetValue("parent", 0);
            pequi40.SetValue("position", KSPUtil.WriteVector(new Vector3(0f, 0f, 51.55f))); // north edge (40m + 11.55m)
            var pramp40 = ProtoVessel.CreatePartNode("BF.Ramp.40m", NewPartId());
            pramp40.SetValue("parent", 0);
            pramp40.SetValue("position", KSPUtil.WriteVector(new Vector3(-60f, 0f, 0f))); // west edge

            ConfigNode baseNode = LandedVessel("Mega Foundation", new[] { p80, ppad60, ptri40, pequi40, pramp40 }, kerbin, Lat, Lon, rootAlt);
            ConfigNode am = baseNode.AddNode("VESSELMODULES").AddNode(nameof(AnchorModule));
            Quaternion q = UprightBodyRelative(kerbin, Lat, Lon, rootAlt);
            am.AddValue("anchored", "True");
            am.AddValue("lat", S(Lat)); am.AddValue("lon", S(Lon)); am.AddValue("alt", S(rootAlt));
            am.AddValue("rot", S(q.x) + "," + S(q.y) + "," + S(q.z) + "," + S(q.w));

            yield return Fly(new List<ConfigNode> { baseNode }, 0);
            yield return new WaitForSecondsRealtime(2);

            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
                if (mb != null && mb.GetType().Name.Contains("WhatsNew")) Object.Destroy(mb.gameObject);

            Vessel v = FlightGlobals.ActiveVessel;
            Check(v != null && v.parts.Count == 5, "spawned 5-piece mega foundation (" + (v != null ? v.parts.Count : 0) + ")");
            Check(Anchor.IsAnchored(v), "mega foundation is anchored");

            // 3. Verify ModuleFoundationScaffold built pillars underneath every piece
            var scaffolds = v.FindPartModulesImplementing<ModuleFoundationScaffold>();
            Check(scaffolds.Count == 5, "found 5 ModuleFoundationScaffold modules (" + scaffolds.Count + ")");
            int totalPillars = 0, totalCells = 0;
            foreach (var s in scaffolds)
            {
                s.Rebuild();
                totalPillars += s.BuiltPillarCount;
                totalCells += s.BuiltCellCount;
                Trace(s.part.partInfo.name + ": " + s.BuiltPillarCount + " pillars, " + s.BuiltCellCount + " cells");
            }
            Check(totalPillars >= 25, "built automatic terrain-adapting pillars underneath (" + totalPillars + " pillars, " + totalCells + " cells)");

            // 4. Take a wide angled showcase screenshot showing the 80m plaza + 60m pad + 40m triangles & ramp + scaffolding
            yield return Shot("mega2", v, 0.32f, 0.65f, 175f);

            // 5. Verify PAW toggle disables and re-enables scaffolding cleanly
            var first = scaffolds[0];
            first.autoScaffold = false;
            first.Rebuild();
            Check(first.BuiltPillarCount == 0, "autoScaffold=false cleared pillars");
            first.autoScaffold = true;
            first.Rebuild();
            Check(first.BuiltPillarCount == 12, "autoScaffold=true restored 12 pillars on 80m plaza (" + first.BuiltPillarCount + ")");

            done = true;
        }
    }
}
