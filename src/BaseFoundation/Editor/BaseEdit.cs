using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using UnityEngine;

namespace BaseFoundation.Editor
{
    /// <summary>
    /// "Edit this base" (ported from KSPShipyard's RefitState/SiteRefit). The anchored base is saved as a design with KSP's own
    /// ShipConstruct.SaveShip, rooted on its PlanetRoot proxy at the anchor pose, each part tagged with a session craft id
    /// (the editor keeps craft ids), and opened in the hosted editor at the base's exact place. The real base is hidden while
    /// designing. Launch spawns the new design anchored at the same pose, restores kept parts' saved module and resource
    /// state, moves the crew back (kerbals of removed parts to free seats), makes it active and removes the original.
    /// Exit shows the original again, unchanged. Free: no cost, no time.
    /// </summary>
    public sealed class BaseEdit
    {
        public static BaseEdit Current { get; private set; }

        /// <summary>Craft id of the design root (the PlanetRoot proxy), as in WriteStartCraft.</summary>
        public const uint ProxyId = 4294000001u;
        /// <summary>First craft id given to the base's parts for the session.</summary>
        public const uint FirstId = 0x2F000000u;
        public const string ProxyPart = "strutOcto";

        /// <summary>Modules whose state the editor may change on a kept part (shape, variant, size): the editor's values win.</summary>
        private static readonly HashSet<string> EditorOwned = new HashSet<string>
        {
            "ModulePartVariants", "ModuleFoundationScaffold", "TweakScale", "ModuleB9PartSwitch",
        };

        public Vessel Vessel;
        public Part Office;
        public uint OfficeId;
        public string ShipName = "";
        /// <summary>Session craft id → the real part of the base.</summary>
        public readonly Dictionary<uint, Part> ById = new Dictionary<uint, Part>();
        public readonly Dictionary<uint, string> OriginalPartName = new Dictionary<uint, string>();
        /// <summary>Session craft id → that part's PART node as captured (modules, resources: what a kept part keeps).</summary>
        private readonly Dictionary<uint, ConfigNode> originalNode = new Dictionary<uint, ConfigNode>();
        /// <summary>The base as a design (proxy root first): the editor's start craft.</summary>
        public ConfigNode Design;
        private CelestialBody body;
        private double lat, lon, alt;
        private Quaternion bodyRelRot;
        private readonly List<Renderer> hidden = new List<Renderer>();
        private bool launching;
        private float notHostedSince = -1;

        private static void Log(string s) => Debug.Log("[BaseFoundation] base edit: " + s);
        private static void Say(string s) => ScreenMessages.PostScreenMessage(s, 6f, ScreenMessageStyle.UPPER_CENTER);

        internal static bool IsProxy(Part p) => p != null && p.partInfo != null && p.partInfo.name == ProxyPart;

        // ---------------------------------------------------------------- entry

        public static bool Enter(Part office)
        {
            if (Current != null || EditorHost.Hosting) { Say("Construction office: the base editor is already open."); return false; }
            var v = office != null ? office.vessel : null;
            var mod = Anchor.ModuleOf(v);
            if (v == null || mod == null || !mod.IsAnchored || !v.loaded) { Say("Construction office: the base must be anchored."); return false; }
            var st = new BaseEdit
            {
                Vessel = v, Office = office, ShipName = v.vesselName, body = v.mainBody,
                lat = mod.Latitude, lon = mod.Longitude, alt = mod.Altitude, bodyRelRot = mod.BodyRelativeRotation,
            };
            try
            {
                st.Capture();
                Vector3 pos = st.body.GetWorldSurfacePosition(st.lat, st.lon, st.alt);
                Quaternion rot = st.body.bodyTransform.rotation * st.bodyRelRot;
                var port = new ModuleShipyardPort(v, v.rootPart, pos, rot);
                Current = st;
                st.Hide();
                Log($"'{st.ShipName}': {st.ById.Count} part(s), office {st.OfficeId}; opening the editor at the anchor pose");
                if (!DesignSession.OpenEdit(port, st.Design)) { st.Abandon("the editor did not open"); Say("Construction office: the editor could not open."); return false; }
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                st.Abandon("failed: " + e.Message);
                Say("Construction office: the base could not be opened for editing.");
                return false;
            }
        }

