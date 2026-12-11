using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Flight-scene IMGUI (Kerbal Engineer's flight windows, any mod's flight addon that draws in OnGUI) must not draw in the
    /// hosted editor: it is flight UI. The OnGUI of every Flight-only KSPAddon (and of the behaviours that sit on the same
    /// GameObject: KER's SectionWindow) skips while hosted. Editor addons and design parts are unaffected; a mod whose editor
    /// addons run in the design view also has its flight-only addons paused (<see cref="HostedMods"/>).
    /// </summary>
    public static class FlightGui
    {
        private static readonly HashSet<MethodBase> patched = new HashSet<MethodBase>();
        public static readonly List<string> Suppressed = new List<string>();
        public static int Skipped, Passed;
        internal static Harmony Harmony;

        private static bool Hosting => EditorHost.Hosting;

        private static readonly Dictionary<Type, bool> flightOnly = new Dictionary<Type, bool>();
        /// <summary>Types already handled (their OnGUI patched, their mod's flight form paused) or never flight UI (stock,
        /// Shipyard): the scan skips them with one lookup. It runs every few seconds while hosted over every behaviour in the
        /// scene, design parts' modules included, so it must not allocate or read attributes per object.</summary>
        private static readonly HashSet<Type> done = new HashSet<Type>();
        private static readonly List<MonoBehaviour> siblings = new List<MonoBehaviour>();

        private static bool FlightOnly(Type t)
        {
            if (flightOnly.TryGetValue(t, out bool b)) return b;
            var a = (KSPAddon)Attribute.GetCustomAttribute(t, typeof(KSPAddon), false);
            b = a != null && a.startup == KSPAddon.Startup.Flight;
            flightOnly[t] = b;
            return b;
        }

        /// <summary>Patches the OnGUI of the flight addons present (instances live in the flight scene when the editor opens).</summary>
        public static void Scan()
        {
            if (Harmony == null) return;
            var v = FlightGlobals.ActiveVessel;
            var flightScene = v != null ? v.gameObject.scene : UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null) continue;
                var t = mb.GetType();
                if (done.Contains(t)) continue;
                if (t.Assembly == typeof(FlightGui).Assembly || t.Assembly == typeof(Part).Assembly || t.Assembly == typeof(MonoBehaviour).Assembly) { done.Add(t); continue; }
                if (EditorHost.StartedAddons.Contains(t.FullName) && (!HostedMods.IsMultiScene(t) || HostedMods.IsEditorInstance(mb))) continue;   // the editor addons started for the build tool
                // Flight addons live in the flight scene (the scene's own behaviours, not the persistent Instantly addons).
                bool flight = FlightOnly(t) || mb.gameObject.scene == flightScene;
                if (!flight)
                {
                    mb.GetComponents(siblings);
                    foreach (var o in siblings)
                        if (o != null && o != mb && FlightOnly(o.GetType())) { flight = true; break; }
                    siblings.Clear();
                }
                if (flight) { PatchOnGUI(t); HostedMods.PauseFlightForm(t); done.Add(t); }
            }
        }

        private static void PatchOnGUI(Type t)
        {
            for (var c = t; c != null && c != typeof(MonoBehaviour); c = c.BaseType)
            {
                var m = c.GetMethod("OnGUI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (m == null || m.IsAbstract || m.GetMethodBody() == null || !patched.Add(m)) continue;
                try
                {
                    Harmony.Patch(m, prefix: new HarmonyMethod(typeof(FlightGui), nameof(SkipWhileHosted)));
                    Suppressed.Add(c.Name);
                    Debug.Log($"[{"BaseFoundation"}] flight IMGUI suppressed while hosted: {c.FullName}.OnGUI");
                }
                catch (Exception e) { Debug.LogWarning($"[{"BaseFoundation"}] flight OnGUI {c.Name} not patched: {e.Message}"); }
            }
        }

        private static bool SkipWhileHosted(object __instance)
        {
            if (!Hosting) { Passed++; return true; }
            // The editor's own: an editor addon's object, or a design part's module (design parts live in the flight scene too).
            if (HostedMods.IsEditorInstance(__instance) || (__instance is PartModule pm && pm != null && pm.part != null && pm.part.vessel == null)) return true;
            Skipped++;
            return false;
        }
    }

    internal sealed class EditorHostBehaviourMarker : MonoBehaviour { }
}
