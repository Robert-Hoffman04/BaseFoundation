using UnityEngine;

namespace BaseFoundation
{
    [KSPAddon(KSPAddon.Startup.Instantly, true)]
    public class Startup : MonoBehaviour
    {
        void Start() => Debug.Log("[BaseFoundation] loaded " + typeof(Startup).Assembly.GetName().Version);
    }
}