        /// <summary>The base as a design rooted on its proxy at the origin, written by KSP's ShipConstruct.SaveShip with
        /// session craft ids (as RefitState.Capture).</summary>
        private void Capture()
        {
            var root = Vessel.rootPart;
            bool rootIsProxy = IsProxy(root);
            var parts = new List<Part> { root };
            parts.AddRange(Vessel.parts.Where(p => p != null && p != root));
            var saved = parts.ToDictionary(p => p, p => p.craftID);
            uint next = FirstId;
            ConfigNode node;
            try
            {
                foreach (var p in parts)
                {
                    if (p == root && rootIsProxy) { p.craftID = ProxyId; continue; }
                    p.craftID = next++;
                    ById[p.craftID] = p;
                    OriginalPartName[p.craftID] = p.partInfo.name;
                    if (p == Office) OfficeId = p.craftID;
                }
                var sc = new ShipConstruct(EditorFacility.SPH) { shipName = ShipName, shipDescription = "" };
                sc.Parts.AddRange(parts);
                node = sc.SaveShip();
                Design = Shape(node, parts, rootIsProxy);
            }
            finally { foreach (var kv in saved) kv.Key.craftID = kv.Value; }
            foreach (var pn in Design.GetNodes("PART"))
            {
                uint id = IdOf(pn.GetValue("part"));
                if (ById.ContainsKey(id)) originalNode[id] = pn.CreateCopy();
            }
            Log($"design: {Design.GetNodes("PART").Length} part node(s), root {(rootIsProxy ? "the PlanetRoot proxy" : "a building (proxy added)")}");
        }

        /// <summary>SaveShip's output as a design: poses relative to the root, persistent ids cleared, docked pairs joined and
        /// Ready (RefitState.Shape), the proxy root bare at the origin.</summary>
        private ConfigNode Shape(ConfigNode node, List<Part> parts, bool rootIsProxy)
        {
            var pns = node.GetNodes("PART");
            var id = new Dictionary<Part, string>();
            for (int i = 0; i < parts.Count; i++) id[parts[i]] = pns[i].GetValue("part");
            var ids = new HashSet<string>(id.Values);
            var rootT = parts[0].transform;
            var inv = rootT.worldToLocalMatrix;
            var invRot = Quaternion.Inverse(rootT.rotation);
            for (int i = 0; i < parts.Count; i++)
            {
                var pn = pns[i];
                pn.SetValue("persistentId", "0", true);
                if (pn.HasValue("pos")) pn.SetValue("pos", KSPUtil.WriteVector(inv.MultiplyPoint3x4(KSPUtil.ParseVector3(pn.GetValue("pos")))));
                if (pn.HasValue("rot")) pn.SetValue("rot", KSPUtil.WriteQuaternion(invRot * KSPUtil.ParseQuaternion(pn.GetValue("rot"))));
                var sym = pn.GetValues("sym");
                pn.RemoveValues("sym");
                foreach (var s in sym) if (ids.Contains(s)) pn.AddValue("sym", s);
            }
            // Docked pairs inside the base on each other's nodes, docking states Ready as in a saved craft.
            void Join(Part a, string nodeId, Part b)
            {
                if (a == null || b == null || string.IsNullOrEmpty(nodeId) || !id.ContainsKey(a) || !id.ContainsKey(b)) return;
                var pn = pns[parts.IndexOf(a)];
                var att = pn.GetValues("attN");
                pn.RemoveValues("attN");
                foreach (var v in att) pn.AddValue("attN", NodeOf(v) == nodeId ? NodeOf(v) + "," + id[b] : v);
            }
            foreach (var p in parts)
                foreach (var m in p.FindModulesImplementing<ModuleDockingNode>())
                    if (m.otherNode != null) Join(p, m.referenceNode?.id, m.otherNode.part);
            foreach (var pn in pns)
                foreach (var mn in pn.GetNodes("MODULE").Where(x => x.GetValue("name") == "ModuleDockingNode"))
                {
                    var st = mn.GetValue("state") ?? "";
                    if (st.StartsWith("Docked") || st.StartsWith("PreAttached") || st.StartsWith("Acquire") || st.StartsWith("Disengage"))
                    {
                        mn.SetValue("state", "Ready");
                        mn.SetValue("dockUId", "0");
                        mn.RemoveNodes("DOCKEDVESSEL");
                        mn.RemoveNodes("DOCKEDVESSEL_Other");
                    }
                }
            node.SetValue("ship", ShipName, true);
            node.SetValue("description", "", true);
            node.SetValue("type", "SPH", true);
            if (rootIsProxy)
            {
                var root = pns[0];
                root.ClearNodes();
                root.AddNode("EVENTS"); root.AddNode("ACTIONS"); root.AddNode("PARTDATA");
                root.SetValue("pos", "0,0,0", true); root.SetValue("rot", "0,0,0,1", true);
                root.RemoveValue("srfN");
                return node;
            }
            // A base whose root is a building: a proxy root at the old root's pose (the origin) holding it.
            var outNode = new ConfigNode();
            foreach (ConfigNode.Value v in node.values) outNode.AddValue(v.name, v.value);
            var proxy = outNode.AddNode("PART");
            proxy.AddValue("part", ProxyPart + "_" + ProxyId);
            proxy.AddValue("partName", "Part");
            proxy.AddValue("persistentId", "0");
            proxy.AddValue("pos", "0,0,0");
            proxy.AddValue("attPos", "0,0,0");
            proxy.AddValue("attPos0", "0,0,0");
            proxy.AddValue("rot", "0,0,0,1");
            proxy.AddValue("attRot", "0,0,0,1");
            proxy.AddValue("attRot0", "0,0,0,1");
            proxy.AddValue("mir", "1,1,1");
            proxy.AddValue("symMethod", "Mirror");
            proxy.AddValue("istg", "-1");
            proxy.AddValue("resPri", "0");
            proxy.AddValue("dstg", "0");
            proxy.AddValue("sidx", "0");
            proxy.AddValue("sqor", "-1");
            proxy.AddValue("sepI", "-1");
            proxy.AddValue("attm", "0");
            proxy.AddValue("sameVesselCollision", "False");
            proxy.AddValue("link", id[parts[0]]);
            proxy.AddNode("EVENTS"); proxy.AddNode("ACTIONS"); proxy.AddNode("PARTDATA");
            pns[0].SetValue("attm", "1", true);
            foreach (ConfigNode n in node.nodes) outNode.AddNode(n);
            return outNode;
        }

