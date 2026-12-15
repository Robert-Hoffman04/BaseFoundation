using System.Linq;
using System.Reflection;
using BaseFoundation.Anchoring;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// Spawns a designed ShipConstruct into the Flight scene at a world-space pose using
    /// ShipConstruction.AssembleForLaunch and immediately anchors it.
    /// </summary>
    public static class BaseSpawner
    {
        private static readonly MethodInfo assemble = typeof(ShipConstruction)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "AssembleForLaunch" && m.GetParameters().Length == 13);

        public static Vessel SpawnAnchored(ConfigNode shipNode, string shipName, CelestialBody body, Vector3 worldPos, Quaternion worldRot)
        {
            if (shipNode == null || body == null || assemble == null)
            {
                Debug.LogError("[BaseFoundation] BaseSpawner: missing input or AssembleForLaunch overload");
                return null;
            }

            double lat = body.GetLatitude(worldPos);
            double lon = body.GetLongitude(worldPos);
            double alt = body.GetAltitude(worldPos);
            Quaternion bodyRelRot = Quaternion.Inverse(body.bodyTransform.rotation) * worldRot;

            var construct = new ShipConstruct();
            if (!construct.LoadShip(shipNode) || construct.Parts.Count == 0)
            {
                Debug.LogError("[BaseFoundation] BaseSpawner: failed to load ShipConstruct for '" + shipName + "'");
                return null;
            }
            construct.shipName = shipName;

            // Place the assembled ShipConstruct at the exact world pose before AssembleForLaunch.
            Part root = construct.Parts[0];
            root.transform.SetPositionAndRotation(worldPos, worldRot);

            var crew = new VesselCrewManifest();
            var orbit = new Orbit(0, 0, body.Radius + alt, 0, 0, 0, Planetarium.GetUniversalTime(), body);
            string flag = HighLogic.CurrentGame != null ? HighLogic.CurrentGame.flagURL : "Squad/Flags/default";

            var v = (Vessel)assemble.Invoke(null, new object[]
            {
                construct, "", "", flag, HighLogic.CurrentGame, crew,
                false, false, true, false, orbit, false, false
            });

            if (v == null)
            {
                Debug.LogError("[BaseFoundation] BaseSpawner: AssembleForLaunch returned null");
                return null;
            }

            v.vesselName = shipName;
            v.vesselType = VesselType.Base;

            // Keep the invisible PlanetRoot proxy hidden and non-collidable in flight if present.
            if (v.rootPart != null && (v.rootPart.name == "BaseFoundation_PlanetRoot" || BaseEdit.IsProxy(v.rootPart)))
            {
                foreach (var r in v.rootPart.GetComponentsInChildren<Renderer>(true)) if (r.GetComponentInParent<Part>() == v.rootPart) r.enabled = false;
                foreach (var c in v.rootPart.GetComponentsInChildren<Collider>(true)) if (c.GetComponentInParent<Part>() == v.rootPart) c.enabled = false;
            }

            // Immediately anchor the newly spawned base at its exact world pose.
            var mod = Anchor.ModuleOf(v);
            if (mod != null)
                mod.SetAnchor(lat, lon, alt, bodyRelRot);
            else
                Anchor.AnchorAt(v, lat, lon, alt, Quaternion.Inverse(Anchor.SurfaceFrame(body, worldPos)) * worldRot);

            Debug.Log($"[BaseFoundation] spawned anchored base '{shipName}' ({v.parts.Count} parts) at lat={lat:F5}, lon={lon:F5}, alt={alt:F2}");
            return v;
        }
    }
}
