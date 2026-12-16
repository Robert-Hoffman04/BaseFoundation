using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BaseFoundation.Anchoring;
using BaseFoundation.Editor;
using KSP.UI.Screens;
using UnityEngine;
using Object = UnityEngine.Object;
using static BaseFoundationDev.EditorTest;

namespace BaseFoundationDev
{
    /// <summary>
    /// The construction rig and the construction office in one run:
    /// rig: folded/mid/deployed shots and the deploy directions, "Design new base here" only once deployed, no Alt+B,
    /// the rig is not in the construction part list, the 200 m limit, a launched base;
    /// office: "Edit this base" on a proxy-rooted base (Exit) and on a building-rooted base: design parts at the real
    /// parts' pose, the seat shortage block and the no-office popup (real input: Go back, undone with Ctrl+Z; later Build anyway), Exit restores the base,
    /// then a real edit (remove the habitat, add a lab): craft ids survive AssembleForLaunch, crew moved, resources kept,
    /// same pose, original removed; save/reload stays anchored;
    /// the folded rig fits a closed Mk3 cargo bay in both orientations.
    /// </summary>
    public class ConstructionTest : DevTest
    {
        const double Lat = 0.02, Lon = -74.80;
        bool done;
        public bool Compat;
        protected override bool Complete => done;
        int deaths;

        const byte VK_CONTROL = 0x11, VK_Z = 0x5A, VK_MENU = 0x12, VK_B = 0x42;

        static Vector2 UiCenter(Component c)
        {
            var rt = c.transform as RectTransform;
            var cam = KSP.UI.UIMasterController.Instance != null ? KSP.UI.UIMasterController.Instance.uiCamera : null;
            if (rt == null) return Vector2.zero;
            Vector3 w = rt.TransformPoint(rt.rect.center);
            return RectTransformUtility.WorldToScreenPoint(cam, w);
        }

        static int diagN;
        static IEnumerator Diag(string what, Vector2 at)
        {
            var locks = string.Join(" ", InputLockManager.lockStack.Select(kv => kv.Key + "=" + kv.Value.ToString("X")));
            string ui = "";
            var es = UnityEngine.EventSystems.EventSystem.current;
            if (es != null)
            {
                var res = new List<UnityEngine.EventSystems.RaycastResult>();
                es.RaycastAll(new UnityEngine.EventSystems.PointerEventData(es) { position = at }, res);
                ui = string.Join(" | ", res.Take(4).Select(r => r.gameObject.name + "@" + r.gameObject.transform.root.name));
            }
            string phys = Physics.Raycast(Cam.ScreenPointToRay(at), out RaycastHit h, 5000f) ? h.collider.name + " L" + h.collider.gameObject.layer + " part " + (h.collider.GetComponentInParent<Part>()?.partInfo.name ?? "-") : "none";
            Trace("DIAG " + what + " at " + at + ": focus " + Application.isFocused + ", locks [" + locks + "], ui [" + ui + "], phys " + phys + ", fsm " + (EditorLogic.fetch != null ? EditorLogic.fetch.EditorConstructionMode.ToString() : "-"));
            yield return Capture("diag" + (diagN++) + "_" + what.Replace(' ', '_'));
        }

        static Camera Cam => FlightCamera.fetch.mainCamera;

        static bool OnScreen(Vector3 s) => s.z > 0 && s.x > 300 && s.x < Screen.width - 150 && s.y > 150 && s.y < Screen.height - 150;

        static IEnumerator Capture(string name)
        {
            ScreenCapture.CaptureScreenshot(KSPUtil.ApplicationRootPath + "basefoundation-" + name + ".png");
            yield return null; yield return null; yield return new WaitForSecondsRealtime(1);
        }

        static IEnumerator CtrlZ()
        {
            MoveMouseUnity(Screen.width * 0.5f, Screen.height * 0.5f);
            yield return new WaitForSecondsRealtime(0.3f);
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
            keybd_event(VK_Z, 0, 0, UIntPtr.Zero);
            yield return null; yield return null;
            keybd_event(VK_Z, 0, 2, UIntPtr.Zero);
            yield return null;
            keybd_event(VK_CONTROL, 0, 2, UIntPtr.Zero);
            yield return new WaitForSecondsRealtime(1.5f);
        }

        /// <summary>Points the editor camera at a world point from a distance (SPHCamera pivot).</summary>
        static IEnumerator Look(Vector3 world, float dist)
        {
            var sph = EditorCamera.Instance != null ? EditorCamera.Instance.GetComponent<SPHCamera>() : null;
            if (sph == null) yield break;
            Vector3 local = EditorHost.Frame.InverseTransformPoint(world);
            var t = typeof(SPHCamera);
            const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            foreach (var n in new[] { "endPos", "offset" })
            {
                var f = t.GetField(n, F);
                if (f != null && f.FieldType == typeof(Vector3)) f.SetValue(sph, new Vector3(local.x, local.y, local.z));
            }
            typeof(SPHCamera).GetField("distance", F)?.SetValue(sph, dist);
            sph.camPitch = 0.6f;
            yield return new WaitForSecondsRealtime(1.0f);
        }

        /// <summary>Real click on a placed part (picks it up), then a real click on the part list (deletes it).</summary>
        IEnumerator RealDelete(Part p, string what)
        {
            var el = EditorLogic.fetch;
            Bounds b = BuildingTest.PartBounds(p);
            Vector3 s = Cam.WorldToScreenPoint(b.center);
            if (!OnScreen(s)) { yield return Look(b.center, Mathf.Max(30f, b.size.magnitude * 1.6f)); s = Cam.WorldToScreenPoint(b.center); }
            for (int k = 0; k < 400; k++)
            {
                Vector3 w = b.center + Vector3.Scale(b.extents * 0.8f, new Vector3((k * 37 % 11) / 5f - 1, (k * 17 % 7) / 3f - 1, (k * 23 % 13) / 6f - 1));
                Vector3 sc = k == 0 ? s : Cam.WorldToScreenPoint(w);
                if (OnScreen(sc) && Physics.Raycast(Cam.ScreenPointToRay(sc), out RaycastHit h, 5000f) && h.collider.GetComponentInParent<Part>() == p) { s = sc; break; }
            }
            Trace(what + ": part on screen at " + s);
            yield return Diag(what, s);
            int before = el.ship.parts.Count;
            yield return OsClick(s.x, s.y);
            yield return new WaitForSecondsRealtime(0.4f);
            Check(EditorLogic.SelectedPart == p, what + ": real click picked up " + p.partInfo.name + " (selected " + (EditorLogic.SelectedPart?.partInfo.name ?? "none") + ")");
            Vector2 list = EditorPartList.Instance != null ? UiCenter(EditorPartList.Instance) : new Vector2(Screen.width * 0.1f, Screen.height * 0.5f);
            yield return OsClick(list.x, list.y);
            yield return new WaitForSecondsRealtime(0.6f);
            Check(EditorLogic.SelectedPart == null && el.ship.parts.Count < before && !el.ship.parts.Contains(p),
                what + ": real click on the part list deleted it (parts " + before + " -> " + el.ship.parts.Count + ")");
        }

        IEnumerator RealLaunchButton()
        {
            var el = EditorLogic.fetch;
            Vector2 c = UiCenter(el.launchBtn);
            Trace("launch button at " + c);
            yield return Diag("launch", c);
            yield return OsClick(c.x, c.y);
            yield return new WaitForSecondsRealtime(1.0f);
        }