        private static string NodeOf(string v) { int c = v.IndexOf(','); return c < 0 ? "" : v.Substring(0, c).Trim(); }

        /// <summary>The craft id of a "name_craftid" reference, or 0.</summary>
        private static uint IdOf(string r)
        {
            if (string.IsNullOrEmpty(r)) return 0;
            int us = r.LastIndexOf('_');
            return us >= 0 && uint.TryParse(r.Substring(us + 1), out uint id) ? id : 0;
        }

        private static string NameOf(string r)
        {
            if (string.IsNullOrEmpty(r)) return "";
            int us = r.LastIndexOf('_');
            return us >= 0 ? r.Substring(0, us) : r;
        }

        // ---------------------------------------------------------------- visibility

        private void Hide()
        {
            foreach (var p in Vessel.parts)
                foreach (var r in p.GetComponentsInChildren<Renderer>(true))
                    if (r.enabled) { r.enabled = false; hidden.Add(r); }
            Log($"{hidden.Count} renderer(s) of the base hidden while editing");
        }

        private void Show()
        {
            foreach (var r in hidden) if (r != null) r.enabled = true;
            hidden.Clear();
        }

        private void Abandon(string why)
        {
            Log("ended without a launch (" + why + "): the base is shown again");
            Show();
            if (Current == this) Current = null;
        }

        /// <summary>Exit: the original base as before, visible.</summary>
        public static void AfterExit() => Current?.Abandon("Exit");

        /// <summary>Called every frame by <see cref="BaseEditWatch"/>: an edit whose editor is gone without Exit or Launch
        /// shows the base again.</summary>
        internal static void Watch()
        {
            var st = Current;
            if (st == null || st.launching) return;
            if (EditorHost.Hosting) { st.notHostedSince = -1; return; }
            if (st.notHostedSince < 0) { st.notHostedSince = Time.unscaledTime; return; }
            if (Time.unscaledTime - st.notHostedSince > 3f) st.Abandon("the editor is not open");
        }

        internal static void Drop() { if (Current != null) Log("scene change: edit dropped"); Current = null; }

        // ---------------------------------------------------------------- launch

        private bool IsKept(Part p, out uint id)
        {
            id = p != null ? p.craftID : 0;
            return p != null && p.partInfo != null && ById.ContainsKey(id) && OriginalPartName[id] == p.partInfo.name;
        }

