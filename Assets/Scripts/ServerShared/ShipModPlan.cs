using System;
using System.Collections.Generic;
using System.Linq;

// Which anchor fills which slot of a ship's component arrays. Pure over (hull, visual) so the Unity assembler only
// follows it: the hull's hardpoint type decides what a mount is, the anchor's role decides which node plays the part.
public sealed class ShipModPlan
{
    public string MapIcon;
    public string HullCollider;
    public string Shield;
    public string Tractor;
    // Mount ids whose anchor (role thruster-emitter / radiator-mesh) is the emitter / mesh node itself.
    public string[] Thrusters;
    public string[] Radiators;
    // Each weapon mount (role weapon-mount) and its muzzle anchors, by Order then id.
    public (string Mount, string[] Muzzles)[] Weapons;
    // One entry per driven joint (one a weapon mount names), by its first weapon in hull order: the joint, its chain
    // root-first (RigChains), and the lead mount (the joint's first weapon in hull order) with that mount's first muzzle.
    // Presentation only: the assembler rigs these and nothing here reaches the simulation.
    public (string Joint, string[] Chain, string LeadMount, string LeadMuzzle)[] Rigs;

    // One entry per articulated hull part in HullData.Parts order: the part id, its driving joint, and that joint's
    // chain root-first. Shared by Unity presentation and headless sim so both follow the exact same rig plan.
    public (string Id, string Joint, string[] Chain)[] Parts;
    public ShipJoint[] Joints;
    public string[] SchematicBoxes;

    // Maps a pair Validate accepts; every rule about which anchor may play which part is Validate's, so this refuses nothing.
    public static ShipModPlan Build(HullData hull, ShipAuthoring visual)
    {
        ShipAuthoringStore.Validate(hull, visual);
        var partList = hull.Parts ?? new List<HullPartData>();
        var hardpoints = (hull.Hardpoints ?? new List<HardpointData>())
            .Concat(partList.SelectMany(part => part.Hardpoints ?? new List<HardpointData>()))
            .ToList();
        string Only(string wanted) => visual.Anchors.Single(anchor => anchor.Role == wanted).Id;
        string[] Mounts(HardpointType type) => hardpoints.Where(hardpoint => hardpoint.Type == type).Select(hardpoint => hardpoint.Transform).ToArray();
        var muzzles = visual.Anchors.Where(anchor => anchor.Role == "weapon-muzzle")
            .OrderBy(anchor => anchor.Order).ThenBy(anchor => anchor.Id, StringComparer.Ordinal).ToArray();

        var weapons = hardpoints.Where(hardpoint => ShipAuthoringStore.IsWeapon(hardpoint.Type)).Select(hardpoint => hardpoint.Transform).ToHashSet(StringComparer.Ordinal);
        var jointOf = RigChains.Drives(visual).Where(drive => weapons.Contains(drive.Anchor.Id))
            .ToDictionary(drive => drive.Anchor.Id, drive => drive.Joint, StringComparer.Ordinal);
        var leads = hardpoints.Where(hardpoint => jointOf.ContainsKey(hardpoint.Transform)).GroupBy(hardpoint => jointOf[hardpoint.Transform], StringComparer.Ordinal)
            .Select(group => (Joint: group.Key, Lead: group.First().Transform));

        var partAnchors = visual.Anchors.Where(anchor => anchor.Role == "hull-part")
            .ToDictionary(anchor => anchor.Id, StringComparer.Ordinal);

        return new ShipModPlan
        {
            MapIcon = Only("map-icon"),
            HullCollider = Only("hull-collider"),
            Shield = Only("shield"),
            Tractor = Only("tractor"),
            Thrusters = Mounts(HardpointType.Thruster),
            Radiators = Mounts(HardpointType.Radiator),
            Weapons = hardpoints.Where(hardpoint => ShipAuthoringStore.IsWeapon(hardpoint.Type)).Select(hardpoint => (
                hardpoint.Transform,
                muzzles.Where(muzzle => muzzle.ParentId == hardpoint.Transform).Select(muzzle => muzzle.Id).ToArray())).ToArray(),
            Rigs = leads.Select(rig => (rig.Joint, RigChains.Chain(visual, rig.Joint), rig.Lead,
                muzzles.First(muzzle => muzzle.ParentId == rig.Lead).Id)).ToArray(),
            Parts = partList.Select(part =>
            {
                var anchor = partAnchors[part.Id];
                return (part.Id, anchor.Joint, RigChains.Chain(visual, anchor.Joint));
            }).ToArray(),
            Joints = (visual.Joints ?? new List<ShipJoint>()).ToArray(),
            SchematicBoxes = visual.Anchors.Where(anchor => anchor.Role == "schematic-box").Select(anchor => anchor.Id).ToArray()
        };
    }
}
