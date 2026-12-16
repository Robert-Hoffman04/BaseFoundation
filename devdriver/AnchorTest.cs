using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using UnityEngine;

namespace BaseFoundationDev
{
    /// <summary>
    /// The anchoring system end to end, on Kerbin west of the KSC:
    /// a pre-anchored 3-tank tower loaded from the save 25 m up in the air, held still (and not re-placed while nothing
    /// happens), a probe dropped on it that comes to rest on top, AnchorAt to a new spot and heading, on-rails warp,
    /// save and reload, and Release (it falls).
    /// </summary>
    public class AnchorTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70, RootAboveTerrain = 25;
        bool done;
        protected override bool Complete => done;

        Vessel baseV, dropV;
        AnchorModule M => Anchor.ModuleOf(baseV);

        protected override IEnumerator Run()
        {
            yield return NewGame();
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);
            double rootAlt = ground + RootAboveTerrain;
            Trace("terrain at test spot " + R(ground, 2) + " m");

            ConfigNode baseNode = LandedVessel("anchor base", Stack("Rockomax16_BW", "Rockomax32_BW", "Rockomax64_BW"), kerbin, Lat, Lon, rootAlt);
            // Pre-anchored in the save: covers AnchorModule.OnLoad and anchoring from the first physics frame.
            ConfigNode am = baseNode.AddNode("VESSELMODULES").AddNode(nameof(AnchorModule));
            Quaternion q = UprightBodyRelative(kerbin, Lat, Lon, rootAlt);
            am.AddValue("anchored", "True");
            am.AddValue("lat", S(Lat)); am.AddValue("lon", S(Lon)); am.AddValue("alt", S(rootAlt));
            am.AddValue("rot", S(q.x) + "," + S(q.y) + "," + S(q.z) + "," + S(q.w));
            // The dropper starts 8 m over the tower's top (the X200-8's top node is ~0.9 m above its root origin).
            ConfigNode dropNode = LandedVessel("dropper", Stack("probeCoreOcto", "fuelTank"), kerbin, Lat, Lon, rootAlt + 9);
            yield return Fly(new List<ConfigNode> { baseNode, dropNode }, 0);

            baseV = FlightGlobals.Vessels.First(v => v.vesselName == "anchor base");
            dropV = FlightGlobals.Vessels.First(v => v.vesselName == "dropper");
            yield return Until(() => !dropV.packed, 30, "dropper unpacks");

            // ---- loaded from the save ----
            Check(Anchor.IsAnchored(baseV), "loaded anchored from the save");
            Check(baseV.parts.Count == 3, "base has its 3 parts (" + baseV.parts.Count + ")");
            CheckPose("after load", 0.05, 0.5);
            CheckKinematic("after load", true);
            Check(baseV.parts.All(p => p.dragModel == Part.DragModel.NONE), "stock dragModel disabled while anchored");
            var farVm = baseV.vesselModules.FirstOrDefault(vm => vm != null && vm.GetType().Name == "FARVesselAero");
            if (farVm != null)
            {
                Check(!farVm.enabled, "FARVesselAero disabled while anchored");
                bool anyFarPm = baseV.parts.SelectMany(p => p.Modules.Cast<PartModule>())
                    .Any(pm => pm != null && pm.enabled && pm.GetType().Namespace != null && pm.GetType().Namespace.StartsWith("FerramAerospaceResearch"));
                Check(!anyFarPm, "FAR PartModules disabled while anchored");
            }

            // ---- holding still, and not re-placed while nothing happens ----
            yield return new WaitForSecondsRealtime(1); // past the unpack settle window
            yield return Hold("hold", 8, true);

            // ---- a normal craft lands on it ----
            double topAlt = kerbin.GetAltitude(baseV.rootPart.transform.position) + 0.9;
            yield return new WaitForSeconds(8);
            double dropAlt = kerbin.GetAltitude(dropV.rootPart.transform.position);
            Trace("dropper root " + R(dropAlt - topAlt, 2) + " m over the tower top, speed " + R(dropV.srfSpeed, 3) + " m/s, situation " + dropV.situation);
            Check(dropAlt > topAlt && dropAlt < topAlt + 3, "dropper rests on top of the anchored tower (not through it, not on the ground)");
            Check(dropV.srfSpeed < 0.5, "dropper has come to rest (" + R(dropV.srfSpeed, 3) + " m/s)");
            Check(!dropV.parts.Any(p => p.rb == null || p.rb.isKinematic), "dropper still has normal physics");
            CheckPose("after the impact", 0.01, 0.1);
            yield return Shot("dropped", baseV, 10, 40, 40);

