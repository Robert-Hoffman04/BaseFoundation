using BaseFoundation.Anchoring;
using BaseFoundation.Editor;

namespace BaseFoundation.Parts
{
    /// <summary>
    /// Construction office: "Edit this base" opens the base editor on the anchored base it belongs to, in place.
    /// Available when the base is anchored, is the active vessel and the editor is closed. Free (no cost, no time).
    /// </summary>
    public class ModuleBaseConstructionOffice : PartModule
    {
        public override void OnStart(StartState state)
        {
            Events[nameof(EditThisBase)].active = false;
        }

        /// <summary>Why the event can't run now, or null when it can.</summary>
        private string Blocker()
        {
            var v = vessel;
            if (v == null) return "no vessel";
            if (!Anchor.IsAnchored(v)) return "the base is not anchored";
            if (v != FlightGlobals.ActiveVessel) return "the base is not the active vessel";
            if (EditorHost.Hosting || BaseEdit.Current != null) return "the base editor is already open";
            return null;
        }

        public void Update()
        {
            if (!HighLogic.LoadedSceneIsFlight) return;
            Events[nameof(EditThisBase)].active = Blocker() == null;
        }

        [KSPEvent(guiName = "Edit this base", guiActive = true, guiActiveUncommand = true, guiActiveUnfocused = false, guiActiveEditor = false)]
        public void EditThisBase()
        {
            string why = Blocker();
            if (why != null)
            {
                ScreenMessages.PostScreenMessage("Construction office: " + why + ".", 5f, ScreenMessageStyle.UPPER_CENTER);
                return;
            }
            BaseEdit.Enter(part);
        }

        public override string GetInfo() =>
            "Edit this base: redesign the anchored base in place. Kept buildings keep their contents and crew; new ones start empty. Free and instant.";
    }
}
