using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BaseFoundation.Anchoring;
using UnityEngine;
using Object = UnityEngine.Object;

namespace BaseFoundationDev
{
    /// <summary>
    /// The building set end to end, in one run: every building loads (with the installed Kerbalism/B9 patches), snaps
    /// to the top cell nodes of 80m, 40m and 20m decks, corridors line up building door to door, crew moves between
    /// buildings, the refinery/drill/lab/relay/generator run, and the anchored bases neither explode nor drift.
    /// Close-up screenshots of every building.
    /// </summary>
    public class BuildingTest : DevTest
    {
        const double Lat = -0.0486, Lon = -74.70;
        bool done;
        protected override bool Complete => done;

        static readonly string[] Buildings = {
            "BF.Habitat", "BF.Greenhouse", "BF.Workshop", "BF.Silo", "BF.Refinery", "BF.DrillRig", "BF.PowerStation",
            "BF.ResearchLab", "BF.CommsTower", "BF.AssemblyBuilding", "BF.CommandCenter", "BF.Corridor.10m", "BF.Corridor.20m" };

        internal class Placed { public string part; public int parent; public string parentNode; public string myNode; public ProtoCrewMember[] crew; }

        int deaths;

        protected override IEnumerator Run()
        {
            yield return NewGame();
            GameEvents.onPartDie.Add(p => { deaths++; Trace("PART DIED " + p.partInfo.name); });

            bool kerbalism = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "Kerbalism" || a.GetName().Name.StartsWith("Kerbalism1"));
            bool b9 = AssemblyLoader.loadedAssemblies.Any(a => a.assembly.GetName().Name == "B9PartSwitch");
            Trace("Kerbalism " + kerbalism + ", B9PartSwitch " + b9);

