using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Headless proof of cut-t6a (rulings cut-t6-cultmath-managed and cut-t6-posed-3d-parts-per-part-schematics):
// open-vs-closed petal shielding over a stationary radiator, over-penetration punch-through, skewed 3D hinge axis
// canonical 1:1 cell projection, Bind rejection of degenerate/edge-on bases, HitProbability-vs-Commit single-authority
// parity (R3/R4), ShipPack JointPoses + PartArmor persistence, StationServices petal repair, and UnfoldedSchematicLayout.
public sealed class PresentedHullShieldingTests : CombatFixture
{
    // ---- Programmatic GLB builder (Sim coordinates -> glTF X-mirrored binary) ----

    private sealed class GlbBuilder
    {
        private readonly List<float> _verts = new List<float>();
        private readonly List<(int ByteOffset, int ByteLength, int Count, float3 Min, float3 Max)> _meshes = new();
        private readonly List<GlbNode> _nodes = new();

        public sealed class GlbNode
        {
            public string Name;
            public string Id;
            public int MeshIndex = -1;
            public int ParentIndex = -1;
            public float3 Translation;
            public float3? Scale;
        }

        // Adds a closed 12-triangle box defined in Sim space (+X starboard, +Y up, +Z bow), mirrored to glTF (+X port).
        public int AddSimBox(float3 simMin, float3 simMax)
        {
            var gMin = float3(-simMax.x, simMin.y, simMin.z);
            var gMax = float3(-simMin.x, simMax.y, simMax.z);

            var p000 = float3(gMin.x, gMin.y, gMin.z);
            var p100 = float3(gMax.x, gMin.y, gMin.z);
            var p010 = float3(gMin.x, gMax.y, gMin.z);
            var p110 = float3(gMax.x, gMax.y, gMin.z);
            var p001 = float3(gMin.x, gMin.y, gMax.z);
            var p101 = float3(gMax.x, gMin.y, gMax.z);
            var p011 = float3(gMin.x, gMax.y, gMax.z);
            var p111 = float3(gMax.x, gMax.y, gMax.z);

            var byteOffset = _verts.Count * 4;
            void Tri(float3 a, float3 b, float3 c)
            {
                _verts.Add(a.x); _verts.Add(a.y); _verts.Add(a.z);
                _verts.Add(b.x); _verts.Add(b.y); _verts.Add(b.z);
                _verts.Add(c.x); _verts.Add(c.y); _verts.Add(c.z);
            }

            Tri(p000, p010, p110); Tri(p000, p110, p100);
            Tri(p001, p111, p011); Tri(p001, p101, p111);
            Tri(p000, p001, p011); Tri(p000, p011, p010);
            Tri(p100, p111, p101); Tri(p100, p110, p111);
            Tri(p000, p100, p101); Tri(p000, p101, p001);
            Tri(p010, p111, p110); Tri(p010, p011, p111);

            var idx = _meshes.Count;
            _meshes.Add((byteOffset, 36 * 12, 36, gMin, gMax));
            return idx;
        }

        // One-sided quad facing +Z (glTF nose) for directional thruster emitter compliance.
        public int AddExhaustQuad()
        {
            var byteOffset = _verts.Count * 4;
            void V(float x, float y, float z) { _verts.Add(x); _verts.Add(y); _verts.Add(z); }
            V(0, 0, 0); V(1, 0, 0); V(1, 1, 0);
            V(0, 0, 0); V(1, 1, 0); V(0, 1, 0);
            var idx = _meshes.Count;
            _meshes.Add((byteOffset, 6 * 12, 6, float3(0, 0, 0), float3(1, 1, 0)));
            return idx;
        }

        public int AddNode(string name, string aetheriaId, int meshIndex = -1, int parentIndex = -1, float3 simTranslation = default, float3? scale = null)
        {
            var idx = _nodes.Count;
            _nodes.Add(new GlbNode
            {
                Name = name,
                Id = aetheriaId,
                MeshIndex = meshIndex,
                ParentIndex = parentIndex,
                Translation = float3(-simTranslation.x, simTranslation.y, simTranslation.z),
                Scale = scale
            });
            return idx;
        }