        IEnumerator RealExitButton()
        {
            var el = EditorLogic.fetch;
            Vector2 c = UiCenter(el.exitBtn);
            Trace("exit button at " + c);
            yield return Diag("exit", c);
            yield return OsClick(c.x, c.y);
            yield return Until(() => !EditorHost.Hosting, 30, "editor closed after Exit");
            yield return new WaitForSecondsRealtime(2);
        }

        /// <summary>Spawns a part on the cursor and real-clicks it onto the screen point of a world position.</summary>
        IEnumerator RealPlace(string partName, Vector3 world, string what)
        {
            var el = EditorLogic.fetch;
            Vector3 s = Cam.WorldToScreenPoint(world);
            if (!OnScreen(s)) { yield return Look(world, 60f); s = Cam.WorldToScreenPoint(world); }
            el.SpawnPart(PartLoader.getPartInfoByName(partName));
            yield return null; yield return null;
            Part held = EditorLogic.SelectedPart;
            for (int k = 0; k < 12; k++)
            {
                MoveMouseUnity(s.x + 12 * Mathf.Cos(k), s.y + 12 * Mathf.Sin(k) - 6 + k);
                yield return new WaitForSecondsRealtime(0.05f);
            }
            MoveMouseUnity(s.x, s.y);
            yield return new WaitForSecondsRealtime(0.4f);
            yield return OsClick(s.x, s.y);
            yield return new WaitForSecondsRealtime(0.5f);
            Check(held != null && EditorLogic.SelectedPart == null && el.ship.parts.Contains(held),
                what + ": real click placed " + partName + " (parent " + (held?.parent?.partInfo.name ?? "none") + ", mode " + held?.attachMode + ")");
        }

        // Body-fixed positions as lat/lon/alt doubles: a float body-frame Vector3 at Kerbin's radius has a 6 cm ulp.
        static Vector3d Geo(Vector3 w) { var b = FlightGlobals.GetHomeBody(); return new Vector3d(b.GetLatitude(w), b.GetLongitude(w), b.GetAltitude(w)); }
        static Vector3 World(Vector3d g) => FlightGlobals.GetHomeBody().GetWorldSurfacePosition(g.x, g.y, g.z);
        static float Off(Vector3d g, Part p) => Vector3.Distance(World(g), p.transform.position);

        static Part Find(Vessel v, string n) => v?.parts.FirstOrDefault(p => p.partInfo.name == n);

        static string CrewOf(Part p) => p == null ? "-" : string.Join(",", p.protoModuleCrew.Select(c => c.name.Split(' ')[0] + "#" + c.seatIdx));