            // ---- 1. parts load, carry the menu tag and the BF. prefix the in-flight construction menu filters on
            foreach (string n in Buildings)
            {
                AvailablePart ap = PartLoader.getPartInfoByName(n);
                if (!Check(ap != null, "loaded " + n)) continue;
                Check(ap.name.StartsWith("BF.") && ap.tags.Contains("basefoundation") && ap.category != PartCategories.none,
                    n + " is a BF.* part with the basefoundation tag (" + ap.category + ")");
                Check(ap.partPrefab.FindAttachNode("bottom") != null, n + " has a bottom node");
                var r = ap.partPrefab.GetComponentsInChildren<Renderer>(true);
                var c = ap.partPrefab.GetComponentsInChildren<Collider>(true);
                Check(r.Length > 3 && c.Length > 0, n + ": " + r.Length + " renderers, " + c.Length + " colliders, mass " + ap.partPrefab.mass + ", cost " + ap.cost);
            }
            Part P(string n) => PartLoader.getPartInfoByName(n).partPrefab;
            Check(P("BF.Platform.40m").attachNodes.Count(a => a.id.StartsWith("cell")) == 4, "BF.Platform.40m has 4 cell top nodes");
            Check(P("BF.Platform.80m").attachNodes.Count(a => a.id.StartsWith("cell")) == 16, "BF.Platform.80m has 16 cell top nodes");
            Check(P("BF.Platform.80m").FindAttachNode("top") != null, "BF.Platform.80m keeps node_stack_top");
            Check(P("BF.Habitat").CrewCapacity == 16 && P("BF.ResearchLab").CrewCapacity >= 4 && P("BF.Corridor.10m").CrewCapacity > 0, "crew capacities");
            Check(P("BF.Workshop").FindModuleImplementing<ModuleInventoryPart>()?.InventorySlots == 30, "workshop inventory has 30 slots");
            Check(P("BF.Refinery").FindModulesImplementing<ModuleResourceConverter>().Count >= 4 && P("BF.Refinery").FindModuleImplementing<ModuleCoreHeat>() != null, "refinery converters + core heat");
            Check(P("BF.DrillRig").FindModuleImplementing<ModuleResourceHarvester>() != null, "drill harvester");
            Check(P("BF.CommsTower").FindModuleImplementing<ModuleDataTransmitter>()?.antennaType == AntennaType.RELAY, "comms tower is a relay");
            Check(P("BF.PowerStation").FindModuleImplementing<ModuleGenerator>() != null && P("BF.PowerStation").Resources["ElectricCharge"].maxAmount >= 40000, "power station generator + battery");
            {
                Part cc = P("BF.CommandCenter");
                ModuleCommand mc = cc.FindModuleImplementing<ModuleCommand>();
                Check(mc != null && mc.minimumCrew == 1 && mc.hasHibernation && cc.CrewCapacity == 6, "command center: crewed ModuleCommand (min crew 1, hibernation, 6 seats)");
                Check(cc.FindModuleImplementing<ModuleSAS>()?.SASServiceLevel == 3 && cc.FindModuleImplementing<ModuleReactionWheel>() == null, "command center: SAS level 3, no reaction wheel");
                Check(cc.FindModuleImplementing<ModuleKerbNetAccess>() != null, "command center: KerbNet access");
                Check(cc.FindModuleImplementing<ModuleDataTransmitter>()?.antennaType == AntennaType.DIRECT, "command center: direct antenna");
                Check(cc.Resources["ElectricCharge"]?.maxAmount > 0 && cc.FindAttachNode("doorE") != null && cc.FindAttachNode("doorW") != null, "command center: battery + door nodes");
                Check(cc.FindAttachNode("doorE").position == P("BF.Habitat").FindAttachNode("doorE").position, "command center door node height matches the habitat");
                Check(P("BF.CommsTower").FindModuleImplementing<ModuleCommand>()?.minimumCrew == 0, "comms tower keeps its unmanned control point");
            }
            bool HasModule(string part, string module) => P(part).Modules.Cast<PartModule>().Any(m => m.moduleName == module);
            Check(HasModule("BF.ResearchLab", "ModuleScienceLab") || HasModule("BF.ResearchLab", "Laboratory"), "lab has a lab module");
            if (kerbalism)
            {
                Check(HasModule("BF.Habitat", "Habitat") && HasModule("BF.Habitat", "Comfort"), "Kerbalism: habitat has Habitat + Comfort");
                Check(HasModule("BF.Greenhouse", "Greenhouse"), "Kerbalism: greenhouse has Greenhouse");
                Check(HasModule("BF.Corridor.20m", "Habitat"), "Kerbalism: corridor has Habitat");
                Check(HasModule("BF.DrillRig", "Harvester"), "Kerbalism: drill has a water Harvester");
                Check(HasModule("BF.CommandCenter", "Habitat") && HasModule("BF.CommandCenter", "Comfort"), "Kerbalism: command center has Habitat + Comfort");
            }
            if (b9)
            {
                PartModule sw = P("BF.Silo").Modules.Cast<PartModule>().FirstOrDefault(m => m.moduleName == "ModuleB9PartSwitch");
                Check(sw != null, "B9: silo has ModuleB9PartSwitch");
            }

