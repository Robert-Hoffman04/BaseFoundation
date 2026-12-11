using System.Linq;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// The flight world's freeze while the editor is hosted (PLAN §3), without stopping Unity's clock.
    ///
    /// The stock editor runs at Time.timeScale 1: part animations (legacy Animation and Animator advance with scaled time),
    /// coroutines on scaled time, FixedUpdate, tweens and the UI all depend on it, so no list of per-method time patches can
    /// make a timeScale-0 editor behave like stock. Instead the game is paused the stock way (FlightDriver.SetPause: the pause
    /// flag, onGamePause for every listener, the pause input lock that the host swaps) and then the clock runs again, with
    /// the flight world held still by other means:
    /// <list type="bullet">
    /// <item>Physics: Physics.autoSimulation off (no rigidbody, joint or collision step; velocities kept for the resume).</item>
    /// <item>Universal time and the planetarium: Planetarium.pause (UT doesn't advance, bodies don't move or turn).</item>
    /// <item>Loaded vessels: every script (Vessel, Part, PartModule, VesselModule, OrbitDriver, mods' components), Animation
    /// and Animator on every part (each physical part is a root object in flight) is disabled, and particle systems are paused: no part or module update, resource
    /// flow, engine, converter, heat or animation runs.</item>
    /// <item>The flight frame: Krakensbane, FloatingOrigin and OrbitPhysicsManager are disabled (no frame shifts or packing).</item>
    /// </list>
    /// Everything is put back exactly on thaw. Design parts are separate roots (never in a vessel hierarchy) and the editor
    /// scene isn't touched, so they run with normal time, as in the VAB.
    /// </summary>
    internal static class WorldFreeze
    {
        public static bool Active { get; private set; }

        private static bool autoSim, autoSync, planetariumPause;
        private static readonly List<Behaviour> disabled = new List<Behaviour>();
        private static readonly List<ParticleSystem> paused = new List<ParticleSystem>();
        private static readonly HashSet<Vessel> held = new HashSet<Vessel>();
        private static readonly List<string> skippedCamera = new List<string>();

        private static void Log(string s) => Debug.Log($"[{"BaseFoundation"}] world freeze: {s}");

        public static void Freeze()
        {
            if (Active) return;
            Active = true;
            autoSim = Physics.autoSimulation;
            autoSync = Physics.autoSyncTransforms;
            Physics.autoSimulation = false;
            Physics.autoSyncTransforms = true;   // the editor's raycasts see moved design parts without a physics step
            planetariumPause = Planetarium.fetch != null && Planetarium.fetch.pause;
            if (Planetarium.fetch != null) Planetarium.fetch.pause = true;
            skippedCamera.Clear();
            HoldGlobals();
            foreach (var v in FlightGlobals.VesselsLoaded.ToArray()) Hold(v);
            Log($"physics off, UT {Planetarium.GetUniversalTime():F2} held, {held.Count} loaded vessel(s): {disabled.Count} component(s) disabled, {paused.Count} particle system(s) paused; camera components left running: [{string.Join(", ", skippedCamera.ToArray())}]; disabled: [{string.Join(", ", disabled.Select(b => b == null ? "-" : b.GetType().Name).Distinct().ToArray())}]");
        }

        private static void HoldGlobals()
        {
            foreach (var b in new Behaviour[] { Object.FindObjectOfType<Krakensbane>(), FloatingOrigin.fetch, Object.FindObjectOfType<OrbitPhysicsManager>() })
                if (b != null && b.enabled) { b.enabled = false; disabled.Add(b); }
        }

        private static void Hold(Vessel v)
        {
            if (v == null || !held.Add(v)) return;
            // Every part, not only the vessel's hierarchy: in flight each physical part is a root object of its own (Part.SetupRigidbody
            // unparents it), so the vessel's hierarchy is only the root part and its physicsless children. Held that way, the other
            // parts' modules ran on: the wheels' VehiclePhysics FixedUpdate kept calling AddForceAtPosition with physics off, and
            // the forces of the whole session, accumulated, were applied in the first physics step after the thaw (a landed rover
            // jumped and bounced). Each object is visited once (a part's hierarchy holds its physicsless children).
            var roots = new List<GameObject> { v.gameObject };
            foreach (var part in v.parts) if (part != null && part.gameObject != v.gameObject) roots.Add(part.gameObject);
            foreach (var go in roots)
            foreach (var b in go.GetComponentsInChildren<Behaviour>(true))
            {
                if (b == null || !b.enabled) continue;
                if (!(b is MonoBehaviour || b is Animation || b is Animator)) continue;
                if (b.GetType().Assembly == typeof(WorldFreeze).Assembly) continue;   // the build port (its menu entries, markers)
                // The flight cameras can sit in the active vessel's hierarchy (the camera pivot follows the vessel): they and
                // the render components mods put on them (EVE's cloud renderer, scatterer) keep running; the view isn't frozen.
                if (b.GetComponentInParent<Camera>() != null || (FlightCamera.fetch != null && b.transform.IsChildOf(FlightCamera.fetch.transform)))
                {
                    if (!(b is Camera)) skippedCamera.Add(b.GetType().Name + " on " + b.name);
                    continue;
                }
                // The vessel's reflection probe (FlightReflectionProbe: the sky/ground reflections on its parts) is rendering,
                // not simulation: frozen, the parts lose their reflections and look different from flight.
                if (b is FlightReflectionProbe) { skippedCamera.Add(b.GetType().Name + " on " + b.name); continue; }
                var p = b.GetComponentInParent<Part>();
                if (p != null && p.vessel != v) continue;   // design parts are never under a vessel; be safe anyway
                b.enabled = false;
                disabled.Add(b);
            }
            foreach (var go in roots)
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                    if (ps != null && ps.isPlaying) { ps.Pause(false); paused.Add(ps); }
        }

        /// <summary>Each frame while hosted: nothing has thawed (a mod or stock code turning physics or the clock back on).</summary>
        public static string Reassert()
        {
            if (!Active) return null;
            var sb = new StringBuilder();
            if (Physics.autoSimulation) { Physics.autoSimulation = false; sb.Append("physics simulation was on; "); }
            if (Planetarium.fetch != null && !Planetarium.fetch.pause) { Planetarium.fetch.pause = true; sb.Append("planetarium was running; "); }
            int before = disabled.Count;
            foreach (var v in FlightGlobals.VesselsLoaded.ToArray()) Hold(v);
            if (disabled.Count != before) sb.Append("held a newly loaded vessel; ");
            return sb.Length == 0 ? null : sb.ToString();
        }

        /// <summary>The world is still (for checks): physics off, UT held, loaded vessels' scripts off.</summary>
        public static bool Holding => Active && !Physics.autoSimulation && Planetarium.fetch != null && Planetarium.fetch.pause;

        public static string Thaw()
        {
            if (!Active) return "not frozen";
            int n = 0, ps = 0;
            foreach (var b in disabled) if (b != null) { b.enabled = true; n++; }
            foreach (var p in paused) if (p != null) { p.Play(false); ps++; }
            disabled.Clear(); paused.Clear(); held.Clear();
            if (Planetarium.fetch != null) Planetarium.fetch.pause = planetariumPause;
            Physics.autoSyncTransforms = autoSync;
            Physics.autoSimulation = autoSim;
            Active = false;
            return $"world thawed: {n} component(s) re-enabled, {ps} particle system(s) resumed, physics simulation {autoSim}, planetarium pause {planetariumPause}";
        }
    }
}
