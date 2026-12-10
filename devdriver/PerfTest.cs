using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using BaseFoundation.Editor;
using UnityEngine;

namespace BaseFoundationDev
{
    /// <summary>
    /// Benchmarks a 475-part base (matching Minimus Base.craft's 475 part count)
    /// anchored (kinematic, collider-only) vs. live (unanchored normal physics).
    /// </summary>
    public class PerfTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70;
        const int TargetParts = 475;
        bool done;
        protected override bool Complete => done;

        protected override IEnumerator Run()
        {
            yield return NewGame();
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);

            // Build a 475-part stock craft (1 root + 474 surface-attached structural panels/tanks in a grid)
            // Keep joints/crash unbreakable during the benchmark so all 475 parts stay 100% intact for both measurements.
            CheatOptions.NoCrashDamage = true;
            CheatOptions.UnbreakableJoints = true;
            var parts = BuildBaseParts(TargetParts);
            ConfigNode baseNode = LandedVessel("475-Part Base", parts, kerbin, Lat, Lon, ground + 2);
            yield return Fly(new List<ConfigNode> { baseNode }, 0);

            Vessel v = FlightGlobals.ActiveVessel;
            Check(v != null && v.parts.Count == TargetParts, "spawned " + (v != null ? v.parts.Count : 0) + "/" + TargetParts + " parts");
            if (v == null) yield break;

            yield return new WaitForSecondsRealtime(4);

            // 1. Measure LIVE (unanchored)
            Check(!Anchor.IsAnchored(v), "starts unanchored (live)");
            var live = new Stats();
            yield return Measure("LIVE (unanchored)", 10f, live);
            Check(v.parts.Count == TargetParts, "still " + v.parts.Count + "/" + TargetParts + " parts after LIVE");

            // 2. Anchor in place and measure ANCHORED
            Check(Anchor.AnchorHere(v), "AnchorHere accepted");
            yield return new WaitForSecondsRealtime(2);
            Check(Anchor.IsAnchored(v), "is anchored");
            Check(v.parts.Count == TargetParts && v.parts.All(p => p.rb == null || p.rb.isKinematic), "all " + v.parts.Count + " parts kinematic");
            var anchored = new Stats();
            yield return Measure("ANCHORED (kinematic)", 10f, anchored);

            double fpsGain = (anchored.fps - live.fps) / Math.Max(0.001, live.fps) * 100.0;
            double msDrop = (live.meanMs - anchored.meanMs) / Math.Max(0.001, live.meanMs) * 100.0;
            Trace("SUMMARY (" + v.vesselName + ", " + v.parts.Count + " parts):");
            Trace("  LIVE:     " + R(live.fps, 1) + " FPS | mean " + R(live.meanMs, 2) + " ms | p95 " + R(live.p95Ms, 2) + " ms | sim/real " + R(live.simRatio, 2) + "x");
            Trace("  ANCHORED: " + R(anchored.fps, 1) + " FPS | mean " + R(anchored.meanMs, 2) + " ms | p95 " + R(anchored.p95Ms, 2) + " ms | sim/real " + R(anchored.simRatio, 2) + "x");
            Trace("  DELTA:    " + (fpsGain >= 0 ? "+" : "") + R(fpsGain, 1) + "% FPS | frame time " + (msDrop >= 0 ? "-" : "+") + R(Math.Abs(msDrop), 1) + "%");

            done = true;
        }

        static ConfigNode[] BuildBaseParts(int count)
        {
            var nodes = new List<ConfigNode>(count);
            // Root: Rockomax16.BW
            nodes.Add(ProtoVessel.CreatePartNode("Rockomax16.BW", NewPartId()));
            // Attach remaining parts in a flat 22x22 grid of fuelTankSmallFlat around the root (parent = 0)
            int cols = 22;
            for (int i = 1; i < count; i++)
            {
                int r = (i - 1) / cols - cols / 2;
                int c = (i - 1) % cols - cols / 2;
                ConfigNode n = ProtoVessel.CreatePartNode("fuelTankSmallFlat", NewPartId());
                n.SetValue("parent", 0);
                n.SetValue("position", KSPUtil.WriteVector(new Vector3(c * 2.6f, 0f, r * 2.6f)));
                nodes.Add(n);
            }
            return nodes.ToArray();
        }

        class Stats { public double fps, meanMs, p95Ms, simRatio; }

        IEnumerator Measure(string label, float seconds, Stats outStats)
        {
            var dts = new List<float>(1000);
            float t0 = Time.realtimeSinceStartup;
            double ut0 = Planetarium.GetUniversalTime();
            while (Time.realtimeSinceStartup - t0 < seconds)
            {
                yield return null;
                dts.Add(Time.unscaledDeltaTime * 1000f);
            }
            float elapsed = Time.realtimeSinceStartup - t0;
            double utElapsed = Planetarium.GetUniversalTime() - ut0;
            dts.Sort();
            outStats.fps = dts.Count / elapsed;
            outStats.meanMs = dts.Average();
            outStats.p95Ms = dts[(int)(dts.Count * 0.95)];
            outStats.simRatio = utElapsed / elapsed;
            Trace(label + ": " + dts.Count + " frames in " + R(elapsed, 2) + " s -> " + R(outStats.fps, 1) + " FPS, mean "
                + R(outStats.meanMs, 2) + " ms, p95 " + R(outStats.p95Ms, 2) + " ms, sim/real " + R(outStats.simRatio, 2) + "x");
        }
    }
}