            // ---- 2. bases: an 80m colony, a 40m deck with 4 cell buildings, a 40m deck with the assembly building, a 20m deck
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            KerbalRoster roster = HighLogic.CurrentGame.CrewRoster;
            var crew4 = roster.Crew.Where(c => c.rosterStatus == ProtoCrewMember.RosterStatus.Available).Take(4).ToList();
            while (crew4.Count < 4) crew4.Add(roster.GetNewKerbal(ProtoCrewMember.KerbalType.Crew));
            ProtoCrewMember bob = crew4.FirstOrDefault(c => c.trait == "Scientist") ?? crew4[2];
            var rest = crew4.Where(c => c != bob).ToList();
            ProtoCrewMember jeb = rest[0], val = rest[1], bill = rest[2];
            ProtoCrewMember ced = roster.GetNewKerbal(ProtoCrewMember.KerbalType.Crew);
            Trace("crew: " + ced.name + " (" + ced.trait + "), " + string.Join(", ", new[] { jeb, val, bob, bill }.Select(c => c.name + " (" + c.trait + ")")));
            var colony = new List<Placed> {
                new Placed { part = "BF.Platform.80m", parent = -1 },
                new Placed { part = "BF.Habitat", parent = 0, parentNode = "cell01", myNode = "bottom", crew = new[] { jeb, val } },   // (-30,-30)
                new Placed { part = "BF.ResearchLab", parent = 0, parentNode = "cell03", myNode = "bottom", crew = new[] { bob } },     // (10,-30)
                new Placed { part = "BF.Greenhouse", parent = 0, parentNode = "cell04", myNode = "bottom" },                          // (30,-30)
                new Placed { part = "BF.Workshop", parent = 0, parentNode = "cell05", myNode = "bottom", crew = new[] { bill } },     // (-30,-10)
                new Placed { part = "BF.Refinery", parent = 0, parentNode = "cell07", myNode = "bottom" },                            // (10,-10)
                new Placed { part = "BF.DrillRig", parent = 0, parentNode = "cell08", myNode = "bottom" },                            // (30,-10)
                new Placed { part = "BF.PowerStation", parent = 0, parentNode = "cell09", myNode = "bottom" },                        // (-30,10)
                new Placed { part = "BF.Silo", parent = 0, parentNode = "cell10", myNode = "bottom" },                                // (-10,10)
                new Placed { part = "BF.CommsTower", parent = 0, parentNode = "cell12", myNode = "bottom" },                          // (30,10)
                new Placed { part = "BF.Corridor.20m", parent = 1, parentNode = "doorE", myNode = "endW" },                         // hab -> lab
                new Placed { part = "BF.Corridor.10m", parent = 4, parentNode = "doorE", myNode = "endW" },                         // workshop stub
            };
            var deck40 = new List<Placed> {
                new Placed { part = "BF.Platform.40m", parent = -1 },
                new Placed { part = "BF.Habitat", parent = 0, parentNode = "cell01", myNode = "bottom" },
                new Placed { part = "BF.Silo", parent = 0, parentNode = "cell02", myNode = "bottom" },
                new Placed { part = "BF.Greenhouse", parent = 0, parentNode = "cell03", myNode = "bottom" },
                new Placed { part = "BF.ResearchLab", parent = 0, parentNode = "cell04", myNode = "bottom" },
            };
            var vab40 = new List<Placed> {
                new Placed { part = "BF.Platform.40m", parent = -1 },
                new Placed { part = "BF.AssemblyBuilding", parent = 0, parentNode = "top", myNode = "bottom" },
            };
            var deck20 = new List<Placed> {
                new Placed { part = "BF.Platform.20m", parent = -1 },
                new Placed { part = "BF.Workshop", parent = 0, parentNode = "top", myNode = "bottom" },
            };
            // command center + corridor + habitat on their own deck, with no comms tower: control comes from the crew only
            var command = new List<Placed> {
                new Placed { part = "BF.Platform.80m", parent = -1 },
                new Placed { part = "BF.CommandCenter", parent = 0, parentNode = "cell01", myNode = "bottom" },                     // (-30,-30)
                new Placed { part = "BF.Corridor.20m", parent = 1, parentNode = "doorE", myNode = "endW" },
                new Placed { part = "BF.Habitat", parent = 0, parentNode = "cell03", myNode = "bottom", crew = new[] { ced } },      // (10,-30)
            };
            // The colony stands 4 m over the terrain so the drill string reaches into the ground.
            var bases = new List<ConfigNode> {
                Base("BF colony", colony, kerbin, Lat, Lon, 4),
                Base("BF deck40", deck40, kerbin, Lat + 0.0012, Lon - 0.0095, 4),
                Base("BF vab40", vab40, kerbin, Lat - 0.009, Lon - 0.009, 4),
                Base("BF deck20", deck20, kerbin, Lat + 0.009, Lon + 0.002, 4),
                Base("BF command", command, kerbin, Lat - 0.0095, Lon + 0.008, 4),
            };
            yield return Fly(bases, 0);
            yield return new WaitForSecondsRealtime(3);
            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();

            var vessels = new[] { "BF colony", "BF deck40", "BF vab40", "BF deck20", "BF command" }.Select(n => FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == n)).ToArray();
            int[] expectParts = { colony.Count, deck40.Count, vab40.Count, deck20.Count, command.Count };
            for (int i = 0; i < vessels.Length; i++)
            {
                Vessel v = vessels[i];
                if (!Check(v != null, "vessel " + i + " exists")) continue;
                yield return Until(() => !v.packed, 60, v.vesselName + " unpacks");
                Check(v.parts.Count == expectParts[i], v.vesselName + " has " + v.parts.Count + "/" + expectParts[i] + " parts");
                Check(Anchor.IsAnchored(v), v.vesselName + " anchored");
            }
            Vessel col = vessels[0];

