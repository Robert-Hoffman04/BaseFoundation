using BaseFoundation.Editor;
using UnityEngine;

namespace BaseFoundation.Parts
{
    /// <summary>
    /// Mobile construction rig: once the vessel is landed and the rig's stock ModuleAnimateGeneric has fully deployed,
    /// "Design new base here" opens the new-base editor centred on the rig, limited to placement within buildRadius.
    /// Construction is free (no cost, no time).
    /// </summary>
    public class ModuleBaseConstructionRig : PartModule
    {
        /// <summary>Animation name of the ModuleAnimateGeneric that unfolds the rig.</summary>
        [KSPField] public string deployAnimationName = "BF_RigDeploy";

        /// <summary>Horizontal placement radius (m) around the rig's ground position.</summary>
        [KSPField(guiActive = true, guiActiveEditor = true, guiName = "Build radius", guiUnits = " m", guiFormat = "F0")]
        public float buildRadius = 200f;

        private ModuleAnimateGeneric deploy;

        internal static bool IsRig(AvailablePart ap)
        {
            if (ap == null) return false;
            if (ap.name == "BF.ConstructionRig") return true;
            return ap.partPrefab != null && ap.partPrefab.FindModuleImplementing<ModuleBaseConstructionRig>() != null;
        }

        public override void OnStart(StartState state)
        {
            foreach (var m in part.FindModulesImplementing<ModuleAnimateGeneric>())
                if (m.animationName == deployAnimationName) { deploy = m; break; }
            Events[nameof(DesignNewBase)].active = false;
        }

        /// <summary>Why the event can't run now, or null when it can.</summary>
        private string Blocker()
        {
            var v = vessel;
            if (v == null) return "no vessel";
            if (v != FlightGlobals.ActiveVessel) return "rig vessel is not the active vessel";
            if (v.situation != Vessel.Situations.LANDED && v.situation != Vessel.Situations.SPLASHED && v.situation != Vessel.Situations.PRELAUNCH)
                return "vessel must be landed or splashed";
            if (!v.IsControllable) return "vessel is not controllable";
            if (deploy == null || deploy.animTime < 0.99f || deploy.IsMoving()) return "rig must be fully deployed";
            if (EditorHost.Hosting) return "construction editor already open";
            return null;
        }

        public void Update()
        {
            if (!HighLogic.LoadedSceneIsFlight) return;
            Events[nameof(DesignNewBase)].active = Blocker() == null;
        }

        [KSPEvent(guiName = "Design new base here", guiActive = true, guiActiveUncommand = false, guiActiveUnfocused = false, guiActiveEditor = false)]
        public void DesignNewBase()
        {
            string why = Blocker();
            if (why == null && !DesignSession.Open(part, buildRadius)) why = "editor could not open";
            if (why != null)
                ScreenMessages.PostScreenMessage("Construction rig: " + why + ".", 5f, ScreenMessageStyle.UPPER_CENTER);
        }

        public override string GetInfo() =>
            $"Unfold on the ground to design a new base within {buildRadius:0} m. Construction is free and instant.";
    }
}