            // ---- AnchorAt: a new spot 40 m up, turned 90 degrees ----
            double lat2 = Lat + 0.0006, alt2 = kerbin.TerrainAltitude(lat2, Lon, true) + 40;
            var layout = Layout();
            Check(Anchor.AnchorAt(baseV, lat2, Lon, alt2, Quaternion.AngleAxis(90, Vector3.up)), "AnchorAt accepted");
            yield return new WaitForFixedUpdate(); yield return new WaitForFixedUpdate();
            Check(Math.Abs(M.Latitude - lat2) < 1e-9 && Math.Abs(M.Altitude - alt2) < 1e-6, "anchor values set");
            CheckPose("after AnchorAt", 0.05, 0.5);
            Vector3 north = Vector3.ProjectOnPlane(kerbin.bodyTransform.up, baseV.rootPart.transform.up).normalized;
            float heading = Vector3.SignedAngle(north, baseV.rootPart.transform.forward, baseV.rootPart.transform.up);
            Check(Math.Abs(Math.Abs(heading) - 90) < 1, "turned 90 degrees about up (" + R(heading, 2) + ")");
            CheckLayout(layout, "after AnchorAt");
            yield return Hold("hold after AnchorAt", 4, true);

            // ---- on-rails warp: pack and unpack ----
            Vector3d before = Geo();
            TimeWarp.SetRate(2, true);
            yield return Until(() => baseV.packed, 15, "packs in warp");
            yield return new WaitForSecondsRealtime(3);
            Check(baseV.situation == Vessel.Situations.LANDED, "landed while packed (" + baseV.situation + ")");
            TimeWarp.SetRate(0, true);
            yield return Until(() => !baseV.packed, 30, "unpacks after warp");
            yield return new WaitForSecondsRealtime(2);
            CheckPose("after warp", 0.05, 0.5);
            CheckLayout(layout, "after warp");
            CheckKinematic("after warp", true);
            Trace("moved over warp " + R((Geo() - before).magnitude, 4) + " m");
            yield return Hold("hold after warp", 3, false);

            // ---- save and reload ----
            Guid id = baseV.id;
            GamePersistence.SaveGame(HighLogic.CurrentGame.Updated(), "persistent", Save, SaveMode.OVERWRITE);
            yield return LoadAndFly(id);
            baseV = FlightGlobals.Vessels.First(v => v.id == id);
            Check(Anchor.IsAnchored(baseV), "still anchored after save and reload");
            Check(Math.Abs(M.Latitude - lat2) < 1e-9 && Math.Abs(M.Altitude - alt2) < 1e-6, "anchor values kept through the save");
            CheckPose("after reload", 0.05, 0.5);
            CheckLayout(layout, "after reload");
            CheckKinematic("after reload", true);
            yield return Hold("hold after reload", 3, false);