        protected override IEnumerator Run()
        {
            yield return NewGame();
            GameEvents.onPartDie.Add(p => { deaths++; Trace("PART DIED " + p.partInfo.name); });
            var bf = AssemblyLoader.loadedAssemblies.First(a => a.assembly.GetName().Name == "BaseFoundation").assembly;

            // ---- 1. parts
            AvailablePart rigAp = PartLoader.getPartInfoByName("BF.ConstructionRig"), offAp = PartLoader.getPartInfoByName("BF.ConstructionOffice");
            Check(rigAp != null && offAp != null, "rig and office parts loaded");
            if (rigAp == null || offAp == null) yield break;
            Check(rigAp.partPrefab.FindModuleImplementing<ModuleAnimateGeneric>()?.animationName == "BF_RigDeploy"
                && rigAp.partPrefab.FindModelComponent<Animation>()?.GetClip("BF_RigDeploy") != null, "rig has the BF_RigDeploy clip and ModuleAnimateGeneric");
            Check(offAp.partPrefab.CrewCapacity == 4 && offAp.partPrefab.FindAttachNode("doorE") != null && offAp.partPrefab.FindAttachNode("bottom") != null, "office: 4 seats, bottom and door nodes");
            Check(bf.GetType("BaseFoundation.Editor.BaseEditorHotkey") == null, "Alt+B hotkey addon is gone");
            var isRig = bf.GetType("BaseFoundation.Parts.ModuleBaseConstructionRig").GetMethod("IsRig", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Check((bool)isRig.Invoke(null, new object[] { rigAp }) && !(bool)isRig.Invoke(null, new object[] { offAp }), "IsRig: rig yes, office no");

            // ---- 2. the world: the rig rover, and an office base 157 m south (building root)
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            KerbalRoster roster = HighLogic.CurrentGame.CrewRoster;
            var crew = roster.Crew.Where(c => c.rosterStatus == ProtoCrewMember.RosterStatus.Available).Take(10).ToList();
            while (crew.Count < 10) crew.Add(roster.GetNewKerbal(ProtoCrewMember.KerbalType.Crew));
            ProtoCrewMember[] offCrew = crew.Take(4).ToArray(), corCrew = crew.Skip(4).Take(4).ToArray(), habCrew = crew.Skip(8).Take(2).ToArray();
            double ground = kerbin.TerrainAltitude(Lat, Lon, true);
            ConfigNode rigNode = LandedVessel("BF rig rover", Stack("probeCoreOcto", "BF_ConstructionRig"), kerbin, Lat, Lon, ground + 2.2);
            var office = new List<BuildingTest.Placed> {
                new BuildingTest.Placed { part = "BF.Platform.80m", parent = -1 },
                new BuildingTest.Placed { part = "BF.ConstructionOffice", parent = 0, parentNode = "cell01", myNode = "bottom", crew = offCrew },
                new BuildingTest.Placed { part = "BF.Corridor.20m", parent = 1, parentNode = "doorE", myNode = "endW", crew = corCrew },
                new BuildingTest.Placed { part = "BF.Habitat", parent = 0, parentNode = "cell03", myNode = "bottom", crew = habCrew },
                new BuildingTest.Placed { part = "BF.Silo", parent = 0, parentNode = "cell04", myNode = "bottom" },
            };
            ConfigNode offNode = BuildingTest.Base("BF office base", office, kerbin, Lat - 0.0015, Lon, 4);
            yield return Fly(new List<ConfigNode> { rigNode, offNode }, 0);
            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
            Vessel rover = FlightGlobals.ActiveVessel;
            Part rig = Find(rover, "BF.ConstructionRig");
            Check(rig != null, "rig rover flying");
            if (rig == null) yield break;
            BuildingTest.SetNoon(kerbin, Lat, Lon);
            yield return Until(() => rover.Landed, 30, "rover landed");
            yield return new WaitForSecondsRealtime(2);
            var anim = rig.FindModuleImplementing<ModuleAnimateGeneric>();
            var rigMod = rig.Modules.Cast<PartModule>().First(m => m.moduleName == "ModuleBaseConstructionRig");
            BaseEvent designEv = rigMod.Events["DesignNewBase"];

            // ---- 3. folded: no design, no Alt+B
            Check(anim.animTime < 0.01f, "rig starts folded (animTime " + R(anim.animTime, 3) + ")");
            Check(!designEv.active, "folded: 'Design new base here' hidden");
            designEv.Invoke();
            yield return new WaitForSecondsRealtime(1);
            Check(!EditorHost.Hosting, "folded: 'Design new base here' refused");
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero); yield return null;
            yield return OsKeyTap(VK_B);
            keybd_event(VK_MENU, 0, 2, UIntPtr.Zero);
            yield return new WaitForSecondsRealtime(2);
            Check(!EditorHost.Hosting, "real Alt+B opens nothing");

            Transform T(string n) => rig.FindModelTransform(n);
            Vector3 up = rig.transform.up, c0 = rig.transform.position;
            Func<Vector3, Vector3> flat = v => Vector3.ProjectOnPlane(v, up);
            Func<int, Vector3> foot = i => T("Leg" + i + "Ext").TransformPoint(new Vector3(0, -1.05f, 0));
            var foot0 = Enumerable.Range(0, 4).Select(foot).ToArray();
            float mastTip0 = Vector3.Dot(T("MastPivot").TransformPoint(new Vector3(-1.6f, 0, 0)) - c0, up);
            float boomTip0 = Vector3.Dot(T("BoomPivot").TransformPoint(new Vector3(1.55f, 0, 0)) - c0, up);
            Check(Vector3.Dot(T("HookPivot").up, up) > 0.98f, "folded: hook vertical");

            FlightCamera.fetch.SetTargetPart(rig);
            yield return Shot("rig_folded", rover, 0.25f, 0.9f, 9f);
            yield return Shot("rig_folded_side", rover, 0.15f, 0.9f + Mathf.PI / 2, 9f);
            // ---- 4. deploy (stock ModuleAnimateGeneric), mid-deploy shot
            GameEvents.onHideUI.Fire();
            FlightCamera.fetch.SetDistance(12f); FlightCamera.fetch.camPitch = 0.25f; FlightCamera.fetch.camHdg = 0.9f;
            yield return new WaitForSecondsRealtime(1);
            anim.Toggle();
            float t0 = Time.realtimeSinceStartup;
            yield return Until(() => anim.animTime > 0.45f, 15, "mid deploy");
            bool hookMid = Vector3.Dot(T("HookPivot").up, up) > 0.98f;
            yield return Capture("rig_middeploy");
            GameEvents.onShowUI.Fire();
            Trace("mid-deploy shot at animTime " + R(anim.animTime, 2));
            Check(hookMid, "mid-deploy: hook vertical");
            yield return Until(() => anim.animTime >= 0.999f && !anim.IsMoving(), 20, "deployed");
            Trace("deploy took " + R(Time.realtimeSinceStartup - t0, 1) + " s");
            yield return new WaitForSecondsRealtime(1);
            up = rig.transform.up; c0 = rig.transform.position;
            for (int i = 0; i < 4; i++)
            {
                Vector3 hinge = T("Leg" + i).position, f = foot(i);
                float outward = Vector3.Dot(flat(f - hinge), flat(hinge - c0).normalized);
                float grew = flat(f - c0).magnitude - flat(foot0[i] - c0).magnitude;
                Check(outward > 0.4f && grew > 0.4f && Vector3.Dot(f - hinge, up) < -0.5f, "leg " + i + " swings outward (" + R(outward, 2) + " m out of the hinge, foot " + R(grew, 2) + " m farther out, below the hinge)");
            }
            float mastTip = Vector3.Dot(T("MastPivot").TransformPoint(new Vector3(-1.6f, 0, 0)) - c0, up);
            float mastUp = Vector3.Dot(T("MastPivot").TransformDirection(Vector3.left), up);
            Check(mastUp > 0.95f && mastTip - mastTip0 > 1.3f, "mast stands up (axis . up " + R(mastUp, 3) + ", tip rose " + R(mastTip - mastTip0, 2) + " m)");
            float boomTip = Vector3.Dot(T("BoomPivot").TransformPoint(new Vector3(1.55f, 0, 0)) - c0, up);
            Check(boomTip - boomTip0 > 1.0f, "boom lifts (tip rose " + R(boomTip - boomTip0, 2) + " m)");
            Check(Vector3.Dot(T("HookPivot").up, up) > 0.98f, "deployed: hook vertical (" + R(Vector3.Dot(T("HookPivot").up, up), 3) + ")");
            float dish = Vector3.Dot(T("MastPivot").TransformDirection(Vector3.up), up);
            Check(Mathf.Abs(dish) < 0.1f, "dish faces sideways (normal . up " + R(dish, 3) + ")");
            yield return Shot("rig_deployed", rover, 0.25f, 0.9f, 12f);
            yield return Shot("rig_deployed_side", rover, 0.15f, 0.9f + Mathf.PI / 2, 12f);
            yield return Shot("rig_deployed_back", rover, 0.3f, 0.9f + Mathf.PI, 12f);

            // ---- 5. "Design new base here": filter, 200 m limit, a launched base (proxy root, with an office)
            yield return Until(() => designEv.active, 5, "design event active");
            Check(designEv.active, "deployed: 'Design new base here' shown");
            designEv.Invoke();
            yield return Until(() => EditorHost.Ready, 60, "rig editor ready");
            yield return new WaitForSecondsRealtime(1.5f);
            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
            var el = EditorLogic.fetch;
            var filters = EditorPartList.Instance.ExcludeFilters;
            bool Allowed(AvailablePart ap) => filters.GetFilteredList(new List<AvailablePart> { ap }).Count == 1;
            Check(!Allowed(rigAp) && Allowed(offAp) && Allowed(PartLoader.getPartInfoByName("BF.Habitat")), "part list: rig excluded, office and habitat listed");
            Vector3 fp = EditorHost.Frame.position;
            Check(Vector3.Distance(fp, rig.transform.position) < 3f, "editor frame at the rig (" + R(Vector3.Distance(fp, rig.transform.position), 2) + " m)");
            Vector3 target = fp + EditorHost.Frame.forward * 40f;
            yield return RealPlace("BF.Platform.20m", target, "rig editor");
            Part plat = el.ship.parts.LastOrDefault(p => p.partInfo.name == "BF.Platform.20m");
            // no office yet: real Launch shows the warning; real "Go back" keeps the editor
            {
                int vc = FlightGlobals.Vessels.Count, pc = el.ship.parts.Count;
                yield return RealLaunchButton();
                yield return Until(() => NoOfficePopup() != null, 5, "no-office popup (new base)");
                Check(NoOfficePopup() != null && EditorHost.Hosting && FlightGlobals.Vessels.Count == vc, "new base without an office: real Launch shows 'No Construction Office', nothing spawned");
                yield return Capture("popup_new_base");
                yield return RealPopupClick("Go back");
                Check(NoOfficePopup() == null && EditorHost.Hosting && EditorLogic.fetch == el && el.ship.parts.Count == pc && FlightGlobals.Vessels.Count == vc,
                    "real 'Go back': popup closed, editor still open, design unchanged (" + el.ship.parts.Count + " parts)");
            }
            if (plat != null)
            {
                Vector3 top = plat.transform.TransformPoint(plat.FindAttachNode("top").position);
                yield return RealPlace("BF.ConstructionOffice", top, "rig editor");
                Part off = el.ship.parts.LastOrDefault(p => p.partInfo.name == "BF.ConstructionOffice");
                Check(off != null && off.parent == plat && off.attachMode == AttachModes.STACK, "office snapped onto the platform's top node (parent " + off?.parent?.partInfo.name + ")");
            }
            // a part 250 m out: Launch refused
            int nBefore = el.ship.parts.Count;
            yield return RealPlace("BF.Platform.20m", fp - EditorHost.Frame.forward * 35f, "second platform");
            Part far = el.ship.parts.Count > nBefore ? el.ship.parts.Last(p => p.partInfo.name == "BF.Platform.20m") : null;
            if (EditorLogic.SelectedPart != null) { EditorLogic.fetch.DestroySelectedPart(); yield return null; }
            if (far != null) far.transform.position = fp + EditorHost.Frame.right * 250f;
            int vesselsBefore = FlightGlobals.Vessels.Count;
            yield return RealLaunchButton();
            yield return new WaitForSecondsRealtime(1);
            Check(EditorHost.Hosting && !FlightGlobals.Vessels.Any(x => x.vesselName == "BF rig base"), "real Launch refused with a part 250 m from the rig");
            Check(NoOfficePopup() == null, "with an office: no 'No Construction Office' popup");
            el.ship.shipName = "BF rig base";
            if (far != null) far.transform.position = fp + EditorHost.Frame.right * 150f;
            if (EditorHost.Hosting)
            {
                yield return RealLaunchButton();
                Check(NoOfficePopup() == null, "launch with an office: no popup");
                yield return Until(() => !EditorHost.Hosting, 30, "editor closed after launch");
                yield return new WaitForSecondsRealtime(3);
            }
            Vessel rigBase = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == "BF rig base");
            Check(rigBase != null && Anchor.IsAnchored(rigBase) && rigBase.parts.Count == 4, "launch at 150 m: anchored base with proxy + 3 parts (" + rigBase?.parts.Count + ")");
            if (rigBase != null)
            {
                double d = rigBase.parts.Max(p => Vector3.ProjectOnPlane(p.transform.position - rig.transform.position, up).magnitude);
                Check(d < 201, "rig base within 200 m (farthest " + R(d, 1) + " m)");
            }

