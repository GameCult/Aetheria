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
            public string Role;
            public int MeshIndex = -1;
            public int ParentIndex = -1;
            public float3 Translation;
            public float3? Scale;
            public float[] Rotation;
            public float[] Matrix;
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

        public int AddNode(string name, string aetheriaId, int meshIndex = -1, int parentIndex = -1, float3 simTranslation = default, float3? scale = null,
            string aetheriaRole = null, float[] rotation = null, float[] matrix = null)
        {
            var idx = _nodes.Count;
            _nodes.Add(new GlbNode
            {
                Name = name,
                Id = aetheriaId,
                Role = aetheriaRole,
                MeshIndex = meshIndex,
                ParentIndex = parentIndex,
                Translation = float3(-simTranslation.x, simTranslation.y, simTranslation.z),
                Scale = scale,
                Rotation = rotation,
                Matrix = matrix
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
                if (n.Matrix != null)
                {
                    sb.Append(@",""matrix"":[" + string.Join(",", n.Matrix.Select(v => v.ToString(ic))) + "]");
                }
                else
                {
                    if (n.Translation.x != 0f || n.Translation.y != 0f || n.Translation.z != 0f)
                        sb.Append(string.Format(ic, @",""translation"":[{0},{1},{2}]", n.Translation.x, n.Translation.y, n.Translation.z));
                    if (n.Rotation != null)
                        sb.Append(@",""rotation"":[" + string.Join(",", n.Rotation.Select(v => v.ToString(ic))) + "]");
                    if (n.Scale.HasValue)
                        sb.Append(string.Format(ic, @",""scale"":[{0},{1},{2}]", n.Scale.Value.x, n.Scale.Value.y, n.Scale.Value.z));
                }
                var kids = Enumerable.Range(0, _nodes.Count).Where(c => _nodes[c].ParentIndex == i).ToArray();
                if (kids.Length > 0) sb.Append(@",""children"":[" + string.Join(",", kids) + "]");
                if (!string.IsNullOrEmpty(n.Id) || !string.IsNullOrEmpty(n.Role))
                {
                    var extras = new List<string>();
                    if (!string.IsNullOrEmpty(n.Id)) extras.Add($@"""aetheria.id"":""{n.Id}""");
                    if (!string.IsNullOrEmpty(n.Role)) extras.Add($@"""aetheria.role"":""{n.Role}""");
                    sb.Append(@",""extras"":{" + string.Join(",", extras) + "}");
                }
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

    // ---- cut-t6a.h2 regression harnesses (findings 1-9 of verdict cut-t6a.s1) ----

    private static (ItemManager Items, Zone Zone) MakeTestWorld(CultCache cache, GameplaySettings settings = null, string modsRoot = null)
    {
        settings ??= TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: 100f, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        var ledger = new ProvenanceLedger();
        for (var i = 1; i <= 50; i++) ledger.Lots[i] = new Lot { Origin = new Attributed(), Quality = 1 };
        var items = new ItemManager(12345u, cache, ledger, settings, _ => { }, modsRoot);
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "T6aRegTest", Owner = null }, null);
        return (items, zone);
    }

    private static EquippableItem MakeUnit(ItemManager items, ItemData data, float durability, ref int lot) =>
        new EquippableItem { Data = items.ItemData.RefOf<ItemData>(data), Durability = durability, Lot = lot++ };

    [Fact]
    public void DetonateFiltersArticulatedPartsBy3DNormalDistance()
    {
        var s = BuildPetalScenario(petalArmor: 100f);
        s.Target.Position = float3.zero;
        s.Target.Direction = float2(0f, 1f);
        s.Target.SetJointPose("hinge.starboard", 0f); // petal plane sits at X=+2.5m along its Normal

        float TotalArmor(HullPartState part)
        {
            var sum = 0f;
            foreach (var c in part.Shape.Coordinates) sum += part.Armor[c.x, c.y];
            return sum;
        }

        var coreBefore = TotalArmor(s.Target.Parts[0]);
        var petalBefore = TotalArmor(s.Target.Parts[1]);

        // Small 0.3m blast at Core origin (0,0): must damage Core only and deal 0 damage to petal 2.5m away.
        FireControl.Detonate(s.Zone, float2.zero, 0.3f, 50f, DamageType.Kinetic);

        var coreDmg = coreBefore - TotalArmor(s.Target.Parts[0]);
        var petalDmg = petalBefore - TotalArmor(s.Target.Parts[1]);
        Assert.True(coreDmg > 0f, $"Expected Core to take blast damage, got {coreDmg}");
        Assert.Equal(0f, petalDmg, 3);
    }

    [Fact]
    public void ApplyBlastHit3DRespectsDelayedFusePenetration()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-delayed-{Guid.NewGuid():N}");
        const string shipId = "mod.delayed3d";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-2.5f, -0.5f, -2.5f), float3(2.5f, 0.5f, 2.5f));
        var petalBox = glb.AddSimBox(float3(-0.15f, -1.0f, -1.0f), float3(0.15f, 1.0f, 1.0f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox);
        glb.AddNode("shield", "shield", -1, -1, default, float3(3f, 3f, 3f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        var hingeIdx = glb.AddNode("hinge.starboard", "hinge.starboard", -1, -1, float3(3.0f, 1.0f, 0f));
        glb.AddNode("petal-mesh", "petal-mesh", petalBox, hingeIdx, float3(0f, -1.0f, 0f));

        var modelPath = Path.Combine(pkgDir, "delayed.glb");
        File.WriteAllBytes(modelPath, glb.Build());

        var hull = new HullData
        {
            Name = "Delayed 3D Hull",
            Shape = SolidShape(5, 5),
            Armor = 100f,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 1000,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "petal.starboard",
                    Shape = SolidShape(2, 2),
                    Armor = 100f,
                    Slew = 90f,
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3(0f, -0.5f, -0.5f),
                        AxisU = float3(0f, 0f, 1f),
                        AxisV = float3(0f, 1f, 0f),
                        Normal = float3(1f, 0f, 0f),
                        CellSize = 1f
                    },
                    UiOffset = new int2(6, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "delayed.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "petal.starboard", Role = "hull-part", ModelNodeId = "petal-mesh", Joint = "hinge.starboard" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.starboard", Axes = new[] { 0f, 0f, 1f }, Min = new[] { -90f }, Max = new[] { 90f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var apWeapon = new WeaponItemData
        {
            Name = "Delayed AP",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Fuse = WeaponFuse.Delayed,
            BlastRadius = 0.6f,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(40f, 100f, null, velocity: 0f, penetration: 2.0f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        cache.Upsert(shooterHull);
        cache.Upsert(apWeapon);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache, modsRoot: modsRoot);
        var lot = 1;
        var targetHullRef = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId));
        var target = new Ship(items, zone, new EquippableItem { Data = targetHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());
        target.SetJointPose("hinge.starboard", 90f); // swing petal up to Y=+1.0m out of core blast plane

        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Delayed AP"), 100f, ref lot), new int2(0, 0)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(20f, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);
        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);
        zone.Update(0.05f);

        var gun = (InstantWeapon)shooter.Weapons.Single();
        ShotOutcome resolved = null;
        using var sub = zone.ShotResolved.Subscribe(o => resolved = o);
        shooter.Aim = target.Position;
        FireControl.Fire(gun, gun.Item, shooter);
        zone.Update(0.05f);

        Assert.NotNull(resolved);
        Assert.True(resolved.Hit);
        // Surface cells (x=4) must be untouched because the delayed fuse penetrated 2.0m inward to x=2..3.
        Assert.Equal(100f, target.Parts[0].Armor[4, 2], 2);
        var interiorDmg = (100f - target.Parts[0].Armor[2, 2]) + (100f - target.Parts[0].Armor[3, 2]);
        Assert.True(interiorDmg > 0f, $"Expected Delayed fuse blast to damage interior cells (2,2)/(3,2), got {interiorDmg}");
        // Lifted petal at Y=+1.0m is outside 0.6m blast radius and must take 0 damage.
        foreach (var c in target.Parts[1].Shape.Coordinates)
            Assert.Equal(100f, target.Parts[1].Armor[c.x, c.y], 2);
    }

    [Fact]
    public void PresentedSilhouette3DVNormDoesNotDiluteCorePOnHullWhenPetalLifts()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-vnorm-{Guid.NewGuid():N}");
        const string shipId = "mod.vnorm";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-2f, -0.5f, -2f), float3(2f, 0.5f, 2f));
        var petalBox = glb.AddSimBox(float3(-0.25f, -0.25f, -0.5f), float3(0.25f, 0.25f, 0.5f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox);
        glb.AddNode("shield", "shield", -1, -1, default, float3(3f, 3f, 3f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        // Hinge at (+2.5, 0, 0) with petal extending out to (+6, 0, 0) flat, or swinging up to (+2.5, +6, 0) at 90 deg.
        var hingeIdx = glb.AddNode("hinge.arm", "hinge.arm", -1, -1, float3(2.5f, 0f, 0f));
        glb.AddNode("petal-mesh", "petal-mesh", petalBox, hingeIdx, float3(6f, 0f, 0f));

        var modelPath = Path.Combine(pkgDir, "vnorm.glb");
        File.WriteAllBytes(modelPath, glb.Build());

        var hull = new HullData
        {
            Name = "VNorm Test",
            Shape = SolidShape(4, 4),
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
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "petal.arm",
                    Shape = SolidShape(1, 1),
                    Armor = 20f,
                    Slew = 90f,
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3(0f, 0f, 0f),
                        AxisU = float3(1f, 0f, 0f),
                        AxisV = float3(0f, 0f, 1f),
                        Normal = float3(0f, 1f, 0f),
                        CellSize = 1f
                    },
                    UiOffset = new int2(5, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "vnorm.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "petal.arm", Role = "hull-part", ModelNodeId = "petal-mesh", Joint = "hinge.arm" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.arm", Axes = new[] { 0f, 0f, 1f }, Min = new[] { -90f }, Max = new[] { 90f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var gunData = new WeaponItemData
        {
            Name = "Probe Gun",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(10f, 100f, null, 0f, 1f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        var hiOpticsData = new GearData
        {
            Name = "High Optics",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 1f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                new TargetingSystemData { Accuracy = Constant(1f), Precision = Constant(100f), Tracking = Constant(100000f), Resolution = Constant(100f) }
            }
        };
        cache.Upsert(shooterHull);
        cache.Upsert(gunData);
        cache.Upsert(hiOpticsData);
        cache.FlushAsync().Wait();

        var lowSettings = TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: 1f, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        var (items, zone) = MakeTestWorld(cache, lowSettings, modsRoot);
        var lot = 1;
        var targetHullRef = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId));
        var target = new Ship(items, zone, new EquippableItem { Data = targetHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());

        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Probe Gun"), 100f, ref lot), new int2(0, 0)));

        var shooterHi = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooterHi.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Probe Gun"), 100f, ref lot), new int2(0, 0)));
        Assert.True(shooterHi.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("High Optics"), 100f, ref lot), new int2(1, 1)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        zone.Admit(shooterHi, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(0f, 0f, 20f); // firing from bow (-Z) so arm at +X is unoccluding laterally
        shooter.Direction = float2(0f, -1f);
        shooterHi.Position = float3(0f, 0f, 20f);
        shooterHi.Direction = float2(0f, -1f);
        zone.Update(0.05f);

        var lowGun = (InstantWeapon)shooter.Weapons.Single();
        var hiGun = (InstantWeapon)shooterHi.Weapons.Single();

        // Pose 1: petal flat at Y=0.
        target.SetJointPose("hinge.arm", 0f);
        var flatLowP = FireControl.Inspect(lowGun, shooter, target).POnHull;

        // Pose 2: petal lifted +6m vertically (+90 deg). Core POnHull must NOT drop!
        target.SetJointPose("hinge.arm", 90f);
        var liftedLowP = FireControl.Inspect(lowGun, shooter, target).POnHull;
        var liftedHiP = FireControl.Inspect(hiGun, shooterHi, target).POnHull;

        Assert.True(liftedLowP >= flatLowP - 0.02f,
            $"Lifting an unoccluding petal to +6m diluted POnHull from {flatLowP:F4} to {liftedLowP:F4}");
        Assert.True(liftedHiP >= 0.98f,
            $"High-precision aimed shot at solid Core with lifted petal had POnHull={liftedHiP:F4}, expected >= 0.98");
    }

    [Fact]
    public void EntitySerializerPreservesWeaponGroupsAcrossInterleavedPartAndCoreEquipment()
    {
        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "WG MultiPart Hull",
            Shape = SolidShape(3, 3),
            Armor = 20f,
            Durability = 1000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun.core", FiringArc = 360f }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "petal.1",
                    Shape = SolidShape(3, 3),
                    Armor = 20f,
                    SchematicBasis = new PartSchematicBasis { Origin = float3.zero, AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1f }
                }
            }
        };
        var toolData = new GearData
        {
            Name = "Probe Tool",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        var gunData = new WeaponItemData
        {
            Name = "Probe Gun",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(10f, 50f, null, 0f, 1f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        cache.Upsert(hull);
        cache.Upsert(toolData);
        cache.Upsert(gunData);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache);
        var lot = 1;
        var ship = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("WG MultiPart Hull"), 1000f, ref lot), new EntitySettings());

        // Equip Part 1 tool FIRST at interior (1,1), then Core weapon SECOND (interleaved indices 0=Part1, 1=Core).
        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Probe Tool"), 100f, ref lot), 1, new int2(1, 1)));
        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Probe Gun"), 100f, ref lot), 0, new int2(0, 0)));
        var equippedGun = ship.Equipment.Single(e => e.Data.Name == "Probe Gun");
        ship.WeaponGroups[0].items.Add(equippedGun);
        ship.WeaponGroups[0].weapons.Add(equippedGun.GetBehavior<Weapon>());

        var packed = EntitySerializer.Copy(EntitySerializer.Pack(ship));
        var unpacked = EntitySerializer.Unpack(items, zone, packed);

        Assert.Single(unpacked.WeaponGroups[0].items);
        Assert.Equal("Probe Gun", unpacked.WeaponGroups[0].items[0].Data.Name);
        Assert.Single(unpacked.WeaponGroups[0].weapons);
        Assert.NotNull(unpacked.WeaponGroups[0].weapons[0]);
    }

    [Fact]
    public void EquippedItemAddHeatRoutesToOwningPartInsteadOfCore()
    {
        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "Small Core Big Part",
            Shape = SolidShape(2, 2),
            Armor = 20f,
            Durability = 1000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "wing.big",
                    Shape = SolidShape(5, 5),
                    Armor = 20f,
                    SchematicBasis = new PartSchematicBasis { Origin = float3.zero, AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1f }
                }
            }
        };
        var heaterData = new GearData
        {
            Name = "Part Heater",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        cache.Upsert(hull);
        cache.Upsert(heaterData);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache);
        var lot = 1;
        var ship = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Small Core Big Part"), 1000f, ref lot), new EntitySettings());

        // Equip on Part 1 at interior (3,3) -- strictly outside Core's 2x2 bounds!
        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Part Heater"), 100f, ref lot), 1, new int2(3, 3)));
        var equipped = ship.Equipment.Single(e => e.Data.Name == "Part Heater");
        var coreTempBefore = ship.Parts[0].Temperature[0, 0];
        var partTempBefore = ship.Parts[1].Temperature[3, 3];

        equipped.AddHeat(10f);

        Assert.Equal(coreTempBefore, ship.Parts[0].Temperature[0, 0], 4);
        Assert.True(ship.Parts[1].Temperature[3, 3] > partTempBefore, "Part 1 cell (3,3) must absorb heat from its equipped item");
    }

    [Fact]
    public void PartMountedCargoBayAndDockingBayPreservePartIndexOnUnequipAndSave()
    {
        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "Part Bay Hull",
            Shape = SolidShape(1, 1), // Core too small for 2x2 bays; bays only fit on Part 1
            Armor = 20f,
            Durability = 1000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "pod.cargo",
                    Shape = SolidShape(6, 4),
                    Armor = 20f,
                    SchematicBasis = new PartSchematicBasis { Origin = float3.zero, AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1f }
                }
            }
        };
        var cargoData = new CargoBayData
        {
            Name = "Part Cargo Bay",
            Shape = SolidShape(2, 2),
            InteriorShape = SolidShape(2, 2),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        var dockData = new DockingBayData
        {
            Name = "Part Docking Bay",
            Shape = SolidShape(2, 2),
            InteriorShape = SolidShape(2, 2),
            MaxSize = new int2(4, 4),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        cache.Upsert(hull);
        cache.Upsert(cargoData);
        cache.Upsert(dockData);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache);
        var lot = 1;
        var ship = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Part Bay Hull"), 1000f, ref lot), new EntitySettings());

        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<CargoBayData>("Part Cargo Bay"), 100f, ref lot), 1, new int2(1, 1)));
        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<DockingBayData>("Part Docking Bay"), 100f, ref lot), 1, new int2(3, 1)));
        Assert.Single(ship.CargoBays);
        Assert.Single(ship.DockingBays);
        Assert.Equal(1, ship.CargoBays[0].PartIndex);
        Assert.Equal(1, ship.DockingBays[0].PartIndex);
        Assert.Same(ship.CargoBays[0], ship.Parts[1].GearOccupancy[1, 1]);
        Assert.Same(ship.DockingBays[0], ship.Parts[1].GearOccupancy[3, 1]);

        // Pack -> Unpack must preserve both bays on Part 1.
        var packed = EntitySerializer.Copy(EntitySerializer.Pack(ship));
        var unpacked = EntitySerializer.Unpack(items, zone, packed);
        Assert.Single(unpacked.CargoBays);
        Assert.Single(unpacked.DockingBays);
        Assert.Equal(1, unpacked.CargoBays[0].PartIndex);
        Assert.Equal(1, unpacked.DockingBays[0].PartIndex);
        Assert.Same(unpacked.CargoBays[0], unpacked.Parts[1].GearOccupancy[1, 1]);
        Assert.Same(unpacked.DockingBays[0], unpacked.Parts[1].GearOccupancy[3, 1]);

        // TryUnequip must clear Part 1 GearOccupancy for both bays.
        Assert.NotNull(unpacked.TryUnequip(unpacked.CargoBays[0]));
        Assert.NotNull(unpacked.TryUnequip(unpacked.DockingBays[0]));
        Assert.Empty(unpacked.CargoBays);
        Assert.Empty(unpacked.DockingBays);
        Assert.Null(unpacked.Parts[1].GearOccupancy[1, 1]);
        Assert.Null(unpacked.Parts[1].GearOccupancy[3, 1]);
    }

    [Fact]
    public void EquippedItemOrientOnPartRotatesWithShipFacing()
    {
        var s = BuildPetalScenario(petalArmor: 100f);
        var toolData = new GearData
        {
            Name = "Part Mount",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        s.Items.ItemData.Upsert(toolData);
        s.Items.ItemData.FlushAsync().Wait();
        var toolRef = s.Items.ItemData.RefOf<ItemData>(s.Items.ItemData.GetByName<GearData>("Part Mount"));
        // Petal 1 uses a vertical schematic basis: AxisU=(0,0,1), AxisV=(0,1,0), Normal=(1,0,0).
        // Construct EquippedItem on Part 1 rotated 90 deg so its local forward maps along AxisU=(0,0,1) (ship bow).
        var itemInst = new EquippableItem { Data = toolRef, Durability = 100f, Lot = 40, Rotation = ItemRotation.Clockwise };
        var equipped = new EquippedItem(s.Items, itemInst, new int2(0, 0), s.Target, null, partIndex: 1);

        s.Target.Direction = float2(0f, 1f); // Ship faces North
        var dirNorth = FireControl.MountDirection(equipped);

        s.Target.Direction = float2(1f, 0f); // Ship faces East
        var dirEast = FireControl.MountDirection(equipped);

        Assert.True(length(dirNorth - dirEast) > 1.0f,
            $"Part mount direction must rotate with ship facing (North={dirNorth}, East={dirEast})");
        // Rotating ship 90 deg clockwise (North -> East) must rotate MountDirection 90 deg clockwise too.
        Assert.True(abs(dot(dirNorth.xz, dirEast.xz)) < 0.05f,
            $"Expected orthogonal mount directions for North vs East ship facing (North={dirNorth}, East={dirEast})");
    }

    [Fact]
    public void ApplyDirectHit3DAppliesDamageSpreadAcrossAdjacentLanes()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-spread-{Guid.NewGuid():N}");
        const string shipId = "mod.spread3d";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-2.5f, -0.5f, -2.5f), float3(2.5f, 0.5f, 2.5f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox);
        glb.AddNode("shield", "shield", -1, -1, default, float3(3f, 3f, 3f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);

        var modelPath = Path.Combine(pkgDir, "spread.glb");
        File.WriteAllBytes(modelPath, glb.Build());

        var hull = new HullData
        {
            Name = "Spread 3D Hull",
            Shape = SolidShape(5, 5),
            Armor = 0f,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 1000,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "spread.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var barData = new GearData
        {
            Name = "Adjacent Bar",
            Hardpoint = HardpointType.Tool,
            Shape = SolidShape(2, 1),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var spreadGunData = new WeaponItemData
        {
            Name = "Spread Beam",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(50f, 100f, null, velocity: 0f, penetration: 5f, false, true, spread: 0f, damageSpread: 2f)
            }
        };
        cache.Upsert(barData);
        cache.Upsert(shooterHull);
        cache.Upsert(spreadGunData);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache, modsRoot: modsRoot);
        var lot = 1;
        var targetHullRef = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId));
        var target = new Ship(items, zone, new EquippableItem { Data = targetHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());
        // Place 2x1 Bar on row y=3 (adjacent to center row y=2 which the aimed ray hits).
        Assert.True(target.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Adjacent Bar"), 100f, ref lot), 0, new int2(1, 3)));
        var bar = target.Equipment.Single(e => e.Data.Name == "Adjacent Bar");

        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Spread Beam"), 100f, ref lot), new int2(0, 0)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(20f, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);
        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);
        zone.Update(0.05f);

        var gun = (InstantWeapon)shooter.Weapons.Single();
        ShotOutcome resolved = null;
        using var sub = zone.ShotResolved.Subscribe(o => resolved = o);
        shooter.Aim = target.Position;
        FireControl.Fire(gun, gun.Item, shooter);
        zone.Update(0.05f);

        Assert.NotNull(resolved);
        Assert.True(resolved.Hit);
        Assert.True(bar.EquippableItem.Durability < 100f,
            $"Expected DamageSpread=2 to hit adjacent Bar on row y=3, but durability remained {bar.EquippableItem.Durability}");
    }

    [Fact]
    public void BindRejectsEdgeOnCoreBasisEvenWithoutParts()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-corebasis-{Guid.NewGuid():N}");
        const string shipId = "mod.edgecore";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        // Flat XZ collider (Y=0 everywhere) so a vertical CoreBasis with AxisV=(0,1,0) projects with spanV=0.
        var glb = new GlbBuilder();
        var flatCore = glb.AddSimBox(float3(-1f, 0f, -1f), float3(1f, 0f, 1f));
        var quad = glb.AddExhaustQuad();
        glb.AddNode("map", "map", flatCore);
        glb.AddNode("collider", "collider", flatCore);
        glb.AddNode("shield", "shield", -1, -1, default, float3(2f, 2f, 2f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        File.WriteAllBytes(Path.Combine(pkgDir, "edgecore.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "Edge Core",
            Shape = SolidShape(2, 2),
            Armor = 10f,
            Durability = 100f,
            Mass = 10f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 100,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            CoreBasis = new PartSchematicBasis
            {
                Origin = float3.zero,
                AxisU = float3(1f, 0f, 0f),
                AxisV = float3(0f, 1f, 0f),
                Normal = float3(0f, 0f, 1f),
                CellSize = 1f
            },
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };
        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "edgecore.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }

        var ex = Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(packagePath));
        Assert.Contains("CoreBasis", ex.Message);
    }

    // ---- cut-t6a.h3 regression harnesses (findings 1-2 of verdict cut-t6a.s2) ----

    [Fact]
    public void PartMountedThrusterOutsideCoreBoundsProducesFiniteTorque()
    {
        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "Part Thruster Hull",
            Shape = SolidShape(3, 3),
            Armor = 20f,
            Durability = 1000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "wing.thruster",
                    Shape = SolidShape(4, 4),
                    Armor = 20f,
                    Hardpoints = new List<HardpointData>
                    {
                        new HardpointData { Type = HardpointType.Thruster, Position = new int2(3, 3), Shape = new Shape(), Transform = "thruster.wing" }
                    },
                    SchematicBasis = new PartSchematicBasis { Origin = float3.zero, AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1f }
                }
            }
        };
        var thrusterData = new GearData
        {
            Name = "Wing Thruster",
            Hardpoint = HardpointType.Thruster,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                new ThrusterData
                {
                    Thrust = Constant(100f),
                    Visibility = Constant(1f),
                    Heat = Constant(1f),
                    EnergyUsage = Constant(1f),
                    Slew = Constant(90f)
                }
            }
        };
        cache.Upsert(hull);
        cache.Upsert(thrusterData);
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache);
        var lot = 1;
        var ship = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Part Thruster Hull"), 1000f, ref lot), new EntitySettings());

        // Equip Thruster on Part 1 (4x4) at (3,3), strictly outside Core (3x3) bounds!
        Assert.True(ship.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Wing Thruster"), 100f, ref lot), 1, new int2(3, 3)));
        var equipped = ship.Equipment.Single(e => e.Data.Name == "Wing Thruster");
        var thruster = equipped.GetBehavior<Thruster>();
        Assert.NotNull(thruster);
        Assert.True(float.IsFinite(thruster.Torque), $"Expected finite torque for part-mounted thruster outside Core bounds, got {thruster.Torque}");
        Assert.True(abs(thruster.Torque) > 0.1f, $"Expected non-zero lever torque at (3,3), got {thruster.Torque}");
    }

    [Fact]
    public void PresentedSilhouette3DPreservesHighPOnHullWhenAimingAtElevatedPart()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-elev-{Guid.NewGuid():N}");
        const string shipId = "mod.elevpart";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-2f, -0.5f, -2f), float3(2f, 0.5f, 2f));
        // Wide elevated pod sitting at Y = +2m (well above Core's [-0.5, +0.5]).
        var podBox = glb.AddSimBox(float3(-2f, -0.5f, -2f), float3(2f, 0.5f, 2f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox);
        glb.AddNode("shield", "shield", -1, -1, default, float3(3f, 3f, 3f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        var hingeIdx = glb.AddNode("hinge.upper", "hinge.upper", -1, -1, float3(0f, 2f, 0f));
        glb.AddNode("pod-mesh", "pod-mesh", podBox, hingeIdx, float3(0f, 0f, 0f));

        File.WriteAllBytes(Path.Combine(pkgDir, "elev.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "Elevated Pod Hull",
            Shape = SolidShape(4, 4),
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
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "pod.upper",
                    Shape = SolidShape(4, 4),
                    Armor = 20f,
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3(-1.5f, 0f, -1.5f),
                        AxisU = float3(1f, 0f, 0f),
                        AxisV = float3(0f, 0f, 1f),
                        Normal = float3(0f, 1f, 0f),
                        CellSize = 1f
                    },
                    UiOffset = new int2(5, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "elev.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "pod.upper", Role = "hull-part", ModelNodeId = "pod-mesh", Joint = "hinge.upper" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.upper", Axes = new[] { 0f, 0f, 1f }, Min = new[] { -45f }, Max = new[] { 45f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var podGearData = new GearData
        {
            Name = "Upper Sensor",
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var gunData = new WeaponItemData
        {
            Name = "Probe Gun",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(10f, 100f, null, 0f, 1f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        cache.Upsert(podGearData);
        cache.Upsert(shooterHull);
        cache.Upsert(gunData);
        cache.FlushAsync().Wait();

        var settings = TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: 1f, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        var (items, zone) = MakeTestWorld(cache, settings, modsRoot);
        var lot = 1;
        var targetHullRef = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId));
        var target = new Ship(items, zone, new EquippableItem { Data = targetHullRef, Durability = 10000f, Lot = lot++ }, new EntitySettings());
        Assert.True(target.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Upper Sensor"), 100f, ref lot), 1, new int2(1, 1)));
        var upperGear = target.Equipment.Single(e => e.PartIndex == 1);

        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Probe Gun"), 100f, ref lot), new int2(0, 0)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(20f, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);
        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);
        zone.Update(0.05f);

        var gun = (InstantWeapon)shooter.Weapons.Single();
        var pElevated = FireControl.HitProbability(gun, shooter, target, AimTarget.OfItem(upperGear));
        Assert.True(pElevated >= 0.70f,
            $"Aiming at elevated Part 1 (Y=+2m) must use Part 1's vertical reference band instead of snapping vRefNorm=1 (got P={pElevated:F4})");
    }

    // ---- cut-t6c: opt-in IsTwoSided part schematics & wireframe-box GLB projection authoring ----

    [Fact]
    public void TwoSidedPartSelectsOuterVsInnerArmorByRayDotNormalAndSingleSidedKeepsInnerNull()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-twosided-{Guid.NewGuid():N}");
        const string shipId = "mod.twosided";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-0.5f, -0.5f, -0.5f), float3(0.5f, 0.5f, 0.5f));
        // Tall vertical petal plate at X = 0m: Outer normal points +X (starboard), Inner normal points -X (port).
        var petalBox = glb.AddSimBox(float3(-0.2f, -1.5f, -1.5f), float3(0.2f, 1.5f, 1.5f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox, -1, float3(-10f, 0f, 0f));
        glb.AddNode("shield", "shield", -1, -1, default, float3(12f, 4f, 4f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        var hinge = glb.AddNode("hinge.plate", "hinge.plate", -1, -1, float3.zero);
        glb.AddNode("plate-mesh", "plate-mesh", petalBox, hinge, float3.zero);

        File.WriteAllBytes(Path.Combine(pkgDir, "plate.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "TwoSided Plate Hull",
            Shape = SolidShape(1, 1),
            Armor = 20f,
            CoreTwoSided = false,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 1000,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "plate.starboard",
                    IsTwoSided = true,
                    Shape = SolidShape(3, 3),
                    Armor = 100f,
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3(0f, -1f, -1f),
                        AxisU = float3(0f, 0f, 1f),
                        AxisV = float3(0f, 1f, 0f),
                        Normal = float3(1f, 0f, 0f), // +X is Outer face
                        CellSize = 1f
                    },
                    UiOffset = new int2(3, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "plate.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "plate.starboard", Role = "hull-part", ModelNodeId = "plate-mesh", Joint = "hinge.plate" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.plate", Axes = new[] { 0f, 1f, 0f }, Min = new[] { -45f }, Max = new[] { 45f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var gunData = new WeaponItemData
        {
            Name = "Test Laser",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(35f, 100f, null, 0f, 1f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        cache.Upsert(shooterHull);
        cache.Upsert(gunData);
        cache.FlushAsync().Wait();

        var settings = TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: 100f, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        var (items, zone) = MakeTestWorld(cache, settings, modsRoot);
        var lot = 1;
        var target = new Ship(items, zone, new EquippableItem { Data = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId)), Durability = 10000f, Lot = lot++ }, new EntitySettings());
        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Test Laser"), 100f, ref lot), new int2(0, 0)));

        // Single-sided Core keeps InnerArmor null; two-sided part allocates both.
        Assert.False(target.Parts[0].IsTwoSided);
        Assert.Null(target.Parts[0].InnerArmor);
        Assert.True(target.Parts[1].IsTwoSided);
        Assert.NotNull(target.Parts[1].InnerArmor);
        Assert.Same(target.Parts[1].OuterArmor, target.Parts[1].Armor);
        var layout = UnfoldedSchematicLayout.Build(pkg.Hull);
        Assert.True(layout.HasTwoSidedParts);
        Assert.False(layout.Placements[0].IsTwoSided);
        Assert.True(layout.Placements[1].IsTwoSided);

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);

        var faceEvents = new List<(int partIndex, int2 pos, PartFace face, float damage)>();
        using var sub = target.PartArmorFaceDamage.Subscribe(e => faceEvents.Add(e));
        var gun = (InstantWeapon)shooter.Weapons.Single();

        // 1. Fire from starboard (+X = +10m) toward the plate at X=0m -> rayDir = -X, dot(-X, +X) < 0 -> PartFace.Outer!
        shooter.Position = float3(10f, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);
        shooter.Aim = float3.zero;
        zone.Update(0.05f);
        FireControl.Fire(gun, gun.Item, shooter);
        for (var i = 0; i < 10 && faceEvents.Count == 0; i++) zone.Update(0.05f);

        Assert.Contains(faceEvents, e => e.partIndex == 1 && e.face == PartFace.Outer);
        var outerSumAfterOuterShot = SumGrid(target.Parts[1].OuterArmor);
        var innerSumAfterOuterShot = SumGrid(target.Parts[1].InnerArmor);
        Assert.True(outerSumAfterOuterShot < 900f, "Outer armor should absorb the starboard shot");
        Assert.Equal(900f, innerSumAfterOuterShot, 2);

        // 2. Fire from between Core (-10) and plate (0) at X=-4m toward +X -> rayDir = +X, dot(+X, +X) > 0 -> PartFace.Inner!
        faceEvents.Clear();
        shooter.Position = float3(-4f, 0f, 0f);
        shooter.Direction = float2(1f, 0f);
        shooter.Aim = float3.zero;
        zone.Update(1.1f); // clear weapon cooldown
        FireControl.Fire(gun, gun.Item, shooter);
        for (var i = 0; i < 10 && faceEvents.Count == 0; i++) zone.Update(0.05f);

        Assert.Contains(faceEvents, e => e.partIndex == 1 && e.face == PartFace.Inner);
        Assert.Equal(outerSumAfterOuterShot, SumGrid(target.Parts[1].OuterArmor), 2);
        Assert.True(SumGrid(target.Parts[1].InnerArmor) < 900f, "Inner armor should absorb the port-side shot");
    }

    [Fact]
    public void HardpointFaceAddsArmorOnlyToOwnFaceAndMountHitsRouteToHardpointFace()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-hpface-{Guid.NewGuid():N}");
        const string shipId = "mod.hpface";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-0.5f, -0.5f, -0.5f), float3(0.5f, 0.5f, 0.5f));
        var plateBox = glb.AddSimBox(float3(-0.1f, -1f, -1f), float3(0.1f, 1f, 1f));
        // Radiator mesh sits cleanly on the Inner (-X) side of the plate so a shot from -X hits the mount sub-BVH first.
        var radBox = glb.AddSimBox(float3(-0.6f, -0.4f, -0.4f), float3(-0.2f, 0.4f, 0.4f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox, -1, float3(-8f, 0f, 0f));
        glb.AddNode("shield", "shield", -1, -1, default, float3(10f, 4f, 4f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        var hinge = glb.AddNode("hinge.plate", "hinge.plate", -1, -1, float3(4f, 0f, 0f));
        glb.AddNode("plate-mesh", "plate-mesh", plateBox, hinge, float3.zero);
        // Radiator mounted on the articulated plate sits under hinge.plate at local (0, 0, 0) (world X=4 - 0.4 = 3.6).
        glb.AddNode("rad-inner", "rad-inner", radBox, hinge, float3.zero);

        File.WriteAllBytes(Path.Combine(pkgDir, "hpface.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "Hardpoint Face Hull",
            Shape = SolidShape(1, 1),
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
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "plate",
                    IsTwoSided = true,
                    Shape = SolidShape(2, 2),
                    Armor = 40f,
                    Hardpoints = new List<HardpointData>
                    {
                        new HardpointData { Type = HardpointType.Tool, Position = new int2(0, 0), Shape = new Shape(), Transform = "tool.outer", Armor = 30f, Face = PartFace.Outer },
                        new HardpointData { Type = HardpointType.Radiator, Position = new int2(1, 0), Shape = new Shape(), Transform = "rad.inner", Armor = 50f, Face = PartFace.Inner }
                    },
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3(0f, -0.5f, -0.5f),
                        AxisU = float3(0f, 0f, 1f),
                        AxisV = float3(0f, 1f, 0f),
                        Normal = float3(1f, 0f, 0f),
                        CellSize = 1f
                    },
                    UiOffset = new int2(3, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "hpface.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "plate", Role = "hull-part", ModelNodeId = "plate-mesh", Joint = "hinge.plate" },
                new ShipAnchor { Id = "rad.inner", Role = "radiator-mesh", ModelNodeId = "rad-inner", Joint = "hinge.plate" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.plate", Axes = new[] { 0f, 1f, 0f }, Min = new[] { -45f }, Max = new[] { 45f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache, TestSettings(), modsRoot);
        var lot = 1;
        var ship = new Ship(items, zone, new EquippableItem { Data = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId)), Durability = 10000f, Lot = lot++ }, new EntitySettings());

        var plate = ship.Parts[1];
        // Outer hardpoint (+30) at (0,0) adds ONLY to OuterArmor (40+30=70), leaving InnerArmor at base (40).
        Assert.Equal(70f, plate.MaxOuterArmor[0, 0], 2);
        Assert.Equal(40f, plate.MaxInnerArmor[0, 0], 2);
        // Inner hardpoint (+50) at (1,0) adds ONLY to InnerArmor (40+50=90), leaving OuterArmor at base (40).
        Assert.Equal(40f, plate.MaxOuterArmor[1, 0], 2);
        Assert.Equal(90f, plate.MaxInnerArmor[1, 0], 2);

        // MountVolume carries PartFace.Inner.
        var radMount = Assert.Single(ship.HitModel.Mounts, m => m.HardpointTransform == "rad.inner");
        Assert.Equal(PartFace.Inner, radMount.Face);
    }

    [Fact]
    public void CoreTwoSidedEnables3DHitModelHandlesBlastFacesAndRoundTripsPackAndRepair()
    {
        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "Coronal Core Hull",
            Shape = SolidShape(2, 2),
            Armor = 50f,
            CoreTwoSided = true,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 2000
        };
        cache.Upsert(hull);
        cache.FlushAsync().Wait();

        var repairSettings = TestSettings();
        repairSettings.RepairFraction = 0.5f;
        repairSettings.SellFraction = 0.5f;
        repairSettings.QualityPriceModifier = new ExponentialLerp { Minimum = 1f, Maximum = 1f, Exponent = 1f };
        var (items, zone) = MakeTestWorld(cache, repairSettings);
        var lot = 1;
        var ship = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Coronal Core Hull"), 10000f, ref lot), new EntitySettings());

        Assert.True(ship.HitModel.Is3DPosed);
        Assert.True(ship.HitModel.Parts[0].IsTwoSided);
        Assert.True(ship.Parts[0].IsTwoSided);
        Assert.NotNull(ship.Parts[0].InnerArmor);

        // Core ArmorDamage mirrors ONLY Core Outer face, never Core Inner face.
        var coreOuterEvents = 0;
        var faceEvents = new List<PartFace>();
        using var sub1 = ship.ArmorDamage.Subscribe(_ => coreOuterEvents++);
        using var sub2 = ship.PartArmorFaceDamage.Subscribe(e => faceEvents.Add(e.face));

        ship.ArmorAbsorb(0, new int2(0, 0), 20f, PartFace.Inner);
        Assert.Equal(0, coreOuterEvents);
        Assert.Equal(new[] { PartFace.Inner }, faceEvents);
        Assert.Equal(50f, ship.Parts[0].OuterArmor[0, 0], 2);
        Assert.Equal(30f, ship.Parts[0].InnerArmor[0, 0], 2);

        // ShipPack round-trips CoreInnerArmor cleanly.
        var packed = EntitySerializer.Copy(EntitySerializer.Pack(ship));
        var unpacked = EntitySerializer.Unpack(items, zone, packed);
        Assert.Equal(50f, unpacked.Parts[0].OuterArmor[0, 0], 2);
        Assert.Equal(30f, unpacked.Parts[0].InnerArmor[0, 0], 2);

        // StationServices prices and restores InnerArmor-only wear.
        var cost = StationServices.RepairCost(items, unpacked);
        Assert.True(cost > 0, "Core InnerArmor damage must produce a positive repair cost");
        var credits = cost + 100;
        Assert.True(StationServices.TryRepair(unpacked, ref credits));
        Assert.Equal(100, credits);
        Assert.Equal(50f, unpacked.Parts[0].InnerArmor[0, 0], 2);
        Assert.Equal(0, StationServices.RepairCost(items, unpacked));
    }

    [Fact]
    public void WireframeBoxGlbProjectionDerivesBasisForEmptyAndMeshCubeAndRefusesMisparentAndSkew()
    {
        // Helper to build a package with a configurable child box under petal-mesh (4x3 shape, span 4m x 3m).
        ShipModCatalog.Package BuildBoxPackage(string tag, Action<GlbBuilder, int, int, List<ShipAnchor>> configureBox, PartSchematicBasis explicitBasis = null)
        {
            var modsRoot = Path.Combine(Temp.Path, $"mods-box-{tag}-{Guid.NewGuid():N}");
            var shipId = $"mod.box{tag}";
            var pkgDir = Path.Combine(modsRoot, shipId);
            Directory.CreateDirectory(pkgDir);

            var glb = new GlbBuilder();
            var coreBox = glb.AddSimBox(float3(-1f, -0.5f, -1f), float3(1f, 0.5f, 1f));
            var petalBox = glb.AddSimBox(float3(-2f, -0.25f, -1.5f), float3(2f, 0.25f, 1.5f));
            var quad = glb.AddExhaustQuad();

            glb.AddNode("map", "map", coreBox);
            var coreNode = glb.AddNode("collider", "collider", coreBox);
            glb.AddNode("shield", "shield", -1, -1, default, float3(4f, 2f, 4f));
            glb.AddNode("tractor", "tractor");
            glb.AddNode("thruster-port", "thruster-port", quad);
            var hinge = glb.AddNode("hinge.wing", "hinge.wing", -1, -1, float3(3f, 0f, 0f));
            var petalNode = glb.AddNode("wing-mesh", "wing-mesh", petalBox, hinge);

            var anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "wing.a", Role = "hull-part", ModelNodeId = "wing-mesh", Joint = "hinge.wing" }
            };

            configureBox(glb, coreNode, petalNode, anchors);
            File.WriteAllBytes(Path.Combine(pkgDir, "box.glb"), glb.Build());

            var hull = new HullData
            {
                Name = $"Box Hull {tag}",
                Shape = SolidShape(2, 2),
                Armor = 20f,
                Durability = 1000f,
                Mass = 100f,
                SpecificHeat = 1f,
                Conductivity = 1f,
                HullType = HullType.Ship,
                Price = 1000,
                Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
                Hardpoints = new List<HardpointData>
                {
                    new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
                },
                Parts = new List<HullPartData>
                {
                    new HullPartData
                    {
                        Id = "wing.a",
                        Shape = SolidShape(4, 3),
                        Armor = 20f,
                        SchematicBasis = explicitBasis,
                        UiOffset = new int2(4, 0)
                    }
                },
                Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
            };

            var visual = new ShipAuthoring
            {
                Id = shipId,
                ModelAsset = "box.glb",
                Anchors = anchors,
                Joints = new List<ShipJoint>
                {
                    new ShipJoint { Id = "hinge.wing", Axes = new[] { 0f, 0f, 1f }, Min = new[] { -45f }, Max = new[] { 45f } }
                }
            };

            var packagePath = Path.Combine(pkgDir, "ship.cc");
            using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
            {
                ShipAuthoringStore.Write(store, hull, visual);
                store.FlushAsync().Wait();
            }
            return ShipModCatalog.ReadPackage(packagePath);
        }

        // 1. Anchored meshless Empty cube (half-extents 1 * scale (2, 0.25, 1.5) = 4m x 3m -> CellSize=1, Origin=(-1.5,0,-1)) with null SchematicBasis.
        var emptyPkg = BuildBoxPackage("empty", (glb, _, petalNode, anchors) =>
        {
            glb.AddNode("schematic:wing.a", "schematic:wing.a", -1, petalNode, float3.zero, float3(2f, 0.25f, 1.5f), aetheriaRole: "schematic-box");
            anchors.Add(new ShipAnchor { Id = "schematic:wing.a", Role = "schematic-box", ModelNodeId = "schematic:wing.a", ParentId = "wing.a" });
        }, explicitBasis: null);
        var emptyModel = ShipModCatalog.BuildHitModel(emptyPkg.Hull, emptyPkg.Visual, emptyPkg.ModelPath, emptyPkg.NodeIndices);
        var emptyFrame = emptyModel.Parts[1].Frame;
        Assert.Equal(1f, emptyFrame.CellSize, 3);
        Assert.Equal(-1.5f, emptyFrame.Origin.x, 3);
        Assert.Equal(0f, emptyFrame.Origin.y, 3);
        Assert.Equal(-1.0f, emptyFrame.Origin.z, 3);
        Assert.Equal(float3(1f, 0f, 0f), emptyFrame.AxisU);
        Assert.Equal(float3(0f, 0f, 1f), emptyFrame.AxisV);
        Assert.Equal(float3(0f, 1f, 0f), emptyFrame.Normal);
        Assert.Single(ShipModPlan.Build(emptyPkg.Hull, emptyPkg.Visual).SchematicBoxes, "schematic:wing.a");

        // 2. Unanchored mesh cube (unit cube [-0.5,+0.5] scaled by (4,0.5,3)) named "schematic:wing.a" overrides explicit fallback basis.
        var fallbackBasis = new PartSchematicBasis { Origin = float3(9f, 9f, 9f), AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 2.5f };
        var meshPkg = BuildBoxPackage("mesh", (glb, _, petalNode, _) =>
        {
            var unitCube = glb.AddSimBox(float3(-0.5f, -0.5f, -0.5f), float3(0.5f, 0.5f, 0.5f));
            glb.AddNode("schematic:wing.a", null, unitCube, petalNode, float3.zero, float3(4f, 0.5f, 3f));
        }, explicitBasis: fallbackBasis);
        var meshModel = ShipModCatalog.BuildHitModel(meshPkg.Hull, meshPkg.Visual, meshPkg.ModelPath, meshPkg.NodeIndices);
        Assert.Equal(1f, meshModel.Parts[1].Frame.CellSize, 3);
        Assert.Equal(-1.5f, meshModel.Parts[1].Frame.Origin.x, 3);
        Assert.Equal(-1.0f, meshModel.Parts[1].Frame.Origin.z, 3);

        // 3. Fallback: when no schematic-box child exists, explicit PartSchematicBasis is used cleanly.
        var cleanFallback = new PartSchematicBasis { Origin = float3(-1.5f, 0f, -1f), AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1.25f };
        var fallbackPkg = BuildBoxPackage("fallback", (_, _, _, _) => { }, explicitBasis: cleanFallback);
        var fallbackModel = ShipModCatalog.BuildHitModel(fallbackPkg.Hull, fallbackPkg.Visual, fallbackPkg.ModelPath, fallbackPkg.NodeIndices);

        // 4. Negative scale / det <= 0 schematic-box is refused.
        Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("negscale", (glb, _, petalNode, anchors) =>
        {
            glb.AddNode("schematic:wing.a", "schematic:wing.a", -1, petalNode, float3.zero, float3(-2f, 0.25f, 1.5f), aetheriaRole: "schematic-box");
            anchors.Add(new ShipAnchor { Id = "schematic:wing.a", Role = "schematic-box", ModelNodeId = "schematic:wing.a", ParentId = "wing.a" });
        }, explicitBasis: null));

        // 5. Orphaned schematic-box GLB tag (root-level, not parented to core or a hull-part) is refused.
        Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("orphanbox", (glb, _, _, _) =>
        {
            glb.AddNode("schematic:ghost", "schematic:ghost", -1, -1, float3.zero, float3(2f, 0.25f, 1.5f), aetheriaRole: "schematic-box");
        }, explicitBasis: cleanFallback));

        // 6. Orphaned hull-part GLB tag (not declared in HullData.Parts) is refused.
        Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("orphanpart", (glb, _, _, _) =>
        {
            var extraBox = glb.AddSimBox(float3(-1f, -0.2f, -1f), float3(1f, 0.2f, 1f));
            glb.AddNode("rogue-part", "rogue-part", extraBox, -1, float3.zero, float3(1f, 1f, 1f), aetheriaRole: "hull-part");
        }, explicitBasis: cleanFallback));

        // 7. Schematic-box declaring a broken/out-of-range mesh fails closed (no silent [-1..1] fallback).
        Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("brokenboxmesh", (glb, _, petalNode, anchors) =>
        {
            glb.AddNode("schematic:wing.a", "schematic:wing.a", 999, petalNode, float3.zero, float3(2f, 0.25f, 1.5f), aetheriaRole: "schematic-box");
            anchors.Add(new ShipAnchor { Id = "schematic:wing.a", Role = "schematic-box", ModelNodeId = "schematic:wing.a", ParentId = "wing.a" });
        }, explicitBasis: null));

        // 8. HullPartData.Id matching "core" (case-insensitive) is refused by ShipAuthoringStore.Validate.
        var badHull = new HullData
        {
            Name = "CoreCollide",
            Shape = SolidShape(2, 2),
            HullType = HullType.Ship,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey("mod.corecollide")),
            Parts = { new HullPartData { Id = "Core", Shape = SolidShape(2, 2), Armor = 10f, Slew = 30f, SchematicBasis = cleanFallback } },
            Behaviors = { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };
        var badVisual = new ShipAuthoring
        {
            Id = "mod.corecollide",
            ModelAsset = "box.glb",
            Anchors =
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "Core", Role = "hull-part", ModelNodeId = "Core", Joint = "j.core" }
            },
            Joints = { new ShipJoint { Id = "j.core", Axes = new[] { 0f, 0f, 1f }, Min = new[] { -30f }, Max = new[] { 30f } } }
        };
        Assert.Contains("collides with the hull core", Assert.Throws<InvalidOperationException>(() => ShipAuthoringStore.Validate(badHull, badVisual)).Message);
        Assert.Equal(1.25f, fallbackModel.Parts[1].Frame.CellSize, 3);

        // 4. Misparented schematic-box anchor (child of Core instead of wing.a) -> refused loudly at Bind.
        var misparentEx = Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("misparent", (glb, coreNode, _, anchors) =>
        {
            glb.AddNode("schematic:wing.a", "schematic:wing.a", -1, coreNode, float3.zero, float3(2f, 0.25f, 1.5f));
            anchors.Add(new ShipAnchor { Id = "schematic:wing.a", Role = "schematic-box", ModelNodeId = "schematic:wing.a", ParentId = "wing.a" });
        }, explicitBasis: null));
        Assert.Contains("direct child", misparentEx.Message);

        // 5. Skewed/sheared schematic-box matrix -> refused loudly at Bind.
        var skewEx = Assert.Throws<InvalidOperationException>(() => BuildBoxPackage("skew", (glb, _, petalNode, anchors) =>
        {
            // Sheared row-major matrix: X axis (2, 0.5, 0) not orthogonal to Y axis (0, 1, 0).
            var sheared = new[]
            {
                2f, 0.5f, 0f, 0f,
                0f, 1f,   0f, 0f,
                0f, 0f,   1.5f, 0f,
                0f, 0f,   0f, 1f
            };
            glb.AddNode("schematic:wing.a", "schematic:wing.a", -1, petalNode, matrix: sheared);
            anchors.Add(new ShipAnchor { Id = "schematic:wing.a", Role = "schematic-box", ModelNodeId = "schematic:wing.a", ParentId = "wing.a" });
        }, explicitBasis: null));
        Assert.Contains("skewed", skewEx.Message);
    }

    private static float SumGrid(float[,] grid)
    {
        var sum = 0f;
        for (var x = 0; x < grid.GetLength(0); x++)
            for (var y = 0; y < grid.GetLength(1); y++)
                sum += grid[x, y];
        return sum;
    }

    // ---- cut-t6c.h2 regression harnesses (findings of verdict cut-t6c.s1) ----

    [Fact]
    public void FrontalShotIntoTwoSidedCellWithInnerMountDrainsOuterArmorFirst()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-dedupface-{Guid.NewGuid():N}");
        const string shipId = "mod.dedupface";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreBox = glb.AddSimBox(float3(-0.5f, -0.5f, -0.5f), float3(0.5f, 0.5f, 0.5f));
        // 1x1 two-sided vertical plate at X=0m (Outer normal = +X), with an Inner-face radiator sitting behind it at X=[-0.8, -0.3].
        var plateBox = glb.AddSimBox(float3(-0.1f, -1.5f, -1.5f), float3(0.1f, 1.5f, 1.5f));
        var radBox = glb.AddSimBox(float3(-0.8f, -1.2f, -1.2f), float3(-0.3f, 1.2f, 1.2f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreBox);
        glb.AddNode("collider", "collider", coreBox, -1, float3(-10f, 0f, 0f));
        glb.AddNode("shield", "shield", -1, -1, default, float3(12f, 4f, 4f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);
        var hinge = glb.AddNode("hinge.plate", "hinge.plate", -1, -1, float3.zero);
        glb.AddNode("plate-mesh", "plate-mesh", plateBox, hinge, float3.zero);
        glb.AddNode("rad-inner", "rad-inner", radBox, hinge, float3.zero);

        File.WriteAllBytes(Path.Combine(pkgDir, "dedupface.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "Dedup Face Hull",
            Shape = SolidShape(1, 1),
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
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "plate",
                    IsTwoSided = true,
                    Shape = SolidShape(1, 1),
                    Armor = 100f,
                    Hardpoints = new List<HardpointData>
                    {
                        new HardpointData { Type = HardpointType.Radiator, Position = new int2(0, 0), Shape = new Shape(), Transform = "rad.inner", Armor = 50f, Face = PartFace.Inner }
                    },
                    SchematicBasis = new PartSchematicBasis
                    {
                        Origin = float3.zero,
                        AxisU = float3(0f, 0f, 1f),
                        AxisV = float3(0f, 1f, 0f),
                        Normal = float3(1f, 0f, 0f),
                        CellSize = 3f
                    },
                    UiOffset = new int2(3, 0)
                }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "dedupface.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "plate", Role = "hull-part", ModelNodeId = "plate-mesh", Joint = "hinge.plate" },
                new ShipAnchor { Id = "rad.inner", Role = "radiator-mesh", ModelNodeId = "rad-inner", Joint = "hinge.plate" }
            },
            Joints = new List<ShipJoint>
            {
                new ShipJoint { Id = "hinge.plate", Axes = new[] { 0f, 1f, 0f }, Min = new[] { -45f }, Max = new[] { 45f } }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();

        var radData = new GearData
        {
            Name = "Inner Rad",
            Hardpoint = HardpointType.Radiator,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000
        };
        var shooterHull = new HullData
        {
            Name = "Shooter",
            Shape = SolidShape(3, 3),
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
        var gunData = new WeaponItemData
        {
            Name = "Frontal Laser",
            Hardpoint = HardpointType.Energy,
            Shape = new Shape(),
            Durability = 100f,
            Mass = 5f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            MinimumTemperature = -1000, MaximumTemperature = 1000, OptimalTemperature = 0, PlateauWidth = 2000,
            Behaviors = new List<BehaviorData>
            {
                WeaponBehavior(40f, 100f, null, 0f, 1f, false, true, spread: 0f, damageSpread: 0f)
            }
        };
        cache.Upsert(radData);
        cache.Upsert(shooterHull);
        cache.Upsert(gunData);
        cache.FlushAsync().Wait();

        var settings = TestSettings(commitHorizon: 0.5f, cellSize: 1f, unaidedPrecision: 100f, unaidedAccuracy: 1f, unaidedTracking: 100000f);
        var (items, zone) = MakeTestWorld(cache, settings, modsRoot);
        var lot = 1;
        var target = new Ship(items, zone, new EquippableItem { Data = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId)), Durability = 10000f, Lot = lot++ }, new EntitySettings());
        Assert.True(target.TryEquip(MakeUnit(items, items.ItemData.GetByName<GearData>("Inner Rad"), 100f, ref lot), 1, new int2(0, 0)));
        var shooter = new Ship(items, zone, MakeUnit(items, items.ItemData.GetByName<HullData>("Shooter"), 10000f, ref lot), new EntitySettings());
        Assert.True(shooter.TryEquip(MakeUnit(items, items.ItemData.GetByName<WeaponItemData>("Frontal Laser"), 100f, ref lot), new int2(0, 0)));

        zone.Admit(target, piloted: false);
        zone.Admit(shooter, piloted: false);
        target.Position = float3.zero;
        target.Direction = float2(0f, 1f);
        shooter.Position = float3(10f, 0f, 0f);
        shooter.Direction = float2(-1f, 0f);
        shooter.Aim = float3.zero;
        shooter.SetTarget(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);

        var faceEvents = new List<PartFace>();
        using var sub = target.PartArmorFaceDamage.Subscribe(e => { if (e.partIndex == 1) faceEvents.Add(e.face); });
        var gun = (InstantWeapon)shooter.Weapons.Single();
        zone.Update(0.05f);
        FireControl.Fire(gun, gun.Item, shooter);
        for (var i = 0; i < 10 && faceEvents.Count == 0; i++) zone.Update(0.05f);

        // Frontal shot (+X -> -X) hits plate Outer face first and then passes through the Inner-side radiator mount on cell (0,0).
        // Dedup must preserve prev.Face (Outer) so OuterArmor absorbs the hit first and InnerArmor stays untouched (150).
        Assert.Equal(new[] { PartFace.Outer }, faceEvents);
        Assert.Equal(60f, target.Parts[1].OuterArmor[0, 0], 2);
        Assert.Equal(150f, target.Parts[1].InnerArmor[0, 0], 2);
    }

    [Fact]
    public void DetonateAtUsesCoreSchematicBoxFrameWhenCoreBasisIsNullAndNotTwoSided()
    {
        var modsRoot = Path.Combine(Temp.Path, $"mods-corebox-{Guid.NewGuid():N}");
        const string shipId = "mod.corebox";
        var pkgDir = Path.Combine(modsRoot, shipId);
        Directory.CreateDirectory(pkgDir);

        var glb = new GlbBuilder();
        var coreMesh = glb.AddSimBox(float3(9f, -0.5f, -1f), float3(11f, 0.5f, 1f));
        var quad = glb.AddExhaustQuad();

        glb.AddNode("map", "map", coreMesh);
        var coreNode = glb.AddNode("collider", "collider", coreMesh);
        // Core schematic-box Empty centered at X=+10m (far from default Core origin X=0), scale (1, 0.5, 1) -> 2m x 2m for 2x2 shape.
        glb.AddNode("schematic:core", "schematic:core", -1, coreNode, float3(10f, 0f, 0f), float3(1f, 0.5f, 1f), aetheriaRole: "schematic-box");
        glb.AddNode("shield", "shield", -1, -1, default, float3(12f, 2f, 2f));
        glb.AddNode("tractor", "tractor");
        glb.AddNode("thruster-port", "thruster-port", quad);

        File.WriteAllBytes(Path.Combine(pkgDir, "corebox.glb"), glb.Build());

        var hull = new HullData
        {
            Name = "Core Box Hull",
            Shape = SolidShape(2, 2),
            Armor = 100f,
            CoreBasis = null,
            CoreTwoSided = false,
            Durability = 10000f,
            Mass = 100f,
            SpecificHeat = 1f,
            Conductivity = 1f,
            HullType = HullType.Ship,
            Price = 1000,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints = new List<HardpointData>
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" }
            },
            Behaviors = new List<BehaviorData> { new VelocityLimitData { TopSpeed = Constant(100f) } }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "corebox.glb",
            Anchors = new List<ShipAnchor>
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "schematic:core", Role = "schematic-box", ModelNodeId = "schematic:core", ParentId = "core" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" }
            }
        };

        var packagePath = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(packagePath, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }
        var pkg = ShipModCatalog.ReadPackage(packagePath);

        var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.UpsertAsync(typeof(ShipAuthoring), pkg.Visual, ShipModCatalog.AuthoringKey(shipId)).GetAwaiter().GetResult();
        cache.UpsertAsync(typeof(HullData), pkg.Hull, ShipModCatalog.HullKey(shipId)).GetAwaiter().GetResult();
        cache.FlushAsync().Wait();

        var (items, zone) = MakeTestWorld(cache, TestSettings(), modsRoot);
        var lot = 1;
        var ship = new Ship(items, zone, new EquippableItem { Data = new CultRecordRef<ItemData>(ShipModCatalog.HullKey(shipId)), Durability = 10000f, Lot = lot++ }, new EntitySettings());
        zone.Admit(ship, piloted: false);
        ship.Position = float3.zero;
        ship.Direction = float2(0f, 1f);

        Assert.True(ship.HitModel.Is3DPosed);
        var armorBefore = SumGrid(ship.Parts[0].OuterArmor);

        // Detonate at X=+10m (center of the GLB schematic-box Core frame, well outside default Core at X=0m).
        FireControl.Detonate(zone, float2(10f, 0f), radius: 1.5f, damage: 80f, DamageType.Kinetic);
        Assert.True(SumGrid(ship.Parts[0].OuterArmor) < armorBefore,
            "DetonateAt must evaluate Core through HitModel.Parts[0].Frame when CoreBasis==null && !CoreTwoSided and a GLB schematic-box authored the Core frame");
    }
}
