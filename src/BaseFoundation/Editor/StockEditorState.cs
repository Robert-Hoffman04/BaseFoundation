using System.Collections.Generic;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// The stock statics that the stock editor and the flight reverts read, and that the hosted editor writes as a side effect
    /// (EditorLogic.SetBackup / saveShip -> ShipConstruction.CreateBackup sets ShipConfig/ShipType and fills the undo list).
    /// Left alone, the next stock VAB/SPH entry (LOAD_FROM_CACHE) or Revert to VAB/SPH loads the shipyard design with the
    /// port proxy. Captured before the hosted editor opens and put back exactly when it closes.
    /// </summary>
    internal sealed class StockEditorState
    {
        private ConfigNode shipConfig;
        private VesselCrewManifest shipManifest;
        private EditorFacility shipType;
        private List<ConfigNode> backups;
        private GameBackup postInit, preLaunch;
        private bool canRevertPostInit, canRevertPrelaunch;
        private string newShipPath, newShipFlag, launchSite;
        private VesselCrewManifest newShipManifest;
        private EditorFacility gameFacility;
        private GameScenes gameStartScene;
        private Game game;

        public static StockEditorState Capture()
        {
            var s = new StockEditorState
            {
                shipConfig = ShipConstruction.ShipConfig,
                shipManifest = ShipConstruction.ShipManifest,
                shipType = ShipConstruction.ShipType,
                backups = new List<ConfigNode>(ShipConstruction.backups),
                postInit = FlightDriver.PostInitState,
                preLaunch = FlightDriver.PreLaunchState,
                canRevertPostInit = FlightDriver.CanRevertToPostInit,
                canRevertPrelaunch = FlightDriver.CanRevertToPrelaunch,
                newShipPath = FlightDriver.newShipToLoadPath,
                newShipFlag = FlightDriver.newShipFlagURL,
                newShipManifest = FlightDriver.newShipManifest,
                launchSite = FlightDriver.LaunchSiteName,
                game = HighLogic.CurrentGame,
            };
            if (s.game != null) { s.gameFacility = s.game.editorFacility; s.gameStartScene = s.game.startScene; }
            return s;
        }

        /// <summary>Puts every captured static back; returns a short description of what had changed.</summary>
        public string Restore()
        {
            var changed = new List<string>();
            if (!ReferenceEquals(ShipConstruction.ShipConfig, shipConfig)) changed.Add("ShipConfig");
            if (!ReferenceEquals(ShipConstruction.ShipManifest, shipManifest)) changed.Add("ShipManifest");
            if (ShipConstruction.ShipType != shipType) changed.Add("ShipType");
            if (ShipConstruction.backups.Count != backups.Count) changed.Add("undo backups " + ShipConstruction.backups.Count + "->" + backups.Count);
            if (!ReferenceEquals(FlightDriver.PostInitState, postInit) || !ReferenceEquals(FlightDriver.PreLaunchState, preLaunch)) changed.Add("revert states");
            ShipConstruction.ShipConfig = shipConfig;
            ShipConstruction.ShipManifest = shipManifest;
            ShipConstruction.ShipType = shipType;
            ShipConstruction.backups.Clear();
            ShipConstruction.backups.AddRange(backups);
            FlightDriver.PostInitState = postInit;
            FlightDriver.PreLaunchState = preLaunch;
            FlightDriver.CanRevertToPostInit = canRevertPostInit;
            FlightDriver.CanRevertToPrelaunch = canRevertPrelaunch;
            FlightDriver.newShipToLoadPath = newShipPath;
            FlightDriver.newShipFlagURL = newShipFlag;
            FlightDriver.newShipManifest = newShipManifest;
            FlightDriver.LaunchSiteName = launchSite;
            if (game != null && ReferenceEquals(HighLogic.CurrentGame, game))
            {
                if (game.editorFacility != gameFacility || game.startScene != gameStartScene) changed.Add("game editorFacility/startScene");
                game.editorFacility = gameFacility;
                game.startScene = gameStartScene;
            }
            return changed.Count == 0 ? "unchanged" : "restored " + string.Join(", ", changed.ToArray());
        }
    }
}