            // ---- 3. node snapping: every building's bottom node is joined to and coincides with its deck cell node
            foreach (Vessel v in vessels.Where(x => x != null))
                foreach (Part p in v.parts.Where(x => x.parent != null))
                {
                    AttachNode mine = p.attachNodes.FirstOrDefault(a => a.attachedPart == p.parent);
                    AttachNode theirs = mine == null ? null : p.parent.attachNodes.FirstOrDefault(a => a.attachedPart == p);
                    if (!Check(mine != null && theirs != null, v.vesselName + ": " + p.partInfo.name + " is node-attached")) continue;
                    float gap = Vector3.Distance(p.transform.TransformPoint(mine.position), p.parent.transform.TransformPoint(theirs.position));
                    Check(gap < 0.05f, v.vesselName + ": " + p.partInfo.name + " " + mine.id + " -> " + p.parent.partInfo.name + " " + theirs.id + " gap " + R(gap, 3) + " m");
                }

            // ---- 4. corridors: the 20m corridor bridges habitat -> lab; the lab's east door meets the greenhouse's west door
            Part Find(Vessel v, string n, int k = 0) => v.parts.Where(p => p.partInfo.name == n).ElementAtOrDefault(k);
            Vector3 NodeW(Part p, string id) => p.transform.TransformPoint(p.FindAttachNode(id).position);
            Part hab = Find(col, "BF.Habitat"), lab = Find(col, "BF.ResearchLab"), gh = Find(col, "BF.Greenhouse"), cor = Find(col, "BF.Corridor.20m");
            Part ws = Find(col, "BF.Workshop"), refi = Find(col, "BF.Refinery"), drill = Find(col, "BF.DrillRig"), silo = Find(col, "BF.Silo");
            Part pwr = Find(col, "BF.PowerStation"), comms = Find(col, "BF.CommsTower");
            Check(Vector3.Distance(NodeW(cor, "endE"), NodeW(lab, "doorW")) < 0.05f, "corridor far end meets the lab's west door (" + R(Vector3.Distance(NodeW(cor, "endE"), NodeW(lab, "doorW")), 3) + " m)");
            Check(Vector3.Distance(NodeW(lab, "doorE"), NodeW(gh, "doorW")) < 0.05f, "lab east door meets greenhouse west door");
            Check(cor.fuelCrossFeed, "corridor passes resources (crossfeed)");
            Check(silo.Resources["LiquidFuel"]?.maxAmount == 18000 && silo.Resources["Oxidizer"]?.maxAmount == 22000, "silo holds 18000 LF + 22000 Ox by default");

            // ---- 5. crew transfer habitat -> corridor -> lab
            Check(hab.protoModuleCrew.Count == 2 && lab.protoModuleCrew.Count == 1 && ws.protoModuleCrew.Count == 1, "crew aboard: habitat 2, lab 1, workshop 1");
            yield return Transfer(jeb, hab, cor);
            Check(cor.protoModuleCrew.Contains(jeb) && !hab.protoModuleCrew.Contains(jeb), "Jeb moved habitat -> corridor");
            yield return Transfer(jeb, cor, lab);
            Check(lab.protoModuleCrew.Contains(jeb) && lab.protoModuleCrew.Count == 2, "Jeb moved corridor -> lab");
            Check(col.GetCrewCount() == 4, "colony crew count still 4 (" + col.GetCrewCount() + ")");

