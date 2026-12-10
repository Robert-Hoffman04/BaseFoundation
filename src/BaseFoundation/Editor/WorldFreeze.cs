using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Freezes the flight world while the base construction editor is open, without stopping Unity's clock
    /// (stock editor UI, tweens, coroutines and animations require Time.timeScale == 1).
    /// </summary>
    internal static class WorldFreeze
    {
        public static bool Active { get; private set; }

        private static bool autoSim, autoSync, planetariumPause;
        private static readonly List<Behaviour> disabled = new List<Behaviour>();
        private static readonly List<ParticleSystem> paused = new List<ParticleSystem>();
        private static readonly HashSet<Vessel> held = new HashSet<Vessel>();

        private static void Log(string s) => Debug.Log("[BaseFoundation] world freeze: " + s);

        public static void Freeze()
        {
            if (Active) return;
            Active = true;
            autoSim = Physics.autoSimulation;
            autoSync = Physics.autoSyncTransforms;
            Physics.autoSimulation = false;
            Physics.autoSyncTransforms = true;
            planetariumPause = Planetarium.fetch != null && Planetarium.fetch.pause;
            if (Planetarium.fetch != null) Planetarium.fetch.pause = true;
            HoldGlobals();
            foreach (var v in FlightGlobals.VesselsLoaded.ToArray()) Hold(v);
            Log($"physics off, UT {Planetarium.GetUniversalTime():F2} held, {held.Count} loaded vessel(s), {disabled.Count} component(s) disabled");
        }

        private static void HoldGlobals()
        {
            foreach (var b in new Behaviour[] { Object.FindObjectOfType<Krakensbane>(), FloatingOrigin.fetch, Object.FindObjectOfType<OrbitPhysicsManager>() })
                if (b != null && b.enabled) { b.enabled = false; disabled.Add(b); }
        }

        private static void Hold(Vessel v)
        {
            if (v == null || !held.Add(v)) return;
            var roots = new List<GameObject> { v.gameObject };
            foreach (var part in v.parts) if (part != null && part.gameObject != v.gameObject) roots.Add(part.gameObject);
            foreach (var go in roots)
            foreach (var b in go.GetComponentsInChildren<Behaviour>(true))
            {
                if (b == null || !b.enabled) continue;
                if (!(b is MonoBehaviour || b is Animation || b is Animator)) continue;
                if (b.GetType().Assembly == typeof(WorldFreeze).Assembly) continue;
                if (b.GetComponentInParent<Camera>() != null || (FlightCamera.fetch != null && b.transform.IsChildOf(FlightCamera.fetch.transform)))
                    continue;
                if (b is FlightReflectionProbe) continue;
                var p = b.GetComponentInParent<Part>();
                if (p != null && p.vessel != v) continue;
                b.enabled = false;
                disabled.Add(b);
            }
            foreach (var go in roots)
                foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
                    if (ps != null && ps.isPlaying) { ps.Pause(false); paused.Add(ps); }
        }

        public static void Reassert()
        {
            if (!Active) return;
            if (Physics.autoSimulation) Physics.autoSimulation = false;
            if (Planetarium.fetch != null && !Planetarium.fetch.pause) Planetarium.fetch.pause = true;
            foreach (var v in FlightGlobals.VesselsLoaded.ToArray()) Hold(v);
        }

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
            return $"thawed {n} component(s), {ps} particle system(s)";
        }
    }
}
