using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using KSP.UI.Screens;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// KSP's ApplicationLauncher (the bottom-right buttons) while the editor is hosted (PLAN §3: the editor looks and behaves like
    /// the stock VAB/SPH). The launcher is one persistent object; on a real scene change it runs its private StartupSequence for
    /// the new scene (layout, spacers, which buttons are visible) and fires onGUIApplicationLauncherReady, on which every app
    /// adds its button. Hosted, that same sequence runs in the editor's scene context on open and in flight's on close. Apps
    /// that already have their button (flight's own, which stay alive in the frozen flight scene) are not told again, so they
    /// don't add a second one; only listeners the editor scene registered get the event on open, none on close.
    /// </summary>
    public static class HostedLauncher
    {
        private static readonly MethodInfo startup = AccessTools.Method(typeof(ApplicationLauncher), "StartupSequence");
        private static readonly FieldInfo eventsField = AccessTools.Field(typeof(EventVoid), "events");

        /// <summary>The frozen flight scene whose apps' panels stay closed while the editor is hosted.</summary>
        private static UnityEngine.SceneManagement.Scene HiddenScene;

        /// <summary>A flight app (alive in the frozen flight scene) while the editor is hosted: its panel must not open.</summary>
        public static bool FlightAppBlocked(UIApp a) => InEditorMode && a != null && HiddenScene.IsValid() && a.gameObject.scene == HiddenScene;

        /// <summary>The launcher shows its editor layout and buttons (true between open and close).</summary>
        public static bool InEditorMode { get; private set; }

        private static List<object> flightListeners;
        private static readonly List<KeyValuePair<ApplicationLauncherButton, ApplicationLauncher.AppScenes>> parked = new List<KeyValuePair<ApplicationLauncherButton, ApplicationLauncher.AppScenes>>();
        private static readonly string[] buttonLists = { "appList", "appListHidden", "appListMod", "appListModHidden" };

        /// <summary>Every button the launcher holds (stock and mod, shown or hidden).</summary>
        public static List<ApplicationLauncherButton> AllButtons()
        {
            var r = new List<ApplicationLauncherButton>();
            var al = ApplicationLauncher.Instance;
            if (al == null) return r;
            foreach (var f in buttonLists)
                if (AccessTools.Field(typeof(ApplicationLauncher), f)?.GetValue(al) is List<ApplicationLauncherButton> l)
                    foreach (var b in l) if (b != null && !r.Contains(b)) r.Add(b);
            return r;
        }

        /// <summary>The scene object a button belongs to (the app that added it), from its callbacks.</summary>
        public static GameObject Owner(ApplicationLauncherButton b)
        {
            foreach (var a in Resources.FindObjectsOfTypeAll<UIApp>())
                if (a != null && a.appLauncherButton == b) return a.gameObject;
            foreach (Delegate d in new Delegate[] { b.onTrue, b.onFalse, b.onHover, b.onEnable })
                if (d != null && d.Target is Component c && c != null) return c.gameObject;
            // The callbacks don't always lead back to the app (Kerbal Engineer's come out with no target): a mod behaviour that
            // keeps the button in a field of its own owns it.
            foreach (var mb in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                // Not a helper some mod put on the button itself (Janitor's Closet's click handler keeps its own button).
                if (mb == null || mb.gameObject == b.gameObject || mb.GetType().Assembly == typeof(Part).Assembly) continue;
                foreach (var f in ButtonFields(mb.GetType()))
                    if (ReferenceEquals(f.GetValue(mb), b)) return mb.gameObject;
            }
            return null;
        }

        private static readonly Dictionary<Type, List<FieldInfo>> buttonFields = new Dictionary<Type, List<FieldInfo>>();

        private static List<FieldInfo> ButtonFields(Type t)
        {
            if (buttonFields.TryGetValue(t, out var l)) return l;
            l = new List<FieldInfo>();
            for (var c = t; c != null && c != typeof(MonoBehaviour); c = c.BaseType)
                foreach (var f in c.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (f.FieldType == typeof(ApplicationLauncherButton)) l.Add(f);
            buttonFields[t] = l;
            return l;
        }

        private static void Log(string s) => Debug.Log($"[{"BaseFoundation"}] hosted editor: launcher: {s}");

        private static IList Listeners => eventsField?.GetValue(GameEvents.onGUIApplicationLauncherReady) as IList;

        /// <summary>Before the editor scene loads: who already listens is flight.</summary>
        private static readonly List<KeyValuePair<ApplicationLauncherButton, bool>> flightActive = new List<KeyValuePair<ApplicationLauncherButton, bool>>();

        public static void Capture()
        {
            flightActive.Clear();
            foreach (var b in AllButtons()) flightActive.Add(new KeyValuePair<ApplicationLauncherButton, bool>(b, b.gameObject.activeSelf));
            var l = Listeners;
            flightListeners = new List<object>();
            if (l != null) foreach (var e in l) flightListeners.Add(e);
            InEditorMode = false;
        }

        public static bool IsLauncherUi(GameObject g)
        {
            var al = ApplicationLauncher.Instance;
            return al != null && g != null && (g == al.gameObject || al.transform.IsChildOf(g.transform) || g.GetComponentInChildren<ApplicationLauncher>(true) != null);
        }

        /// <summary>Runs the launcher's own startup for the current (editor or flight) context, with the given listeners held back.</summary>
        private static void Run(bool editor, Func<object, bool> holdBack)
        {
            var al = ApplicationLauncher.Instance;
            var l = Listeners;
            if (al == null || startup == null || l == null) { Log("not available (launcher " + (al != null) + ")"); return; }
            var held = new List<object>();
            for (int i = l.Count - 1; i >= 0; i--)
                if (holdBack(l[i])) { held.Insert(0, l[i]); l.RemoveAt(i); }
            if (editor) EditorHostPatches.EditorScope.Enter();
            try { startup.Invoke(al, null); }
            catch (Exception e) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: launcher StartupSequence failed: {e}"); }
            finally
            {
                if (editor) EditorHostPatches.EditorScope.Exit();
                for (int i = held.Count - 1; i >= 0; i--) if (!l.Contains(held[i])) l.Insert(0, held[i]);
            }
            InEditorMode = editor;
            var vis = VisibleButtons();
            Log($"visible buttons: [{string.Join(", ", vis.ConvertAll(Describe).ToArray())}]");
            Log($"{(editor ? "editor" : "flight")} layout (at top {al.IsPositionedAtTop}); {held.Count} listener(s) held back, {l.Count - held.Count} told");
        }

        /// <summary>
        /// A real scene change destroys the flight scene's apps and their buttons; here they stay alive in the frozen flight
        /// scene, so their buttons are parked (shown in no scene, which the launcher's own visibility pass applies) and the
        /// editor's apps add theirs. Apps that live across scenes (DontDestroyOnLoad) keep their buttons and scene rules.
        /// </summary>
        private static readonly List<KeyValuePair<UIAppSpawner.AppWrapper, GameObject>> spawnedFor = new List<KeyValuePair<UIAppSpawner.AppWrapper, GameObject>>();
        private static readonly MethodInfo spawnerLevelLoaded = AccessTools.Method(typeof(UIAppSpawner), "OnLevelLoaded");
        private static readonly MethodInfo setHidden = AccessTools.Method(typeof(ApplicationLauncher), "SetHidden");

        /// <summary>
        /// The launcher's editor apps (Engineer's Report, Delta-V, KSPedia, ...) come from KSP's UIAppSpawner on a level load:
        /// it is run for the editor (in the editor context), the apps it makes go into the editor scene and with it on close.
        /// The spawner skips apps it already has an instance of, so flight's instances are set aside meanwhile and put back.
        /// </summary>
        private static readonly List<KeyValuePair<FieldInfo, object>> statics = new List<KeyValuePair<FieldInfo, object>>();

        public static void SpawnEditorApps(UnityEngine.SceneManagement.Scene editorScene, UnityEngine.SceneManagement.Scene flightScene)
        {
            spawnedFor.Clear();
            statics.Clear();
            var sp = UnityEngine.Object.FindObjectOfType<UIAppSpawner>();
            if (sp == null || sp.apps == null || spawnerLevelLoaded == null) { Log("no UIAppSpawner"); return; }
            var wrappers = new List<UIAppSpawner.AppWrapper>();
            foreach (var w in sp.apps)
                if (w != null && w.scenes != null && w.scenes.Contains(GameScenes.EDITOR)
                    && (w.instantiatedApp == null || w.instantiatedApp.scene == flightScene))   // apps living across scenes stay as they are
                {
                    // A real scene change destroys flight's instance first; its singleton slots (Instance, fetch) are cleared
                    // meanwhile so the editor's instance takes them, and given back on close.
                    if (w.instantiatedApp != null)
                        foreach (var c in w.instantiatedApp.GetComponentsInChildren<MonoBehaviour>(true))
                        {
                            if (c == null) continue;
                            foreach (var f in c.GetType().GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                                if (!f.IsLiteral && !f.IsInitOnly && f.FieldType.IsInstanceOfType(c) && ReferenceEquals(f.GetValue(null), c))
                                { statics.Add(new KeyValuePair<FieldInfo, object>(f, c)); f.SetValue(null, null); }
                            foreach (var pr in c.GetType().GetProperties(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                            {
                                var bf = AccessTools.Field(c.GetType(), "<" + pr.Name + ">k__BackingField");
                                if (bf != null && bf.IsStatic && pr.PropertyType.IsInstanceOfType(c) && ReferenceEquals(bf.GetValue(null), c))
                                { statics.Add(new KeyValuePair<FieldInfo, object>(bf, c)); bf.SetValue(null, null); }
                            }
                        }
                    wrappers.Add(w);
                    spawnedFor.Add(new KeyValuePair<UIAppSpawner.AppWrapper, GameObject>(w, w.instantiatedApp));
                    w.instantiatedApp = null;
                }
            EditorHostPatches.EditorScope.Enter();
            try { spawnerLevelLoaded.Invoke(sp, new object[] { GameScenes.EDITOR }); }
            catch (Exception e) { Debug.LogError($"[{"BaseFoundation"}] hosted editor: spawning the editor's launcher apps failed: {e}"); }
            finally { EditorHostPatches.EditorScope.Exit(); }
            var made = new List<string>();
            foreach (var w in wrappers)
                if (w.instantiatedApp != null && w.instantiatedApp.transform.parent == null)
                {
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(w.instantiatedApp, editorScene);
                    made.Add(w.instantiatedApp.name);
                }
            Log($"editor apps spawned into the editor scene: [{string.Join(", ", made.ToArray())}]; flight singletons set aside: {statics.Count}");
        }

        private static void RestoreSpawner()
        {
            foreach (var kv in spawnedFor) kv.Key.instantiatedApp = kv.Value;
            spawnedFor.Clear();
            foreach (var kv in statics) kv.Key.SetValue(null, kv.Value);
            if (statics.Count > 0) Log("flight apps' singletons back: " + string.Join(", ", statics.ConvertAll(kv => kv.Key.DeclaringType.Name + "." + kv.Key.Name).ToArray()));
            statics.Clear();
        }

        /// <summary>
        /// Stock-list buttons whose app is gone: no live UIApp holds them and their callbacks have no live target. After a
        /// stock editor visit the flight scene was found holding such leftovers for the editor apps (Delta-V, KSPedia, Alarm
        /// Clock, Contracts); they drew a second copy of those buttons next to the editor's own. They do nothing when clicked,
        /// so they are removed the way stock removes an app's button.
        /// </summary>
        private static void RemoveDeadButtons()
        {
            var al = ApplicationLauncher.Instance;
            if (al == null) return;
            var dead = new List<ApplicationLauncherButton>();
            foreach (var f in new[] { "appList", "appListHidden" })
                if (AccessTools.Field(typeof(ApplicationLauncher), f)?.GetValue(al) is List<ApplicationLauncherButton> l)
                    foreach (var b in l)
                    {
                        if (b == null || Owner(b) != null) continue;
                        bool live = false;
                        foreach (Delegate d in new Delegate[] { b.onTrue, b.onFalse, b.onEnable, b.onDisable })
                            if (d != null && d.Target != null && !(d.Target is UnityEngine.Object uo && uo == null)) live = true;
                        if (!live) dead.Add(b);
                    }
            foreach (var b in dead) { Log("removing a dead app's button " + Describe(b)); al.RemoveApplication(b); }
        }

        public static void EnterEditor(UnityEngine.SceneManagement.Scene flightScene)
        {
            RemoveDeadButtons();
            parked.Clear();
            foreach (var b in AllButtons())
            {
                var o = Owner(b);
                if (o != null && o.scene == flightScene && !HostedMods.RunsInEveryScene(o)) { parked.Add(new KeyValuePair<ApplicationLauncherButton, ApplicationLauncher.AppScenes>(b, b.VisibleInScenes)); b.VisibleInScenes = ApplicationLauncher.AppScenes.NEVER; }
            }
            Log($"{parked.Count} flight-scene button(s) parked: [{string.Join(", ", parked.ConvertAll(kv => Describe(kv.Key) + "<-" + kv.Value).ToArray())}]");
            Run(true, e => flightListeners != null && flightListeners.Contains(e));
            var al = ApplicationLauncher.Instance;
            // Parked buttons go to the launcher's own hidden list (its SetHidden, as its visibility pass does for an app not
            // shown in this scene): only deactivating them left them in the shown list, where later layout passes turned them
            // back on (duplicate Delta-V/Alarm/KSPedia buttons). SetHidden also calls the button's onDisable, which closes the
            // flight app's panel the way a scene change does, so an open flight panel (Maneuver Tool) can't show here.
            foreach (var kv in parked)
                if (kv.Key != null)
                {
                    if (setHidden != null) setHidden.Invoke(al, new object[] { kv.Key });
                    if (kv.Key.gameObject.activeSelf) kv.Key.gameObject.SetActive(false);
                }
            // A real scene change destroys flight's apps and their panels with them; here they stay alive, so each flight app's
            // panel is closed (its own HideApp) and FlightAppBlocked keeps it from reopening until the editor closes.
            HiddenScene = flightScene;
            foreach (var a in Resources.FindObjectsOfTypeAll<UIApp>())
                if (a != null && a.gameObject.scene == flightScene)
                {
                    try { AccessTools.Method(a.GetType(), "HideApp")?.Invoke(a, null); }
                    catch (Exception e) { Log("hiding " + a.name + " failed: " + (e.InnerException ?? e).Message); }
                }
            var apps = new List<string>();
            foreach (var a in Resources.FindObjectsOfTypeAll<UIApp>())
            {
                if (!a.gameObject.scene.IsValid()) continue;
                var path = a.name; for (var t = a.transform.parent; t != null; t = t.parent) path = t.name + "/" + path;
                apps.Add(a.GetType().Name + "@" + a.gameObject.scene.name + ":" + path + (a.gameObject.activeInHierarchy ? "" : "(inactive)") + (a.appLauncherButton != null ? "+btn" : ""));
            }
            Log("apps: " + string.Join(", ", apps.ToArray()));
        }

        public static void BackToFlight()
        {
            RestoreSpawner();
            if (!InEditorMode) return;
            foreach (var kv in parked) if (kv.Key != null) kv.Key.VisibleInScenes = kv.Value;
            parked.Clear();
            HiddenScene = default;
            Run(false, e => true);
            // The layout respawn turns every list item on; each flight button is shown or hidden exactly as before.
            int fixedUp = 0;
            foreach (var kv in flightActive)
                if (kv.Key != null && kv.Key.gameObject.activeSelf != kv.Value) { kv.Key.gameObject.SetActive(kv.Value); fixedUp++; }
            flightActive.Clear();
            if (fixedUp > 0) Log($"{fixedUp} flight button(s) back to their shown/hidden state");
            flightListeners = null;
        }

        /// <summary>Visible launcher buttons (for logs and checks).</summary>
        public static List<ApplicationLauncherButton> VisibleButtons()
        {
            var r = new List<ApplicationLauncherButton>();
            foreach (var b in UnityEngine.Object.FindObjectsOfType<ApplicationLauncherButton>())
                if (b.gameObject.activeInHierarchy && b.enabled) r.Add(b);
            return r;
        }

        /// <summary>The button's icon: its texture (null for an animated icon).</summary>
        public static string IconName(ApplicationLauncherButton b)
        {
            if (b == null) return null;
            if (b.sprite is UnityEngine.UI.RawImage ri && ri.texture != null) return ri.texture.name;
            return null;
        }

        public static string Describe(ApplicationLauncherButton b)
        {
            string icon = null;
            var ri = b.sprite as UnityEngine.UI.RawImage;
            if (ri != null && ri.texture != null) icon = ri.texture.name;
            var o = Owner(b);
            string extra = "";
            if (o == null)
                foreach (Delegate d in new Delegate[] { b.onTrue, b.onEnable })
                    if (d != null) { var t = d.Target; extra += "{" + (t == null ? "static " + d.Method.DeclaringType?.Name : t.GetType().Name + ((t is UnityEngine.Object uo && uo == null) ? " destroyed" : (t is Component tc ? "@" + tc.gameObject.scene.name + " id" + tc.GetInstanceID() : ""))) + "}"; }
            return (o != null ? o.name : icon ?? b.name) + extra + "[" + b.VisibleInScenes + "]";
        }
    }

    /// <summary>Flight apps' panels stay closed while the editor is hosted (see HostedLauncher.FlightAppBlocked).</summary>
    [HarmonyPatch]
    internal static class FlightAppPanelBlock
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var n in new[] { "Show", "OnAppLauncherShow", "EnablePanel", "displayApp", "Hover" })
            {
                var m = AccessTools.DeclaredMethod(typeof(UIApp), n);
                if (m != null) yield return m;
            }
        }
        private static bool Prefix(UIApp __instance) => !HostedLauncher.FlightAppBlocked(__instance);
    }

    /// <summary>
    /// Stock removes a destroyed app's button only from the layout it is current in; a button made under the other (flight or
    /// editor) layout of the hosted launcher stayed behind as an orphan, still drawn: the duplicate Delta-V, Alarm Clock and
    /// KSPedia buttons. Whatever stock's RemoveItem left, the button's list item goes with the button.
    /// </summary>
    [HarmonyPatch(typeof(ApplicationLauncher), nameof(ApplicationLauncher.RemoveApplication))]
    internal static class LauncherOrphanButtons
    {
        private static void Postfix(ApplicationLauncherButton button)
        {
            if (button == null) return;
            var go = button.container != null ? button.container.gameObject : button.gameObject;
            if (go != null) UnityEngine.Object.Destroy(go);
        }
    }
}