        /// <summary>Where each kerbal goes: kept parts keep their crew (same seat while it exists), everyone else takes a free
        /// seat. Keys are design part craft ids; null when there are not enough seats.</summary>
        private List<KeyValuePair<ProtoCrewMember, KeyValuePair<uint, int>>> PlanCrew(IList<KeyValuePair<uint, int>> capacity, out int crew, out int seats)
        {
            var plan = new List<KeyValuePair<ProtoCrewMember, KeyValuePair<uint, int>>>();
            var used = capacity.ToDictionary(kv => kv.Key, kv => new bool[Math.Max(0, kv.Value)]);
            var overflow = new List<ProtoCrewMember>();
            crew = 0;
            seats = capacity.Sum(kv => Math.Max(0, kv.Value));
            foreach (var kv in ById)
            {
                var from = kv.Value;
                if (from == null) continue;
                foreach (var c in from.protoModuleCrew)
                {
                    crew++;
                    if (used.TryGetValue(kv.Key, out var s) && s.Length > 0)
                    {
                        int seat = c.seatIdx >= 0 && c.seatIdx < s.Length && !s[c.seatIdx] ? c.seatIdx : Array.IndexOf(s, false);
                        if (seat >= 0) { s[seat] = true; plan.Add(Pair(c, kv.Key, seat)); continue; }
                    }
                    overflow.Add(c);
                }
            }
            foreach (var c in overflow)
            {
                var free = used.FirstOrDefault(kv => Array.IndexOf(kv.Value, false) >= 0);
                if (free.Value == null) return null;
                int seat = Array.IndexOf(free.Value, false);
                free.Value[seat] = true;
                plan.Add(Pair(c, free.Key, seat));
            }
            return plan;
        }

        private static KeyValuePair<ProtoCrewMember, KeyValuePair<uint, int>> Pair(ProtoCrewMember c, uint id, int seat) =>
            new KeyValuePair<ProtoCrewMember, KeyValuePair<uint, int>>(c, new KeyValuePair<uint, int>(id, seat));

        /// <summary>Launch from the editor: warns if the design has no office (Build anyway / Go back), checks a seat for every kerbal, then closes and replaces.</summary>
        public void Launch(EditorLogic el) => Launch(el, false);

        private void Launch(EditorLogic el, bool noOfficeConfirmed)
        {
            var parts = el.ship.Parts.Where(p => p != null && p != DesignSession.PlanetRoot).ToList();
            if (!noOfficeConfirmed && !parts.Any(p => p.FindModuleImplementing<BaseFoundation.Parts.ModuleBaseConstructionOffice>() != null))
            {
                Log("launch: no construction office in the design, asking");
                var st0 = this;
                PopupDialog.SpawnPopupDialog(new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f),
                    new MultiOptionDialog("BaseFoundation_NoOfficeWarning",
                        "This base will have no Construction Office. Without one you won't be able to edit it again after it is built.\n\nBuild it anyway?",
                        "No Construction Office", HighLogic.UISkin,
                        new DialogGUIButton("Build anyway", () => { var e = EditorLogic.fetch; if (e != null && e.ship != null) st0.Launch(e, true); }),
                        new DialogGUIButton("Go back", () => { })),
                    false, HighLogic.UISkin);
                return;
            }
            // Design parts' craft ids are unique in the editor; new parts get the editor's ids.
            var cap = parts.Select(p => new KeyValuePair<uint, int>(p.craftID, p.CrewCapacity)).ToList();
            if (PlanCrew(cap, out int crew, out int seats) == null)
            {
                Say($"Not enough seats for the base's crew: {crew} kerbal(s), {seats} seat(s) in the new design. Add crewed buildings to launch.");
                Log($"launch refused: {crew} crew, {seats} seat(s)");
                return;
            }
            ConfigNode node = el.ship.SaveShip();
            int restored = RestoreKept(node);
            var kept = new HashSet<uint>(parts.Where(p => IsKept(p, out _)).Select(p => p.craftID));
            Log($"launch: {parts.Count} part(s) ({kept.Count} kept, {parts.Count - kept.Count} new, {ById.Count - kept.Count} removed), {restored} kept part(s) given back their state, {crew} crew");
            launching = true;
            var st = this;
            EditorHost.Close("edit launch", () => st.Replace(node));
        }

        /// <summary>Kept parts' MODULE and RESOURCE nodes as captured (state the editor round trip may lose), except the
        /// modules the editor owns (variants, size, scaffolding).</summary>
        private int RestoreKept(ConfigNode design)
        {
            int n = 0;
            foreach (var pn in design.GetNodes("PART"))
            {
                var r = pn.GetValue("part");
                uint id = IdOf(r);
                if (!originalNode.TryGetValue(id, out var o) || !OriginalPartName.TryGetValue(id, out var name) || NameOf(r) != name) continue;
                pn.RemoveNodes("RESOURCE");
                foreach (var rn in o.GetNodes("RESOURCE")) pn.AddNode(rn.CreateCopy());
                var now = pn.GetNodes("MODULE");
                var was = o.GetNodes("MODULE");
                if (now.Length == was.Length && now.Select(m => m.GetValue("name")).SequenceEqual(was.Select(m => m.GetValue("name"))))
                {
                    pn.RemoveNodes("MODULE");
                    for (int i = 0; i < was.Length; i++)
                        pn.AddNode(EditorOwned.Contains(was[i].GetValue("name") ?? "") ? now[i] : was[i].CreateCopy());
                }
                else Log($"{r}: module list changed in the editor; its modules keep the editor's state");
                n++;
            }
            return n;
        }