            // ---- 6. machines run
            ModuleResourceHarvester harv = drill.FindModuleImplementing<ModuleResourceHarvester>();
            Transform it = drill.FindModelTransform("ImpactTransform");
            Check(it != null && Vector3.Dot(it.forward, -drill.transform.up) > 0.99f, "drill ImpactTransform points down");
            Check(Physics.Raycast(it.position, it.forward, out RaycastHit hit, 25f, 1 << 15), "ground within 25 m under the drill (" + (hit.collider != null ? R(hit.distance, 2) + " m" : "none") + ")");
            foreach (PartResource r in silo.Resources) r.amount = 0;
            refi.Resources["Ore"].amount = refi.Resources["Ore"].maxAmount;
            double ec0 = Total(col, "ElectricCharge");
            ModuleResourceConverter lfox = refi.FindModulesImplementing<ModuleResourceConverter>().First(c => c.ConverterName == "Lf+Ox");
            lfox.StartResourceConverter();
            harv.StartResourceConverter();
            ModuleScienceConverter sci = lab.FindModuleImplementing<ModuleScienceConverter>();
            sci?.StartResourceConverter();
            double ore0 = drill.Resources["Ore"].amount;
            double maxH = 0; int restarts = 0;
            float tEnd = Time.realtimeSinceStartup + 15;
            while (Time.realtimeSinceStartup < tEnd)
            {
                yield return new WaitForFixedUpdate();
                maxH = Math.Max(maxH, col.horizontalSrfSpeed);
                if (!harv.IsActivated) { Trace("harvester stopped: " + harv.status + " active " + drill.vessel.isActiveVessel + " landed " + drill.vessel.Landed + " hSpeed " + R(col.horizontalSrfSpeed, 3)); restarts++; if (restarts < 5) harv.StartResourceConverter(); }
            }
            Trace("max horizontalSrfSpeed " + R(maxH, 3));
            Trace("colony srfSpeed " + R(col.srfSpeed, 3) + ", horizontalSrfSpeed " + R(col.horizontalSrfSpeed, 3) + ", landed " + col.Landed + ", rootKinematic " + col.rootPart.rb?.isKinematic
                + ", commnet " + HighLogic.CurrentGame.Parameters.Difficulty.EnableCommNet + ", connected " + col.connection?.IsConnected + ", ctrl " + col.connection?.ControlPath?.Count);
            Trace("refinery status: " + lfox.status + "; drill status: " + harv.status + (sci != null ? "; lab status: " + sci.status : ""));
            Check(lfox.IsActivated && silo.Resources["LiquidFuel"].amount > 0 && silo.Resources["Oxidizer"].amount > 0,
                "refinery made LF " + R(silo.Resources["LiquidFuel"].amount, 3) + " / Ox " + R(silo.Resources["Oxidizer"].amount, 3) + " into the silo");
            Check(harv.IsActivated && drill.Resources["Ore"].amount > ore0, "drill harvested Ore " + R(drill.Resources["Ore"].amount - ore0, 4));
            if (sci != null) Check(sci.IsActivated, "lab research converter running (" + sci.status + ")");
            else
            {
                PartModule klab = lab.Modules.Cast<PartModule>().FirstOrDefault(m => m.moduleName == "Laboratory");
                Check(klab != null, "Kerbalism Laboratory present");
                if (klab != null)
                {
                    klab.Events["Toggle"]?.Invoke();
                    yield return new WaitForSecondsRealtime(3);
                    var f = klab.Fields["running"];
                    Check(f != null && (bool)f.GetValue(klab), "Kerbalism Laboratory running");
                }
            }
            ModuleGenerator gen = pwr.FindModuleImplementing<ModuleGenerator>();
            Check(gen.generatorIsActive || gen.isAlwaysActive, "power station generator active (" + gen.status + ")");
            Trace("EC before " + R(ec0, 1) + ", after " + R(Total(col, "ElectricCharge"), 1));
            ModuleDataTransmitter relay = comms.FindModuleImplementing<ModuleDataTransmitter>();
            Trace("relay: enabled " + relay.moduleIsEnabled + ", isEnabled " + relay.isEnabled + ", CanComm " + relay.CanComm() + ", connection " + (col.connection != null) + ", Comm " + (col.connection?.Comm != null) + ", active " + (FlightGlobals.ActiveVessel == col) + ", drill on colony " + (drill.vessel == col));
            if (!kerbalism)
            {
                // stock CommNet recomputes paths on its own schedule; give it a few seconds
                float cEnd = Time.realtimeSinceStartup + 10;
                while (Time.realtimeSinceStartup < cEnd && !(col.connection?.IsConnected ?? false)) yield return new WaitForSecondsRealtime(0.5f);
            }
            var cn = CommNet.CommNetNetwork.Instance?.CommNet;
            var cm = col.connection?.Comm;
            Trace("commnet: nodes " + (cn?.Count ?? -1) + ", colony node in net " + (cm != null && cn != null && cn.Contains(cm)) + ", links " + (cm?.Count ?? -1)
                + ", pos " + (cm != null ? cm.precisePosition.ToString() : "?") + ", vessel pos " + col.GetWorldPos3D() + ", canComm " + col.connection?.CanComm);
            if (kerbalism) Trace("NOTE Kerbalism runs its own signal model; stock CommNet connected = " + col.connection?.IsConnected);
            Check(relay.CanComm() && col.connection != null && (kerbalism || col.connection.IsConnected) && col.connection.Comm.antennaRelay.power > 1e11,
                "relay tower connected, relay power " + (col.connection?.Comm != null ? col.connection.Comm.antennaRelay.power.ToString("E2") : "?"));
            lfox.StopResourceConverter(); harv.StopResourceConverter(); sci?.StopResourceConverter();

