using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Suppresses Flight-only IMGUI addons while the base construction editor is open.
    /// </summary>
    internal static class FlightGui
    {
        private static readonly HashSet<MethodBase> patched = new HashSet<MethodBase>();
        internal static Harmony Harmony;

        private static readonly Dictionary<Type, bool> flightOnly = new Dictionary<Type, bool>();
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
                if (t.Assembly == typeof(FlightGui).Assembly || t.Assembly == typeof(Part).Assembly || t.Assembly == typeof(MonoBehaviour).Assembly)
                {
                    done.Add(t);
                    continue;
                }
                bool flight = FlightOnly(t) || mb.gameObject.scene == flightScene;
                if (!flight)
                {
                    mb.GetComponents(siblings);
                    foreach (var o in siblings)
                        if (o != null && o != mb && FlightOnly(o.GetType())) { flight = true; break; }
                    siblings.Clear();
                }
                if (flight) { PatchOnGUI(t); done.Add(t); }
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
                }
                catch (Exception e) { Debug.LogWarning("[BaseFoundation] flight OnGUI " + c.Name + " not patched: " + e.Message); }
            }
        }

        private static bool SkipWhileHosted(object __instance)
        {
            if (!BaseEditorHost.Hosting) return true;
            if (__instance is PartModule pm && pm != null && pm.part != null && pm.part.vessel == null) return true;
            return false;
        }
    }
}