            // ---- release: it falls ----
            double a0 = kerbin.GetAltitude(baseV.rootPart.transform.position);
            Anchor.Release(baseV);
            Check(!Anchor.IsAnchored(baseV), "released");
            for (int f = 0; f < 75; f++)
            {
                yield return new WaitForFixedUpdate();
                if (f < 6 || f % 15 == 0) TraceState("release f" + f, a0);
            }
            ReleaseDiag();
            CheckKinematic("after release", false);
            double a1 = kerbin.GetAltitude(baseV.rootPart.transform.position);
            Check(a0 - a1 > 5, "falls after release (dropped " + R(a0 - a1, 2) + " m in 1.5 s)");
            if (a0 - a1 <= 5)
            {
                // Diagnosis only: does the body simulate at all?
                baseV.rootPart.rb.AddForce(-baseV.upAxis * 2f, ForceMode.VelocityChange);
                yield return new WaitForFixedUpdate();
                TraceState("probe after 2 m/s down kick", a0);
                yield return new WaitForFixedUpdate();
                TraceState("probe +1", a0);
                yield return new WaitForSeconds(0.5f);
                TraceState("probe +0.5 s", a0);
            }
            done = true;
        }

        // ---- measurements ----

        void ReleaseDiag()
        {
            Trace("DIAG autoSim " + Physics.autoSimulation + " gravity " + Physics.gravity + " krakensbane " + R(Krakensbane.GetFrameVelocity().magnitude, 3)
                + " pause " + FlightDriver.Pause + " planetPause " + (Planetarium.fetch != null && Planetarium.fetch.pause));
            foreach (var p in baseV.parts)
            {
                var rb = p.rb;
                var fi = p.GetComponent<FlightIntegrator>() ?? baseV.GetComponent<FlightIntegrator>();
                Trace("DIAG part " + p.partInfo.name + " packed " + p.packed + " state " + p.State + " phys " + p.physicalSignificance
                    + " mass " + (rb ? R(rb.mass, 3) : "-") + " kin " + (rb ? rb.isKinematic.ToString() : "-") + " rbPos-tr " + (rb ? R((rb.position - p.transform.position).magnitude, 3) : "-")
                    + " detect " + (rb ? rb.detectCollisions.ToString() : "-") + " ce " + (p.GetComponent<CollisionEnhancer>()?.enabled)
                    + " fiRun " + (fi != null ? fi.isRunning.ToString() : "none") + " enabled " + p.enabled + " active " + p.gameObject.activeInHierarchy
                    + " joints [" + string.Join(", ", p.GetComponents<Joint>().Select(j => (j.connectedBody ? j.connectedBody.name + (j.connectedBody.isKinematic ? "(kin)" : "") : "world")).ToArray()) + "]");
            }
        }

        void TraceState(string what, double a0)
        {
            var rb = baseV.rootPart.rb;
            var pc = baseV.precalc;
            Trace(what + ": dAlt " + R(baseV.mainBody.GetAltitude(baseV.rootPart.transform.position) - a0, 3)
                + " v " + (rb ? R(rb.velocity.magnitude, 3) : "-") + " kin " + (rb ? rb.isKinematic.ToString() : "-")
                + " sleep " + (rb ? rb.IsSleeping().ToString() : "-") + " cons " + (rb ? rb.constraints.ToString() : "-")
                + " mode " + baseV.orbitDriver.updateMode + " last " + baseV.orbitDriver.lastMode
                + " gMul " + R(baseV.gravityMultiplier, 3) + " ease " + pc.isEasingGravity
                + " iAcc " + R(pc.integrationAccel.magnitude, 3) + " preOff " + R(pc.preIntegrationVelocityOffset.magnitude, 3)
                + " landed " + baseV.Landed + " sit " + baseV.situation + " pgc " + baseV.permanentGroundContact
                + " packed " + baseV.packed + " ts " + R(Time.timeScale, 2) + " fdt " + R(Time.fixedDeltaTime, 3)
                + " anchored " + Anchor.IsAnchored(baseV) + " pins " + M.PinCount + " active " + (FlightGlobals.ActiveVessel == baseV)
                + " fi " + (baseV.rootPart.GetComponent<FlightIntegrator>() != null || baseV.GetComponent<FlightIntegrator>() != null));
        }

        Vector3d AnchorWorld() => baseV.mainBody.GetWorldSurfacePosition(M.Latitude, M.Longitude, M.Altitude);

        /// <summary>Root position in the body's frame (immune to floating origin shifts).</summary>
        Vector3d Geo() => baseV.mainBody.bodyTransform.InverseTransformPoint(baseV.rootPart.transform.position);

        void CheckPose(string what, double maxMetres, double maxDegrees)
        {
            double d = (AnchorWorld() - (Vector3d)baseV.rootPart.transform.position).magnitude;
            float a = Quaternion.Angle(baseV.rootPart.transform.rotation, baseV.mainBody.bodyTransform.rotation * M.BodyRelativeRotation);
            Check(d < maxMetres && a < maxDegrees, what + ": root at the anchor (" + R(d) + " m, " + R(a, 3) + " deg off)");
            Check(baseV.situation == Vessel.Situations.LANDED, what + ": situation LANDED (" + baseV.situation + ")");
        }

        void CheckKinematic(string what, bool want)
        {
            int n = baseV.parts.Count(p => p.rb != null && p.rb.isKinematic == want);
            Check(n == baseV.parts.Count, what + ": " + n + "/" + baseV.parts.Count + " parts " + (want ? "kinematic" : "non-kinematic"));
        }

        List<Vector3> Layout()
        {
            Transform r = baseV.rootPart.transform;
            return baseV.parts.Select(p => r.InverseTransformPoint(p.transform.position)).ToList();
        }

        void CheckLayout(List<Vector3> before, string what)
        {
            var now = Layout();
            float worst = before.Count == now.Count ? before.Zip(now, (a, b) => (a - b).magnitude).Max() : float.MaxValue;
            Check(worst < 0.01f, what + ": part layout kept (worst " + R(worst) + " m)");
        }

        /// <summary>Watch for seconds: the root must not move in the body frame and, when idle, no part re-placing.</summary>
        IEnumerator Hold(string what, float seconds, bool expectNoPins)
        {
            Vector3d start = Geo();
            int pins = M.PinCount;
            double worst = 0;
            float t = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - t < seconds)
            {
                yield return new WaitForFixedUpdate();
                worst = Math.Max(worst, (Geo() - start).magnitude);
            }
            int extra = M.PinCount - pins;
            Trace(what + ": moved at most " + R(worst, 5) + " m over " + seconds + " s, re-placed " + extra + " times");
            Check(worst < 0.005, what + ": did not move (" + R(worst, 5) + " m)");
            if (expectNoPins) Check(extra == 0, what + ": no re-placing while nothing happens (" + extra + ")");
        }
    }
}