            // ---- 6b. command center: corridor joint, crew transfer, control only with a kerbal aboard, CommNet
            Vessel cv = vessels[4];
            Part cmd = cv != null ? Find(cv, "BF.CommandCenter") : null, ccor = cv != null ? Find(cv, "BF.Corridor.20m") : null, chab = cv != null ? Find(cv, "BF.Habitat") : null;
            if (Check(cmd != null && ccor != null && chab != null, "command base has command center, corridor, habitat"))
            {
                float dj = Vector3.Distance(NodeW(ccor, "endE"), NodeW(chab, "doorW"));
                Check(dj < 0.05f, "command center corridor reaches the habitat's west door (" + R(dj, 3) + " m)");
                Check(Vector3.Distance(NodeW(ccor, "endW"), NodeW(cmd, "doorE")) < 0.05f, "corridor meets the command center's east door");
                Check(cv.FindPartModulesImplementing<ModuleCommand>().Count == 1, "command base: the command center is its only control point");
                yield return new WaitForSecondsRealtime(1);
                Trace("command base empty: controllable " + cv.IsControllable + ", level " + cv.CurrentControlLevel);
                Check(!cv.IsControllable && cv.CurrentControlLevel == Vessel.ControlLevel.NONE, "command base not controllable with the command center empty (" + cv.CurrentControlLevel + ")");
                yield return Transfer(ced, chab, ccor);
                yield return Transfer(ced, ccor, cmd);
                Check(cmd.protoModuleCrew.Contains(ced) && chab.protoModuleCrew.Count == 0, ced.name + " moved habitat -> corridor -> command center");
                float tc = Time.realtimeSinceStartup + 10;
                while (Time.realtimeSinceStartup < tc && !cv.IsControllable) yield return new WaitForSecondsRealtime(0.25f);
                Check(cv.IsControllable && cv.CurrentControlLevel != Vessel.ControlLevel.NONE, "command base controllable with a kerbal in the command center (" + cv.CurrentControlLevel + ")");
                if (!kerbalism)
                {
                    float cEnd = Time.realtimeSinceStartup + 15;
                    while (Time.realtimeSinceStartup < cEnd && !(cv.connection?.IsConnected ?? false)) yield return new WaitForSecondsRealtime(0.5f);
                }
                Trace("command base commnet: canComm " + cv.connection?.CanComm + ", connected " + cv.connection?.IsConnected + ", signal " + cv.connection?.SignalStrength + ", hops " + cv.connection?.ControlPath?.Count);
                Check(cv.connection != null && cv.connection.CanComm && (kerbalism || cv.connection.IsConnected), "command center connects to CommNet (" + cv.connection?.IsConnected + ")");
                // manned control drops to PARTIAL_MANNED until CommNet has a link home
                float tf = Time.realtimeSinceStartup + 5;
                while (Time.realtimeSinceStartup < tf && cv.CurrentControlLevel != Vessel.ControlLevel.FULL) yield return new WaitForSecondsRealtime(0.25f);
                Check(kerbalism || cv.CurrentControlLevel == Vessel.ControlLevel.FULL, "command base has full control once connected (" + cv.CurrentControlLevel + ")");
                // the kerbal stays aboard: the shots below show the base as built
            }

