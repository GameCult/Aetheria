using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using Xunit;

// Per-part local schematics and 3D hull-part anchors (ruling cut-t6-posed-3d-parts-per-part-schematics and
// one-joint-one-driver): HullData.Parts is their one home and ShipAuthoringStore.Validate their one judge.
public sealed class AssemblyTests
{
    private static readonly float[] Up = { 0f, 1f, 0f };
    private static readonly float[] Skewed = { 0f, 0.7071068f, 0.7071068f };

    private static ShipJoint Joint(string id, string parent, float min, float max, float[] axis = null) =>
        new ShipJoint { Id = id, Parent = parent, Axes = axis ?? Up, Min = new[] { min }, Max = new[] { max } };

    private static PartSchematicBasis DefaultBasis() => new PartSchematicBasis
    {
        Origin = new float3(0f, 0f, 0f),
        AxisU = new float3(1f, 0f, 0f),
        AxisV = new float3(0f, 0f, 1f),
        Normal = new float3(0f, 1f, 0f),
        CellSize = 1f
    };

    // Core 2x1 hull with a fixed thruster t1, plus articulated HullPart "A" (2x1 local schematic) holding gun g0 on
    // joint gj and thruster t0 on joint tj, both children of A's root joint "root" (3D hinge).
    private static ShipParts Fixture()
    {
        var ship = ShipAuthoringTests.Fixture();
        ship.Hull.Shape = new Shape(2, 1);
        ship.Hull.Shape.Cells[0, 0] = ship.Hull.Shape.Cells[1, 0] = true;
        ship.Hull.Hardpoints.Clear();
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Id == "thruster.port");

        ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape(), Transform = "t1" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "t1", Role = "thruster-emitter", ModelNodeId = "t1" });

        var partShape = new Shape(2, 1);
        partShape.Cells[0, 0] = partShape.Cells[1, 0] = true;
        var part = new HullPartData
        {
            Id = "A",
            Shape = partShape,
            Armor = 25f,
            Slew = 30f,
            SchematicBasis = DefaultBasis(),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "g0", FiringArc = 90 },
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape(), Transform = "t0", Row = "r", FiringArc = 90 }
            }
        };
        ship.Hull.Parts.Add(part);

        ship.Visual.Anchors.Add(new ShipAnchor { Id = "g0", Role = "weapon-mount", ModelNodeId = "g0", Joint = "gj" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "g0.muzzle", Role = "weapon-muzzle", ModelNodeId = "g0-muzzle", ParentId = "g0" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "t0", Role = "thruster-emitter", ModelNodeId = "t0", Joint = "tj" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "A", Role = "hull-part", ModelNodeId = "A-mesh", Joint = "root" });

        ship.Visual.Joints.Add(Joint("root", null, -90f, 90f, Skewed));
        ship.Visual.Joints.Add(Joint("gj", "root", -45f, 45f));
        ship.Visual.Joints.Add(Joint("tj", "root", -45f, 45f));
        return ship;
    }

    private static HullPartData Only(ShipParts ship) => ship.Hull.Parts.Single();

    private static string Refusal(ShipParts ship) => Assert.Throws<InvalidOperationException>(ship.Validate).Message;

    [Fact]
    public void AHullPartHoldingAGunOnItsOwnJointAndAThrusterRowIsValid() => Fixture().Validate();

    [Fact]
    public void HullPartIdsArePresentAndUnique()
    {
        var ship = Fixture();
        Only(ship).Id = " ";
        Assert.Contains("hull part IDs must be present and unique", Refusal(ship));

        ship = Fixture();
        ship.Hull.Parts.Add(new HullPartData { Id = "A", Shape = new Shape(), Slew = 10f, SchematicBasis = DefaultBasis() });
        Assert.Contains("hull part IDs must be present and unique", Refusal(ship));
    }

    [Fact]
    public void HullPartRequiresNonEmptyShapeAndValidArmorAndSlew()
    {
        var ship = Fixture();
        Only(ship).Shape = new Shape(2, 1);
        Assert.Contains("hull part A has no cells", Refusal(ship));

        ship = Fixture();
        Only(ship).Armor = -1f;
        Assert.Contains("armor must be finite and not negative", Refusal(ship));

        ship = Fixture();
        Only(ship).Slew = 0f;
        Assert.Contains("slew must be finite and above 0", Refusal(ship));

        ship = Fixture();
        Only(ship).Slew = float.NaN;
        Assert.Contains("slew must be finite and above 0", Refusal(ship));
    }

    [Fact]
    public void PartHardpointsMustStayInsidePartShapeAndNotOverlap()
    {
        var ship = Fixture();
        Only(ship).Hardpoints[0].Position = new int2(5, 0);
        Assert.Contains("lies outside hull part A schematic", Refusal(ship));

        ship = Fixture();
        Only(ship).Hardpoints[1].Position = new int2(0, 0);
        Assert.Contains("overlaps another hardpoint", Refusal(ship));
    }

    [Fact]
    public void PartSchematicBasisMustBeFiniteOrthonormalWithPositiveCellSize()
    {
        var ship = Fixture();
        Only(ship).SchematicBasis = null;
        Assert.Contains("schematic basis is invalid", Refusal(ship));

        ship = Fixture();
        Only(ship).SchematicBasis.AxisU = new float3(2f, 0f, 0f);
        Assert.Contains("unit vectors", Refusal(ship));

        ship = Fixture();
        Only(ship).SchematicBasis.AxisV = new float3(1f, 0f, 0f);
        Assert.Contains("mutually orthogonal", Refusal(ship));

        ship = Fixture();
        Only(ship).SchematicBasis.CellSize = 0f;
        Assert.Contains("CellSize must be positive", Refusal(ship));

        ship = Fixture();
        Only(ship).SchematicBasis.Origin = new float3(float.NaN, 0f, 0f);
        Assert.Contains("must be finite", Refusal(ship));
    }

    [Fact]
    public void SchematicBoxAnchorAdmitsNullSchematicBasisAndEnforcesParentRules()
    {
        // Null SchematicBasis is admitted when a schematic-box anchor targets that part.
        var ship = Fixture();
        Only(ship).SchematicBasis = null;
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "schematic:A", Role = "schematic-box", ModelNodeId = "schematic:A", ParentId = "A" });
        ShipAuthoringStore.Validate(ship.Hull, ship.Visual);

        // Schematic-box targeting core via "core" or hull-collider id is admitted.
        ship = Fixture();
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "schematic:core", Role = "schematic-box", ModelNodeId = "schematic:core", ParentId = "core" });
        ShipAuthoringStore.Validate(ship.Hull, ship.Visual);

        // Unknown ParentId is refused.
        ship = Fixture();
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "box.bad", Role = "schematic-box", ModelNodeId = "box.bad", ParentId = "no-such-part" });
        Assert.Contains("unknown parent", Refusal(ship));

        // Duplicate schematic-box targeting the same part is refused.
        ship = Fixture();
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "box.a1", Role = "schematic-box", ModelNodeId = "box.a1", ParentId = "A" });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "box.a2", Role = "schematic-box", ModelNodeId = "box.a2", ParentId = "A" });
        Assert.Contains("duplicate schematic-box", Refusal(ship));
    }

    [Fact]
    public void PartFaceInnerIsRefusedOnOneSidedHostsAndAdmittedOnTwoSidedHosts()
    {
        // One-sided part refuses PartFace.Inner.
        var ship = Fixture();
        Only(ship).IsTwoSided = false;
        Only(ship).Hardpoints[0].Face = PartFace.Inner;
        Assert.Contains("PartFace.Inner on one-sided", Refusal(ship));

        // Two-sided part admits PartFace.Inner.
        ship = Fixture();
        Only(ship).IsTwoSided = true;
        Only(ship).Hardpoints[0].Face = PartFace.Inner;
        ShipAuthoringStore.Validate(ship.Hull, ship.Visual);

        // One-sided Core refuses PartFace.Inner; two-sided Core admits it.
        ship = Fixture();
        ship.Hull.CoreTwoSided = false;
        ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Tool, Position = new int2(0, 0), Shape = new Shape(), Transform = "core.tool", Face = PartFace.Inner });
        Assert.Contains("PartFace.Inner on one-sided", Refusal(ship));

        ship.Hull.CoreTwoSided = true;
        ShipAuthoringStore.Validate(ship.Hull, ship.Visual);
    }

    [Fact]
    public void HullPartNeedsMatchingHullPartAnchorWithJoint()
    {
        var ship = Fixture();
        ship.Visual.Anchors.RemoveAll(anchor => anchor.Role == "hull-part");
        Assert.Contains("hull part A needs a hull-part anchor of that id", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Single(anchor => anchor.Role == "hull-part").Joint = null;
        Assert.Contains("hull-part anchor A must name a joint", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Single(anchor => anchor.Role == "hull-part").Joint = "ghost";
        Assert.Contains("names an unknown joint", Refusal(ship));

        ship = Fixture();
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "Z", Role = "hull-part", ModelNodeId = "Z-mesh", Joint = "gj" });
        Assert.Contains("hull-part anchor Z must match a hull part of that id", Refusal(ship));
    }

    [Fact]
    public void AMembersReachIsItsOwnJointsAndNotThePartsRootJoint()
    {
        var ship = Fixture();
        var gj = ship.Visual.Joints.Single(j => j.Id == "gj");
        (gj.Min[0], gj.Max[0]) = (-10f, 10f);
        Assert.Contains("reaches 20 degrees of yaw, short of the 90 degree firing arc", Refusal(ship));
    }

    [Fact]
    public void OneJointOneDriverStillHoldsAcrossHullPartsAndNonMembers()
    {
        var ship = Fixture();
        ship.Hull.Parts.Add(new HullPartData { Id = "B", Shape = new Shape(), Slew = 10f, SchematicBasis = DefaultBasis() });
        ship.Visual.Anchors.Add(new ShipAnchor { Id = "B", Role = "hull-part", ModelNodeId = "B-mesh", Joint = "root" });
        Assert.Contains("carries more than one actuator", Refusal(ship));

        // Core thruster t1 may not ride under A's root joint.
        ship = Fixture();
        ship.Hull.Hardpoints.Single(h => h.Transform == "t1").FiringArc = 90f;
        ship.Visual.Joints.Add(Joint("t1j", "root", -45f, 45f));
        ship.Visual.Anchors.Single(a => a.Id == "t1").Joint = "t1j";
        Assert.Contains("reaches through joint root, which another actuator drives", Refusal(ship));
    }

    [Fact]
    public void RoleNameIsCaseSensitiveExactHullPart()
    {
        foreach (var role in new[] { "Hull-Part", "hull-part ", "hull_part" })
        {
            var ship = Fixture();
            ship.Visual.Anchors.Single(a => a.Role == "hull-part").Role = role;
            Assert.Contains($"has unknown role '{role}'", Refusal(ship));
        }
    }

    [Fact]
    public void HullPartsRoundTripThroughTheShipFile()
    {
        var ship = Fixture();
        var path = Path.Combine(Path.GetTempPath(), $"aeth-part-rt-{Guid.NewGuid():N}.cc");
        try
        {
            using (var cache = ShipAuthoringStore.Open(path, writable: true))
            {
                ShipAuthoringStore.Write(cache, ship.Hull, ship.Visual);
                cache.FlushAsync().GetAwaiter().GetResult();
            }

            var (hull, visual, _) = ShipAuthoringStore.Load(path);
            ShipAuthoringStore.Validate(hull, visual);
            var read = Assert.Single(hull.Parts);
            Assert.Equal("A", read.Id);
            Assert.Equal(25f, read.Armor);
            Assert.Equal(30f, read.Slew);
            Assert.Equal(2, read.Hardpoints.Count);
            Assert.Equal(1f, read.SchematicBasis.CellSize);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ALikeHullCopiesNoPartsOrCoreBasis()
    {
        var reference = Fixture().Hull;
        reference.CoreBasis = DefaultBasis();
        var hull = ShipAuthoringStore.HullLike(reference, "Like", "mod.like");
        Assert.Empty(hull.Parts);
        Assert.Null(hull.CoreBasis);
        Assert.Single(reference.Parts);
    }
}
