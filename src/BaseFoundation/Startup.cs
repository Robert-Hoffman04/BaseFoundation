using System;
using BaseFoundation.Editor;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BaseFoundation
{
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class Startup : MonoBehaviour
    {
        private static bool patched;

        void Start()
        {
            Debug.Log("[BaseFoundation] loaded " + typeof(Startup).Assembly.GetName().Version);
            if (!patched)
            {
                patched = true;
                var h = new Harmony("BaseFoundation");
                foreach (var t in typeof(Startup).Assembly.GetTypes())
                {
                    try { h.CreateClassProcessor(t).Patch(); }
                    catch (Exception e) { Debug.LogError($"[BaseFoundation] Harmony patch {t.FullName} failed: {e.Message}"); }
                }
                FlightGui.Harmony = h;
                HostedMods.Harmony = h;
                HostedMods.PatchScenarios();
                EditorHostPatches.EditorScope.Patch(h);
                EditorHostPatches.PatchAsteroidSpawner(h);
                SceneManager.sceneLoaded += EditorHost.SceneLoaded;
            }
        }
    }
}