        public byte[] Build()
        {
            var ic = CultureInfo.InvariantCulture;
            var bin = _verts.SelectMany(BitConverter.GetBytes).ToArray();
            var sb = new StringBuilder();
            sb.Append(@"{""asset"":{""version"":""2.0""},""scene"":0,""scenes"":[{""nodes"":[");
            var roots = Enumerable.Range(0, _nodes.Count).Where(i => _nodes[i].ParentIndex < 0).ToArray();
            sb.Append(string.Join(",", roots));
            sb.Append(@"]}],""meshes"":[");
            for (var i = 0; i < _meshes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($@"{{""primitives"":[{{""attributes"":{{""POSITION"":{i}}}}}]}}");
            }
            sb.Append(@"],""accessors"":[");
            for (var i = 0; i < _meshes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var m = _meshes[i];
                sb.Append(string.Format(ic,
                    @"{{""bufferView"":{0},""componentType"":5126,""count"":{1},""type"":""VEC3"",""min"":[{2},{3},{4}],""max"":[{5},{6},{7}]}}",
                    i, m.Count, m.Min.x, m.Min.y, m.Min.z, m.Max.x, m.Max.y, m.Max.z));
            }
            sb.Append(@"],""bufferViews"":[");
            for (var i = 0; i < _meshes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var m = _meshes[i];
                sb.Append($@"{{""buffer"":0,""byteOffset"":{m.ByteOffset},""byteLength"":{m.ByteLength}}}");
            }
            sb.Append($@"],""buffers"":[{{""byteLength"":{bin.Length}}}],""nodes"":[");
            for (var i = 0; i < _nodes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var n = _nodes[i];
                sb.Append($@"{{""name"":""{n.Name}""");
                if (n.MeshIndex >= 0) sb.Append($@",""mesh"":{n.MeshIndex}");
                if (n.Translation.x != 0f || n.Translation.y != 0f || n.Translation.z != 0f)
                    sb.Append(string.Format(ic, @",""translation"":[{0},{1},{2}]", n.Translation.x, n.Translation.y, n.Translation.z));
                if (n.Scale.HasValue)
                    sb.Append(string.Format(ic, @",""scale"":[{0},{1},{2}]", n.Scale.Value.x, n.Scale.Value.y, n.Scale.Value.z));
                var kids = Enumerable.Range(0, _nodes.Count).Where(c => _nodes[c].ParentIndex == i).ToArray();
                if (kids.Length > 0) sb.Append(@",""children"":[" + string.Join(",", kids) + "]");
                if (!string.IsNullOrEmpty(n.Id)) sb.Append($@",""extras"":{{""aetheria.id"":""{n.Id}""}}");
                sb.Append('}');
            }
            sb.Append("]}");
            return ShipFixture.Glb(sb.ToString(), bin);
        }
    }

    // ---- Petal-shielding ship package fixture ----

    private sealed class PetalScenario
    {
        public ItemManager Items;
        public Zone Zone;
        public Ship Target;
        public Ship Shooter;
        public InstantWeapon Gun;
        public EquippedItem Radiator;
        public HullData TargetHull;
    }

