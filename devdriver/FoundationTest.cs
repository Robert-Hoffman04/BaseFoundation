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

            // 1. Verify all 4 mega parts loaded and are tagged "basefoundation"
            foreach (var name in new[] { "BF.Platform.20m", "BF.Platform.40m", "BF.LandingPad.30m", "BF.Ramp.20m" })
            {
                var ap = PartLoader.getPartInfoByName(name);
                Check(ap != null, "loaded part " + name);
                if (ap != null)
                    Check(ap.tags != null && ap.tags.IndexOf("basefoundation", StringComparison.OrdinalIgnoreCase) >= 0, name + " has basefoundation tag");
            }

            // 2. Spawn an anchored elevated platform + landing pad + ramp 8m above the runway so scaffolding extends clearly down to ground
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);
            double rootAlt = ground + 8.0;

            var p20 = ProtoVessel.CreatePartNode("BF.Platform.20m", NewPartId());
            var ppad = ProtoVessel.CreatePartNode("BF.LandingPad.30m", NewPartId());
            ppad.SetValue("parent", 0);
            ppad.SetValue("position", KSPUtil.WriteVector(new Vector3(25f, 0f, 0f))); // east edge (10m + 15m)
            var pramp = ProtoVessel.CreatePartNode("BF.Ramp.20m", NewPartId());
            pramp.SetValue("parent", 0);
            pramp.SetValue("position", KSPUtil.WriteVector(new Vector3(0f, 0f, 20f))); // north edge (10m + 10m)

            ConfigNode baseNode = LandedVessel("Mega Foundation", new[] { p20, ppad, pramp }, kerbin, Lat, Lon, rootAlt);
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
            Check(v != null && v.parts.Count == 3, "spawned 3-piece mega foundation (" + (v != null ? v.parts.Count : 0) + ")");
            Check(Anchor.IsAnchored(v), "mega foundation is anchored");

            // 3. Verify ModuleFoundationScaffold built pillars underneath every piece
            var scaffolds = v.FindPartModulesImplementing<ModuleFoundationScaffold>();
            Check(scaffolds.Count == 3, "found 3 ModuleFoundationScaffold modules (" + scaffolds.Count + ")");
            int totalPillars = 0, totalCells = 0;
            foreach (var s in scaffolds)
            {
                s.Rebuild();
                totalPillars += s.BuiltPillarCount;
                totalCells += s.BuiltCellCount;
                Trace(s.part.partInfo.name + ": " + s.BuiltPillarCount + " pillars, " + s.BuiltCellCount + " cells");
            }
            Check(totalPillars >= 10, "built automatic terrain-adapting pillars underneath (" + totalPillars + " pillars, " + totalCells + " cells)");

            // 4. Take a low-angle showcase screenshot showing the decks + truss pillars underneath
            yield return Shot("mega", v, 0.28f, 0.65f, 65f);

            // 5. Verify PAW toggle disables and re-enables scaffolding cleanly
            var first = scaffolds[0];
            first.autoScaffold = false;
            first.Rebuild();
            Check(first.BuiltPillarCount == 0, "autoScaffold=false cleared pillars");
            first.autoScaffold = true;
            first.Rebuild();
            Check(first.BuiltPillarCount == 4, "autoScaffold=true restored 4 corner pillars (" + first.BuiltPillarCount + ")");

            done = true;
        }
    }
}
