using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using KSP.UI.Screens;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Other mods in the hosted design view show what they show in the stock editor (PLAN §3): their editor windows, their
    /// editor launcher buttons and their editor part-menu fields, not their flight forms. Mods decide editor or flight from the
    /// scene they start in (KSPAddon startup) and from HighLogic's scene flags; the hosted editor lives in the flight scene, so:
    /// <list type="bullet">
    /// <item>Editor addons (KSPAddon EditorAny) start when the editor opens, as KSP's AddonLoader would start them for the
    /// editor scene, and go when it closes. Their Unity messages and IMGUI windows run in the editor scene context
    /// (<see cref="EditorHostPatches.EditorScope"/>). Addons that change how the world renders stay off (HOSTED_EDITOR
    /// skipAddon): the design view shows the live flight world.</item>
    /// <item>Mod scenario modules that also run in the editor (KSPScenario with EDITOR, e.g. Kerbalism's UI and planner) run
    /// their Update, LateUpdate and OnGUI in the editor context while the design view is up. Their FixedUpdate (simulation)
    /// stays with the frozen flight world.</item>
    /// <item>The flight-only addons (KSPAddon Flight, FlightAndKSC) of a mod whose editor addons run here pause while hosted,
    /// as on a real scene change their flight form would be gone (Kerbal Engineer's flight core no longer feeds the shared
    /// simulation with the flight vessel). Flight-scene IMGUI is skipped for every mod (<see cref="FlightGui"/>).</item>
    /// </list>
    /// Part modules on design parts and their part menus already run in the editor context (EditorHostPatches.EditorScope).
    /// Background threads a mod starts read HighLogic's flags directly and see flight (Kerbal Engineer's simulation thread:
    /// its editor results don't depend on it, except the RCS delta-v line it only fills in the editor).
    /// </summary>
    public static class HostedMods
    {
        internal static Harmony Harmony;
        private static void Log(string s) => Debug.Log($"[{"BaseFoundation"}] hosted editor: mods: {s}");

        /// <summary>Default for HOSTED_EDITOR skipAddon: editor addons that change rendering (lighting, materials, reflections).</summary>
        public static readonly string[] DefaultSkip =
        {
            "Deferred.EditorLighting",
            "Kopernicus.Components.EditorMaterialFixer",
            "KSPShaderTools.Addon.EditorReflectionUpdate",
            // Hangar Extender: enlarges the VAB/SPH building. There is none here, and it searches the whole scene for it every frame.
            "FShangarExtender.FSeditorExtender",
        };

        private static readonly HashSet<GameObject> editorObjects = new HashSet<GameObject>();
        private static readonly HashSet<KeyValuePair<MethodBase, string>> patched = new HashSet<KeyValuePair<MethodBase, string>>();
        private static List<Type> editorAddons;
        private static HashSet<string> skip;
        private static readonly HashSet<Assembly> scopedAssemblies = new HashSet<Assembly>();
        public static readonly List<string> ScopedScenarios = new List<string>();
        public static readonly List<string> PausedFlightForms = new List<string>();
        public static readonly List<string> SkippedAddons = new List<string>();
        /// <summary>Calls run in the editor context (for checks): editor addon messages, scenario UI, IMGUI windows.</summary>
        public static int AddonCalls, ScenarioCalls, WindowCalls, FlightFormSkips;

        private static readonly HashSet<string> Messages = new HashSet<string> { "Awake", "Start", "OnEnable", "OnDisable", "Update", "LateUpdate", "FixedUpdate", "OnGUI", "OnDestroy" };
        private static readonly HashSet<string> ScenarioMessages = new HashSet<string> { "Update", "LateUpdate", "OnGUI" };
        private static readonly HashSet<string> FlightMessages = new HashSet<string> { "Update", "LateUpdate", "FixedUpdate" };

        private static bool Stock(Assembly a) =>
            a == typeof(Part).Assembly || a == typeof(MonoBehaviour).Assembly || a == typeof(HostedMods).Assembly || a.GetName().Name.StartsWith("UnityEngine")
            || a.GetName().Name == "KSPShipyardDev" || a.GetName().Name == "Assembly-CSharp-firstpass";

        private static IEnumerable<Type> ModTypes()
        {
            foreach (var la in AssemblyLoader.loadedAssemblies)
            {
                if (la?.assembly == null || Stock(la.assembly)) continue;
                Type[] ts;
                try { ts = la.assembly.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); } catch { continue; }
                foreach (var t in ts) if (t != null && !t.ContainsGenericParameters) yield return t;
            }
        }

        private static KSPAddon Addon(Type t)
        {
            try { return t.GetCustomAttributes(typeof(KSPAddon), true).FirstOrDefault() as KSPAddon; }
            catch { return null; }
        }

        /// <summary>An addon KSP starts in every scene: the flight one serves the hosted editor too (none is started beside it), so its button stays.</summary>
        internal static bool RunsInEveryScene(GameObject g) => g.GetComponents<MonoBehaviour>().Any(m =>
        {
            var a = m != null && !Stock(m.GetType().Assembly) ? Addon(m.GetType()) : null;
            return a != null && (a.startup == KSPAddon.Startup.EveryScene || a.startup == KSPAddon.Startup.AllGameScenes);
        });

        private static HashSet<string> Skip()
        {
            if (skip != null) return skip;
            skip = new HashSet<string>();
            var cfg = GameDatabase.Instance?.GetConfigNodes(ShipyardConfig.NodeName)?.FirstOrDefault()?.GetNode("HOSTED_EDITOR");
            if (cfg != null) { foreach (var v in cfg.GetValues("skipAddon")) if (!string.IsNullOrEmpty(v)) skip.Add(v.Trim()); }
            else foreach (var v in DefaultSkip) skip.Add(v);
            return skip;
        }

        /// <summary>The editor addons KSP would start for the editor scene (KSPAddon EditorAny), minus the skipped ones.</summary>
        public static List<Type> EditorAddons()
        {
            if (editorAddons != null) return editorAddons;
            editorAddons = new List<Type>();
            var sk = Skip();
            foreach (var t in ModTypes())
            {
                if (!typeof(MonoBehaviour).IsAssignableFrom(t)) continue;
                var a = Addon(t);
                if (a == null || !(a.startup == KSPAddon.Startup.EditorAny || MultiScene(a))) continue;
                // KSPShipyard's editor addons serve its own VAB/SPH (immersive world, construction sites): in the base editor its
                // ImmersiveEditorWorld hid the flight scene's renderers, the design parts included. None of them run here.
                if (sk.Contains(t.FullName) || t.Assembly.GetName().Name == "KSPShipyard") { SkippedAddons.Add(t.FullName); continue; }
                editorAddons.Add(t);
            }
            Log($"editor addons: [{string.Join(", ", editorAddons.Select(t => t.FullName).ToArray())}]; skipped: [{string.Join(", ", SkippedAddons.ToArray())}]");
            return editorAddons;
        }

        /// <summary>
        /// An addon KSP starts anew in flight and in the editor (KSPAddon FlightAndEditor / FlightEditorAndKSC, not once). On a real
        /// scene change its flight instance is destroyed and an editor instance made, which sets up its editor form (toolbar
        /// buttons, editor windows) from the scene it starts in. Hosted, the flight instance lives on in the frozen flight
        /// scene, so an editor instance is started beside it (as for EditorAny addons) and the flight one pauses meanwhile.
        /// </summary>
        private static bool MultiScene(KSPAddon a) =>
            a != null && !a.once && (a.startup == KSPAddon.Startup.FlightAndEditor || a.startup == KSPAddon.Startup.FlightEditorAndKSC);
        public static bool IsMultiScene(Type t) => MultiScene(Addon(t));

        /// <summary>Static slots (Instance, fetch...) that held a flight instance of a multi-scene addon: given back on close.</summary>
        private static readonly List<KeyValuePair<FieldInfo, object>> flightStatics = new List<KeyValuePair<FieldInfo, object>>();

        private static void SaveStatics(Type t, Component flight)
        {
            for (var c = t; c != null && c != typeof(MonoBehaviour) && !Stock(c.Assembly); c = c.BaseType)
                foreach (var f in c.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsLiteral || f.IsInitOnly) continue;
                    object v;
                    try { v = f.GetValue(null); } catch { continue; }
                    if (ReferenceEquals(v, flight)) { flightStatics.Add(new KeyValuePair<FieldInfo, object>(f, flight)); f.SetValue(null, null); }
                }
        }

        public static void RestoreStatics()
        {
            foreach (var kv in flightStatics)
                if (kv.Value is UnityEngine.Object o && o != null) kv.Key.SetValue(null, kv.Value);
        }

        /// <summary>Puts the flight instances' static slots back once the editor instances' OnDestroy has run (end of frame).</summary>
        private sealed class StaticsRestorer : MonoBehaviour
        {
            private int frames;
            private void LateUpdate()
            {
                RestoreStatics();
                if (++frames < 3) return;
                if (flightStatics.Count > 0) Log("flight instances' singletons back: " + string.Join(", ", flightStatics.Select(kv => kv.Key.DeclaringType.Name + "." + kv.Key.Name).ToArray()));
                flightStatics.Clear();
                Destroy(gameObject);
            }
        }

        /// <summary>Assemblies whose editor form runs in the hosted editor (their flight-only addons pause while hosted).</summary>
        public static bool HasEditorForm(Assembly a) => EditorAddons().Any(t => t.Assembly == a);

        /// <summary>A component of an editor addon started for the hosted editor (or on its GameObject).</summary>
        public static bool IsEditorInstance(object o) => o is Component c && c != null && editorObjects.Contains(c.gameObject);
        public static bool IsEditorObject(GameObject g) => g != null && editorObjects.Contains(g);

        // ---------------------------------------------------------------- run-once addons (KSPAddon once)

        /// <summary>
        /// An addon KSP starts only once per game run (Janitor's Closet's icon click handler: a second start made every click on
        /// a part icon count twice, in the VAB too). KSP's AddonLoader keeps the list of those already started; the hosted
        /// editor follows it and adds to it.
        /// </summary>
        private static bool RanOnce(Type t)
        {
            var la = Loaded(t);
            return AddonLoader.Instance != null && la != null
                && (bool)AccessTools.Method(typeof(AddonLoader), "LoadedOnceContains").Invoke(AddonLoader.Instance, new object[] { t, la });
        }

        private static void MarkRanOnce(Type t)
        {
            var la = Loaded(t);
            if (AddonLoader.Instance == null || la == null) return;
            var list = (System.Collections.IList)AccessTools.Field(typeof(AddonLoader), "loadedOnceList").GetValue(AddonLoader.Instance);
            list.Add(Activator.CreateInstance(AccessTools.Inner(typeof(AddonLoader), "LoadedBehaviour"), t, la));
        }

        private static AssemblyLoader.LoadedAssembly Loaded(Type t) => AssemblyLoader.loadedAssemblies.FirstOrDefault(a => a.assembly == t.Assembly);

        /// <summary>A run-once addon that made itself live across scenes: KSP wouldn't start it again, so it stays.</summary>
        private static bool Lives(GameObject go) =>
            go.scene.name == "DontDestroyOnLoad" && go.GetComponents<MonoBehaviour>().Any(m => m != null && Addon(m.GetType())?.once == true);

        // ---------------------------------------------------------------- open and close

        /// <summary>Starts the editor addons (in the editor context, as AddonLoader would for the editor scene).</summary>
        public static void Start(List<string> started, List<string> already)
        {
            editorObjects.Clear();
            AddonCalls = ScenarioCalls = WindowCalls = FlightFormSkips = 0;
            flightStatics.Clear();
            var v = FlightGlobals.ActiveVessel;
            var flightScene = v != null ? v.gameObject.scene : default(UnityEngine.SceneManagement.Scene);
            foreach (var t in EditorAddons())
            {
                var existing = UnityEngine.Object.FindObjectsOfType(t);
                if (IsMultiScene(t))
                {
                    // Only the flight scene's own instance is replaced; one living across scenes is already the right one.
                    if (existing.Any(o => o is Component c && c.gameObject.scene != flightScene)) { already.Add(t.FullName); continue; }
                    foreach (var o in existing) if (o is Component c) SaveStatics(t, c);
                    PauseFlightForm(t);
                }
                else if (existing.Length > 0) { already.Add(t.FullName); continue; }
                bool once = Addon(t).once;
                if (once && RanOnce(t)) { already.Add(t.FullName + " (runs once)"); continue; }
                ScopeAddon(t);
                EditorHostPatches.EditorScope.Enter();
                try
                {
                    var go = new GameObject(t.Name);
                    // In the editor scene, as for a real scene load: unloaded with it, and not taken for a flight app's object.
                    if (EditorHost.Scene.IsValid() && EditorHost.Scene.isLoaded) UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, EditorHost.Scene);
                    editorObjects.Add(go);
                    go.AddComponent(t);
                    started.Add(t.FullName);
                    if (once) MarkRanOnce(t);
                }
                catch (Exception e) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: starting editor addon {t.FullName} failed: {e}"); }
                finally { EditorHostPatches.EditorScope.Exit(); }
            }
        }

        /// <summary>
        /// Closing: the editor addons' launcher buttons go (a real scene change removes them through the launcher's unreadifying
        /// event, which would also reach flight's apps); the addons themselves go with the other objects the editor made.
        /// </summary>
        public static void Stop()
        {
            var al = ApplicationLauncher.Instance;
            var gone = new List<string>();
            editorObjects.RemoveWhere(go => go != null && Lives(go));
            if (al != null)
                foreach (var b in HostedLauncher.AllButtons())
                {
                    var owner = HostedLauncher.Owner(b);
                    if (owner == null || !editorObjects.Contains(owner)) continue;
                    gone.Add(HostedLauncher.Describe(b));
                    al.RemoveModApplication(b);
                    al.RemoveApplication(b);
                }
            Log($"editor addons' launcher buttons removed: [{string.Join(", ", gone.ToArray())}]; editor calls: {AddonCalls} addon, {ScenarioCalls} scenario UI, {WindowCalls} window; {FlightFormSkips} flight-form call(s) paused");
            foreach (var go in editorObjects) if (go != null) UnityEngine.Object.Destroy(go);
            editorObjects.Clear();
            RestoreStatics();
            if (flightStatics.Count > 0) { var r = new GameObject("KSPShipyard statics restorer"); UnityEngine.Object.DontDestroyOnLoad(r); r.AddComponent<StaticsRestorer>(); }
        }

        // ---------------------------------------------------------------- the editor context for mods' code

        private static void PatchMessages(Type t, HashSet<string> names, string prefix, bool baseTypes)
        {
            for (var c = t; c != null && c != typeof(MonoBehaviour) && c != typeof(ScenarioModule) && !Stock(c.Assembly); c = baseTypes ? c.BaseType : null)
                foreach (var m in AccessTools.GetDeclaredMethods(c))
                {
                    if (m.IsStatic || m.IsAbstract || m.GetParameters().Length != 0 || !names.Contains(m.Name) || m.GetMethodBody() == null || !patched.Add(new KeyValuePair<MethodBase, string>(m, prefix))) continue;
                    try
                    {
                        if (prefix == nameof(SkipFlightForm)) Harmony.Patch(m, prefix: new HarmonyMethod(typeof(HostedMods), prefix));
                        else Harmony.Patch(m, prefix: new HarmonyMethod(typeof(HostedMods), prefix), finalizer: new HarmonyMethod(typeof(HostedMods), nameof(ScopeFinalizer)));
                    }
                    catch (Exception e) { Debug.LogWarning($"[{"BaseFoundation"}] hosted editor: {c.Name}.{m.Name} not patched: {e.Message}"); }
                }
        }

        private static void ScopeAddon(Type t)
        {
            if (Harmony == null) return;
            PatchMessages(t, Messages, nameof(AddonPrefix), true);
            scopedAssemblies.Add(t.Assembly);
        }

        /// <summary>At load: mod scenario modules that also run in the editor get the editor context for their UI messages while hosted.</summary>
        public static void PatchScenarios()
        {
            if (Harmony == null) return;
            foreach (var t in ModTypes())
            {
                if (!typeof(ScenarioModule).IsAssignableFrom(t)) continue;
                KSPScenario a;
                try { a = t.GetCustomAttributes(typeof(KSPScenario), true).FirstOrDefault() as KSPScenario; } catch { continue; }
                if (a?.tgtScenes == null || !a.tgtScenes.Contains(GameScenes.EDITOR)) continue;
                PatchMessages(t, ScenarioMessages, nameof(ScenarioPrefix), true);
                scopedAssemblies.Add(t.Assembly);
                ScopedScenarios.Add(t.FullName);
            }
            Log($"scenario modules that also run in the editor (UI in the editor context while hosted): [{string.Join(", ", ScopedScenarios.ToArray())}]");
        }

        /// <summary>A flight-only addon (KSPAddon Flight / FlightAndKSC) of a mod whose editor addons run in the hosted editor.</summary>
        internal static bool IsFlightForm(Type t)
        {
            if (Stock(t.Assembly) || !HasEditorForm(t.Assembly)) return false;
            var a = Addon(t);
            return a != null && (a.startup == KSPAddon.Startup.Flight || a.startup == KSPAddon.Startup.FlightAndKSC || MultiScene(a));
        }

        /// <summary>Called by FlightGui.Scan for the flight scene's addons: pauses the flight form of a mod with an editor form.</summary>
        internal static void PauseFlightForm(Type t)
        {
            if (Harmony == null || !IsFlightForm(t) || PausedFlightForms.Contains(t.FullName)) return;
            PatchMessages(t, FlightMessages, nameof(SkipFlightForm), MultiScene(Addon(t)));
            PausedFlightForms.Add(t.FullName);
            Log($"flight form paused while hosted: {t.FullName} (its mod's editor addons run in the design view)");
        }

        private static void AddonPrefix(object __instance, out bool __state)
        {
            __state = EditorHost.Hosting && IsEditorInstance(__instance);
            if (__state) { AddonCalls++; EditorHostPatches.EditorScope.Enter(); }
        }

        private static void ScenarioPrefix(out bool __state)
        {
            __state = EditorHost.Hosting && EditorHost.Ready && !EditorHost.Restoring;
            if (__state) { ScenarioCalls++; EditorHostPatches.EditorScope.Enter(); }
        }

        private static void ScopeFinalizer(bool __state) { if (__state) EditorHostPatches.EditorScope.Exit(); }

        private static bool SkipFlightForm(object __instance)
        {
            if (!EditorHost.Hosting || IsEditorInstance(__instance)) return true;
            FlightFormSkips++;
            return false;
        }

        /// <summary>
        /// IMGUI window functions run after the OnGUI that declared them returns (Unity calls them at the end of that OnGUI
        /// pass): a window of an editor addon or of a scoped mod (scenario UI) is drawn in the editor context too.
        /// </summary>
        /// <summary>Window ids last declared (GUI.Window / GUILayout.Window, which wraps the function) from the editor context.</summary>
        private static readonly Dictionary<int, bool> editorWindows = new Dictionary<int, bool>();

        [HarmonyPatch(typeof(GUI), "DoWindow")]
        private static class WindowDeclared
        {
            private static void Prefix(int id)
            {
                if (EditorHost.Hosting) editorWindows[id] = EditorHostPatches.EditorScope.Active;
                else if (editorWindows.Count > 0) editorWindows.Clear();
            }
        }

        [HarmonyPatch(typeof(GUI), "CallWindowDelegate")]
        private static class WindowScope
        {
            private static void Prefix(GUI.WindowFunction func, int id, out bool __state)
            {
                __state = false;
                if (!EditorHost.Hosting || !EditorHost.Ready || EditorHost.Restoring || func == null) return;
                if (editorWindows.TryGetValue(id, out bool ed)) __state = ed;
                else if (func.Target is Component c) __state = c != null && IsEditorInstance(c);
                else __state = func.Method.DeclaringType != null && scopedAssemblies.Contains(func.Method.DeclaringType.Assembly);
                if (__state) { WindowCalls++; EditorHostPatches.EditorScope.Enter(); }
            }

            private static void Finalizer(bool __state) { if (__state) EditorHostPatches.EditorScope.Exit(); }
        }
    }
}
