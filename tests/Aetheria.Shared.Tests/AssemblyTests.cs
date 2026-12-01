using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CultMath;
using Xunit;

// Actuated assemblies in the hull record (rulings actuated-assemblies-are-their-own-kind, assembly-slew-hull-authored and
// one-joint-one-driver): HullData.Assemblies is their one home and ShipAuthoringStore.Validate their one judge. Each rule
// below has the mutant it refuses; the fixture with one assembly holding a gun on its own joint and a thruster row passes.
public sealed class AssemblyTests
{
    private static readonly float[] Up = { 0f, 1f, 0f };

    private static ShipJoint Joint(string id, string parent, float min, float max) =>
        new ShipJoint { Id = id, Parent = parent, Axes = Up, Min = new[] { min }, Max = new[] { max } };

    // A 3x1 hull. Assembly "A" holds cells 0 and 1: gun g0 (cell 0) on joint gj and thruster t0 (cell 1, a row of one) on joint
    // tj, both children of A's root joint "root" (yaw -90..90, the assembly's arc is -60..60). Thruster t1 (cell 2) is no member
    // and rides no joint.
    private static ShipParts Fixture()
    {
        var ship = ShipAuthoringTests.Fixture();
        ship.Hull.Shape = new Shape(3, 1);
        for (var x = 0; x < 3; x++) ship.Hull.Shape.Cells[x, 0] = true;
        ship.Hull.Hardpoints.Clear();
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Id == "thruster.port");
        ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "g0", FiringArc = 90 });
        ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape(), Transform = "t0", Row = "r", FiringArc = 90 });
        ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Thruster, Position = new int2(2, 0), Shape = new Shape(), Transform = "t1" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "g0", Role = "weapon-mount", ModelNodeId = "g0", Joint = "gj" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "g0.muzzle", Role = "weapon-muzzle", ModelNodeId = "g0-muzzle", ParentId = "g0" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "t0", Role = "thruster-emitter", ModelNodeId = "t0", Joint = "tj" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "t1", Role = "thruster-emitter", ModelNodeId = "t1" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "A", Role = "assembly-root", ModelNodeId = "A-root", Joint = "root" });
        ship.Visual.Joints.Add(Joint("root", null, -90f, 90f));
        ship.Visual.Joints.Add(Joint("gj", "root", -45f, 45f));
        ship.Visual.Joints.Add(Joint("tj", "root", -45f, 45f));
        var region = new Shape(2, 1);
        region.Cells[0, 0] = region.Cells[1, 0] = true;
        ship.Hull.Assemblies.Add(new AssemblyData { Id = "A", Position = new int2(0, 0), Shape = region, Pivot = new float2(1f, .5f), Min = -60f, Max = 60f, Slew = 30f });
        return ship;
    }

    private static AssemblyData Only(ShipParts ship) => ship.Hull.Assemblies.Single();

    private static string Refusal(ShipParts ship) => Assert.Throws<InvalidOperationException>(ship.Validate).Message;

    [Fact]
    public void AnAssemblyHoldingAGunOnItsOwnJointAndAThrusterRowIsValid() => Fixture().Validate();

    [Fact]
    public void MembershipIsDerivedFromTheRegionAndStoredNowhere()
    {
        var ship = Fixture();
        var of = ship.Hull.Hardpoints.ToDictionary(hardpoint => hardpoint.Transform, hardpoint => Assemblies.Of(ship.Hull, hardpoint)?.Id);
        Assert.Equal(("A", "A", (string)null), (of["g0"], of["t0"], of["t1"]));
        Assert.Null(Assemblies.Of(new HullData { Hardpoints = ship.Hull.Hardpoints }, ship.Hull.Hardpoints[0]));
    }

    [Fact]
    public void AssemblyIdsArePresentAndUnique()
    {
        var ship = Fixture();
        Only(ship).Id = " ";
        Assert.Contains("assembly IDs must be present and unique", Refusal(ship));

        ship = Fixture();
        ship.Hull.Assemblies.Add(new AssemblyData { Id = "A", Position = new int2(2, 0), Shape = new Shape(), Min = -10f, Max = 10f, Slew = 10f });
        Assert.Contains("assembly IDs must be present and unique", Refusal(ship));
    }

    [Fact]
    public void ARegionHasCellsAndLiesInsideTheHull()
    {
        var ship = Fixture();
        Only(ship).Shape = new Shape(2, 1);
        Assert.Contains("assembly A has no cells", Refusal(ship));

        ship = Fixture();
        Only(ship).Position = new int2(2, 0);
        Assert.Contains("assembly A lies outside the hull schematic", Refusal(ship));

        // A hull cell the schematic leaves empty is outside it too.
        ship = Fixture();
        ship.Hull.Shape.Cells[1, 0] = false;
        ship.Hull.Hardpoints.RemoveAll(hardpoint => hardpoint.Transform == "t0");
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Id == "t0");
        Assert.Contains("assembly A lies outside the hull schematic", Refusal(ship));
    }

    [Fact]
    public void RegionsDoNotOverlap()
    {
        var ship = Fixture();
        ship.Hull.Assemblies.Add(new AssemblyData { Id = "B", Position = new int2(1, 0), Shape = new Shape(), Min = -10f, Max = 10f, Slew = 10f });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "B", Role = "assembly-root", ModelNodeId = "B-root", Joint = "root" });
        Assert.Contains("assembly B overlaps assembly A", Refusal(ship));
    }

    [Fact]
    public void NoHardpointStraddlesARegionEdge()
    {
        var ship = Fixture();
        ship.Hull.Hardpoints.RemoveAll(hardpoint => hardpoint.Transform == "t0");
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Id == "t0");
        var across = ship.Hull.Hardpoints.Single(hardpoint => hardpoint.Transform == "t1");
        across.Position = new int2(1, 0);
        across.Shape = new Shape(2, 1);
        across.Shape.Cells[0, 0] = across.Shape.Cells[1, 0] = true;
        Assert.Contains("hardpoint t1 straddles the edge of an assembly", Refusal(ship));

        // Wholly outside, and wholly inside, are both fine.
        across.Position = new int2(2, 0);
        across.Shape = new Shape();
        ship.Validate();
    }

    [Fact]
    public void PivotMustBeFinite()
    {
        foreach (var bad in new[] { float.NaN, float.PositiveInfinity })
        {
            var ship = Fixture();
            Only(ship).Pivot = new float2(bad, 0f);
            Assert.Contains("pivot must be finite", Refusal(ship));
            ship = Fixture();
            Only(ship).Pivot = new float2(0f, bad);
            Assert.Contains("pivot must be finite", Refusal(ship));
        }
    }

    [Fact]
    public void YawLimitsBracketTheAuthoredLayoutAndSpanAtMostATurn()
    {
        foreach (var (min, max, reason) in new[]
                 {
                     (10f, 60f, "Min <= 0 <= Max"), (-60f, -10f, "Min <= 0 <= Max"), (float.NaN, 60f, "Min <= 0 <= Max"), (-60f, float.NaN, "Min <= 0 <= Max"),
                     (0f, 0f, "yaw span must be above 0"), (-181f, 180f, "at most 360"),
                 })
        {
            var ship = Fixture();
            (Only(ship).Min, Only(ship).Max) = (min, max);
            Assert.Contains(reason, Refusal(ship));
        }
        var turn = Fixture();
        (Only(turn).Min, Only(turn).Max) = (-180f, 180f);
        turn.Visual.Joints.Single(joint => joint.Id == "root").Min[0] = -180f;
        turn.Visual.Joints.Single(joint => joint.Id == "root").Max[0] = 180f;
        turn.Validate();
        (Only(turn).Min, Only(turn).Max) = (0f, 60f);
        turn.Validate();
    }

    [Fact]
    public void SlewIsFiniteAndAboveZero()
    {
        foreach (var bad in new[] { 0f, -5f, float.NaN, float.PositiveInfinity })
        {
            var ship = Fixture();
            Only(ship).Slew = bad;
            Assert.Contains("slew must be finite and above 0", Refusal(ship));
        }
    }

    [Fact]
    public void EachAssemblyHasExactlyOneRootAnchorOfItsIdNamingAJoint()
    {
        var ship = Fixture();
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Role == "assembly-root");
        Assert.Contains("assembly A needs an assembly-root anchor of that id", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Single(anchor => anchor.Role == "assembly-root").Joint = null;
        Assert.Contains("assembly-root anchor A must name a joint", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Single(anchor => anchor.Role == "assembly-root").Joint = "ghost";
        Assert.Contains("names an unknown joint", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "Z", Role = "assembly-root", ModelNodeId = "Z-root", Joint = "gj" });
        Assert.Contains("assembly-root anchor Z must be the root of an assembly of that id", Refusal(ship));
    }

    [Fact]
    public void TheRootJointMustReachTheAssembliesArc()
    {
        var ship = Fixture();
        ship.Visual.Joints.Single(joint => joint.Id == "root").Min[0] = -60f;
        ship.Visual.Joints.Single(joint => joint.Id == "root").Max[0] = 59f;
        Assert.Contains("joint root chain sweeps yaw -60 to 59, short of the -60 to 60 arc of assembly A", Refusal(ship));
        ship.Visual.Joints.Single(joint => joint.Id == "root").Max[0] = 60f;
        ship.Validate();
    }

    // The assembly's arc is a range, not a span: 0..90 is no 90 degrees of a joint that sweeps -45..45.
    [Fact]
    public void TheRootJointMustSweepTheArcRangeNotOnlyItsSpan()
    {
        var ship = Fixture();
        var root = ship.Visual.Joints.Single(joint => joint.Id == "root");
        (root.Min[0], root.Max[0]) = (-45f, 45f);
        (Only(ship).Min, Only(ship).Max) = (-45f, 45f);
        ship.Validate();
        (Only(ship).Min, Only(ship).Max) = (0f, 90f);
        Assert.Contains("chain sweeps yaw -45 to 45, short of the 0 to 90 arc of assembly A", Refusal(ship));
        (Only(ship).Min, Only(ship).Max) = (-90f, 0f);
        Assert.Contains("short of the -90 to 0 arc", Refusal(ship));
        // A joint whose axis points down turns the other way: its 0..90 is yaw -90..0, and its -90..0 is yaw 0..90.
        root.Axes = new[] { 0f, -1f, 0f };
        (Only(ship).Min, Only(ship).Max) = (-90f, 0f);
        (root.Min[0], root.Max[0]) = (0f, 90f);
        ship.Validate();
        (root.Min[0], root.Max[0]) = (-90f, 0f);
        Assert.Contains("chain sweeps yaw 0 to 90, short of the -90 to 0 arc", Refusal(ship));
    }

    // A member's motion composes on top of the assembly's pose: its own reach is its own joints', never the root's
    // (Soul s1 P1 and P1b).
    [Fact]
    public void AMembersReachIsItsOwnJointsAndNotTheAssembliesYaw()
    {
        var gun = Fixture();
        var gj = gun.Visual.Joints.Single(joint => joint.Id == "gj");
        (gj.Min[0], gj.Max[0]) = (0f, 0f);
        Assert.Contains("joint gj chain reaches 0 degrees of yaw, short of the 90 degree firing arc of g0", Refusal(gun));
        (gj.Min[0], gj.Max[0]) = (-45f, 44f);
        Assert.Contains("reaches 89 degrees", Refusal(gun));
        (gj.Min[0], gj.Max[0]) = (-45f, 45f);
        gun.Validate();

        var row = Fixture();
        var tj = row.Visual.Joints.Single(joint => joint.Id == "tj");
        (tj.Min[0], tj.Max[0]) = (0f, 0f);
        Assert.Contains("joint tj chain reaches 0 degrees of yaw, short of the 90 degree gimbal arc of t0", Refusal(row));
    }

    [Fact]
    public void AssembliesMembershipNeedsEveryCellInTheRegion()
    {
        var ship = Fixture();
        var across = new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape(2, 1), Transform = "x" };
        across.Shape.Cells[0, 0] = across.Shape.Cells[1, 0] = true;
        Assert.Null(Assemblies.Of(ship.Hull, across));
    }

    [Fact]
    public void ASpanOverATurnIsRefusedHoweverLittle()
    {
        var ship = Fixture();
        (Only(ship).Min, Only(ship).Max) = (-180f, 180.25f);
        Assert.Contains("at most 360", Refusal(ship));
    }

    [Fact]
    public void EachAssemblyNeedsItsOwnRootAnchorAndItsOwnActuator()
    {
        // B's root is missing: A's root is no root of B.
        var ship = Fixture();
        ship.Hull.Shape = new Shape(4, 1);
        for (var x = 0; x < 4; x++) ship.Hull.Shape.Cells[x, 0] = true;
        ship.Hull.Assemblies.Add(new AssemblyData { Id = "B", Position = new int2(3, 0), Shape = new Shape(), Min = -10f, Max = 10f, Slew = 5f });
        Assert.Contains("assembly B needs an assembly-root anchor of that id", Refusal(ship));

        // Two roots on one joint are two actuators, and B's root may not hang under A's root joint.
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "B", Role = "assembly-root", ModelNodeId = "B-root", Joint = "root" });
        Assert.Contains("joint root carries more than one actuator (A and B)", Refusal(ship));
        ship.Visual.Joints.Add(Joint("bj", "root", -45f, 45f));
        ship.Visual.Anchors.Single(anchor => anchor.Id == "B").Joint = "bj";
        Assert.Contains("reaches through joint root", Refusal(ship));
        ship.Visual.Joints.Single(joint => joint.Id == "bj").Parent = null;
        ship.Validate();
    }

    [Fact]
    public void OnlyTheAssemblyRootRoleIsExemptFromTheMountRule()
    {
        foreach (var role in new[] { "weapon-mount", "thruster-emitter", "radiator-mesh" })
        {
            var ship = Fixture();
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "loose", Role = role, ModelNodeId = "loose" });
            Assert.Contains("must be the mount of a hardpoint", Refusal(ship));
        }
        foreach (var role in new[] { "Assembly-Root", "assembly-root ", "assembly_root" })
        {
            var ship = Fixture();
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "loose", Role = role, ModelNodeId = "loose" });
            Assert.Contains("unknown role", Refusal(ship));
        }
        var shared = Fixture();
        shared.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Hull, Position = new int2(1, 0), Shape = new Shape(), Transform = "A" });
        Refusal(shared);
    }

    [Fact]
    public void AMembersChainMayPassItsOwnRootJointAndNoOtherDrivenJoint()
    {
        // The fixture itself: g0's chain is root, gj, and root is its own assembly's.
        Fixture().Validate();

        // Between the root and the gun sits a joint the member thruster drives: that one is another actuator's.
        var ship = Fixture();
        ship.Visual.Joints.Add(Joint("mid", "root", -45f, 45f));
        ship.Visual.Joints.Single(joint => joint.Id == "gj").Parent = "mid";
        ship.Visual.Anchors.Single(anchor => anchor.Id == "t0").Joint = "mid";
        Assert.Contains("joint gj reaches through joint mid, which another actuator drives", Refusal(ship));
    }

    [Fact]
    public void ANonMemberMayNotRideUnderAnAssembliesRootJoint()
    {
        var ship = Fixture();
        ship.Hull.Hardpoints.Single(hardpoint => hardpoint.Transform == "t1").FiringArc = 90;
        ship.Visual.Joints.Add(Joint("k", "root", -45f, 45f));
        ship.Visual.Anchors.Single(anchor => anchor.Id == "t1").Joint = "k";
        Assert.Contains("joint k reaches through joint root, which another actuator drives", Refusal(ship));
    }

    [Fact]
    public void ARootJointOwnChainMayNotPassAnotherDrivenJoint()
    {
        var ship = Fixture();
        ship.Visual.Joints.Single(joint => joint.Id == "root").Parent = "base";
        ship.Visual.Joints.Add(Joint("base", null, -90f, 90f));
        ship.Hull.Hardpoints.Single(hardpoint => hardpoint.Transform == "t1").FiringArc = 90;
        ship.Visual.Anchors.Single(anchor => anchor.Id == "t1").Joint = "base";
        Assert.Contains("reaches through joint base, which another actuator drives", Refusal(ship));
    }

    [Fact]
    public void AJointHasOneDriverTheRootJointIncluded()
    {
        var ship = Fixture();
        ship.Visual.Anchors.Single(anchor => anchor.Id == "g0").Joint = "root";
        Assert.Contains("joint root carries more than one actuator (g0 and A)", Refusal(ship));
    }

    [Fact]
    public void AssembliesRoundTripThroughTheShipFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "assembly.cc");
        var ship = Fixture();
        ship.Validate();
        using (var cache = ShipAuthoringStore.Open(path, writable: true))
        {
            ShipAuthoringStore.Write(cache, ship.Hull, ship.Visual);
            cache.FlushAsync().GetAwaiter().GetResult();
        }
        var (hull, visual, _) = ShipAuthoringStore.Read(path);
        var read = Assert.Single(hull.Assemblies);
        Assert.Equal(("A", new int2(0, 0), 2, new float2(1f, .5f), -60f, 60f, 30f),
            (read.Id, read.Position, read.Shape.Width, read.Pivot, read.Min, read.Max, read.Slew));
        ShipAuthoringStore.Validate(hull, visual);
    }

    [Fact]
    public void ALikeHullCopiesNoAssemblies()
    {
        var reference = Fixture().Hull;
        var hull = ShipAuthoringStore.HullLike(reference, "Gale", "mod.gale");
        Assert.Empty(hull.Assemblies);
        Assert.Single(reference.Assemblies);
    }
}