    private PetalScenario BuildPetalScenario(
        float petalArmor = 100f,
        float weaponDamage = 40f,
        float weaponPenetration = 5f,
        float weaponPrecision = 100f,
        float[] hingeAxisGlb = null,
        PartSchematicBasis petalBasisOverride = null,
        float3? petalHalfExtents = null,
        float weaponVelocity = 0f,
        float shooterX = 20f)
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-{Guid.NewGuid():N}");
        const string shipId = "mod.petal";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-1f, -0.5f, -1f), float3(1f, 0.5f, 1f));
        var radBox = glb.AddSimBox(float3(-0.3f, -0.4f, -0.4f), float3(0.3f, 0.4f, 0.4f));
        var pExt = petalHalfExtents ?? float3(0.15f, 1.0f, 1.0f);
        var petalBox = glb.AddSimBox(-pExt, pExt);
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox);
        glb.AddNode("shield", "shield", -1, -1, default, float3(2f, 2f, 2f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        // Stationary radiator mesh on Core's starboard side (+X = +1.5m).
        glb.AddNode("rad-starboard", "rad-starboard", radBox, -1, float3(1.5f, 0f, 0f));
        // 3D hinge joint at Sim (+2.5, +1.0, 0); petal hangs below at (0, -1.0, 0) so at 0 deg it sits at (+2.5, 0, 0)
        // directly in front of the radiator, and at +90 deg around +Z it swings up to Y=+1.0 out of the firing plane.
        var hingeIdx = glb.AddNode("hinge.starboard", "hinge.starboard", -1, -1, float3(2.5f, 1.0f, 0f));
        glb.AddNode("petal-mesh", "petal-mesh", petalBox, hingeIdx, float3(0f, -1.0f, 0f));

        var modelPath = Path.Combine(pkgDir, "petal.glb");
        File.WriteAllBytes(modelPath, glb.Build());

        var coreShape = SolidShape(3, 3);
        var petalShape = SolidShape(2, 2);

        var basis = petalBasisOverride ?? new PartSchematicBasis
        {
            Origin = float3(0f, -0.5f, -0.5f),
            AxisU = float3(0f, 0f, 1f),
            AxisV = float3(0f, 1f, 0f),
            Normal = float3(1f, 0f, 0f),
            CellSize = 1f
        };

        var hull = new HullData
        {
            Name = "Petal Test",
            Shape = coreShape,
            Armor = 20f,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 1000,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" },
                new HardpointData { Type = HardpointType.Radiator, Position = new int2(2, 1), Shape = new Shape(), Transform = "rad.starboard", Armor = 0f }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "petal.starboard",
                    Shape = petalShape,
                    Armor = petalArmor,
                    Slew = 90f,
                    SchematicBasis = basis,
                    UiOffset = new int2(4, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "petal.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "rad.starboard", Role = "radiator-mesh", ModelNodeId = "rad-starboard" },
                new ShipAnchor { Id = "petal.starboard", Role = "hull-part", ModelNodeId = "petal-mesh", Joint = "hinge.starboard" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint
                {
                    Id = "hinge.starboard",
                    Parent = null,
                    Axes = hingeAxisGlb ?? new[] { 0f, 0f, 1f },
                    Min = new[] { -90f },
                    Max = new[] { 90f }
                }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }

        // Validate & bind via ShipModCatalog.ReadPackage (proves full pipeline compliance).
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var radData = new GearData
        {
            Name = "Test Radiator",
            Hardpoint = HardpointType.Radiator,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 10f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            Price = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData> { new RadiatorData { Emissivity = Constant(1f) } }
        };
        var cockpitData = new GearData
        {
            Name = "Test Cockpit",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 500f,
            Mass = 10f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            Price = 100,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData> { new CockpitData() }
        };
        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(5, 5),
            Armor = 10f,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun", FiringArc = 360f }
            }
        };
        var weaponData = new WeaponItemData
        {
            Name = "Precision Laser",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(weaponDamage, 200f, null, weaponVelocity, weaponPenetration, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        var targetingData = new GearData
        {
            Name = "Precision Optics",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 1f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                new TargetingSystemData
                {
                    Accuracy = Constant(1f),
                    Precision = Constant(weaponPrecision),
                    Tracking = Constant(100000f),
                    Resolution = Constant(100f)
                }
            }
        };

        cache.Upsert(radData);
        cache.Upsert(cockpitData);
        cache.Upsert(shooterHull);
        cache.Upsert(weaponData);
        cache.Upsert(targetingData);
        cache.FlushAsync().Wait();

        var settings = TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: weaponPrecision, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        settings.RepairFraction = 0.5f;
        settings.SellFraction = 0.5f;
        settings.QualityPriceModifier = new ExponentialLerp { Minimum = 1f, Maximum = 1f, Exponent = 1f };

        var ledger = new ProvenanceLedger();
        for (var i = 1; i <= 50; i++) ledger.Lots[i] = new Lot { Origin = new Attributed(), Quality = 1 };
        var items = new ItemManager(12345u, cache, ledger, settings, _ => { }, modsRoot);
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "PetalTest", Owner = null }, null);

        var lot = 1;
        var targetHullRef = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId));
        var target = new Ship(items, zone, new EquippableItem { Data = targetHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());
        var radRef = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<GearData>("Test Radiator"));
        var cockpitRef = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<GearData>("Test Cockpit"));
        var radInst = new EquippableItem { Data = radRef, Durability = 100f, Lot = lot++ };
        var cockpitInst = new EquippableItem { Data = cockpitRef, Durability = 500f, Lot = lot++ };
        Assert.True(target.TryEquip(radInst, new int2(2, 1)));
        Assert.True(target.TryEquip(cockpitInst, new int2(1, 1)));

        var shooterHullRef = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<HullData>("Shooter"));
        var shooter = new Ship(items, zone, new EquippableItem { Data = shooterHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());
        var gunRef = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<WeaponItemData>("Precision Laser"));
        var opticsRef = items.ItemData.RefOf<ItemData>(items.ItemData.GetByName<GearData>("Precision Optics"));
        var gunInst = new EquippableItem { Data = gunRef, Durability = 100f, Lot = lot++ };
        var opticsInst = new EquippableItem { Data = opticsRef, Durability = 100f, Lot = lot++ };
        Assert.True(shooter.TryEquip(gunInst, new int2(0, 0)));
        Assert.True(shooter.TryEquip(opticsInst, new int2(2, 2)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3(0f, 0f, 0f);
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(shooterX, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);

        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);
        zone.Update(0.05f);

        var radEquipped = target.Equipment.Single(e => e.EquippableItem == radInst);
        var gun = (InstantWeapon)shooter.Weapons.Single();

        return new PetalScenario
        {
            Items = items,
            Zone = zone,
            Target = target,
            Shooter = shooter,
            Gun = gun,
            Radiator = radEquipped,
            TargetHull = pkg.Hull
        };
    }

    private static ShotOutcome FireAndResolve(PetalScenario s)
    {
        ShotOutcome resolved = null;
        using var sub = s.Zone.ShotResolved.Subscribe(o => resolved = o);
        s.Shooter.TrySelectMount(s.Radiator.Hardpoint);
        s.Shooter.Aim = s.Target.Position;
        FireControl.Fire(s.Gun, s.Gun.Item, s.Shooter);
        for (var i = 0; i < 120 && resolved == null; i++)
            s.Zone.Update(0.05f);
        return resolved;
    }

    [Fact]
    public void OpenPetalExposesRadiatorAndLeavesPetalUndamaged()
    {
        var s = BuildPetalScenario(petalArmor: 100f, weaponDamage: 40f, weaponPenetration: 2f);
        // Open the petal (+90 deg lifts the petal plate above the Y=0 firing plane).
        s.Target.SetJointPose("hinge.starboard", 90f);

        var radDurBefore = s.Radiator.EquippableItem.Durability;
        var petalPartHits = 0;
        using var partSub = s.Target.PartArmorDamage.Subscribe(e => { if (e.partIndex == 1) petalPartHits++; });

        var outcome = FireAndResolve(s);
        Assert.NotNull(outcome);
        Assert.True(outcome.Hit, "Expected aimed shot against exposed radiator to hit");
        Assert.True(outcome.HasHitPoint3D);
        Assert.Equal(0, outcome.HitPartIndex);
        Assert.True(s.Radiator.EquippableItem.Durability < radDurBefore, "Exposed radiator must take damage");
        Assert.Equal(0, petalPartHits);
        foreach (var c in s.Target.Parts[1].Shape.Coordinates)
            Assert.Equal(100f, s.Target.Parts[1].Armor[c.x, c.y]);
    }

    [Fact]
    public void ClosedPetalInterceptsAimedShotAndShieldsRadiator()
    {
        var s = BuildPetalScenario(petalArmor: 100f, weaponDamage: 40f, weaponPenetration: 5f);
        // Closed petal (0 deg) sits directly at Sim (+2.5, 0, 0) in front of the radiator at (+1.5, 0, 0).
        s.Target.SetJointPose("hinge.starboard", 0f);

        var radDurBefore = s.Radiator.EquippableItem.Durability;
        var petalArmorEvents = new List<(int partIndex, int2 cell, float damage)>();
        using var partSub = s.Target.PartArmorDamage.Subscribe(e => petalArmorEvents.Add(e));

        var outcome = FireAndResolve(s);
        Assert.NotNull(outcome);
        Assert.True(outcome.Hit, "Expected aimed shot against closed petal to hit");
        Assert.True(outcome.HasHitPoint3D);
        Assert.Equal(1, outcome.HitPartIndex);

        // Petal absorbed 100% of damage in its own local schematic; behind-it radiator took 0 damage.
        Assert.Single(petalArmorEvents);
        Assert.Equal(1, petalArmorEvents[0].partIndex);
        Assert.Equal(40f, petalArmorEvents[0].damage, 2);
        var hitCell = petalArmorEvents[0].cell;
        Assert.Equal(60f, s.Target.Parts[1].Armor[hitCell.x, hitCell.y], 2);
        Assert.Equal(radDurBefore, s.Radiator.EquippableItem.Durability);
    }

    [Fact]
    public void OverPenetrationOnDepletedPetalArmorReachesRadiator()
    {
        var s = BuildPetalScenario(petalArmor: 10f, weaponDamage: 50f, weaponPenetration: 6f);
        s.Target.SetJointPose("hinge.starboard", 0f);
        // Deplete petal armor to 5 so 45 damage punches through to the radiator behind it.
        foreach (var c in s.Target.Parts[1].Shape.Coordinates)
            s.Target.Parts[1].Armor[c.x, c.y] = 5f;

        var radDurBefore = s.Radiator.EquippableItem.Durability;
        var outcome = FireAndResolve(s);
        Assert.NotNull(outcome);
        Assert.True(outcome.Hit);
        Assert.Equal(1, outcome.HitPartIndex);
        Assert.Equal(0f, s.Target.Parts[1].Armor[outcome.Cell.x, outcome.Cell.y], 2);
        Assert.True(s.Radiator.EquippableItem.Durability < radDurBefore,
            "Over-penetrating shot on depleted petal armor must punch through to behind-it radiator");
    }

    [Fact]
    public void Skewed3DHingeAxisPreservesCanonicalOneToOneCellMapping()
    {
        // Hinge axis is skewed diagonally in 3D: normalize(1, 1, 1).
        var invSqrt3 = 1f / MathF.Sqrt(3f);
        var s = BuildPetalScenario(
            petalArmor: 100f,
            hingeAxisGlb: new[] { invSqrt3, invSqrt3, invSqrt3 });

        // Pose the petal at 45 degrees about the skewed 3D hinge axis.
        s.Target.SetJointPose("hinge.starboard", 45f);
        var partVol = s.Target.HitModel.Parts[1];
        var partToWorld = s.Target.PartToWorld(1);
        var worldToPart = s.Target.WorldToPart(1);

        // For every cell in the 2x2 local schematic, fire a world ray straight at that cell's posed 3D center
        // along the posed normal, and prove 1:1 canonical local-point-to-cell invariance.
        var worldNormal = normalize(GlbFrame.TransformVector(partVol.Frame.Normal, partToWorld));
        foreach (var expectedCell in s.Target.Parts[1].Shape.Coordinates)
        {
            var localCenter = partVol.Frame.CellCenterLocal(expectedCell);
            var worldCenter = GlbFrame.TransformPoint(localCenter, partToWorld);
            var rayOriginWorld = worldCenter + worldNormal * 5f;
            var rayDirWorld = -worldNormal;

            var localOrigin = GlbFrame.TransformPoint(rayOriginWorld, worldToPart);
            var localDir = GlbFrame.TransformVector(rayDirWorld, worldToPart);
            Assert.True(partVol.Bvh.Raycast(localOrigin, localDir, 0f, 20f, out var hit),
                $"Expected BVH raycast to hit cell {expectedCell} under skewed 3D hinge pose");
            Assert.True(partVol.Frame.LocalPointToCell(hit.LocalPoint, s.Target.Parts[1].Shape, out var mappedCell));
            Assert.Equal(expectedCell, mappedCell);
        }
    }

    [Fact]
    public void BindRejectsDegenerateOrEdgeOnPartSchematicBasis()
    {
        // 1. Non-orthonormal basis (AxisU and AxisV parallel) fails Validate / ReadPackage.
        Assert.Throws<InvalidOperationException>(() => BuildPetalScenario(
            petalBasisOverride: new PartSchematicBasis
            {
                Origin = float3.zero,
                AxisU = float3(0f, 0f, 1f),
                AxisV = float3(0f, 0f, 1f),
                Normal = float3(1f, 0f, 0f),
                CellSize = 1f
            }));

        // 2. Orthonormal basis, but flat petal mesh has zero extent along AxisU (edge-on misprojection) -> Bind fails loudly.
        var err = Assert.Throws<InvalidOperationException>(() => BuildPetalScenario(
            petalHalfExtents: float3(0.0f, 1.0f, 1.0f),
            petalBasisOverride: new PartSchematicBasis
            {
                Origin = float3.zero,
                AxisU = float3(1f, 0f, 0f), // along the zero-thickness X axis -> spanU == 0!
                AxisV = float3(0f, 1f, 0f),
                Normal = float3(0f, 0f, 1f),
                CellSize = 1f
            }));
        Assert.Contains("zero extent onto its PartSchematicBasis", err.Message);
    }

    [Fact]
    public void HitProbabilityInspectAndCommitShareSinglePresentedSilhouette3DAndHoldR4()
    {
        // Finite flight speed so Commit happens at CommitHorizon while Arrival is later, allowing us to test R4
        // (opening the petal after Commit must not alter the committed petal hit).
        var s = BuildPetalScenario(petalArmor: 100f, weaponDamage: 30f, weaponVelocity: 20f, shooterX: 10f);
        s.Target.SetJointPose("hinge.starboard", 0f); // CLOSED at fire & commit

        var aim = AimTarget.OfMount(s.Radiator.Hardpoint);
        s.Shooter.TrySelectMount(s.Radiator.Hardpoint);
        var pHit = FireControl.HitProbability(s.Gun, s.Shooter, s.Target, aim);
        var diag = FireControl.Inspect(s.Gun, s.Shooter, s.Target);
        Assert.True(pHit > 0.9f, $"Expected high HitProbability on posed 3D hull, got {pHit}");
        Assert.True(diag.POnHull > 0.9f, $"Expected high Inspect POnHull on posed 3D hull, got {diag.POnHull}");

        ShotOutcome committed = null;
        ShotOutcome resolved = null;
        using var subC = s.Zone.ShotCommitted.Subscribe(o => committed = o);
        using var subR = s.Zone.ShotResolved.Subscribe(o => resolved = o);

        var radDurBefore = s.Radiator.EquippableItem.Durability;
        s.Shooter.Aim = s.Target.Position;
        FireControl.Fire(s.Gun, s.Gun.Item, s.Shooter);

        // Step until Commit fires, then immediately open the petal before Arrival.
        for (var i = 0; i < 60 && committed == null; i++)
            s.Zone.Update(0.02f);
        Assert.NotNull(committed);
        Assert.True(committed.Hit);
        Assert.Equal(1, committed.HitPartIndex);

        // Open petal AFTER commit (R4: committed hit is immutable).
        s.Target.SetJointPose("hinge.starboard", 90f);
        for (var i = 0; i < 120 && resolved == null; i++)
            s.Zone.Update(0.02f);
        Assert.NotNull(resolved);
        Assert.Equal(1, resolved.HitPartIndex);
        Assert.Equal(radDurBefore, s.Radiator.EquippableItem.Durability);
    }

    [Fact]
    public void ShipPackRoundTripsJointPosesAndPartArmor()
    {
        var s = BuildPetalScenario(petalArmor: 100f);
        s.Target.SetJointPose("hinge.starboard", 37.5f);
        s.Target.ArmorAbsorb(1, new int2(1, 0), 42f);

        var packed = EntitySerializer.Copy(EntitySerializer.Pack(s.Target));
        var unpacked = EntitySerializer.Unpack(s.Items, s.Zone, packed);

        var pose = unpacked.GetJointPose("hinge.starboard");
        Assert.Single(pose);
        Assert.Equal(37.5f, pose[0], 3);
        Assert.Equal(58f, unpacked.Parts[1].Armor[1, 0], 2);
        Assert.Equal(100f, unpacked.Parts[1].Armor[0, 0], 2);
    }

    [Fact]
    public void StationServicesPricesAndRestoresDamagedPetalArmor()
    {
        var s = BuildPetalScenario(petalArmor: 100f);
        Assert.Equal(0, StationServices.RepairCost(s.Items, s.Target));

        // Damage ONLY petal armor (Core stays pristine).
        s.Target.ArmorAbsorb(1, new int2(0, 0), 80f);
        var cost = StationServices.RepairCost(s.Items, s.Target);
        Assert.True(cost > 0, "Damaged petal armor must produce a positive repair cost");

        var credits = cost + 50;
        Assert.True(StationServices.TryRepair(s.Target, ref credits));
        Assert.Equal(50, credits);
        Assert.Equal(100f, s.Target.Parts[1].Armor[0, 0], 2);
        Assert.Equal(0, StationServices.RepairCost(s.Items, s.Target));
    }

    [Fact]
    public void UnfoldedSchematicLayoutIsZeroOverlapBijection()
    {
        var core = SolidShape(3, 3);
        var p1 = SolidShape(2, 2);
        var p2 = SolidShape(2, 1);

        var hull = new HullData
        {
            Shape = core,
            Parts = new List<HullPartData>
            {
                // Intentionally colliding UiOffsets (0,0) to prove deterministic non-overlapping packing.
                new HullPartData { Id = "petal.a", Shape = p1, UiOffset = new int2(0, 0) },
                new HullPartData { Id = "petal.b", Shape = p2, UiOffset = new int2(0, 0) }
            }
        };

        var layout = UnfoldedSchematicLayout.Build(hull);
        Assert.Equal(3, layout.Placements.Length);

        var seen = new HashSet<int2>();
        var shapes = new[] { core, p1, p2 };
        for (var p = 0; p < shapes.Length; p++)
        {
            foreach (var local in shapes[p].Coordinates)
            {
                var unfolded = layout.ToUnfolded(p, local);
                Assert.True(seen.Add(unfolded), $"Overlap detected at unfolded cell {unfolded}");
                Assert.True(layout.TryFromUnfolded(unfolded, out var backPart, out var backLocal));
                Assert.Equal(p, backPart);
                Assert.Equal(local, backLocal);
            }
        }
        Assert.Equal(core.Coordinates.Length + p1.Coordinates.Length + p2.Coordinates.Length, seen.Count);
    }
}
