using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BaseFoundation.Anchoring
{
    /// <summary>
    /// Per-vessel anchor state. The anchor pose (root part lat/lon/alt + body-relative rotation) is persisted;
    /// the part layout relative to the root is captured in-session whenever the vessel is (re)anchored,
    /// unpacked or modified. Each physics frame every part is placed from those values and kept kinematic.
    /// </summary>
    public class AnchorModule : VesselModule
    {
        const float AnchoredCrashTolerance = 1e9f;

        public bool IsAnchored { get; private set; }
        public double Latitude { get; private set; }
        public double Longitude { get; private set; }
        public double Altitude { get; private set; }
        /// <summary>Root part rotation relative to the body transform.</summary>
        public Quaternion BodyRelativeRotation { get; private set; } = Quaternion.identity;

        struct PartState
        {
            public Vector3 offPos;      // relative to root, in root frame
            public Quaternion offRot;
            public float crashTolerance;
            public CollisionDetectionMode collisionMode;
        }

        readonly Dictionary<Part, PartState> parts = new Dictionary<Part, PartState>();
        bool layoutDirty = true;

        public override Activation GetActivation() => Activation.LoadedVessels;

        protected override void OnStart()
        {
            GameEvents.onVesselWasModified.Add(OnVesselModified);
            GameEvents.onVesselGoOffRails.Add(OnVesselModified);
        }

        void OnDestroy()
        {
            GameEvents.onVesselWasModified.Remove(OnVesselModified);
            GameEvents.onVesselGoOffRails.Remove(OnVesselModified);
        }

        void OnVesselModified(Vessel v)
        {
            if (v == vessel) layoutDirty = true;
        }

        internal void SetAnchor(double lat, double lon, double alt, Quaternion bodyRelRot)
        {
            Latitude = lat; Longitude = lon; Altitude = alt; BodyRelativeRotation = bodyRelRot;
            if (IsAnchored) RestoreParts(); // re-capture layout from the current pose
            IsAnchored = true;
            layoutDirty = true;
            Enforce();
        }

        internal void Release()
        {
            if (!IsAnchored) return;
            IsAnchored = false;
            RestoreParts();
            if (vessel != null) vessel.permanentGroundContact = false;
        }

        void FixedUpdate() => Enforce();

        // Packed (on-rails) landed vessels are positioned by KSP in Update from lat/lon/alt; re-pin afterwards.
        void LateUpdate()
        {
            if (IsAnchored && vessel != null && vessel.loaded) PinVesselState();
        }

        void Enforce()
        {
            if (!IsAnchored || vessel == null || !vessel.loaded || vessel.rootPart == null) return;
            PinVesselState();
            if (vessel.packed) return;

            if (layoutDirty) CaptureLayout();

            var body = vessel.mainBody;
            Vector3 rootPos = body.GetWorldSurfacePosition(Latitude, Longitude, Altitude);
            Quaternion rootRot = body.bodyTransform.rotation * BodyRelativeRotation;

            foreach (var part in vessel.parts)
            {
                if (!parts.TryGetValue(part, out var s)) { layoutDirty = true; continue; }
                Vector3 pos = rootPos + rootRot * s.offPos;
                Quaternion rot = rootRot * s.offRot;
                part.transform.SetPositionAndRotation(pos, rot);
                var rb = part.rb;
                if (rb == null) continue;
                MakeKinematic(rb);
                rb.position = pos;
                rb.rotation = rot;
            }

            vessel.IgnoreGForces(2);
            vessel.IgnoreSpeed(2);
        }

        void PinVesselState()
        {
            vessel.permanentGroundContact = true; // keeps it LANDED (never put on an orbit) even mid-air
            vessel.Landed = true;
            vessel.Splashed = false;
            vessel.situation = Vessel.Situations.LANDED;
        }

        static void MakeKinematic(Rigidbody rb)
        {
            if (rb.isKinematic) return;
            // Unity rejects ContinuousDynamic/Continuous on kinematic bodies.
            if (rb.collisionDetectionMode == CollisionDetectionMode.ContinuousDynamic ||
                rb.collisionDetectionMode == CollisionDetectionMode.Continuous)
                rb.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            rb.velocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.isKinematic = true;
        }

        void CaptureLayout()
        {
            layoutDirty = false;
            Transform root = vessel.rootPart.transform;
            Quaternion inv = Quaternion.Inverse(root.rotation);
            var keep = new HashSet<Part>();
            foreach (var part in vessel.parts)
            {
                keep.Add(part);
                parts.TryGetValue(part, out var s);
                bool isNew = !parts.ContainsKey(part);
                s.offPos = inv * (part.transform.position - root.position);
                s.offRot = inv * part.transform.rotation;
                if (isNew)
                {
                    s.crashTolerance = part.crashTolerance;
                    s.collisionMode = part.rb != null ? part.rb.collisionDetectionMode : CollisionDetectionMode.Discrete;
                    part.crashTolerance = AnchoredCrashTolerance; // impacts from other craft must not destroy it
                }
                parts[part] = s;
            }
            // Parts that left the vessel (undocked/decoupled/destroyed): give them back their physics.
            var gone = new List<Part>();
            foreach (var kv in parts) if (!keep.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var p in gone) { RestorePart(p, parts[p]); parts.Remove(p); }
        }

        void RestoreParts()
        {
            foreach (var kv in parts) RestorePart(kv.Key, kv.Value);
            parts.Clear();
            layoutDirty = true;
        }

        static void RestorePart(Part p, PartState s)
        {
            if (p == null) return;
            p.crashTolerance = s.crashTolerance;
            var rb = p.rb;
            if (rb == null) return;
            rb.isKinematic = false; // only valid while unpacked; KSP re-manages this on pack/unpack
            rb.collisionDetectionMode = s.collisionMode;
        }

        protected override void OnSave(ConfigNode node)
        {
            node.AddValue("anchored", IsAnchored);
            if (!IsAnchored) return;
            var ci = CultureInfo.InvariantCulture;
            node.AddValue("lat", Latitude.ToString("R", ci));
            node.AddValue("lon", Longitude.ToString("R", ci));
            node.AddValue("alt", Altitude.ToString("R", ci));
            var q = BodyRelativeRotation;
            node.AddValue("rot", string.Format(ci, "{0:R},{1:R},{2:R},{3:R}", q.x, q.y, q.z, q.w));
        }

        protected override void OnLoad(ConfigNode node)
        {
            bool anchored = false;
            node.TryGetValue("anchored", ref anchored);
            if (!anchored) return;
            var ci = CultureInfo.InvariantCulture;
            double lat = 0, lon = 0, alt = 0;
            double.TryParse(node.GetValue("lat"), NumberStyles.Float, ci, out lat);
            double.TryParse(node.GetValue("lon"), NumberStyles.Float, ci, out lon);
            double.TryParse(node.GetValue("alt"), NumberStyles.Float, ci, out alt);
            Quaternion q = Quaternion.identity;
            var r = node.GetValue("rot")?.Split(',');
            if (r != null && r.Length == 4)
                q = new Quaternion(float.Parse(r[0], ci), float.Parse(r[1], ci), float.Parse(r[2], ci), float.Parse(r[3], ci));
            Latitude = lat; Longitude = lon; Altitude = alt; BodyRelativeRotation = q;
            IsAnchored = true;
            layoutDirty = true;
        }
    }
}
