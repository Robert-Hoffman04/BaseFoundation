using BaseFoundation.Editor;
using HarmonyLib;
using UnityEngine;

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
                h.PatchAll(typeof(Startup).Assembly);
                FlightGui.Harmony = h;
                HostedMods.Harmony = h;
            }
        }
    }
}
