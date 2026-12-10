using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Flight hotkey (Alt+B) to toggle the in-flight base construction editor.
    /// </summary>
    [KSPAddon(KSPAddon.Startup.Flight, false)]
    internal class BaseEditorHotkey : MonoBehaviour
    {
        private void Update()
        {
            if ((Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) && Input.GetKeyDown(KeyCode.B))
            {
                BaseEditorHost.Toggle();
            }
        }
    }
}