        /// <summary>After the close: the new base at the anchor pose, crew moved, made active, the original removed.</summary>
        private void Replace(ConfigNode node)
        {
            Vector3 pos = body.GetWorldSurfacePosition(lat, lon, alt);
            Quaternion rot = body.bodyTransform.rotation * bodyRelRot;
            Vessel nv = null;
            try { nv = BaseSpawner.SpawnAnchored(node, ShipName, body, pos, rot); }
            catch (Exception e) { Debug.LogException(e); }
            if (nv == null)
            {
                Abandon("the new base did not spawn");
                Say("The edited base could not be placed; the original base is unchanged.");
                return;
            }
            var go = new GameObject("BaseFoundation base edit");
            go.AddComponent<BaseEditRunner>().StartCoroutine(Finish(nv, go));
        }

        private IEnumerator Finish(Vessel nv, GameObject runner)
        {
            yield return null;
            yield return null;
            try
            {
                var newParts = nv.parts.Where(p => p != null && !IsProxy(p)).ToList();
                var byId = new Dictionary<uint, Part>();
                foreach (var p in newParts) if (!byId.ContainsKey(p.craftID)) byId[p.craftID] = p;
                var cap = newParts.Select(p => new KeyValuePair<uint, int>(p.craftID, p.CrewCapacity)).ToList();
                var plan = PlanCrew(cap, out int crew, out _);
                if (plan == null) Log("crew plan failed after the spawn (seats changed?); kerbals stay in the original");
                int moved = 0;
                if (plan != null)
                    foreach (var kv in plan)
                    {
                        var c = kv.Key;
                        var from = Vessel.parts.FirstOrDefault(p => p.protoModuleCrew.Contains(c));
                        if (!byId.TryGetValue(kv.Value.Key, out var to) || from == null) { Log($"{c.name}: no target part {kv.Value.Key}"); continue; }
                        from.RemoveCrewmember(c);
                        bool ok = to.protoModuleCrew.All(x => x.seatIdx != kv.Value.Value) ? to.AddCrewmemberAt(c, kv.Value.Value) : to.AddCrewmember(c);
                        if (!ok) ok = to.AddCrewmember(c);
                        if (!ok) { from.AddCrewmember(c); Log($"{c.name}: no seat on {to.partInfo.title}"); continue; }
                        GameEvents.onCrewTransferred.Fire(new GameEvents.HostedFromToAction<ProtoCrewMember, Part>(c, from, to));
                        moved++;
                    }
                Vessel.CrewWasModified(Vessel, nv);
                Log($"{moved} of {crew} kerbal(s) moved to the new base");
                int left = Vessel.GetCrewCount();
                Show();
                if (left > 0)
                {
                    // Never kill kerbals: if any could not move, both bases stay and the player is told.
                    Say($"{left} kerbal(s) could not move to the edited base; the original base was kept.");
                    Log($"{left} kerbal(s) left aboard the original: not removed");
                }
                else
                {
                    var old = Vessel;
                    if (FlightGlobals.ActiveVessel == old) FlightGlobals.ForceSetActiveVessel(nv);
                    Log($"original '{old.vesselName}' ({old.parts.Count} part(s)) removed; the edited base is '{nv.vesselName}' ({nv.parts.Count} part(s))");
                    old.Die();
                }
            }
            catch (Exception e) { Debug.LogException(e); }
            finally { if (Current == this) Current = null; }
            yield return null;
            if (nv != null && nv == FlightGlobals.ActiveVessel)
            {
                nv.DespawnCrew();
                yield return null;
                nv.SpawnCrew();
                var g = KSP.UI.Screens.Flight.KerbalPortraitGallery.Instance;
                if (g != null) g.StartReset(nv);
            }
            UnityEngine.Object.Destroy(runner);
        }
    }

    internal class BaseEditRunner : MonoBehaviour { }

    [KSPAddon(KSPAddon.Startup.Flight, false)]
    internal class BaseEditWatch : MonoBehaviour
    {
        private void Update() => BaseEdit.Watch();
        private void OnDestroy() => BaseEdit.Drop();
    }
}
