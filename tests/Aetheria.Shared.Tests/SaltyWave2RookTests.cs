using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using CultMath;
using static CultMath.math;
using GameCult.Caching;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Salty Wave 2 Rook (P0 #1-#4, P1 #6-#9) + Sable (P0 #2 & #3) regression pins.
[Collection("process working directory")]
public sealed class SaltyWave2RookTests : IDisposable
{
    private readonly TempDirectory _dir = new TempDirectory("aeth-w2-rook-");
    private readonly string _previousCwd = Environment.CurrentDirectory;

    public void Dispose()
    {
        Environment.CurrentDirectory = _previousCwd;
        _dir.Dispose();
    }

    private static (int Code, string Output, string Error) RunCli(params string[] args)
    {
        var code = ConsoleProbe.Capture(() => ShipAuthoringCommands.Run(args), out var output, out var error);
        return (code, output, error);
    }

    private static (string Shipped, string Mods, string Derived, CultRecordKey Acme, CultRecordKey Rival, CultRecordKey AcmeShippedLine) CreateWorkspace(string root)
    {
        var gameData = Path.Combine(root, "GameData");
        var mods = Path.Combine(gameData, "Mods");
        var shipped = Path.Combine(gameData, "Aetheria.cc");
        var derived = Path.Combine(root, "Derived", "Aetheria.modded.cc");
        Directory.CreateDirectory(mods);

        CultRecordKey acme, rival, shippedLine;
        using (var cache = AetheriaStores.Open(shipped, catalogWritable: true))
        {
            cache.Upsert(new VerseGrammar { Revision = 1 });
            acme = cache.Upsert(new Faction { Name = "Acme", ShortName = "ACM" }).Key;
            rival = cache.Upsert(new Faction { Name = "Rival", ShortName = "RVL" }).Key;
            var hull = cache.Upsert(new HullData { Name = "Shipped Cruiser", Shape = ShipAuthoringTests.Fixture().Hull.Shape, Price = 500 });
            shippedLine = cache.Upsert(new FactionProductData
            {
                Name = "Acme Cruiser Line",
                Design = new CultRecordRef<CraftedItemData>(hull.Key),
                Manufacturer = new CultRecordRef<Faction>(acme)
            }).Key;
            cache.Upsert(new StationKindData { Name = "Depot" });
            cache.FlushAsync().Wait();
        }
        return (shipped, mods, derived, acme, rival, shippedLine);
    }

    private static void WriteGlbFromJson(string glbPath, JObject json, byte[] bin)
    {
        File.WriteAllBytes(glbPath, ShipFixture.Glb(json.ToString(Formatting.None), bin));
    }

    private static (JObject Json, byte[] Bin) ReadGlb(string glbPath)
    {
        var bytes = File.ReadAllBytes(glbPath);
        var jsonLen = (int)BitConverter.ToUInt32(bytes, 12);
        var json = JObject.Parse(Encoding.UTF8.GetString(bytes, 20, jsonLen));
        var at = 20 + jsonLen;
        byte[] bin = Array.Empty<byte>();
        if (at + 8 <= bytes.Length)
        {
            var binLen = (int)BitConverter.ToUInt32(bytes, at);
            bin = bytes.Skip(at + 8).Take(binLen).ToArray();
        }
        return (json, bin);
    }

    private static ShipJoint MakeJoint(string id, string parent, float[] axes, float[] min, float[] max) =>
        new ShipJoint { Id = id, Parent = parent, Axes = axes, Min = min, Max = max };

    // Builds a valid glTF 2.0 GLB with main scene, tetrahedron (mesh 0), +Z exhaust quad (mesh 1),
    // and -X exhaust quad (mesh 2, facing starboard in Sim / -X in glTF).
    private static byte[] BuildRichGlb(params (string Name, string Id, int Mesh, int Parent, float[] Translation, float[] Rotation, float[] Scale, string Role)[] nodes)
    {
        // Mesh 0: tetrahedron (12 verts); Mesh 1: +Z quad (4 verts, 6 indices); Mesh 2: -X quad (4 verts, 6 indices).
        var baseBin = ShipFixture.MeshBytes().ToList();
        while (baseBin.Count % 4 != 0) baseBin.Add(0);
        // -X facing quad in glTF (CCW seen from -X): (0,0,0), (0,0,1), (0,1,1), (0,1,0) -> normal (-1,0,0).
        var negXQuadPos = new[] { 0f, 0f, 0f, 0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f, 0f };
        var negXQuadIdx = new ushort[] { 0, 1, 2, 0, 2, 3 };
        var posOffset = baseBin.Count;
        baseBin.AddRange(negXQuadPos.SelectMany(BitConverter.GetBytes));
        var idxOffset = baseBin.Count;
        baseBin.AddRange(negXQuadIdx.SelectMany(BitConverter.GetBytes));
        while (baseBin.Count % 4 != 0) baseBin.Add(0);

        var childrenByParent = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        for (var i = 0; i < nodes.Length; i++)
        {
            if (nodes[i].Parent < 0) roots.Add(i);
            else
            {
                if (!childrenByParent.TryGetValue(nodes[i].Parent, out var list))
                    childrenByParent[nodes[i].Parent] = list = new List<int>();
                list.Add(i);
            }
        }

        var nodeArray = new JArray();
        for (var i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            var obj = new JObject { ["name"] = n.Name };
            if (n.Mesh >= 0) obj["mesh"] = n.Mesh;
            if (n.Translation != null) obj["translation"] = new JArray(n.Translation);
            if (n.Rotation != null) obj["rotation"] = new JArray(n.Rotation);
            if (n.Scale != null) obj["scale"] = new JArray(n.Scale);
            if (childrenByParent.TryGetValue(i, out var kids)) obj["children"] = new JArray(kids);
            var extras = new JObject();
            if (n.Id != null) extras["aetheria.id"] = n.Id;
            if (n.Role != null) extras["aetheria.role"] = n.Role;
            if (extras.Count > 0) obj["extras"] = extras;
            nodeArray.Add(obj);
        }

        var rootJson = new JObject
        {
            ["asset"] = new JObject { ["version"] = "2.0" },
            ["scene"] = 0,
            ["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(roots) }),
            ["nodes"] = nodeArray,
            ["meshes"] = new JArray(
                new JObject { ["primitives"] = new JArray(new JObject { ["attributes"] = new JObject { ["POSITION"] = 0 } }) },
                new JObject { ["primitives"] = new JArray(new JObject { ["attributes"] = new JObject { ["POSITION"] = 1 }, ["indices"] = 2 }) },
                new JObject { ["primitives"] = new JArray(new JObject { ["attributes"] = new JObject { ["POSITION"] = 3 }, ["indices"] = 4 }) }
            ),
            ["accessors"] = new JArray(
                new JObject { ["bufferView"] = 0, ["componentType"] = 5126, ["count"] = 12, ["type"] = "VEC3" },
                new JObject { ["bufferView"] = 1, ["componentType"] = 5126, ["count"] = 4, ["type"] = "VEC3" },
                new JObject { ["bufferView"] = 2, ["componentType"] = 5123, ["count"] = 6, ["type"] = "SCALAR" },
                new JObject { ["bufferView"] = 3, ["componentType"] = 5126, ["count"] = 4, ["type"] = "VEC3" },
                new JObject { ["bufferView"] = 4, ["componentType"] = 5123, ["count"] = 6, ["type"] = "SCALAR" }
            ),
            ["bufferViews"] = new JArray(
                new JObject { ["buffer"] = 0, ["byteOffset"] = 0, ["byteLength"] = 144 },
                new JObject { ["buffer"] = 0, ["byteOffset"] = 144, ["byteLength"] = 48 },
                new JObject { ["buffer"] = 0, ["byteOffset"] = 192, ["byteLength"] = 12 },
                new JObject { ["buffer"] = 0, ["byteOffset"] = posOffset, ["byteLength"] = 48 },
                new JObject { ["buffer"] = 0, ["byteOffset"] = idxOffset, ["byteLength"] = 12 }
            ),
            ["buffers"] = new JArray(new JObject { ["byteLength"] = baseBin.Count })
        };

        return ShipFixture.Glb(rootJson.ToString(Formatting.None), baseBin.ToArray());
    }

    // =========================================================================
    // P0 #1 + Sable P0 #3: Non-finite / negative ProductBin.Floor & cross-faction sabotage
    // =========================================================================

    [Fact]
    public void P0_1_NonFiniteAndNegativeProductBinFloor_QuarantinedByValidateBindAndCompose_BootSurvives()
    {
        var (shipped, mods, derived, acme, rival, shippedLine) = CreateWorkspace(_dir.Path);
        Environment.CurrentDirectory = _dir.Path;

        string WriteBinnedMod(string id, string hullName, float floor, CultRecordKey maker)
        {
            var pkgDir = ShipFixture.WritePackage(mods, id, hullName, tweak: p => p.Hull.Price = 100);
            var cc = Path.Combine(pkgDir, "ship.cc");
            using var cache = ShipAuthoringStore.Open(cc, writable: true);
            ShipAuthoringStore.WriteProduct(cache, id, new FactionProductData
            {
                Name = id + " tier",
                Design = new CultRecordRef<CraftedItemData>(ShipModCatalog.HullKey(id)),
                Manufacturer = new CultRecordRef<Faction>(maker),
                Bin = new ProductBin { Line = new CultRecordRef<FactionProductData>(shippedLine), Floor = floor }
            });
            cache.FlushAsync().Wait();
            return cc;
        }

        var goodCc = WriteBinnedMod("mod.goodbin", "Good Bin Hull", 0.5f, acme);
        var nanCc = WriteBinnedMod("mod.nanbin", "NaN Bin Hull", float.NaN, acme);
        var posInfCc = WriteBinnedMod("mod.posinfbin", "PosInf Bin Hull", float.PositiveInfinity, acme);
        var negInfCc = WriteBinnedMod("mod.neginfbin", "NegInf Bin Hull", float.NegativeInfinity, acme);
        var negFloorCc = WriteBinnedMod("mod.negbin", "Neg Bin Hull", -10f, acme);
        var crossFactionCc = WriteBinnedMod("mod.crossfaction", "Cross Faction Hull", 0f, rival);

        // validate accepts the sound package and refuses every poisoned bin package.
        Assert.Equal(0, RunCli("validate", goodCc).Code);
        foreach (var bad in new[] { nanCc, posInfCc, negInfCc, negFloorCc })
        {
            Assert.Contains("bin Floor", Assert.Throws<InvalidOperationException>(() => ShipAuthoringStore.Read(bad)).Message);
            var (code, _, err) = RunCli("validate", bad);
            Assert.Equal(1, code);
            Assert.Contains("bin Floor", err);
        }
        var (crossCode, _, crossErr) = RunCli("validate", crossFactionCc);
        Assert.Equal(1, crossCode);
        Assert.Contains("different manufacturer", crossErr);

        // Compose quarantines every bad mod while composing mod.goodbin, and AetheriaStores.Open boots cleanly!
        var composition = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.goodbin" }, composition.Included);
        Assert.Equal(
            new[] { "mod.crossfaction", "mod.nanbin", "mod.negbin", "mod.neginfbin", "mod.posinfbin" },
            composition.Excluded.Select(e => e.Package).OrderBy(p => p, StringComparer.Ordinal));

        using var booted = AetheriaStores.Open(derived);
        Assert.Contains(booted.GetAll<HullData>(), h => h.Name == "Good Bin Hull");
        Assert.DoesNotContain(booted.GetAll<HullData>(), h => h.Name == "NaN Bin Hull");
        Assert.DoesNotContain(booted.GetAll<HullData>(), h => h.Name == "Cross Faction Hull");
    }

    // =========================================================================
    // P0 #2: GLB main-scene reachability (scene / scenes)
    // =========================================================================

    [Fact]
    public void P0_2_GlbMainSceneReachability_RefusedWhenScenesMissingOrNodesOutsideMainScene()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);
        Environment.CurrentDirectory = _dir.Path;

        string WriteMutatedSceneMod(string id, Action<JObject> mutate)
        {
            var pkgDir = ShipFixture.WritePackage(mods, id, "Hull " + id);
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            mutate(json);
            WriteGlbFromJson(glbPath, json, bin);
            return Path.Combine(pkgDir, "ship.cc");
        }

        ShipFixture.WritePackage(mods, "mod.scenegood", "Scene Good");
        var noScenes = WriteMutatedSceneMod("mod.noscenes", j => { j.Remove("scene"); j.Remove("scenes"); });
        var noSceneIdx = WriteMutatedSceneMod("mod.nosceneidx", j => j.Remove("scene"));
        var oobScene = WriteMutatedSceneMod("mod.oobscene", j => j["scene"] = 5);
        var secondaryScene = WriteMutatedSceneMod("mod.secscene", j =>
        {
            // Move shield (node 2) from scenes[0] to scenes[1].
            j["scenes"] = new JArray(
                new JObject { ["nodes"] = new JArray(0, 1, 3, 4, 5, 6) },
                new JObject { ["nodes"] = new JArray(2) });
        });
        var orphanRoot = WriteMutatedSceneMod("mod.orphanroot", j =>
        {
            // Omit collider (node 1) from scenes[0].nodes entirely.
            j["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(0, 2, 3, 4, 5, 6) });
        });

        foreach (var bad in new[] { noScenes, noSceneIdx, oobScene, secondaryScene, orphanRoot })
        {
            Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(bad));
            Assert.Equal(1, RunCli("validate", bad).Code);
        }

        var composed = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.scenegood" }, composed.Included);
        Assert.Equal(5, composed.Excluded.Length);
    }

    // =========================================================================
    // Sable P0 #2: Unvalidated GLB node transforms
    // =========================================================================

    [Fact]
    public void SableP0_2_InvalidGlbNodeTransforms_ZeroScaleSingularNegativeScaleAndBadArraysRefused()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);

        string WriteMutatedTransformMod(string id, Action<JObject> mutate)
        {
            var pkgDir = ShipFixture.WritePackage(mods, id, "Hull " + id);
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            mutate(json);
            WriteGlbFromJson(glbPath, json, bin);
            return Path.Combine(pkgDir, "ship.cc");
        }

        static JObject NodeByName(JObject json, string name) =>
            (JObject)json["nodes"].Single(n => (string)n["name"] == name);

        var zeroScaleCollider = WriteMutatedTransformMod("mod.zeroscale", j => NodeByName(j, "collider")["scale"] = new JArray(0, 0, 0));
        var tinyScaleCollider = WriteMutatedTransformMod("mod.tinyscale", j => NodeByName(j, "collider")["scale"] = new JArray(1e-4, 1e-4, 1e-4));
        var singularMatrix = WriteMutatedTransformMod("mod.singularmat", j => NodeByName(j, "collider")["matrix"] = new JArray(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1));
        var negScaleCollider = WriteMutatedTransformMod("mod.negcollider", j => NodeByName(j, "collider")["scale"] = new JArray(-1, 1, 1));
        var emptyShieldScale = WriteMutatedTransformMod("mod.emptyshield", j => NodeByName(j, "shield")["scale"] = new JArray());
        var infShieldScale = WriteMutatedTransformMod("mod.infshield", j => NodeByName(j, "shield")["scale"] = new JArray(1, 1, double.PositiveInfinity));
        var zeroQuat = WriteMutatedTransformMod("mod.zeroquat", j => NodeByName(j, "collider")["rotation"] = new JArray(0, 0, 0, 0));
        var shortMatrix = WriteMutatedTransformMod("mod.shortmat", j => NodeByName(j, "collider")["matrix"] = new JArray(1, 0, 0));

        // Mirrored thruster emitter (-1, 1, 1) remains legal (ShipEmitterExhaustTests contract).
        var mirroredThruster = WriteMutatedTransformMod("mod.mirrorthruster", j => NodeByName(j, "thruster-port")["scale"] = new JArray(-1, 1, 1));
        Assert.NotNull(ShipModCatalog.ReadPackage(mirroredThruster));

        foreach (var bad in new[] { zeroScaleCollider, tinyScaleCollider, singularMatrix, negScaleCollider, emptyShieldScale, infShieldScale, zeroQuat, shortMatrix })
        {
            Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(bad));
        }

        // Also test zero-scale & negative-scale on an articulated hull-part node.
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1000, Behaviors = { new VelocityLimitData() } };
        var artZeroCc = ShipStarterCommand.Write(mods, "mod.artzero", "Art Zero", like, articulated: true);
        var artZeroGlb = Path.Combine(Path.GetDirectoryName(artZeroCc), "ship.glb");
        var (azJson, azBin) = ReadGlb(artZeroGlb);
        NodeByName(azJson, "wing.port")["scale"] = new JArray(0, 0, 0);
        WriteGlbFromJson(artZeroGlb, azJson, azBin);
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(artZeroCc));

        var composed = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.mirrorthruster" }, composed.Included);
        Assert.Equal(9, composed.Excluded.Length);
    }

    // =========================================================================
    // P0 #3: Fixed weapons, fixed thrusters, and radiators on articulated HullPartData
    // =========================================================================

    [Fact]
    public void P0_3_ArticulatedHullPart_AcceptsFixedMountsAndRadiator_RefusesDetached_AndRespectsPartBasisInBindExhaust()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);

        string WriteArticulatedWingPackage(string id, bool detachRadiatorToRoot, bool useRotatedBasis, bool exhaustMatchesRotatedBasis)
        {
            var pkgDir = Path.Combine(mods, id);
            Directory.CreateDirectory(pkgDir);

            // Part schematic basis: either identity (+X=U, +Z=V) or rotated 90° so +V points +X (starboard Sim -> -X glTF).
            var wingBasis = useRotatedBasis
                ? new PartSchematicBasis
                {
                    Origin = float3.zero,
                    AxisU = float3(0f, 0f, -1f),
                    AxisV = float3(1f, 0f, 0f),
                    Normal = float3(0f, 1f, 0f),
                    CellSize = 1f
                }
                : new PartSchematicBasis
                {
                    Origin = float3.zero,
                    AxisU = float3(1f, 0f, 0f),
                    AxisV = float3(0f, 0f, 1f),
                    Normal = float3(0f, 1f, 0f),
                    CellSize = 1f
                };

            var wingShape = new Shape(3, 1);
            wingShape.Cells[0, 0] = wingShape.Cells[1, 0] = wingShape.Cells[2, 0] = true;
            var hull = ShipAuthoringTests.Fixture().Hull;
            hull.Name = "Winged " + id;
            hull.Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(id));
            hull.Parts = new List<HullPartData>
            {
                new HullPartData
                {
                    Id = "wing.port",
                    Shape = wingShape,
                    Armor = 50f,
                    Slew = 45f,
                    SchematicBasis = wingBasis,
                    Hardpoints = new List<HardpointData>
                    {
                        // Fixed weapon (FiringArc = 0), fixed thruster (FiringArc = 0), and radiator on the wing!
                        new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "wing.laser", FiringArc = 0f, Rotation = ItemRotation.None },
                        new HardpointData { Type = HardpointType.Thruster, Position = new int2(1, 0), Shape = new Shape(), Transform = "wing.thruster", FiringArc = 0f, Rotation = ItemRotation.None },
                        new HardpointData { Type = HardpointType.Radiator, Position = new int2(2, 0), Shape = new Shape(), Transform = "wing.rad", Rotation = ItemRotation.None }
                    }
                }
            };

            var visual = ShipAuthoringTests.Fixture().Visual;
            visual.Id = id;
            visual.ModelAsset = "wing.glb";
            visual.Joints = new List<ShipJoint>
            {
                MakeJoint("joint.wing.port", null, new[] { 0f, 0f, 1f }, new[] { -45f }, new[] { 45f })
            };
            visual.Anchors.Add(new ShipAnchor { Id = "wing.port", Role = "hull-part", ModelNodeId = "wing.port", Joint = "joint.wing.port" });
            visual.Anchors.Add(new ShipAnchor { Id = "wing.laser", Role = "weapon-mount", ModelNodeId = "wing.laser", Joint = "joint.wing.port" });
            visual.Anchors.Add(new ShipAnchor { Id = "wing.laser.m", Role = "weapon-muzzle", ModelNodeId = "wing.laser.m", ParentId = "wing.laser", Order = 1 });
            visual.Anchors.Add(new ShipAnchor { Id = "wing.thruster", Role = "thruster-emitter", ModelNodeId = "wing.thruster", Joint = "joint.wing.port" });
            visual.Anchors.Add(new ShipAnchor
            {
                Id = "wing.rad",
                Role = "radiator-mesh",
                ModelNodeId = "wing.rad",
                Joint = detachRadiatorToRoot ? null : "joint.wing.port"
            });

            var thrusterMesh = (useRotatedBasis && exhaustMatchesRotatedBasis) ? 2 : 1; // mesh 2 faces -X glTF, mesh 1 faces +Z glTF
            var glbBytes = BuildRichGlb(
                ("map", "map", 0, -1, null, null, null, "map-icon"),
                ("collider", "collider", 0, -1, null, null, null, "hull-collider"),
                ("shield", "shield", -1, -1, null, null, new[] { 4f, 4f, 4f }, "shield"),
                ("tractor", "tractor", -1, -1, null, null, null, "tractor"),
                ("thruster-port", "thruster-port", 1, -1, null, null, null, "thruster-emitter"),
                ("joint.wing.port", "joint.wing.port", -1, -1, new[] { 2f, 0f, 0f }, null, null, "joint"),
                ("wing.port", "wing.port", 0, 5, null, null, null, "hull-part"),
                ("wing.laser", "wing.laser", 0, 6, null, null, null, "weapon-mount"),
                ("wing.laser.m", "wing.laser.m", -1, 7, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle"),
                ("wing.thruster", "wing.thruster", thrusterMesh, 6, null, null, null, "thruster-emitter"),
                ("wing.rad", "wing.rad", 0, detachRadiatorToRoot ? -1 : 6, null, null, null, "radiator-mesh")
            );
            File.WriteAllBytes(Path.Combine(pkgDir, "wing.glb"), glbBytes);

            var cc = Path.Combine(pkgDir, "ship.cc");
            using (var cache = ShipAuthoringStore.Open(cc, writable: true))
            {
                ShipAuthoringStore.Write(cache, hull, visual);
                cache.FlushAsync().Wait();
            }
            return cc;
        }

        // 1. Valid articulated wing with fixed weapon, fixed thruster, and radiator parented under wing.port:
        var validCc = WriteArticulatedWingPackage("mod.wingvalid", detachRadiatorToRoot: false, useRotatedBasis: false, exhaustMatchesRotatedBasis: false);
        var pkg = ShipModCatalog.ReadPackage(validCc);
        var plan = ShipModPlan.Build(pkg.Hull, pkg.Visual);
        // Passive fixed weapon on wing.port must NOT appear in plan.Rigs or hitModel.WeaponJoints!
        Assert.Empty(plan.Rigs);
        Assert.Single(plan.Parts);
        var hitModel = ShipModCatalog.BuildHitModel(pkg.Hull, pkg.Visual, pkg.ModelPath, pkg.NodeIndices, 1f);
        Assert.Empty(hitModel.WeaponJoints);
        Assert.Contains(hitModel.Mounts, m => m.AnchorId == "wing.rad" && m.PartIndex == 1);
        Assert.Contains(hitModel.Mounts, m => m.AnchorId == "wing.thruster" && m.PartIndex == 1);
        Assert.Contains(hitModel.Mounts, m => m.AnchorId == "wing.laser" && m.PartIndex == 1);

        // 2. Detaching wing.rad to Ship Root (Joint = null) is refused by Validate & ReadPackage (prevents visual/hitbox desync).
        var detachedCc = WriteArticulatedWingPackage("mod.wingdetached", detachRadiatorToRoot: true, useRotatedBasis: false, exhaustMatchesRotatedBasis: false);
        Assert.Contains("must ride its root joint", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(detachedCc)).Message);

        // 3. BindExhaust respects part.SchematicBasis: rotated wing basis expects -X glTF exhaust (mesh 2), refuses +Z exhaust (mesh 1)!
        var rotatedGoodCc = WriteArticulatedWingPackage("mod.wingrotgood", detachRadiatorToRoot: false, useRotatedBasis: true, exhaustMatchesRotatedBasis: true);
        Assert.NotNull(ShipModCatalog.ReadPackage(rotatedGoodCc));
        var rotatedBadCc = WriteArticulatedWingPackage("mod.wingrotbad", detachRadiatorToRoot: false, useRotatedBasis: true, exhaustMatchesRotatedBasis: false);
        Assert.Contains("thruster emitter wing.thruster", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(rotatedBadCc)).Message);

        var composed = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.wingrotgood", "mod.wingvalid" }, composed.Included.OrderBy(x => x, StringComparer.Ordinal));
    }

    // =========================================================================
    // P0 #4: 2-axis turrets slew at runtime & rotated joint nodes are refused
    // =========================================================================

    [Fact]
    public void P0_4_TwoAxisTurretSlewsYawJointTowardAim_AndDoesNotClobberParentWing()
    {
        var mods = Path.Combine(_dir.Path, "Mods");
        Directory.CreateDirectory(mods);
        const string shipId = "mod.twoaxis";
        var pkgDir = Path.Combine(mods, shipId);
        Directory.CreateDirectory(pkgDir);

        var hullShape = new Shape(3, 3);
        foreach (var c in hullShape.AllCoordinates) hullShape[c] = true;
        var wingShape = new Shape(2, 2);
        foreach (var c in wingShape.AllCoordinates) wingShape[c] = true;

        var hull = new HullData
        {
            Name = "TwoAxis Hull",
            HullType = HullType.Ship,
            Shape = hullShape,
            Mass = 100f,
            Durability = 500f,
            Armor = 20f,
            Visual = new CultRecordRef<ShipAuthoring>(ShipModCatalog.AuthoringKey(shipId)),
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Thruster, Position = new int2(0, 0), Shape = new Shape(), Transform = "thruster.port" },
                new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 1), Shape = new Shape(), Transform = "gun.core", Rotation = ItemRotation.None, FiringArc = 360f }
            },
            Parts =
            {
                new HullPartData
                {
                    Id = "wing.port",
                    Shape = wingShape,
                    Armor = 20f,
                    Slew = 30f,
                    SchematicBasis = new PartSchematicBasis { Origin = float3.zero, AxisU = float3(1, 0, 0), AxisV = float3(0, 0, 1), Normal = float3(0, 1, 0), CellSize = 1f },
                    Hardpoints =
                    {
                        new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun.wing", Rotation = ItemRotation.None, FiringArc = 180f }
                    }
                }
            },
            Behaviors = { new VelocityLimitData() }
        };

        var visual = new ShipAuthoring
        {
            Id = shipId,
            ModelAsset = "turret.glb",
            Joints =
            {
                // Core 2-axis turret: turret.yaw (Y) -> turret.pitch (X) -> gun.core
                MakeJoint("turret.yaw", null, new[] { 0f, 1f, 0f }, new[] { -180f }, new[] { 180f }),
                MakeJoint("turret.pitch", "turret.yaw", new[] { 1f, 0f, 0f }, new[] { -20f }, new[] { 60f }),
                // Articulated wing + 2-axis wing turret: joint.wing.port (Z) -> wing.port -> wing.yaw (Y) -> wing.pitch (X) -> gun.wing
                MakeJoint("joint.wing.port", null, new[] { 0f, 0f, 1f }, new[] { -60f }, new[] { 60f }),
                MakeJoint("wing.yaw", "joint.wing.port", new[] { 0f, 1f, 0f }, new[] { -90f }, new[] { 90f }),
                MakeJoint("wing.pitch", "wing.yaw", new[] { 1f, 0f, 0f }, new[] { -15f }, new[] { 45f })
            },
            Anchors =
            {
                new ShipAnchor { Id = "map", Role = "map-icon", ModelNodeId = "map" },
                new ShipAnchor { Id = "collider", Role = "hull-collider", ModelNodeId = "collider" },
                new ShipAnchor { Id = "shield", Role = "shield", ModelNodeId = "shield" },
                new ShipAnchor { Id = "tractor", Role = "tractor", ModelNodeId = "tractor" },
                new ShipAnchor { Id = "thruster.port", Role = "thruster-emitter", ModelNodeId = "thruster-port" },
                new ShipAnchor { Id = "gun.core", Role = "weapon-mount", ModelNodeId = "gun.core", Joint = "turret.pitch" },
                new ShipAnchor { Id = "gun.core.m", Role = "weapon-muzzle", ModelNodeId = "gun.core.m", ParentId = "gun.core", Order = 1 },
                new ShipAnchor { Id = "wing.port", Role = "hull-part", ModelNodeId = "wing.port", Joint = "joint.wing.port" },
                new ShipAnchor { Id = "gun.wing", Role = "weapon-mount", ModelNodeId = "gun.wing", Joint = "wing.pitch" },
                new ShipAnchor { Id = "gun.wing.m", Role = "weapon-muzzle", ModelNodeId = "gun.wing.m", ParentId = "gun.wing", Order = 1 }
            }
        };

        var glbBytes = BuildRichGlb(
            ("map", "map", 0, -1, null, null, null, "map-icon"),
            ("collider", "collider", 0, -1, null, null, null, "hull-collider"),
            ("shield", "shield", -1, -1, null, null, new[] { 5f, 5f, 5f }, "shield"),
            ("tractor", "tractor", -1, -1, null, null, null, "tractor"),
            ("thruster-port", "thruster-port", 1, -1, null, null, null, "thruster-emitter"),
            ("turret.yaw", "turret.yaw", -1, -1, null, null, null, "joint"),
            ("turret.pitch", "turret.pitch", -1, 5, null, null, null, "joint"),
            ("gun.core", "gun.core", -1, 6, null, null, null, "weapon-mount"),
            ("gun.core.m", "gun.core.m", -1, 7, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle"),
            ("joint.wing.port", "joint.wing.port", -1, -1, new[] { 2f, 0f, 0f }, null, null, "joint"),
            ("wing.port", "wing.port", 0, 9, null, null, null, "hull-part"),
            ("wing.yaw", "wing.yaw", -1, 10, null, null, null, "joint"),
            ("wing.pitch", "wing.pitch", -1, 11, null, null, null, "joint"),
            ("gun.wing", "gun.wing", -1, 12, null, null, null, "weapon-mount"),
            ("gun.wing.m", "gun.wing.m", -1, 13, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle")
        );
        File.WriteAllBytes(Path.Combine(pkgDir, "turret.glb"), glbBytes);
        var cc = Path.Combine(pkgDir, "ship.cc");
        using (var store = ShipAuthoringStore.Open(cc, writable: true))
        {
            ShipAuthoringStore.Write(store, hull, visual);
            store.FlushAsync().Wait();
        }

        var pkg = ShipModCatalog.ReadPackage(cc);
        var hitModel = ShipModCatalog.BuildHitModel(pkg.Hull, pkg.Visual, pkg.ModelPath, pkg.NodeIndices, 1f);
        Assert.Contains(hitModel.WeaponJoints, w => w.JointId == "turret.yaw" && w.HardpointTransform == "gun.core");
        Assert.Contains(hitModel.WeaponJoints, w => w.JointId == "wing.yaw" && w.HardpointTransform == "gun.wing");
        Assert.DoesNotContain(hitModel.WeaponJoints, w => w.JointId == "joint.wing.port");

        // Tick Entity.Update with starboard Aim (+X): both 2-axis turrets must slew to -90 deg while wing joint holds 25 deg.
        var catalogPath = Path.Combine(_dir.Path, "twoaxis-sim.cc");
        using var cache = AetheriaStores.Open(catalogPath, catalogWritable: true);
        cache.Upsert(pkg.Hull);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TwoAxisTest", Owner = null }, null);
        items.RegisterHitModel(pkg.Hull, hitModel);

        var hullItem = (EquippableItem)items.CreateInstance(items.CreateLot(pkg.Hull, default, 1f));
        var ship = new Ship(items, zone, hullItem, TestCatalog.TestSettings().DefaultEntitySettings);
        zone.Admit(ship, piloted: false);
        ship.Direction = float2(0f, 1f);
        ship.SetJointPose("joint.wing.port", 25f);
        ship.Aim = float3(1f, 0f, 0f); // 90° starboard -> desired yaw = -90°

        for (var i = 0; i < 60; i++) ship.Update(0.1f);

        Assert.Equal(-90f, ship.GetJointPose("turret.yaw")[0], 1);
        Assert.Equal(-90f, ship.GetJointPose("wing.yaw")[0], 1);
        Assert.Equal(25f, ship.GetJointPose("joint.wing.port")[0], 2);

        // Two sibling pitch-only mounts sharing a single undriven yaw joint must be refused by Validate
        // (cannot claim exclusive yaw reach from a shared joint).
        var sharedShip = ShipAuthoringTests.Fixture();
        var s = new Shape(3, 1);
        s.Cells[0, 0] = s.Cells[1, 0] = s.Cells[2, 0] = true;
        sharedShip.Hull.Shape = s;
        sharedShip.Hull.Hardpoints[0].Position = new int2(2, 0);
        sharedShip.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "g0", FiringArc = 90f });
        sharedShip.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(1, 0), Shape = new Shape(), Transform = "g1", FiringArc = 90f });
        sharedShip.Visual.Joints.Add(MakeJoint("shared.yaw", null, new[] { 0f, 1f, 0f }, new[] { -180f }, new[] { 180f }));
        sharedShip.Visual.Joints.Add(MakeJoint("pitch.a", "shared.yaw", new[] { 1f, 0f, 0f }, new[] { -20f }, new[] { 60f }));
        sharedShip.Visual.Joints.Add(MakeJoint("pitch.b", "shared.yaw", new[] { 1f, 0f, 0f }, new[] { -20f }, new[] { 60f }));
        sharedShip.Visual.Anchors.Add(new ShipAnchor { Id = "g0", Role = "weapon-mount", ModelNodeId = "g0", Joint = "pitch.a" });
        sharedShip.Visual.Anchors.Add(new ShipAnchor { Id = "g0.m", Role = "weapon-muzzle", ModelNodeId = "g0.m", ParentId = "g0" });
        sharedShip.Visual.Anchors.Add(new ShipAnchor { Id = "g1", Role = "weapon-mount", ModelNodeId = "g1", Joint = "pitch.b" });
        sharedShip.Visual.Anchors.Add(new ShipAnchor { Id = "g1.m", Role = "weapon-muzzle", ModelNodeId = "g1.m", ParentId = "g1" });
        Assert.Contains("reaches 0 degrees of yaw", Assert.Throws<InvalidOperationException>(sharedShip.Validate).Message);
    }

    [Fact]
    public void P0_4_RotatedJointNodeConflictingWithShipRootAxes_RefusedByBind_WhileAxisAlignedAccepted()
    {
        var mods = Path.Combine(_dir.Path, "Mods");
        Directory.CreateDirectory(mods);

        string WriteJointRotMod(string id, float[] jointRotQuat, float[] axis)
        {
            var pkgDir = Path.Combine(mods, id);
            Directory.CreateDirectory(pkgDir);
            var ship = ShipAuthoringTests.Fixture();
            ship.WithId(id);
            ship.Visual.ModelAsset = "rot.glb";
            ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun", FiringArc = 90f });
            ship.Visual.Joints.Add(MakeJoint("j.turret", null, axis, new[] { -45f }, new[] { 45f }));
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun", Role = "weapon-mount", ModelNodeId = "gun", Joint = "j.turret" });
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun.m", Role = "weapon-muzzle", ModelNodeId = "gun.m", ParentId = "gun" });

            var glb = BuildRichGlb(
                ("map", "map", 0, -1, null, null, null, "map-icon"),
                ("collider", "collider", 0, -1, null, null, null, "hull-collider"),
                ("shield", "shield", -1, -1, null, null, new[] { 4f, 4f, 4f }, "shield"),
                ("tractor", "tractor", -1, -1, null, null, null, "tractor"),
                ("thruster-port", "thruster-port", 1, -1, null, null, null, "thruster-emitter"),
                ("j.turret", "j.turret", -1, -1, null, jointRotQuat, null, "joint"),
                ("gun", "gun", -1, 5, null, null, null, "weapon-mount"),
                ("gun.m", "gun.m", -1, 6, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle")
            );
            File.WriteAllBytes(Path.Combine(pkgDir, "rot.glb"), glb);
            var cc = Path.Combine(pkgDir, "ship.cc");
            using (var store = ShipAuthoringStore.Open(cc, writable: true))
            {
                ShipAuthoringStore.Write(store, ship.Hull, ship.Visual);
                store.FlushAsync().Wait();
            }
            return cc;
        }

        // Upside-down ventral turret (180° around Z): local +Y points along Ship Root -Y (dot = -1) -> REFUSED.
        var upsideDownCc = WriteJointRotMod("mod.ventral", new[] { 0f, 0f, 1f, 0f }, new[] { 0f, 1f, 0f });
        Assert.Contains("away from Ship Root space", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(upsideDownCc)).Message);

        // Tilted 45° around X: local +Y tilts 45° from Ship Root +Y (dot = 0.707) -> REFUSED.
        var tiltedCc = WriteJointRotMod("mod.tilted", new[] { MathF.Sin(MathF.PI / 8f), 0f, 0f, MathF.Cos(MathF.PI / 8f) }, new[] { 0f, 1f, 0f });
        Assert.Contains("away from Ship Root space", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(tiltedCc)).Message);

        // Pre-rotated 90° around its OWN yaw axis +Y: local +Y == Ship Root +Y (dot = +1) -> ACCEPTED!
        var ownAxisRotCc = WriteJointRotMod("mod.aligned", new[] { 0f, MathF.Sin(MathF.PI / 4f), 0f, MathF.Cos(MathF.PI / 4f) }, new[] { 0f, 1f, 0f });
        Assert.NotNull(ShipModCatalog.ReadPackage(ownAxisRotCc));
    }

    // =========================================================================
    // P1 #6: validate/Compose parity on Facility & Kind, symlinks, null lists, trailing-slash Compose
    // =========================================================================

    [Fact]
    public void P1_6_ValidateMatchesCompose_OnFacilityHardpoints_NullLists_Symlinks_AndTrailingSlashCompose()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);
        Environment.CurrentDirectory = _dir.Path;

        // 1. Ship hull with Facility hardpoint on Core -> refused by BOTH validate AND Compose.
        var coreFacDir = ShipFixture.WritePackage(mods, "mod.corefac", "CoreFac Hull", tweak: p =>
        {
            var shape = new Shape(3, 1);
            shape.Cells[0, 0] = shape.Cells[1, 0] = shape.Cells[2, 0] = true;
            p.Hull.Shape = shape;
            p.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Facility, Position = new int2(2, 0), Shape = new Shape(), Transform = "fac.core" });
        });
        var coreFacCc = Path.Combine(coreFacDir, "ship.cc");
        var (cfCode, _, cfErr) = RunCli("validate", coreFacCc);
        Assert.Equal(1, cfCode);
        Assert.Contains("Facility", cfErr);

        // 2. Ship hull with Facility hardpoint on an articulated HullPartData -> refused by BOTH validate AND Compose.
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1000, Behaviors = { new VelocityLimitData() } };
        var partFacCc = ShipStarterCommand.Write(mods, "mod.partfac", "PartFac Hull", like, articulated: true);
        var (pfHull, pfShip, _) = ShipAuthoringStore.Load(partFacCc);
        pfHull.Parts[0].Hardpoints[0].Type = HardpointType.Facility;
        using (var store = ShipAuthoringStore.Open(partFacCc, writable: true))
        {
            ShipAuthoringStore.Write(store, pfHull, pfShip);
            store.FlushAsync().Wait();
        }
        var (pfCode, _, pfErr) = RunCli("validate", partFacCc);
        Assert.Equal(1, pfCode);
        Assert.Contains("Facility", pfErr);

        // 3. Ship hull with Station Kind -> refused by BOTH validate AND Compose.
        var shipKindDir = ShipFixture.WritePackage(mods, "mod.shipkind", "ShipKind Hull", tweak: p =>
            p.Hull.Kind = new CultRecordRef<StationKindData>(new CultRecordKey("station-kind:depot")));
        var shipKindCc = Path.Combine(shipKindDir, "ship.cc");
        var (skCode, _, skErr) = RunCli("validate", shipKindCc);
        Assert.Equal(1, skCode);
        Assert.Contains("only a station hull has one", skErr);

        // 4. Valid unoffered ship with null Hardpoints and null SchematicLines -> validate & regenerate succeed without NRE!
        var nullListDir = ShipFixture.WritePackage(mods, "mod.nulllist", "NullList Hull", tweak: p =>
        {
            p.Hull.Hardpoints = null;
            p.Visual.SchematicLines = null;
            p.Visual.Anchors.RemoveAll(a => a.Role == "thruster-emitter" || a.Role == "weapon-mount" || a.Role == "weapon-muzzle");
        });
        var nullListCc = Path.Combine(nullListDir, "ship.cc");
        var (nlValCode, nlValOut, nlValErr) = RunCli("validate", nullListCc);
        Assert.True(nlValCode == 0, $"validate failed on null-list ship: {nlValErr}");
        Assert.Contains("0 hardpoints", nlValOut);
        Assert.Contains("0 lines", nlValOut);
        var (nlRegCode, nlRegOut, nlRegErr) = RunCli("regenerate", nullListCc);
        Assert.True(nlRegCode == 0, $"regenerate failed on null-list ship: {nlRegErr}");
        Assert.Contains("0 hardpoints", nlRegOut);

        // 5. Trailing slash on modsRoot must NEVER bypass Compose's overwrite guard!
        var modsWithSlash = mods + Path.DirectorySeparatorChar;
        var beforeBytes = File.ReadAllBytes(nullListCc);
        Assert.Contains("cannot replace a mod source or asset", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.Compose(shipped, nullListCc, modsWithSlash)).Message);
        Assert.Contains("cannot replace a mod source or asset", Assert.Throws<InvalidOperationException>(() =>
            ShipModCatalog.Compose(shipped, nullListCc, mods + "/")).Message);
        Assert.Equal(beforeBytes, File.ReadAllBytes(nullListCc));

        // Compose excludes all three Facility/Kind ships and includes mod.nulllist cleanly.
        var composed = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.nulllist" }, composed.Included);
        Assert.Equal(
            new[] { "mod.corefac", "mod.partfac", "mod.shipkind" },
            composed.Excluded.Select(e => e.Package).OrderBy(p => p, StringComparer.Ordinal));

        // 6. Symlinked ship.cc refused by validate (when host permits symlinks).
        var linkDir = Path.Combine(mods, "mod.symcc");
        Directory.CreateDirectory(linkDir);
        File.Copy(Path.Combine(nullListDir, "skiff.glb"), Path.Combine(linkDir, "skiff.glb"));
        var linkedCc = Path.Combine(linkDir, "ship.cc");
        var createdLink = true;
        try { File.CreateSymbolicLink(linkedCc, nullListCc); }
        catch { createdLink = false; }
        if (createdLink)
        {
            var (symCode, _, symErr) = RunCli("validate", linkedCc);
            Assert.Equal(1, symCode);
            Assert.Contains("symlink or reparse point", symErr);
        }
    }

    // =========================================================================
    // P1 #7 & P2 #10: ShipAuthoringPush clears stale joints & CoreBasis, handles missing game root
    // =========================================================================

    [Fact]
    public void P1_7_PushClearsStaleJointsAndCoreBasis_AndHandlesMissingGameRootWithoutCrash()
    {
        // Run outside any game root (no GameData/Aetheria.cc in _dir or ancestors).
        var outsideMods = Path.Combine(_dir.Path, "IsolatedMods");
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1000, Behaviors = { new VelocityLimitData() } };
        var cc = ShipStarterCommand.Write(outsideMods, "mod.clearable", "Clearable", like, articulated: true);

        static JObject ParseNoDate(string jsonText)
        {
            using var reader = new JsonTextReader(new StringReader(jsonText)) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(reader);
        }

        string OpenJson()
        {
            var sw = new StringWriter();
            Assert.Equal(0, ShipAuthoringPush.Open(cc, sw));
            return sw.ToString();
        }

        (int Code, JObject Outcome) PushJson(string body, bool apply)
        {
            var sw = new StringWriter();
            var code = ShipAuthoringPush.Push(cc, new StringReader(body), apply, sw);
            var lines = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
            return (code, ParseNoDate(lines.Last()));
        }

        // 1. Set CoreBasis, then explicitly clear CoreBasis to null!
        var req1 = ParseNoDate(OpenJson());
        req1["coreBasis"] = new JObject
        {
            ["origin"] = new JArray(0, 0, 0),
            ["axisU"] = new JArray(1, 0, 0),
            ["axisV"] = new JArray(0, 0, 1),
            ["normal"] = new JArray(0, 1, 0),
            ["cellSize"] = 1.0
        };
        Assert.Equal(0, PushJson(req1.ToString(), apply: true).Code);
        Assert.NotNull(ShipAuthoringStore.Load(cc).Hull.CoreBasis);

        var req2 = ParseNoDate(OpenJson());
        req2["coreBasis"] = JValue.CreateNull();
        var (clearBasisCode, clearBasisOutcome) = PushJson(req2.ToString(), apply: true);
        Assert.Equal(0, clearBasisCode);
        Assert.Equal("applied", (string)clearBasisOutcome["outcome"]);
        Assert.Null(ShipAuthoringStore.Load(cc).Hull.CoreBasis);

        // 2. Explicitly clear anchor joint ("" and null) and clear joints ([]), simulating Blender Package Ship after deleting last joint!
        var req3 = ParseNoDate(OpenJson());
        var wingAnchor = req3["visual"]["anchors"].First(a => (string)a["id"] == "wing.port");
        wingAnchor["joint"] = "";
        req3["joints"] = new JArray();
        var (clearJointCode, clearJointOutcome) = PushJson(req3.ToString(), apply: true);
        Assert.Equal(0, clearJointCode);
        Assert.Equal("applied", (string)clearJointOutcome["outcome"]);
        var (_, shipAfterClear, _) = ShipAuthoringStore.Load(cc);
        Assert.Empty(shipAfterClear.Joints);
        Assert.Null(shipAfterClear.Anchors.Single(a => a.Id == "wing.port").Joint);

        // Also verify explicit JSON null on anchor "joint" and "joints" clears stored values cleanly.
        var reqSetBack = ParseNoDate(OpenJson());
        reqSetBack["visual"]["anchors"].First(a => (string)a["id"] == "wing.port")["joint"] = "joint.wing.port";
        reqSetBack["joints"] = new JArray(new JObject
        {
            ["id"] = "joint.wing.port",
            ["parent"] = JValue.CreateNull(),
            ["axes"] = new JArray(0f, 0f, 1f),
            ["min"] = new JArray(-45f),
            ["max"] = new JArray(45f)
        });
        Assert.Equal(0, PushJson(reqSetBack.ToString(), apply: true).Code);
        Assert.Equal("joint.wing.port", ShipAuthoringStore.Load(cc).Visual.Anchors.Single(a => a.Id == "wing.port").Joint);

        var reqClearNull = ParseNoDate(OpenJson());
        reqClearNull["visual"]["anchors"].First(a => (string)a["id"] == "wing.port")["joint"] = JValue.CreateNull();
        reqClearNull["joints"] = JValue.CreateNull();
        Assert.Equal(0, PushJson(reqClearNull.ToString(), apply: true).Code);
        var (_, shipAfterNullClear, _) = ShipAuthoringStore.Load(cc);
        Assert.Empty(shipAfterNullClear.Joints);
        Assert.Null(shipAfterNullClear.Anchors.Single(a => a.Id == "wing.port").Joint);

        // 3. Station package outside a game root produces a clean JSON refused verdict (no unhandled DirectoryNotFoundException).
        var stationDir = ShipFixture.WritePackage(outsideMods, "mod.outstation", "Out Station", tweak: p => p.Hull.HullType = HullType.Station);
        var stationCc = Path.Combine(stationDir, "ship.cc");
        Environment.CurrentDirectory = _dir.Path;
        var stSw = new StringWriter();
        Assert.Equal(0, ShipAuthoringPush.Open(stationCc, stSw));
        var stOut = new StringWriter();
        var stCode = ShipAuthoringPush.Push(stationCc, new StringReader(stSw.ToString()), apply: false, stOut);
        Assert.Equal(0, stCode);
        var stOutcome = ParseNoDate(stOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Last());
        Assert.StartsWith("refused: ", (string)stOutcome["verdict"]);
    }

    // =========================================================================
    // P1 #8: ItemManager.GetHitModel clean diagnostic on hot-edited GLBs & logging on null ModsRoot
    // =========================================================================

    [Fact]
    public void P1_8_ItemManagerGetHitModel_HotEditedGlbThrowsCleanDiagnosticInsteadOfKeyNotFoundException()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);
        var like = new HullData { Name = "Like", HullType = HullType.Ship, Mass = 1000, Behaviors = { new VelocityLimitData() } };
        var artCc = ShipStarterCommand.Write(mods, "mod.hotedit", "HotEdit Hull", like, articulated: true);
        var composed = ShipModCatalog.Compose(shipped, derived, mods);
        Assert.Equal(new[] { "mod.hotedit" }, composed.Included);

        using var catalog = AetheriaStores.Open(derived);
        var modHull = catalog.Get<HullData>(ShipModCatalog.HullKey("mod.hotedit"));
        var modVisual = catalog.Get<ShipAuthoring>(ShipModCatalog.AuthoringKey("mod.hotedit"));
        var glbPath = Path.Combine(mods, "mod.hotedit", "ship.glb");
        var originalBytes = File.ReadAllBytes(glbPath);

        // 1. Null ModsRoot logs an explicit fallback diagnostic instead of silently swallowing the downgrade.
        var logs = new List<string>();
        var noModsItems = new ItemManager(1u, catalog, new ProvenanceLedger(), TestCatalog.TestSettings(), logs.Add, modsRoot: null);
        var fallback = noModsItems.GetHitModel(modHull);
        Assert.NotNull(fallback);
        Assert.Contains(logs, line => line.Contains("ModsRoot is unset", StringComparison.Ordinal));

        // 2. Hot-edit GLB on disk: rename joint node -> GetHitModel throws clean InvalidOperationException (never raw KeyNotFoundException).
        var (json1, bin1) = ReadGlb(glbPath);
        json1["nodes"].Single(n => (string)n["extras"]?["aetheria.id"] == "joint.wing.port")["extras"]["aetheria.id"] = "joint.renamed";
        WriteGlbFromJson(glbPath, json1, bin1);

        var items1 = new ItemManager(1u, catalog, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { }, modsRoot: mods);
        var ex1 = Assert.Throws<InvalidOperationException>(() => items1.GetHitModel(modHull));
        Assert.Contains("joint.wing.port", ex1.Message);

        // Direct BuildHitModel with stale nodeIndices also throws clean InvalidOperationException (never raw KeyNotFoundException).
        var staleIndices = ShipModCatalog.ReadNodeIds(glbPath).ToDictionary(kv => kv.Key, kv => kv.Value.Index, StringComparer.Ordinal);
        var exDirect = Assert.Throws<InvalidOperationException>(() => ShipModCatalog.BuildHitModel(modHull, modVisual, glbPath, staleIndices, 1f));
        Assert.Contains("joint.wing.port", exDirect.Message);

        // 3. Hot-edit GLB on disk: inject singular scale [0,0,0] on hull-collider -> GetHitModel refuses cleanly.
        File.WriteAllBytes(glbPath, originalBytes);
        var (json2, bin2) = ReadGlb(glbPath);
        json2["nodes"].Single(n => (string)n["extras"]?["aetheria.id"] == "collider")["scale"] = new JArray(0, 0, 0);
        WriteGlbFromJson(glbPath, json2, bin2);

        var items2 = new ItemManager(1u, catalog, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { }, modsRoot: mods);
        var ex2 = Assert.Throws<InvalidOperationException>(() => items2.GetHitModel(modHull));
        Assert.Contains("collider", ex2.Message);
    }

    // =========================================================================
    // Soul HOLD P1 #1: BindRig rejects non-uniform scale on joint nodes & ancestors
    // =========================================================================

    [Fact]
    public void SoulHold_P1_1_BindRigRejectsNonUniformScaleOnJointAndAncestor()
    {
        var (_, mods, _, _, _, _) = CreateWorkspace(_dir.Path);

        string WriteJointScaleMod(string id, float[] ancestorScale, float[] jointScale)
        {
            var pkgDir = Path.Combine(mods, id);
            Directory.CreateDirectory(pkgDir);
            var ship = ShipAuthoringTests.Fixture();
            ship.WithId(id);
            ship.Visual.ModelAsset = "scale.glb";
            ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun", FiringArc = 90f });
            ship.Visual.Joints.Add(MakeJoint("j.turret", null, new[] { 0f, 1f, 0f }, new[] { -60f }, new[] { 60f }));
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun", Role = "weapon-mount", ModelNodeId = "gun", Joint = "j.turret" });
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun.m", Role = "weapon-muzzle", ModelNodeId = "gun.m", ParentId = "gun" });
            var glb = BuildRichGlb(
                ("map", "map", 0, -1, null, null, null, "map-icon"),
                ("collider", "collider", 0, -1, null, null, null, "hull-collider"),
                ("shield", "shield", -1, -1, null, null, new[] { 4f, 4f, 4f }, "shield"),
                ("tractor", "tractor", -1, -1, null, null, null, "tractor"),
                ("thruster-port", "thruster-port", 1, -1, null, null, null, "thruster-emitter"),
                ("AncHelper", null, -1, -1, null, null, ancestorScale, null),
                ("j.turret", "j.turret", -1, 5, new[] { 0f, 0f, 1f }, null, jointScale, "joint"),
                ("gun", "gun", -1, 6, null, null, null, "weapon-mount"),
                ("gun.m", "gun.m", -1, 7, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle"));
            File.WriteAllBytes(Path.Combine(pkgDir, "scale.glb"), glb);
            var cc = Path.Combine(pkgDir, "ship.cc");
            using (var store = ShipAuthoringStore.Open(cc, writable: true))
            {
                ShipAuthoringStore.Write(store, ship.Hull, ship.Visual);
                store.FlushAsync().Wait();
            }
            return cc;
        }

        // 1. Joint itself has non-uniform scale [2, 1, 1] -> rejected.
        var directBadCc = WriteJointScaleMod("mod.jscale.direct", null, new[] { 2f, 1f, 1f });
        Assert.Contains("non-uniform scale", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(directBadCc)).Message);

        // 2. Ancestor of joint has non-uniform scale [2, 1, 1] -> rejected.
        var ancBadCc = WriteJointScaleMod("mod.jscale.anc", new[] { 2f, 1f, 1f }, null);
        Assert.Contains("non-uniform scale", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(ancBadCc)).Message);

        // 3. Ancestor [2, 1, 1] + joint inverse [0.5, 1, 1] (world looks uniform, yet Unity rotation shears) -> rejected.
        var cancelBadCc = WriteJointScaleMod("mod.jscale.cancel", new[] { 2f, 1f, 1f }, new[] { 0.5f, 1f, 1f });
        Assert.Contains("non-uniform scale", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(cancelBadCc)).Message);

        // 4. Positive control: uniform ancestor [2, 2, 2] + uniform joint [0.5, 0.5, 0.5] -> accepted.
        var uniformGoodCc = WriteJointScaleMod("mod.jscale.ok", new[] { 2f, 2f, 2f }, new[] { 0.5f, 0.5f, 0.5f });
        Assert.NotNull(ShipModCatalog.ReadPackage(uniformGoodCc));
    }

    // =========================================================================
    // Soul HOLD P1 #2: ValidateMainSceneReachability rejects non-root & duplicate roots
    // =========================================================================

    [Fact]
    public void SoulHold_P1_2_ValidateMainSceneReachabilityRejectsNonRootAndDuplicateRoots()
    {
        var (_, mods, _, _, _, _) = CreateWorkspace(_dir.Path);

        string WriteMutatedSceneMod(string id, Action<JObject> mutate)
        {
            var pkgDir = ShipFixture.WritePackage(mods, id, "SceneRoot " + id);
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            mutate(json);
            WriteGlbFromJson(glbPath, json, bin);
            return Path.Combine(pkgDir, "ship.cc");
        }

        // 1. Non-root node listed directly in scenes[0].nodes (hidden parent node 7 owns node 1, yet scenes[0].nodes lists 1).
        var nonRootCc = WriteMutatedSceneMod("mod.nonroot", j =>
        {
            var nodes = (JArray)j["nodes"];
            nodes.Add(new JObject { ["name"] = "HiddenParent", ["children"] = new JArray(1) });
            j["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(0, 1, 2, 3, 4, 5, 6) });
        });
        Assert.Contains("not a root node", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(nonRootCc)).Message);

        // 2. Duplicate root index in scenes[0].nodes.
        var dupRootCc = WriteMutatedSceneMod("mod.duproot", j =>
        {
            j["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(0, 0, 1, 2, 3, 4, 5, 6) });
        });
        Assert.Contains("duplicate root node", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(dupRootCc)).Message);
    }

    // =========================================================================
    // Soul HOLD P2 #4, #5, #6: JSON overflow/extras safety, ItemManager Validate, NaN normals & non-finite tri area
    // =========================================================================

    [Fact]
    public void SoulHold_P2_4_5_6_JsonSafety_ItemManagerValidate_AndNonFiniteNormalOrTriangleArea()
    {
        var (shipped, mods, derived, _, _, _) = CreateWorkspace(_dir.Path);

        string WriteMutatedMod(string id, Action<JObject> mutate)
        {
            var pkgDir = ShipFixture.WritePackage(mods, id, "Safe " + id);
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            mutate(json);
            WriteGlbFromJson(glbPath, json, bin);
            return Path.Combine(pkgDir, "ship.cc");
        }

        // P2 #4a: 64-bit integer overflow in "scene" throws InvalidOperationException (never raw OverflowException).
        var bigSceneCc = WriteMutatedMod("mod.bigscene", j => j["scene"] = 4294967296L);
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(bigSceneCc));

        // P2 #4b: Non-object extras on an unnamed helper node does not crash; non-string aetheria.id on a parent node throws InvalidOperationException (never InvalidCastException).
        var nonObjExtrasCc = WriteMutatedMod("mod.nonobjextras", j =>
        {
            var nodes = (JArray)j["nodes"];
            nodes.Add(new JObject { ["name"] = "Helper", ["extras"] = "plain-string" });
            ((JArray)j["scenes"][0]["nodes"]).Add(nodes.Count - 1);
        });
        Assert.NotNull(ShipModCatalog.ReadPackage(nonObjExtrasCc));

        var badParentIdCc = WriteMutatedMod("mod.badparentid", j =>
        {
            var nodes = (JArray)j["nodes"];
            // Place parent with numeric aetheria.id AFTER child 0 so IdentifiedAncestor inspects it while walking up from node 0.
            var parentIdx = nodes.Count;
            nodes.Add(new JObject { ["name"] = "BadParent", ["children"] = new JArray(0), ["extras"] = new JObject { ["aetheria.id"] = 123 } });
            j["scenes"] = new JArray(new JObject { ["nodes"] = new JArray(parentIdx, 1, 2, 3, 4, 5, 6) });
        });
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(badParentIdCc));

        // P2 #4c: schematic-box with non-numeric scale element throws InvalidOperationException (never FormatException).
        var badBoxScaleCc = WriteMutatedMod("mod.badboxscale", j =>
        {
            var nodes = (JArray)j["nodes"];
            var boxIdx = nodes.Count;
            nodes.Add(new JObject
            {
                ["name"] = "schematic:core",
                ["scale"] = new JArray("bad", 1, 1),
                ["extras"] = new JObject { ["aetheria.id"] = "schematic:core", ["aetheria.role"] = "schematic-box" }
            });
            nodes[1]["children"] = new JArray(boxIdx);
        });
        Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(badBoxScaleCc));

        // P2 #6a: ValidateMeshNode rejects mesh containing a triangle with non-finite area even when another triangle is valid.
        {
            var pkgDir = ShipFixture.WritePackage(mods, "mod.infarea", "Inf Area");
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            var binList = bin.ToList();
            while (binList.Count % 4 != 0) binList.Add(0);
            // 2 triangles: tri 0 is unit valid; tri 1 has finite vertices whose cross product overflows float (+Inf).
            var verts = new[]
            {
                0f, 0f, 0f,  1f, 0f, 0f,  0f, 1f, 0f,
                0f, 0f, 0f,  1e20f, 0f, 0f,  0f, 1e20f, 0f
            };
            var offset = binList.Count;
            binList.AddRange(verts.SelectMany(BitConverter.GetBytes));
            var bvIdx = ((JArray)json["bufferViews"]).Count;
            ((JArray)json["bufferViews"]).Add(new JObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = verts.Length * 4 });
            var accIdx = ((JArray)json["accessors"]).Count;
            ((JArray)json["accessors"]).Add(new JObject { ["bufferView"] = bvIdx, ["componentType"] = 5126, ["count"] = 6, ["type"] = "VEC3" });
            var meshIdx = ((JArray)json["meshes"]).Count;
            ((JArray)json["meshes"]).Add(new JObject { ["primitives"] = new JArray(new JObject { ["attributes"] = new JObject { ["POSITION"] = accIdx } }) });
            json["buffers"][0]["byteLength"] = binList.Count;
            json["nodes"][1]["mesh"] = meshIdx;
            WriteGlbFromJson(glbPath, json, binList.ToArray());

            var ex = Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(Path.Combine(pkgDir, "ship.cc")));
            Assert.Contains("non-finite area", ex.Message);
        }

        // P2 #6b: BindExhaust fails closed when an underflowing vertex normal produces NaN after normalMatrix transform.
        {
            var pkgDir = ShipFixture.WritePackage(mods, "mod.nannorm", "NaN Normal");
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            var binList = bin.ToList();
            while (binList.Count % 4 != 0) binList.Add(0);
            // Quad in z=0 plane facing +Z (matching thruster-port exhaust along +Z in glTF), with scale [1e-2, 1e-2, 1e18]:
            // l2^2 = 1e36 (finite, passes ValidateWorldTransform & Invert), while normalMatrix scales Z by 1e-18,
            // turning vertex normal (0,0,1.5e-6) into (0,0,1.5e-24) whose LengthSquared (2.25e-48) underflows float to 0 -> Normalize = NaN.
            var pos = new[] { 0f, 0f, 0f,  1f, 0f, 0f,  1f, 1f, 0f,  0f, 1f, 0f };
            var nrm = new[] { 0f, 0f, 1.5e-6f,  0f, 0f, 1.5e-6f,  0f, 0f, 1.5e-6f,  0f, 0f, 1.5e-6f };
            var idx = new ushort[] { 0, 1, 2, 0, 2, 3 };
            var posOff = binList.Count;
            binList.AddRange(pos.SelectMany(BitConverter.GetBytes));
            var nrmOff = binList.Count;
            binList.AddRange(nrm.SelectMany(BitConverter.GetBytes));
            var idxOff = binList.Count;
            binList.AddRange(idx.SelectMany(BitConverter.GetBytes));
            while (binList.Count % 4 != 0) binList.Add(0);

            var bvs = (JArray)json["bufferViews"];
            var accs = (JArray)json["accessors"];
            var bvPos = bvs.Count; bvs.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = posOff, ["byteLength"] = pos.Length * 4 });
            var bvNrm = bvs.Count; bvs.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = nrmOff, ["byteLength"] = nrm.Length * 4 });
            var bvIdx = bvs.Count; bvs.Add(new JObject { ["buffer"] = 0, ["byteOffset"] = idxOff, ["byteLength"] = idx.Length * 2 });
            var accPos = accs.Count; accs.Add(new JObject { ["bufferView"] = bvPos, ["componentType"] = 5126, ["count"] = 4, ["type"] = "VEC3" });
            var accNrm = accs.Count; accs.Add(new JObject { ["bufferView"] = bvNrm, ["componentType"] = 5126, ["count"] = 4, ["type"] = "VEC3" });
            var accIdx = accs.Count; accs.Add(new JObject { ["bufferView"] = bvIdx, ["componentType"] = 5123, ["count"] = 6, ["type"] = "SCALAR" });
            var meshIdx = ((JArray)json["meshes"]).Count;
            ((JArray)json["meshes"]).Add(new JObject
            {
                ["primitives"] = new JArray(new JObject
                {
                    ["attributes"] = new JObject { ["POSITION"] = accPos, ["NORMAL"] = accNrm },
                    ["indices"] = accIdx
                })
            });
            json["buffers"][0]["byteLength"] = binList.Count;
            var thrusterNode = (JObject)json["nodes"].Single(n => (string)n["extras"]?["aetheria.id"] == "thruster-port");
            thrusterNode["mesh"] = meshIdx;
            thrusterNode["scale"] = new JArray(1e-2f, 1e-2f, 1e18f);
            WriteGlbFromJson(glbPath, json, binList.ToArray());

            var ex = Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(Path.Combine(pkgDir, "ship.cc")));
            Assert.Contains("do not face its exhaust", ex.Message);
        }

        // P2 #5: ItemManager.GetHitModel runs ShipAuthoringStore.Validate before Bind, catching invalid records directly.
        {
            var goodDir = ShipFixture.WritePackage(mods, "mod.imval", "IM Validate");
            var composed = ShipModCatalog.Compose(shipped, derived, mods);
            Assert.Contains("mod.imval", composed.Included);
            Assert.Contains("mod.bigscene", composed.Excluded.Select(e => e.Package));

            using var catalog = AetheriaStores.Open(derived, catalogWritable: true);
            var hull = catalog.Get<HullData>(ShipModCatalog.HullKey("mod.imval"));
            // Mutate in-store HullData with negative hardpoint armor (valid GLB -> Bind alone would succeed, only Validate catches it).
            hull.Hardpoints[0].Armor = -1f;
            catalog.Upsert(hull);
            catalog.FlushAsync().Wait();

            var items = new ItemManager(1u, catalog, new ProvenanceLedger(), TestCatalog.TestSettings(), _ => { }, modsRoot: mods);
            var ex = Assert.Throws<InvalidOperationException>(() => items.GetHitModel(hull));
            Assert.Contains("armor and firing arc must be finite and not negative", ex.Message);
        }
    }

    // =========================================================================
    // Soul R2 HOLD: double-negative joint TRS scale, Locate() 64-bit wraparound, BigInteger JSON int
    // =========================================================================

    [Fact]
    public void SoulHoldR2_DoubleNegativeJointScale_LocateSigned64Wraparound_AndBigIntegerJsonInt()
    {
        var (_, mods, _, _, _, _) = CreateWorkspace(_dir.Path);

        // 1. P1 #1: Double-negative TRS scale [-1, -1, 1] + rotation [0, 0, 1, 0] (world matrix == Identity!) on joint & ancestor -> rejected.
        string WriteJointTrsMod(string id, float[] ancScale, float[] ancRot, float[] jointScale, float[] jointRot)
        {
            var pkgDir = Path.Combine(mods, id);
            Directory.CreateDirectory(pkgDir);
            var ship = ShipAuthoringTests.Fixture();
            ship.WithId(id);
            ship.Visual.ModelAsset = "trs.glb";
            ship.Hull.Hardpoints.Add(new HardpointData { Type = HardpointType.Energy, Position = new int2(0, 0), Shape = new Shape(), Transform = "gun", FiringArc = 90f });
            ship.Visual.Joints.Add(MakeJoint("j.turret", null, new[] { 0f, 1f, 0f }, new[] { -60f }, new[] { 60f }));
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun", Role = "weapon-mount", ModelNodeId = "gun", Joint = "j.turret" });
            ship.Visual.Anchors.Add(new ShipAnchor { Id = "gun.m", Role = "weapon-muzzle", ModelNodeId = "gun.m", ParentId = "gun" });
            var glb = BuildRichGlb(
                ("map", "map", 0, -1, null, null, null, "map-icon"),
                ("collider", "collider", 0, -1, null, null, null, "hull-collider"),
                ("shield", "shield", -1, -1, null, null, new[] { 4f, 4f, 4f }, "shield"),
                ("tractor", "tractor", -1, -1, null, null, null, "tractor"),
                ("thruster-port", "thruster-port", 1, -1, null, null, null, "thruster-emitter"),
                ("AncHelper", null, -1, -1, null, ancRot, ancScale, null),
                ("j.turret", "j.turret", -1, 5, new[] { 0f, 0f, 1f }, jointRot, jointScale, "joint"),
                ("gun", "gun", -1, 6, null, null, null, "weapon-mount"),
                ("gun.m", "gun.m", -1, 7, new[] { 0f, 0f, 1f }, null, null, "weapon-muzzle"));
            File.WriteAllBytes(Path.Combine(pkgDir, "trs.glb"), glb);
            var cc = Path.Combine(pkgDir, "ship.cc");
            using (var store = ShipAuthoringStore.Open(cc, writable: true))
            {
                ShipAuthoringStore.Write(store, ship.Hull, ship.Visual);
                store.FlushAsync().Wait();
            }
            return cc;
        }

        var jointNegScaleCc = WriteJointTrsMod("mod.jneg.self", null, null, new[] { -1f, -1f, 1f }, new[] { 0f, 0f, 1f, 0f });
        Assert.Contains("non-positive local scale", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(jointNegScaleCc)).Message);

        var ancNegScaleCc = WriteJointTrsMod("mod.jneg.anc", new[] { -1f, -1f, 1f }, new[] { 0f, 0f, 1f, 0f }, null, null);
        Assert.Contains("non-positive local scale", Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(ancNegScaleCc)).Message);

        // 2. P1 #2: Locate() 64-bit signed integer wraparound (0x4000000000000000 + 0x4000000000000000 -> long.MinValue) rejected cleanly.
        {
            var pkgDir = ShipFixture.WritePackage(mods, "mod.wrapoffset", "Wrap Offset");
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            json["bufferViews"][0]["byteOffset"] = 0x4000000000000000L;
            json["accessors"][0]["byteOffset"] = 0x4000000000000000L;
            WriteGlbFromJson(glbPath, json, bin);
            Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(Path.Combine(pkgDir, "ship.cc")));
        }

        // 3. P2 #3: BigInteger JSON int (>= 2^63, e.g. 9223372036854775808) throws InvalidOperationException (never raw InvalidCastException).
        {
            var pkgDir = ShipFixture.WritePackage(mods, "mod.bigintscene", "BigInt Scene");
            var glbPath = Path.Combine(pkgDir, "skiff.glb");
            var (json, bin) = ReadGlb(glbPath);
            var rawJson = json.ToString(Formatting.None).Replace("\"scene\":0", "\"scene\":9223372036854775808", StringComparison.Ordinal);
            File.WriteAllBytes(glbPath, ShipFixture.Glb(rawJson, bin));
            Assert.Throws<InvalidOperationException>(() => ShipModCatalog.ReadPackage(Path.Combine(pkgDir, "ship.cc")));
        }
    }
}
