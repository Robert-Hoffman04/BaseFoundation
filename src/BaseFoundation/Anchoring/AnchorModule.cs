using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BaseFoundation.Anchoring
{
    /// <summary>
    /// Per-vessel anchor state. The anchor pose (root part lat/lon/alt + body-relative rotation) is persisted;
    /// the part layout relative to the root is captured in-session whenever the vessel is (re)anchored,
    /// unpacked or modified.
    /// Kinematic rigidbodies don't move by themselves and KSP's floating origin shifts all vessels together, so parts
    /// are only placed when something can have moved them: anchoring, coming off rails (KSP re-places landed vessels
    /// for a few frames after unpacking), a vessel change, or a part found non-kinematic (KSP's Part.Unpack clears it).
    /// </summary>
    public class AnchorModule : VesselModule
    {
        const float AnchoredCrashTolerance = 1e9f;
        /// <summary>Physics frames after unpacking/modification during which the pose is re-applied every frame.</summary>
        const int SettleFrames = 25;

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
            public Part.DragModel dragModel;
        }

        readonly Dictionary<Part, PartState> parts = new Dictionary<Part, PartState>();
        readonly List<Behaviour> disabledAero = new List<Behaviour>();
        bool layoutDirty = true;
        int settleFrames;

        /// <summary>How many times parts have been re-placed (for tests: should stay flat while nothing happens).</summary>
        public int PinCount { get; private set; }

        public override Activation GetActivation() => Activation.LoadedVessels;
        public override bool ShouldBeActive() => vessel != null && vessel.loaded;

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
            if (v == vessel) { layoutDirty = true; settleFrames = SettleFrames; }
        }

        internal void SetAnchor(double lat, double lon, double alt, Quaternion bodyRelRot)
        {
            Latitude = lat; Longitude = lon; Altitude = alt; BodyRelativeRotation = bodyRelRot;
            if (IsAnchored) RestoreParts(); // re-capture layout from the current pose
            IsAnchored = true;
            layoutDirty = true;
            settleFrames = 0;
            Enforce();
        }

        internal void Release()
        {
            if (!IsAnchored) return;
            IsAnchored = false;
            RestoreParts();
            if (vessel != null)
            {
                vessel.permanentGroundContact = false;
                vessel.Landed = false;
                // KSP's own landed-vessel anchor (VESSEL_ANCHOR settings): a vessel that is Landed and still for a while gets a
                // FixedJoint to the world on its root. An anchored vessel is both, so it gets one; released, the joint held
                // it in the air (gravity alone never reaches its break force). Drop it with the anchor.
                vessel.ResetRBAnchor();
                if (!vessel.packed && vessel.orbitDriver != null && vessel.orbitDriver.updateMode == OrbitDriver.UpdateMode.IDLE)
                    vessel.orbitDriver.updateMode = OrbitDriver.UpdateMode.TRACK_Phys;
            }
        }

        void FixedUpdate() => Enforce();

        void Enforce()
        {
            if (!IsAnchored || vessel == null || !vessel.loaded || vessel.rootPart == null) return;
            if (!proxyHidden) HideProxyRoot();
            PinVesselState();
            if (vessel.packed) return;
            // With a kinematic root, OrbitDriver.TrackRigidbody (TRACK_Phys) never refreshes its velocity and re-swizzles the
            // stale one every frame, so srf_velocity flips between 0 and ~186 m/s and drills report "drill moving".
            // IDLE (KSP's own mode for landed vessels on rails) takes the body's rotating-frame velocity instead: at rest.
            if (vessel.orbitDriver != null && vessel.orbitDriver.updateMode == OrbitDriver.UpdateMode.TRACK_Phys)
                vessel.orbitDriver.updateMode = OrbitDriver.UpdateMode.IDLE;

            bool pin = false;
            if (layoutDirty) { CaptureLayout(); pin = true; }
            if (settleFrames > 0) { settleFrames--; pin = true; }
            if (!pin)
                foreach (var part in vessel.parts)
                    if (part.rb != null && !part.rb.isKinematic) { pin = true; break; }
            if (pin) Pin();
        }

        bool proxyHidden;

        /// <summary>A base laid out in the construction editor is rooted on an invisible octo-strut proxy (the PlanetRoot). The
        /// spawn hides it, but after a scene load it would come back visible and solid inside the ground, and the ground
        /// collision blows it up: hide its own meshes and colliders on every load.</summary>
        void HideProxyRoot()
        {
            proxyHidden = true;
            var root = vessel.rootPart;
            if (root.partInfo == null || root.partInfo.name != "strutOcto" || root.children.Count == 0) return;
            if (!vessel.parts.Any(p => p != root && p.partInfo != null && p.partInfo.name.StartsWith("BF."))) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true)) if (r.GetComponentInParent<Part>() == root) r.enabled = false;
            foreach (var c in root.GetComponentsInChildren<Collider>(true)) if (c.GetComponentInParent<Part>() == root) c.enabled = false;
        }

        void Pin()
        {
            PinCount++;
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
                    s.dragModel = part.dragModel;
                    part.crashTolerance = AnchoredCrashTolerance; // impacts from other craft must not destroy it
                    part.dragModel = Part.DragModel.NONE;         // skip stock aero/drag-cube work on stationary anchored parts
                    DisableFarPartModules(part);
                }
                parts[part] = s;
            }
            DisableFarVesselModules();
            // Parts that left the vessel (undocked/decoupled/destroyed): give them back their physics.
            var gone = new List<Part>();
            foreach (var kv in parts) if (!keep.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var p in gone) { RestorePart(p, parts[p]); parts.Remove(p); }
            Debug.Log("[BaseFoundation] anchor " + vessel.vesselName + ": captured " + parts.Count + " parts");
        }

        void RestoreParts()
        {
            foreach (var kv in parts) RestorePart(kv.Key, kv.Value);
            parts.Clear();
            foreach (var b in disabledAero) if (b != null) b.enabled = true;
            disabledAero.Clear();
            layoutDirty = true;
        }

        static void RestorePart(Part p, PartState s)
        {
            if (p == null) return;
            p.crashTolerance = s.crashTolerance;
            p.dragModel = s.dragModel;
            var rb = p.rb;
            if (rb == null) return;
            rb.isKinematic = false; // only valid while unpacked; KSP re-manages this on pack/unpack
            rb.collisionDetectionMode = s.collisionMode;
            rb.WakeUp();
        }

        void DisableFarVesselModules()
        {
            if (vessel == null || vessel.vesselModules == null) return;
            foreach (var vm in vessel.vesselModules)
            {
                if (vm == null || !vm.enabled) continue;
                var t = vm.GetType();
                if (t.Name == "FARVesselAero" || (t.Namespace != null && t.Namespace.StartsWith("FerramAerospaceResearch")))
                {
                    vm.enabled = false;
                    disabledAero.Add(vm);
                }
            }
        }

        void DisableFarPartModules(Part part)
        {
            if (part == null || part.Modules == null) return;
            foreach (var pm in part.Modules)
            {
                if (pm == null || !pm.enabled) continue;
                var t = pm.GetType();
                if (t.Namespace != null && t.Namespace.StartsWith("FerramAerospaceResearch"))
                {
                    pm.enabled = false;
                    disabledAero.Add(pm);
                }
            }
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
            Debug.Log("[BaseFoundation] anchor loaded from save: " + lat + ", " + lon + ", " + alt);
        }
    }
}
