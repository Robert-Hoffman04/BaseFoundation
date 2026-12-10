using UnityEngine;

namespace BaseFoundation.Anchoring
{
    /// <summary>
    /// Internal API for pinning a vessel to a fixed geographic position, elevation and orientation on a body.
    /// While anchored, every part's rigidbody is kinematic: no gravity, forces, joints flex or collisions move it,
    /// but its colliders still push other (normal) craft around. Not exposed to players.
    /// </summary>
    public static class Anchor
    {
        public static AnchorModule ModuleOf(Vessel v) => v == null ? null : v.FindVesselModuleImplementing<AnchorModule>();

        public static bool IsAnchored(Vessel v) => ModuleOf(v)?.IsAnchored ?? false;

        /// <summary>Anchor the vessel exactly where and how it currently is (root part pose).</summary>
        public static bool AnchorHere(Vessel v)
        {
            var m = ModuleOf(v);
            if (m == null || !v.loaded || v.rootPart == null) return false;
            var body = v.mainBody;
            Vector3d p = v.rootPart.transform.position;
            m.SetAnchor(body.GetLatitude(p), body.GetLongitude(p), body.GetAltitude(p),
                Quaternion.Inverse(body.bodyTransform.rotation) * v.rootPart.transform.rotation);
            return true;
        }

        /// <summary>
        /// Anchor the vessel's root part at latitude/longitude (degrees) and altitude above sea level (m).
        /// <paramref name="surfaceRotation"/> is relative to the local surface frame (forward = north, up = away from
        /// body centre); null keeps the vessel's current surface-relative orientation.
        /// </summary>
        public static bool AnchorAt(Vessel v, double lat, double lon, double alt, Quaternion? surfaceRotation = null)
        {
            var m = ModuleOf(v);
            if (m == null || !v.loaded || v.rootPart == null) return false;
            var body = v.mainBody;
            Quaternion rot;
            if (surfaceRotation.HasValue)
                rot = SurfaceFrame(body, body.GetWorldSurfacePosition(lat, lon, alt)) * surfaceRotation.Value;
            else
            {
                Vector3d cur = v.rootPart.transform.position;
                Quaternion local = Quaternion.Inverse(SurfaceFrame(body, cur)) * v.rootPart.transform.rotation;
                rot = SurfaceFrame(body, body.GetWorldSurfacePosition(lat, lon, alt)) * local;
            }
            m.SetAnchor(lat, lon, alt, Quaternion.Inverse(body.bodyTransform.rotation) * rot);
            return true;
        }

        /// <summary>As <see cref="AnchorAt"/>, but elevation is metres above the terrain (or sea surface) there.</summary>
        public static bool AnchorAboveTerrain(Vessel v, double lat, double lon, double heightAboveTerrain,
            Quaternion? surfaceRotation = null)
        {
            if (v == null) return false;
            double ground = v.mainBody.TerrainAltitude(lat, lon, true);
            return AnchorAt(v, lat, lon, ground + heightAboveTerrain, surfaceRotation);
        }

        /// <summary>Release the vessel back to normal physics.</summary>
        public static void Release(Vessel v) => ModuleOf(v)?.Release();

        /// <summary>World rotation of the local surface frame at a world position: forward = north, up = radial out.</summary>
        public static Quaternion SurfaceFrame(CelestialBody body, Vector3d worldPos)
        {
            Vector3 up = (worldPos - body.position).normalized;
            Vector3 north = Vector3.ProjectOnPlane(body.bodyTransform.up, up);
            if (north.sqrMagnitude < 1e-8f) north = Vector3.ProjectOnPlane(body.bodyTransform.forward, up); // at a pole
            return Quaternion.LookRotation(north.normalized, up);
        }
    }
}
