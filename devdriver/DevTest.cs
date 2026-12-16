using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace BaseFoundationDev
{
    /// <summary>Starts the test named in basefoundation-test.txt, which tools/launch-test.sh writes. No file, no test.</summary>
    [KSPAddon(KSPAddon.Startup.MainMenu, true)]
    public class DevStart : MonoBehaviour
    {
        private void Start()
        {
            string file = KSPUtil.ApplicationRootPath + "basefoundation-test.txt";
            string[] words = File.Exists(file) ? File.ReadAllText(file).Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries) : new string[0];
            if (words.Length == 0) return;
            DevTest.Queue = new Queue<string>(words);
            DevTest.StartNext();
        }
    }

    /// <summary>Base of in-game tests: trace file, checks, and a result line whatever happens. (After VolumetricAsteroids' DevTest.)</summary>
    public abstract class DevTest : MonoBehaviour
    {
        protected const string Save = "basefoundation-test";
        protected int Bad, Checks;
        private static string _trace;

        // Unbuffered, unlike KSP.log.
        protected static void Trace(string s) { Debug.Log("[BaseFoundationDev] " + s); File.AppendAllText(_trace, s + "\n"); }
        protected bool Check(bool ok, string what) { Checks++; if (!ok) Bad++; Trace((ok ? "ok   " : "FAIL ") + what); return ok; }
        protected static string S(object o) => Convert.ToString(o, CultureInfo.InvariantCulture);
        protected static string R(double d, int digits = 4) => S(Math.Round(d, digits));

        /// <summary>Test words still to run, in order ("anchor compat" runs both in one launch; one RESULT line at the end).</summary>
        internal static Queue<string> Queue = new Queue<string>();
        private static int totalBad, totalChecks;

        internal static void StartNext()
        {
            string w = Queue.Dequeue();
            var go = new GameObject("BaseFoundation test " + w);
            DontDestroyOnLoad(go);
            if (w == "anchor") go.AddComponent<AnchorTest>();
            else if (w == "editor") go.AddComponent<EditorTest>();
            else if (w == "perf") go.AddComponent<PerfTest>();
            else if (w == "foundation") go.AddComponent<FoundationTest>();
            else if (w == "buildings") go.AddComponent<BuildingTest>();
            else if (w == "construction") go.AddComponent<ConstructionTest>();
            else if (w == "compat") go.AddComponent<ConstructionTest>().Compat = true;
            else Debug.Log("[BaseFoundationDev] unknown test " + w);
        }

        protected abstract IEnumerator Run();
        protected abstract bool Complete { get; }

        private void Start()
        {
            _trace = KSPUtil.ApplicationRootPath + "basefoundation-trace.txt";
            StartCoroutine(Guard());
        }

        /// <summary>Runs nested coroutines by hand so that an exception reaches the handler.</summary>
        protected IEnumerator Guarded(IEnumerator run, string what)
        {
            var stack = new Stack<IEnumerator>();
            for (;;)
            {
                bool more;
                try { more = run.MoveNext(); }
                catch (Exception e) { Debug.LogException(e); Check(false, what + ": exception " + e.ToString().Replace("\n", " | ")); yield break; }
                if (!more) { if (stack.Count == 0) yield break; run = stack.Pop(); continue; }
                if (run.Current is IEnumerator inner) { stack.Push(run); run = inner; }
                else yield return run.Current;
            }
        }

        private IEnumerator Guard()
        {
            yield return Guarded(Run(), "test");
            totalBad += Bad + (Complete ? 0 : 1); totalChecks += Checks;
            if (Queue.Count > 0)
            {
                Trace("PART " + GetType().Name + " " + (Bad == 0 && Complete ? "PASS" : "FAIL") + " (" + Checks + " checks, " + Bad + " bad)");
                StartNext();
                Destroy(gameObject);
                yield break;
            }
            Trace("RESULT " + (totalBad == 0 ? "PASS" : "FAIL") + " (" + totalChecks + " checks, " + totalBad + " bad)");
            yield return new WaitForSecondsRealtime(2);
            Application.Quit();
        }

        protected static IEnumerator Until(Func<bool> f, float max, string what)
        {
            float t = Time.realtimeSinceStartup;
            while (!f())
            {
                if (Time.realtimeSinceStartup - t > max) throw new TimeoutException("timed out waiting for " + what);
                yield return null;
            }
        }

        /// <summary>New sandbox save, at the space center.</summary>
        protected IEnumerator NewGame()
        {
            yield return new WaitForSecondsRealtime(5);
            Trace("game " + Versioning.GetVersionString() + ", Unity " + Application.unityVersion + ", " + SystemInfo.graphicsDeviceType);
            Check(AssemblyLoader.loadedAssemblies.Any(a => a.assembly.GetName().Name == "BaseFoundation"), "plugin assembly loaded");
            Game g = GamePersistence.CreateNewGame(Save, Game.Modes.SANDBOX, GameParameters.GetDefaultParameters(Game.Modes.SANDBOX,
                GameParameters.Preset.Normal), "Squad/Flags/default", GameScenes.SPACECENTER, EditorFacility.VAB);
            HighLogic.CurrentGame = g;
            HighLogic.SaveFolder = Save;
            g.Start();
            yield return Until(() => HighLogic.LoadedScene == GameScenes.SPACECENTER, 120, "space center");
            yield return new WaitForSecondsRealtime(5);
        }

        /// <summary>Replace the save's vessels with these, save, load and fly the one at index focus.</summary>
        protected IEnumerator Fly(List<ConfigNode> vessels, int focus)
        {
            Game g = HighLogic.CurrentGame.Updated();
            g.flightState.protoVessels.Clear();
            var ids = new List<Guid>();
            foreach (ConfigNode n in vessels) { var pv = new ProtoVessel(n, g); g.flightState.protoVessels.Add(pv); ids.Add(pv.vesselID); }
            GamePersistence.SaveGame(g, "persistent", Save, SaveMode.OVERWRITE);
            yield return LoadAndFly(ids[focus]);
        }

        /// <summary>Load the persistent save and fly the vessel with this id, unpacked.</summary>
        protected IEnumerator LoadAndFly(Guid id)
        {
            Game g2 = GamePersistence.LoadGame("persistent", Save, true, false);
            FlightDriver.StartAndFocusVessel(g2, g2.flightState.protoVessels.FindIndex(p => p.vesselID == id));
            yield return Until(() => HighLogic.LoadedSceneIsFlight && FlightGlobals.ready && FlightGlobals.ActiveVessel != null
                && !FlightGlobals.ActiveVessel.packed, 120, "flight");
            yield return new WaitForSecondsRealtime(3);
        }

        protected static uint NewPartId() => ShipConstruction.GetUniqueFlightID(HighLogic.CurrentGame.flightState);

        /// <summary>Stacked parts: names[0] is the root (top), each next one below the last. (After VolumetricAsteroids' PhysicsSpike.)</summary>
        protected static ConfigNode[] Stack(params string[] names)
        {
            var nodes = new List<ConfigNode>();
            var prefabs = new List<Part>();
            var pos = new List<Vector3>();
            foreach (string raw in names)
            {
                string name = raw.Replace('_', '.'); // KSP's part names use '.' where the cfg has '_'
                Part pf = (PartLoader.getPartInfoByName(name) ?? throw new ArgumentException("no part " + name)).partPrefab;
                ConfigNode n = ProtoVessel.CreatePartNode(name, NewPartId());
                int me = nodes.Count;
                Vector3 p = Vector3.zero;
                if (me > 0)
                {
                    int parent = me - 1;
                    p = pos[parent] + prefabs[parent].FindAttachNode("bottom").position - pf.FindAttachNode("top").position;
                    n.SetValue("parent", parent);
                    n.SetValue("position", KSPUtil.WriteVector(p));
                    Link(n, "top", parent);
                    Link(nodes[parent], "bottom", me);
                }
                nodes.Add(n); prefabs.Add(pf); pos.Add(p);
            }
            return nodes.ToArray();
        }

        static void Link(ConfigNode part, string node, int other)
        {
            string[] v = part.GetValues("attN");
            part.RemoveValues("attN");
            foreach (string s in v) part.AddValue("attN", s.StartsWith(node + ",") ? node + ", " + other : s);
        }

        /// <summary>A landed vessel node with its root part at lat/lon and altitude above sea level, upright.</summary>
        protected static ConfigNode LandedVessel(string name, ConfigNode[] parts, CelestialBody b, double lat, double lon, double alt)
        {
            var orbit = new Orbit(0, 0, b.Radius + 100000, 0, 0, 0, Planetarium.GetUniversalTime(), b);
            ConfigNode n = ProtoVessel.CreateVesselNode(name, VesselType.Ship, orbit, 0, parts);
            n.SetValue("sit", "LANDED"); n.SetValue("landed", "True"); n.SetValue("splashed", "False");
            n.SetValue("lat", S(lat)); n.SetValue("lon", S(lon)); n.SetValue("alt", S(alt));
            n.SetValue("hgt", S(alt - b.TerrainAltitude(lat, lon, true)), true);
            n.SetValue("rot", KSPUtil.WriteQuaternion(UprightBodyRelative(b, lat, lon, alt)), true);
            return n;
        }

        /// <summary>Body-relative rotation (as vessel "rot" / srfRelRotation) of an upright part at that spot.</summary>
        protected static Quaternion UprightBodyRelative(CelestialBody b, double lat, double lon, double alt)
            => Quaternion.Inverse(b.bodyTransform.rotation) * BaseFoundation.Anchoring.Anchor.SurfaceFrame(b, b.GetWorldSurfacePosition(lat, lon, alt));

        protected static IEnumerator Shot(string name, Vessel target, float pitch, float hdg, float dist)
        {
            GameEvents.onHideUI.Fire();
            FlightCamera cam = FlightCamera.fetch;
            cam.SetDistance(dist); cam.camPitch = pitch; cam.camHdg = hdg;
            yield return new WaitForSecondsRealtime(2);
            ScreenCapture.CaptureScreenshot(KSPUtil.ApplicationRootPath + "basefoundation-" + name + ".png");
            yield return null; yield return null; yield return new WaitForSecondsRealtime(1);
            GameEvents.onShowUI.Fire();
        }
    }
}