            // ---- 6. Edit the rig base (proxy root): design at the real pose, Exit restores it
            if (rigBase != null && Find(rigBase, "BF.ConstructionOffice") != null)
            {
                yield return EditAndCheckPose(rigBase, "rig base");
                if (EditorHost.Hosting)
                {
                    yield return RealExitButton();
                    Check(BaseEdit.Current == null && rigBase != null && rigBase.parts.Count == 4 && rigBase.parts.Where(p => p != rigBase.rootPart).All(p => p.GetComponentsInChildren<Renderer>().Any(r => r.enabled)),
                        "rig base: Exit shows the base again, unchanged");
                }
            }

            // ---- 6b. a new base without an office: real Launch, real "Build anyway" spawns it anchored
            if (FlightGlobals.ActiveVessel != rover)
            {
                FlightGlobals.ForceSetActiveVessel(rover);
                yield return Until(() => FlightGlobals.ActiveVessel == rover && !rover.packed, 30, "rover active again");
                yield return new WaitForSecondsRealtime(2);
            }
            yield return Until(() => designEv.active, 5, "design event active (2nd)");
            designEv.Invoke();
            yield return Until(() => EditorHost.Ready, 60, "rig editor ready (2nd)");
            yield return new WaitForSecondsRealtime(1.5f);
            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null && d != NoOfficePopup()) d.Dismiss();
            if (Check(EditorHost.Ready, "rig editor reopened for an office-less base"))
            {
                el = EditorLogic.fetch;
                fp = EditorHost.Frame.position;
                yield return RealPlace("BF.Platform.20m", fp - EditorHost.Frame.forward * 40f, "bare base");
                el.ship.shipName = "BF bare base";
                yield return RealLaunchButton();
                yield return Until(() => NoOfficePopup() != null, 5, "no-office popup (bare base)");
                Check(NoOfficePopup() != null && EditorHost.Hosting, "bare base: real Launch shows the popup");
                yield return RealPopupClick("Build anyway");
                yield return Until(() => !EditorHost.Hosting, 30, "editor closed after Build anyway");
                yield return new WaitForSecondsRealtime(3);
                Vessel bare = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == "BF bare base");
                Check(bare != null && Anchor.IsAnchored(bare) && bare.parts.Count == 2 && Find(bare, "BF.ConstructionOffice") == null,
                    "real 'Build anyway': anchored base without an office spawned (" + bare?.parts.Count + " parts)");
            }

            // ---- 7. the office base (building root)
            Vessel ob = FlightGlobals.Vessels.FirstOrDefault(v => v.vesselName == "BF office base");
            if (!Check(ob != null, "office base exists")) yield break;
            FlightGlobals.ForceSetActiveVessel(ob);
            yield return Until(() => FlightGlobals.ActiveVessel == ob && !ob.packed, 30, "office base active");
            yield return new WaitForSecondsRealtime(2);
            Check(Anchor.IsAnchored(ob) && ob.parts.Count == office.Count, "office base anchored with " + ob.parts.Count + " parts");
            Part obOffice = Find(ob, "BF.ConstructionOffice"), obSilo = Find(ob, "BF.Silo"), obHab = Find(ob, "BF.Habitat"), obCor = Find(ob, "BF.Corridor.20m");
            obSilo.Resources["LiquidFuel"].amount = 1234.5;
            obOffice.Resources["ElectricCharge"].amount = 321;
            var editEv = obOffice.Modules.Cast<PartModule>().First(m => m.moduleName == "ModuleBaseConstructionOffice").Events["EditThisBase"];
            yield return null;
            Check(editEv.active, "office: 'Edit this base' shown on the active anchored base");
            Trace("crew before: office " + CrewOf(obOffice) + " corridor " + CrewOf(obCor) + " habitat " + CrewOf(obHab));
            OfficeDiag(ob, "office base loaded");
            var statusAtLoad = crew.ToDictionary(c => c.name, c => c.rosterStatus);
            Trace("roster at load: " + string.Join(", ", crew.Select(c => c.name.Split(' ')[0] + " " + c.rosterStatus)));
            yield return new WaitForSecondsRealtime(3);
            OfficeDiag(ob, "office base +3 s");
            var officeSeats = obOffice.protoModuleCrew.ToDictionary(c => c.name, c => c.seatIdx);
            var keptPos = new Dictionary<string, Vector3d> {
                { "BF.ConstructionOffice", Geo(obOffice.transform.position) },
                { "BF.Silo", Geo(obSilo.transform.position) },
                { "BF.Corridor.20m", Geo(obCor.transform.position) },
                { "BF.Platform.80m", Geo(Find(ob, "BF.Platform.80m").transform.position) } };
            Vector3 cellPos = Find(ob, "BF.Platform.80m").transform.TransformPoint(Find(ob, "BF.Platform.80m").FindAttachNode("cell05").position);
            Vector3d cell05Body = Geo(cellPos);
            FlightCamera.fetch.SetTargetPart(obOffice);
            yield return null;
            Bounds ob0 = BuildingTest.PartBounds(obOffice);
            for (int k = 0; k < 4; k++) yield return Shot("office_" + k, ob, 0.3f, 0.9f + k * Mathf.PI / 2, Mathf.Clamp(ob0.size.magnitude * 1.2f, 25f, 80f));
            FlightCamera.fetch.SetTargetPart(Find(ob, "BF.Platform.80m"));
            yield return null;
            yield return Shot("edit_before", ob, 0.55f, 0.7f, 150f);

            // 7a. enter, poses, shortage block, office block, Exit
            yield return EditAndCheckPose(ob, "office base");
            if (EditorHost.Hosting)
            {
                el = EditorLogic.fetch;
                var st = BaseEdit.Current;
                Part edHab = el.ship.parts.FirstOrDefault(p => p.partInfo.name == "BF.Habitat");
                yield return RealDelete(edHab, "seat shortage");
                vesselsBefore = FlightGlobals.Vessels.Count;
                yield return RealLaunchButton();
                Check(EditorHost.Hosting && BaseEdit.Current == st && FlightGlobals.Vessels.Count(x => x.vesselName == "BF office base") == 1 && ob.parts.Count == office.Count,
                    "launch refused: 10 kerbals, 8 seats without the habitat");
                int n0 = el.ship.parts.Count;
                yield return CtrlZ();
                el = EditorLogic.fetch;
                Check(el.ship.parts.Count == n0 + 1 && el.ship.parts.Any(p => p.partInfo.name == "BF.Habitat"), "real Ctrl+Z put the habitat back (" + n0 + " -> " + el.ship.parts.Count + ")");
                Part edOff = el.ship.parts.FirstOrDefault(p => p.partInfo.name == "BF.ConstructionOffice");
                yield return RealDelete(edOff, "office removal");
                yield return RealLaunchButton();
                yield return Until(() => NoOfficePopup() != null, 5, "no-office popup (edit)");
                Check(NoOfficePopup() != null && EditorHost.Hosting && BaseEdit.Current == st, "edit without the office: real Launch shows 'No Construction Office'");
                yield return Capture("popup_edit");
                yield return RealPopupClick("Go back");
                Check(NoOfficePopup() == null && EditorHost.Hosting && BaseEdit.Current == st && FlightGlobals.Vessels.Count(x => x.vesselName == "BF office base") == 1 && ob.parts.Count == office.Count,
                    "real 'Go back': editor stays open, base unchanged");
                yield return CtrlZ();
                el = EditorLogic.fetch;
                Check(el.ship.parts.Count(p => p.partInfo.name != "strutOcto") == office.Count, "real Ctrl+Z put the office (and its corridor) back (" + el.ship.parts.Count + " parts)");
                yield return RealExitButton();
                yield return new WaitForSecondsRealtime(1);
                Check(BaseEdit.Current == null && ob != null && ob.loaded && ob.parts.Count == office.Count && Anchor.IsAnchored(ob) && FlightGlobals.Vessels.Count(x => x.vesselName == "BF office base") == 1,
                    "Exit (cancel): the original base is kept");
                Check(ob.parts.All(p => p.GetComponentsInChildren<Renderer>().Any(r => r.enabled)), "Exit: every part of the base visible again");
                Check(ob.GetCrewCount() == 10 && CrewOf(obOffice) == string.Join(",", offCrew.Select(c => c.name.Split(' ')[0] + "#" + officeSeats[c.name])), "Exit: crew unchanged (" + ob.GetCrewCount() + ")");
            }

            // 7b. the real edit: remove the habitat, add a lab on cell05
            Vessel nv = null;
            yield return EditAndCheckPose(ob, "office base (2nd)");
            if (EditorHost.Hosting)
            {
                el = EditorLogic.fetch;
                yield return Capture("edit_in_editor");
                yield return RealDelete(el.ship.parts.First(p => p.partInfo.name == "BF.Habitat"), "edit");
                Vector3 cell = World(cell05Body);
                yield return RealPlace("BF.ResearchLab", cell, "edit");
                Part lab = el.ship.parts.LastOrDefault(p => p.partInfo.name == "BF.ResearchLab");
                Part deck = el.ship.parts.First(p => p.partInfo.name == "BF.Platform.80m");
                Check(lab != null && Vector3.Dot(lab.transform.up, deck.transform.up) > 0.999f && Vector3.Dot(BuildingTest.PartBounds(lab).center - cell, deck.transform.up) > 3f, "lab stands upright on top of the deck (up . deck up " + (lab != null ? R(Vector3.Dot(lab.transform.up, deck.transform.up), 4) : "-") + ")");
                Check(lab != null && lab.parent != null && lab.parent.partInfo.name == "BF.Platform.80m"
                    && Vector3.Distance(lab.transform.position, cell) < 0.15f, "lab placed on the deck at cell05 (" + lab?.attachMode + ", " + (lab != null ? R(Vector3.Distance(lab.transform.position, cell), 3) : "-") + " m)");
                yield return Capture("edit_in_editor_after");
                vesselsBefore = FlightGlobals.Vessels.Count;
                Vessel old = ob;
                yield return RealLaunchButton();
                yield return Until(() => !EditorHost.Hosting, 30, "editor closed after the edit launch");
                yield return Until(() => BaseEdit.Current == null, 30, "edit finished");
                yield return new WaitForSecondsRealtime(3);
                nv = FlightGlobals.Vessels.FirstOrDefault(v => v != old && v.vesselName == "BF office base");
                Check(nv != null && FlightGlobals.ActiveVessel == nv, "edited base spawned and active");
                Check(old == null || !FlightGlobals.Vessels.Contains(old), "original base removed");
            }
            if (nv != null)
            {
                yield return Until(() => !nv.packed, 30, "edited base unpacked");
                OfficeDiag(nv, "edited base spawned");
                yield return new WaitForSecondsRealtime(2);
                OfficeDiag(nv, "edited base +2 s");
                var real = nv.parts.Where(p => !BaseEdit_IsProxy(p)).ToList();
                Check(Anchor.IsAnchored(nv) && real.Count == office.Count, "edited base anchored, " + real.Count + " parts (platform, office, corridor, silo, lab)");
                Check(Find(nv, "BF.Habitat") == null && Find(nv, "BF.ResearchLab") != null, "habitat gone, lab added");
                // risk 1: the session craft ids survive AssembleForLaunch
                var keptIds = real.Where(p => p.partInfo.name != "BF.ResearchLab").Select(p => p.craftID).ToList();
                Check(keptIds.All(id => id >= BaseEdit.FirstId && id < BaseEdit.FirstId + 100), "kept parts keep their session craft ids (" + string.Join(",", keptIds.Select(i => (i - BaseEdit.FirstId).ToString())) + ")");
                foreach (var kv in keptPos)
                {
                    Part p = Find(nv, kv.Key);
                    float d = p != null ? Off(kv.Value, p) : 999;
                    Check(d < 0.05f, kv.Key + " at its old place (" + R(d, 4) + " m)");
                }
                Part nOff = Find(nv, "BF.ConstructionOffice"), nCor = Find(nv, "BF.Corridor.20m"), nLab = Find(nv, "BF.ResearchLab"), nSilo = Find(nv, "BF.Silo");
                Trace("crew after: office " + CrewOf(nOff) + " corridor " + CrewOf(nCor) + " lab " + CrewOf(nLab));
                Check(nOff.protoModuleCrew.Count == 4 && nOff.protoModuleCrew.All(c => offCrew.Contains(c) && (officeSeats[c.name] < 0 || officeSeats[c.name] == c.seatIdx)), "office crew kept (same seats where they had one)");
                Trace("roster: " + string.Join(", ", crew.Select(c => c.name.Split(' ')[0] + " " + c.rosterStatus + " " + c.type)));
                Check(nCor.protoModuleCrew.Count == 4 && corCrew.All(c => nCor.protoModuleCrew.Contains(c)), "corridor crew kept");
                Check(nLab.protoModuleCrew.Count == 2 && habCrew.All(c => nLab.protoModuleCrew.Contains(c)), "the habitat's 2 kerbals moved to the new lab");
                Check(nv.GetCrewCount() == 10 && crew.All(c => c.rosterStatus == statusAtLoad[c.name]), "all 10 kerbals aboard, roster status as before the edit (" + nv.GetCrewCount() + ")");
                Check(Math.Abs(nSilo.Resources["LiquidFuel"].amount - 1234.5) < 0.01 && Math.Abs(nOff.Resources["ElectricCharge"].amount - 321) < 0.5,
                    "resources kept (silo LF " + R(nSilo.Resources["LiquidFuel"].amount, 2) + ", office EC " + R(nOff.Resources["ElectricCharge"].amount, 1) + ")");
                FlightCamera.fetch.SetTargetPart(Find(nv, "BF.Platform.80m"));
                yield return null;
                yield return Shot("edit_after", nv, 0.55f, 0.7f, 150f);
                // stable for 5 s
                var pose = real.ToDictionary(p => p, p => Geo(p.transform.position));
                yield return new WaitForSecondsRealtime(5);
                double worst = pose.Max(kv => Off(kv.Value, kv.Key));
                Check(worst < 0.05, "edited base still over 5 s (worst " + R(worst, 4) + " m)");

                // ---- 8. save / reload
                var posByFlight = real.ToDictionary(p => p.flightID, p => Geo(p.transform.position));
                Guid id = nv.id;
                GamePersistence.SaveGame(HighLogic.CurrentGame.Updated(), "persistent", Save, SaveMode.OVERWRITE);
                yield return LoadAndFly(id);
                kerbin = FlightGlobals.GetHomeBody();
                Vessel rv = FlightGlobals.ActiveVessel;
                OfficeDiag(rv, "reloaded");
                yield return new WaitForSecondsRealtime(3);
                OfficeDiag(rv, "reloaded +3 s");
                Check(rv != null && rv.id == id && Anchor.IsAnchored(rv), "reloaded: edited base anchored");
                double w2 = rv.parts.Where(p => posByFlight.ContainsKey(p.flightID)).Max(p => Off(posByFlight[p.flightID], p));
                foreach (var p in rv.parts.Where(q => posByFlight.ContainsKey(q.flightID))) { float dd = Off(posByFlight[p.flightID], p); if (dd > 0.01f) Trace("moved on reload: " + p.partInfo.name + " " + R(dd, 4) + " m"); }
                Check(rv.parts.Count(p => posByFlight.ContainsKey(p.flightID)) == posByFlight.Count && w2 < 0.05, "reloaded: every part at its place (worst " + R(w2, 4) + " m)");
                Check(rv.GetCrewCount() == 10 && Math.Abs(Find(rv, "BF.Silo").Resources["LiquidFuel"].amount - 1234.5) < 0.01, "reloaded: crew 10, silo LF kept");
                Check(Find(rv, "BF.ConstructionOffice").Modules.Cast<PartModule>().First(m => m.moduleName == "ModuleBaseConstructionOffice").Events["EditThisBase"].active, "reloaded: 'Edit this base' available again");

                // ---- 8b. remove the office (and its corridor), add a habitat, real Launch + real "Build anyway"
                var offNames = offCrew.Concat(corCrew).Select(c => c.name).ToList();
                yield return EditAndCheckPose(rv, "reloaded base");
                if (EditorHost.Hosting)
                {
                    el = EditorLogic.fetch;
                    yield return RealDelete(el.ship.parts.First(p => p.partInfo.name == "BF.ConstructionOffice"), "office removal (build anyway)");
                    Part deck = el.ship.parts.First(p => p.partInfo.name == "BF.Platform.80m");
                    yield return RealPlace("BF.Habitat", deck.transform.TransformPoint(deck.FindAttachNode("cell03").position), "habitat for the office crew");
                    Vessel old = rv;
                    yield return RealLaunchButton();
                    yield return Until(() => NoOfficePopup() != null, 5, "no-office popup (build anyway)");
                    Check(NoOfficePopup() != null && EditorHost.Hosting, "edit without the office: popup shown again");
                    yield return RealPopupClick("Build anyway");
                    yield return Until(() => !EditorHost.Hosting && BaseEdit.Current == null, 30, "edit launched after Build anyway");
                    yield return new WaitForSecondsRealtime(3);
                    Vessel bv = FlightGlobals.Vessels.FirstOrDefault(v => v != old && v.vesselName == "BF office base");
                    Check(bv != null && Anchor.IsAnchored(bv) && (old == null || !FlightGlobals.Vessels.Contains(old)), "real 'Build anyway': edited base launched anchored, original removed");
                    if (bv != null)
                    {
                        yield return Until(() => !bv.packed, 30, "office-less base unpacked");
                        Part bh = Find(bv, "BF.Habitat");
                        Trace("crew after build anyway: habitat " + CrewOf(bh) + " lab " + CrewOf(Find(bv, "BF.ResearchLab")));
                        Check(Find(bv, "BF.ConstructionOffice") == null && Find(bv, "BF.Corridor.20m") == null && bh != null && Find(bv, "BF.ResearchLab") != null, "office and corridor gone, habitat and lab there");
                        Check(bv.GetCrewCount() == 10 && bv.parts.Sum(p => p.protoModuleCrew.Count(c => offNames.Contains(c.name))) == 8, "crew moved: all 10 aboard, the 8 office/corridor kerbals in free seats (" + bv.GetCrewCount() + ")");
                    }
                }
            }

            // ---- 9. the folded rig in a closed Mk3 cargo bay, both orientations (orbit, lit side)
            if (Compat) yield return StockVab();
            else yield return CargoBay();
            Check(deaths == 0, "no part destroyed (" + deaths + ")");
            done = true;
        }

        /// <summary>"compat": with KSPShipyard installed, after the base editors the stock VAB (KSPShipyard's immersive editor)
        /// opens, loads a stock craft and launches it, with no exception from either mod.</summary>
        IEnumerator StockVab()
        {
            var shipyard = AssemblyLoader.loadedAssemblies.FirstOrDefault(a => a.assembly.GetName().Name == "KSPShipyard")?.assembly;
            Check(shipyard != null, "KSPShipyard loaded");
            var imm = shipyard?.GetType("KSPShipyard.ImmersiveEditor");
            Func<string, bool> flag = n => imm != null && (imm.GetProperty(n, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) as bool? ?? false);
            int ex = 0;
            Application.LogCallback count = (c, st, t) => { if (t == LogType.Exception) ex++; };
            Application.logMessageReceived += count;
            try
            {
                foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
                HighLogic.LoadScene(GameScenes.SPACECENTER);
                yield return Until(() => HighLogic.LoadedScene == GameScenes.SPACECENTER, 120, "space center");
                yield return new WaitForSecondsRealtime(4);
                EditorDriver.StartEditor(EditorFacility.VAB);
                yield return Until(() => HighLogic.LoadedScene == GameScenes.EDITOR && EditorLogic.fetch != null, 120, "VAB");
                float t0 = Time.realtimeSinceStartup;
                while (Time.realtimeSinceStartup - t0 < 45 && (!flag("Active") || flag("HoldingLoadingScreen"))) yield return new WaitForSecondsRealtime(0.5f);
                Check(flag("Active"), "VAB: KSPShipyard immersive editor active");
                Check(!EditorHost.Hosting && BaseEdit.Current == null, "VAB: BaseFoundation's base editor not involved");
                yield return new WaitForSecondsRealtime(3);
                EditorLogic.LoadShipFromFile(System.IO.Path.Combine(KSPUtil.ApplicationRootPath, "Ships/VAB/Kerbal X.craft"));
                yield return new WaitForSecondsRealtime(3);
                Check(EditorLogic.fetch.ship.parts.Count > 10, "VAB: Kerbal X loaded (" + EditorLogic.fetch.ship.parts.Count + " parts)");
                yield return Capture("vab");
                EditorLogic.fetch.launchVessel();
                // The base tests put every kerbal aboard a base, so Kerbal X launches uncrewed and stock's pre-flight check
                // (NoControlSources) asks first: answer it with a real click on its launch button.
                yield return new WaitForSecondsRealtime(2);
                if (!HighLogic.LoadedSceneIsFlight)
                    foreach (var d in Object.FindObjectsOfType<PopupDialog>())
                    {
                        var opts = d?.dialogToDisplay?.Options?.OfType<DialogGUIButton>().Select(o => o.OptionText).ToArray() ?? new string[0];
                        Trace("VAB popup '" + d?.dialogToDisplay?.name + "': [" + string.Join(", ", opts) + "]");
                        var label = opts.FirstOrDefault(o => o != null && o.IndexOf("launch", StringComparison.OrdinalIgnoreCase) >= 0);
                        Vector2? at = label != null ? EditorTest.PopupButtonAt(d, label) : null;
                        if (at != null) { yield return EditorTest.OsClick(at.Value.x, at.Value.y); break; }
                    }
                yield return Until(() => HighLogic.LoadedSceneIsFlight && FlightGlobals.ready && FlightGlobals.ActiveVessel != null && !FlightGlobals.ActiveVessel.packed, 120, "launch from the VAB");
                yield return new WaitForSecondsRealtime(3);
                var v = FlightGlobals.ActiveVessel;
                Check(v.vesselName.StartsWith("Kerbal X") && v.situation == Vessel.Situations.PRELAUNCH, "launched Kerbal X onto the pad (" + v.vesselName + ", " + v.situation + ")");
                yield return Shot("vab_launched", v, 0.2f, 0.9f, 40f);
            }
            finally { Application.logMessageReceived -= count; }
            Check(ex == 0, "VAB and launch: no exception (" + ex + ")");
        }

        static void OfficeDiag(Vessel v, string what)
        {
            Part pl = Find(v, "BF.Platform.80m"), of = Find(v, "BF.ConstructionOffice"), cr = Find(v, "BF.Corridor.20m");
            if (pl == null || of == null) return;
            Vector3 node = pl.FindAttachNode("cell01").position;
            Vector3 lo = pl.transform.InverseTransformPoint(of.transform.position);
            var am = Anchor.ModuleOf(v);
            if (am != null)
            {
                var b = v.mainBody;
                Vector3 exp = b.GetWorldSurfacePosition(am.Latitude, am.Longitude, am.Altitude);
                Quaternion er = b.bodyTransform.rotation * am.BodyRelativeRotation;
                Trace("ANCHOR " + what + ": lat " + am.Latitude.ToString("R") + " lon " + am.Longitude.ToString("R") + " alt " + am.Altitude.ToString("R") + " rot " + am.BodyRelativeRotation.ToString("F6")
                    + "; root " + v.rootPart.partInfo.name + " off anchor " + R(Vector3.Distance(exp, v.rootPart.transform.position), 4) + " m, " + R(Quaternion.Angle(er, v.rootPart.transform.rotation), 4) + " deg");
            }
            Trace("OFFICE " + what + ": office in platform frame " + lo.ToString("F4") + " (cell01 " + node.ToString("F4") + "), rot off " + R(Quaternion.Angle(of.transform.rotation, pl.transform.rotation), 3)
                + " deg, corridor " + (cr != null ? pl.transform.InverseTransformPoint(cr.transform.position).ToString("F4") : "-") + ", office parent " + of.parent?.partInfo.name + " kinematic " + of.rb?.isKinematic + ", rb pos " + (of.rb != null ? pl.transform.InverseTransformPoint(of.rb.position).ToString("F4") : "-"));
        }

        static bool BaseEdit_IsProxy(Part p) => p != null && p.partInfo != null && p.partInfo.name == BaseEdit.ProxyPart;

        /// <summary>"Edit this base" on v (made active): editor opens with the design at the real parts' poses, the base hidden.</summary>
        IEnumerator EditAndCheckPose(Vessel v, string what)
        {
            if (FlightGlobals.ActiveVessel != v)
            {
                FlightGlobals.ForceSetActiveVessel(v);
                yield return Until(() => FlightGlobals.ActiveVessel == v && !v.packed, 30, what + " active");
                yield return new WaitForSecondsRealtime(2);
            }
            Part off = Find(v, "BF.ConstructionOffice");
            var ev = off.Modules.Cast<PartModule>().First(m => m.moduleName == "ModuleBaseConstructionOffice").Events["EditThisBase"];
            yield return null;
            Check(ev.active, what + ": 'Edit this base' shown");
            ev.Invoke();
            yield return Until(() => EditorHost.Ready || (!EditorHost.Hosting && BaseEdit.Current == null), 60, what + " editor ready");
            if (!Check(EditorHost.Ready && BaseEdit.Current != null, what + ": editor open on the base")) yield break;
            yield return new WaitForSecondsRealtime(1.5f);
            foreach (var d in Object.FindObjectsOfType<PopupDialog>()) if (d != null) d.Dismiss();
            var st = BaseEdit.Current;
            var el = EditorLogic.fetch;
            int real = v.parts.Count(p => !BaseEdit_IsProxy(p));
            Check(st.ById.Count == real && st.OfficeId != 0, what + ": captured " + st.ById.Count + "/" + real + " parts, office id " + st.OfficeId);
            Check(el.ship.parts.Count(p => !BaseEdit_IsProxy(p)) == real && BaseEdit_IsProxy(el.ship.parts[0]), what + ": design has the proxy root + " + real + " parts (" + el.ship.parts.Count + ")");
            float worstP = 0, worstR = 0; int matched = 0;
            foreach (var p in el.ship.parts)
            {
                if (!st.ById.TryGetValue(p.craftID, out var rp) || rp == null) continue;
                matched++;
                worstP = Mathf.Max(worstP, Vector3.Distance(p.transform.position, rp.transform.position));
                worstR = Mathf.Max(worstR, Quaternion.Angle(p.transform.rotation, rp.transform.rotation));
            }
            Check(matched == real && worstP < 0.05f && worstR < 0.5f, what + ": editor parts at the real parts' pose (" + matched + " matched, worst " + R(worstP, 4) + " m, " + R(worstR, 3) + " deg)");
            Check(v.parts.All(p => !p.GetComponentsInChildren<Renderer>().Any(r => r.enabled && r.gameObject.activeInHierarchy && !(r is ParticleSystemRenderer))), what + ": the real base is hidden");
            Check(el.ship.parts.Where(p => !BaseEdit_IsProxy(p)).All(p => p.GetComponentsInChildren<Renderer>().Any(r => r.enabled)), what + ": design parts visible (proxy hide kept to the root)");
        }

        IEnumerator CargoBay()
        {
            CelestialBody kerbin = FlightGlobals.GetHomeBody();
            Game g = HighLogic.CurrentGame.Updated();
            double ut = Planetarium.GetUniversalTime();
            Vector3d sun = (Planetarium.fetch.Sun.position - kerbin.position).normalized;
            double sma = kerbin.Radius + 120000, best = -2, bestM = 0;
            for (int k = 0; k < 72; k++)
            {
                var o = new Orbit(0, 0, sma, 0, 0, k * Math.PI / 36, ut, kerbin);
                double d = Vector3d.Dot(o.getPositionAtUT(ut) - kerbin.position, sun) / sma;
                if (d > best) { best = d; bestM = k * Math.PI / 36; }
            }
            // rig up = bay +Z (the doors' side, measured below); A: rig X along the bay, B: rig X across
            var orients = new[] { Quaternion.LookRotation(Vector3.left, Vector3.back), Quaternion.LookRotation(Vector3.up, Vector3.back) };
            var ids = new List<Guid>();
            for (int i = 0; i < 2; i++)
            {
                ConfigNode bay = ProtoVessel.CreatePartNode("mk3CargoBayM", NewPartId());
                ConfigNode rn = ProtoVessel.CreatePartNode("BF.ConstructionRig", NewPartId());
                rn.SetValue("parent", 0);
                rn.SetValue("position", KSPUtil.WriteVector(new Vector3(0, 0, 0.4f)));
                rn.SetValue("rotation", KSPUtil.WriteQuaternion(orients[i]));
                rn.SetValue("srfN", "srfAttach, 0", true);
                var orbit = new Orbit(0, 0, sma, 0, 0, bestM + i * 40.0 / sma, ut, kerbin);
                ConfigNode vn = ProtoVessel.CreateVesselNode("BF bay " + (i == 0 ? "A" : "B"), VesselType.Ship, orbit, 0, new[] { bay, rn });
                var pv = new ProtoVessel(vn, g);
                g.flightState.protoVessels.Add(pv);
                ids.Add(pv.vesselID);
            }
            GamePersistence.SaveGame(g, "persistent", Save, SaveMode.OVERWRITE);
            yield return LoadAndFly(ids[0]);
            yield return new WaitForSecondsRealtime(2);
            for (int i = 0; i < 2; i++)
            {
                string n = i == 0 ? "A (rig along the bay)" : "B (rig across the bay)";
                Vessel v = FlightGlobals.Vessels.FirstOrDefault(x => x.id == ids[i]);
                if (!Check(v != null && v.loaded, "bay " + n + " loaded")) continue;
                yield return Until(() => !v.packed, 30, "bay unpacked");
                if (FlightGlobals.ActiveVessel != v)
                {
                    FlightGlobals.ForceSetActiveVessel(v);
                    yield return Until(() => FlightGlobals.ActiveVessel == v, 30, "bay active");
                    yield return new WaitForSecondsRealtime(2);
                }
                Part bay = v.parts.First(p => p.partInfo.name == "mk3CargoBayM"), rp = v.parts.First(p => p.partInfo.name == "BF.ConstructionRig");
                var doors = bay.FindModuleImplementing<ModuleAnimateGeneric>();
                var cargo = bay.FindModuleImplementing<ModuleCargoBay>();
                var cols0 = bay.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToArray();
                Func<bool> shut = () => { bool hit = false; foreach (var c in bay.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger)) if (c.Raycast(new Ray(bay.transform.position, -bay.transform.forward), out RaycastHit h, 20)) hit = true; return hit; };
                if (!shut() && doors != null)
                {
                    doors.Toggle();
                    yield return Until(() => !doors.IsMoving() && (doors.animTime < 0.01f || doors.animTime > 0.99f) && shut(), 30, "doors closed");
                    yield return new WaitForSecondsRealtime(2);
                }
                Check(shut(), "bay " + n + ": doors closed (animTime " + R(doors?.animTime ?? -1, 2) + ", ClosedAndLocked " + cargo?.ClosedAndLocked() + ")");
                var bayCols = bay.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToArray();
                Vector3 c0 = bay.transform.position;
                Func<Vector3, float> wall = dir => { float best2 = 99; foreach (var c in bayCols) if (c.Raycast(new Ray(c0, dir), out RaycastHit h, 20)) best2 = Mathf.Min(best2, h.distance); return best2; };
                var dirs = new[] { bay.transform.right, -bay.transform.right, bay.transform.forward, -bay.transform.forward };
                var closed = dirs.Select(wall).ToArray();
                Trace("bay " + n + ": doors animTime " + R(doors?.animTime ?? -1, 2) + ", walls +X " + R(closed[0], 2) + " -X " + R(closed[1], 2) + " +Z " + R(closed[2], 2) + " -Z " + R(closed[3], 2) + " (" + bayCols.Length + " colliders)");
                // every rig vertex: the segment from the bay centre to it crosses no bay collider
                int verts = 0, outside = 0; float minClear = 99;
                foreach (var mf in rp.GetComponentsInChildren<MeshFilter>())
                {
                    if (mf.sharedMesh == null) continue;
                    foreach (var lv in mf.sharedMesh.vertices)
                    {
                        Vector3 w = mf.transform.TransformPoint(lv);
                        verts++;
                        Vector3 d = w - c0;
                        float wd = wall(d.normalized);
                        minClear = Mathf.Min(minClear, wd - d.magnitude);
                        if (wd <= d.magnitude) outside++;
                    }
                }
                Check(verts > 100 && outside == 0, "bay " + n + ": folded rig inside the closed bay (" + verts + " vertices, " + outside + " outside, least clearance " + R(minClear, 3) + " m)");
                Check(rp.FindModuleImplementing<ModuleAnimateGeneric>().animTime < 0.01f, "bay " + n + ": rig folded");
                yield return new WaitForSecondsRealtime(1);
                Trace("NOTE bay " + n + ": stock ShieldedFromAirstream " + rp.ShieldedFromAirstream + " (not asserted: orbit, no airstream)");
                FlightCamera.fetch.SetTargetPart(bay);
                yield return Shot("bay_" + (i == 0 ? "A" : "B") + "_closed", v, 0.35f, 0.6f, 14f);
                if (doors != null)
                {
                    doors.Toggle();
                    yield return Until(() => !doors.IsMoving() && !shut(), 30, "doors open");
                    yield return new WaitForSecondsRealtime(1);
                    var open = dirs.Select(wall).ToArray();
                    Trace("bay " + n + ": open walls +X " + R(open[0], 2) + " -X " + R(open[1], 2) + " +Z " + R(open[2], 2) + " -Z " + R(open[3], 2)
                        + "; rig up . bay +Z " + R(Vector3.Dot(rp.transform.up, bay.transform.forward), 2));
                    yield return Shot("bay_" + (i == 0 ? "A" : "B") + "_open", v, 0.9f, 0.6f, 12f);
                    yield return Shot("bay_" + (i == 0 ? "A" : "B") + "_open2", v, 0.9f, 0.6f + Mathf.PI, 12f);
                }
            }
        }
    }
}