            // ---- 7. stability: nothing died, nothing moved
            var pose = vessels.Where(x => x != null).SelectMany(v => v.parts).ToDictionary(p => p, p => kerbin.transform.InverseTransformPoint(p.transform.position));
            yield return new WaitForSecondsRealtime(10);
            double worst = pose.Max(kv => kv.Key != null ? Vector3.Distance(kerbin.transform.InverseTransformPoint(kv.Key.transform.position), kv.Value) : 999);
            Check(worst < 0.05, "no part moved over 10 s (worst " + R(worst, 4) + " m)");
            Check(deaths == 0, "no part destroyed (" + deaths + ")");
            for (int i = 0; i < vessels.Length; i++) if (vessels[i] != null) Check(vessels[i].parts.Count == expectParts[i], vessels[i].vesselName + " still has all parts");

            // ---- 8. close-ups of every building + the overview
            SetNoon(kerbin, Lat, Lon);
            yield return new WaitForSecondsRealtime(2);
            var shots = new List<Part> { hab, gh, ws, silo, refi, drill, pwr, lab, comms, cor, Find(col, "BF.Corridor.10m"),
                Find(vessels[2], "BF.AssemblyBuilding"), cmd };
            foreach (Part p in shots.Where(x => x != null))
            {
                Bounds b = PartBounds(p);
                FlightCamera.fetch.SetTargetPart(p);
                yield return null;
                yield return Shot(p.partInfo.name.Replace('.', '_'), p.vessel, 0.30f, 0.9f, Mathf.Clamp(b.size.magnitude * 1.15f, 25f, 120f));
                yield return Shot(p.partInfo.name.Replace('.', '_') + "_back", p.vessel, 0.22f, 0.9f + Mathf.PI, Mathf.Clamp(b.size.magnitude * 1.15f, 25f, 120f));
                Trace("shots: " + p.partInfo.name);
                // two more angles for winding / z-fighting review: low from the side, steep from above
                yield return Shot(p.partInfo.name.Replace('.', '_') + "_side", p.vessel, 0.08f, 0.9f + Mathf.PI / 2, Mathf.Clamp(b.size.magnitude * 0.8f, 18f, 90f));
                yield return Shot(p.partInfo.name.Replace('.', '_') + "_top", p.vessel, 0.95f, 0.9f - Mathf.PI / 2, Mathf.Clamp(b.size.magnitude * 0.9f, 20f, 100f));
            }
            // close-ups of the door/corridor joints (vestibule base must sit at plinth level, corridor floor flush)
            var joints = new List<KeyValuePair<string, Part>> { new KeyValuePair<string, Part>("joint_cor20", cor),
                new KeyValuePair<string, Part>("joint_cor10", Find(col, "BF.Corridor.10m")), new KeyValuePair<string, Part>("joint_lab_gh", lab), new KeyValuePair<string, Part>("joint_cmd", ccor) };
            foreach (var j in joints.Where(x => x.Value != null))
            {
                FlightCamera.fetch.SetTargetPart(j.Value);
                yield return null;
                for (int k = 0; k < 4; k++)
                    yield return Shot(j.Key + "_" + k, j.Value.vessel, 0.12f, k * Mathf.PI / 2 + 0.3f, j.Key == "joint_cor10" ? 14f : 22f);
            }
            FlightCamera.fetch.SetTargetPart(col.rootPart);
            yield return null;
            yield return Shot("colony", col, 0.55f, 0.7f, 170f);
            FlightCamera.fetch.SetTargetPart(vessels[1].rootPart);
            yield return null;
            yield return Shot("deck40", vessels[1], 0.45f, 0.7f, 90f);
            FlightCamera.fetch.SetTargetPart(vessels[3].rootPart);
            yield return null;
            yield return Shot("deck20", vessels[3], 0.40f, 0.7f, 60f);
            done = true;
        }

        internal static void SetNoon(CelestialBody body, double Lat, double Lon)
        {
            // Advance to local late morning at the base so the shots are lit.
            Vector3d up = body.GetSurfaceNVector(Lat, Lon);
            Vector3d sun = (Planetarium.fetch.Sun.position - body.position).normalized;
            double ang = Vector3d.Angle(up, sun);
            for (int k = 0; k < 96 && ang > 35; k++)
            {
                Planetarium.SetUniversalTime(Planetarium.GetUniversalTime() + body.rotationPeriod / 96);
                body.CBUpdate();
                up = body.GetSurfaceNVector(Lat, Lon);
                sun = (Planetarium.fetch.Sun.position - body.position).normalized;
                ang = Vector3d.Angle(up, sun);
            }
            Trace("sun angle from zenith " + R(ang, 1));
        }

        internal static Bounds PartBounds(Part p)
        {
            var rs = p.GetComponentsInChildren<Renderer>();
            Bounds b = rs[0].bounds;
            foreach (var r in rs) b.Encapsulate(r.bounds);
            return b;
        }

        static double Total(Vessel v, string res) => v.parts.Sum(p => p.Resources[res]?.amount ?? 0);

        /// <summary>Crew transfer the way the stock transfer dialog does it (CrewTransfer.MoveCrewTo).</summary>
        internal static IEnumerator Transfer(ProtoCrewMember c, Part from, Part to)
        {
            from.RemoveCrewmember(c);
            to.AddCrewmember(c);
            c.seat?.SpawnCrew();
            from.vessel.CrewListSetDirty();
            GameEvents.onCrewTransferred.Fire(new GameEvents.HostedFromToAction<ProtoCrewMember, Part>(c, from, to));
            GameEvents.onVesselCrewWasModified.Fire(from.vessel);
            yield return new WaitForSecondsRealtime(1);
        }

        /// <summary>An anchored landed vessel built from Placed parts, with node links and positions from the prefabs' nodes.</summary>
        internal static ConfigNode Base(string name, List<Placed> list, CelestialBody body, double lat, double lon, double above)
        {
            var nodes = new List<ConfigNode>();
            var pos = new List<Vector3>();
            foreach (Placed pl in list)
            {
                if (pl.crew != null) foreach (var c in pl.crew) c.rosterStatus = ProtoCrewMember.RosterStatus.Assigned;
                ConfigNode n = pl.crew != null ? ProtoVessel.CreatePartNode(pl.part, NewPartId(), pl.crew) : ProtoVessel.CreatePartNode(pl.part, NewPartId());
                Vector3 p = Vector3.zero;
                if (pl.parent >= 0)
                {
                    Part parent = PartLoader.getPartInfoByName(list[pl.parent].part).partPrefab;
                    Part me = PartLoader.getPartInfoByName(pl.part).partPrefab;
                    if (parent.FindAttachNode(pl.parentNode) == null || me.FindAttachNode(pl.myNode) == null)
                        throw new ArgumentException(name + ": missing node " + list[pl.parent].part + "." + pl.parentNode + " or " + pl.part + "." + pl.myNode
                            + " (parent nodes: " + string.Join(" ", parent.attachNodes.Select(a => a.id)) + ")");
                    p = pos[pl.parent] + parent.FindAttachNode(pl.parentNode).position - me.FindAttachNode(pl.myNode).position;
                    n.SetValue("parent", pl.parent);
                    n.SetValue("position", KSPUtil.WriteVector(p));
                    LinkNode(n, pl.myNode, pl.parent);
                    LinkNode(nodes[pl.parent], pl.parentNode, nodes.Count);
                }
                nodes.Add(n); pos.Add(p);
            }
            double alt = body.TerrainAltitude(lat, lon, true) + above;
            ConfigNode v = LandedVessel(name, nodes.ToArray(), body, lat, lon, alt);
            ConfigNode am = v.AddNode("VESSELMODULES").AddNode(nameof(AnchorModule));
            Quaternion q = UprightBodyRelative(body, lat, lon, alt);
            am.AddValue("anchored", "True");
            am.AddValue("lat", S(lat)); am.AddValue("lon", S(lon)); am.AddValue("alt", S(alt));
            am.AddValue("rot", S(q.x) + "," + S(q.y) + "," + S(q.z) + "," + S(q.w));
            return v;
        }

        static void LinkNode(ConfigNode part, string node, int other)
        {
            string[] v = part.GetValues("attN");
            if (!v.Any(s => s.StartsWith(node + ","))) throw new ArgumentException(part.GetValue("name") + " has no node " + node);
            part.RemoveValues("attN");
            foreach (string s in v) part.AddValue("attN", s.StartsWith(node + ",") ? node + ", " + other : s);
        }
    }
}
