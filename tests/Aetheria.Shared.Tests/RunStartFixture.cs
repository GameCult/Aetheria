/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using Xunit;
using static CultMath.math;
using int2 = CultMath.int2;

public abstract class RunStartFixture : IDisposable
{
    protected const uint GalaxySeed = 1;
    protected const float Freezing = 273.15f;

    private sealed class Baseline
    {
        public readonly byte[] CatalogBytes;
        public readonly AuthoredSettings Authored;
        public readonly string StartingHull;

        public Baseline()
        {
            var repo = TestCatalog.FindRepoRoot();
            CatalogBytes = File.ReadAllBytes(TestCatalog.Repo);
            Authored = AuthoredSettings.Load(repo);
            StartingHull = File.ReadLines(Path.Combine(repo, "Assets", "Resources", "Settings.asset"))
                .Select(line => Regex.Match(line, @"^  StartingHullName: (.+)$"))
                .First(match => match.Success).Groups[1].Value.Trim();
        }
    }

    private static readonly Lazy<Baseline> SharedBaseline = new Lazy<Baseline>(() => new Baseline());

    protected static AuthoredSettings Authored => SharedBaseline.Value.Authored;

    internal readonly TempDirectory _temp = new TempDirectory();
    protected string _root => _temp.Path;
    protected readonly CultCache _cache;
    protected readonly ItemManager _items;
    protected readonly Galaxy _galaxy;
    protected readonly ZoneGenerationSettings _zoneSettings;
    protected readonly PlanetSettings _planetSettings;
    protected readonly string _startingHull;
    protected readonly Faction _protagonist;

    protected RunStartFixture()
    {
        var baseline = SharedBaseline.Value;
        var catalog = Path.Combine(_root, "Aetheria.cc");
        File.WriteAllBytes(catalog, baseline.CatalogBytes);

        _cache = new CultCache(TestCatalog.Registry());
        _cache.AddBackingStore(new SingleFileMessagePackBackingStore(catalog), AetheriaStores.CatalogTypes);
        _cache.AddBackingStore(new SingleFileMessagePackBackingStore(Path.Combine(_root, "run.cc")), AetheriaStores.RunTypes);

        _zoneSettings = baseline.Authored.Read<ZoneGenerationSettings>("ZoneSettings");
        _planetSettings = baseline.Authored.Read<PlanetSettings>("PlanetSettings");
        var tutorial = TestCasts.Wide;
        _galaxy = new Galaxy(tutorial, baseline.Authored.Read<SectorBackgroundSettings>("CastBackgroundSettings"),
            _cache, _ => { }, null, GalaxySeed);
        _items = new ItemManager(1u, _cache, new ProvenanceLedger(), TestCatalog.PinnedFlight(baseline.Authored.Read<GameplaySettings>("GameplaySettings")), _ => { });
        _protagonist = _galaxy.ResolveFaction(tutorial.ProtagonistFaction);
        _startingHull = baseline.StartingHull;
    }

    public virtual void Dispose()
    {
        _cache.Dispose();
        _temp.Dispose();
    }

    internal static string FindRepoRoot() => TestCatalog.FindRepoRoot();

    // A test's own scenario: a script given inline, staged into the fixture's arena or launched whole.
    protected sealed class Scripted : Scenario
    {
        private readonly bool _ambient;
        private readonly Action<ScenarioStage> _stage;
        private readonly uint _seed;
        private readonly Func<GalaxyStage, Galaxy> _generate;

        public Scripted(bool ambient, Action<ScenarioStage> stage, uint seed = GalaxySeed, Func<GalaxyStage, Galaxy> generate = null)
        {
            _ambient = ambient;
            _stage = stage;
            _seed = seed;
            _generate = generate ?? (stage => stage.Cast(TestCasts.Wide));
        }

        public override string Name => "Scripted";
        public override string Id => "test-scripted";
        public override string Brief => "A test's own scenario.";
        public override uint Seed => _seed;
        public override bool Ambient => _ambient;
        public override Galaxy Generate(GalaxyStage stage) => _generate(stage);
        public override void Stage(ScenarioStage stage) => _stage(stage);
    }

    protected static IEnumerable<Scenario> EveryScenario => Scenarios.Modes.Concat(Scenarios.Development).Concat(Scenarios.Tests);

    // The galaxy inputs the menu hands to RunStart, read from the authored settings.
    protected GalaxyStage Inputs(Func<uint> clock = null, Action<string> progress = null) =>
        new GalaxyStage(
            Authored.Read<SectorGenerationSettings>("SectorGenerationSettings"),
            Authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings"),
            Authored.Read<SectorBackgroundSettings>("CastBackgroundSettings"),
            _cache, _ => { }, progress, clock);

    // What MainMenu.Launch and StartGame do with a scenario: its galaxy, its arena, then staging. beforeStaging stands in
    // for whatever the game runs between the arena and staging.
    protected (Galaxy galaxy, Zone arena, RunStart.Staged staged, List<string> failures) Launch(Scenario scenario, GalaxyStage inputs = null, Action beforeStaging = null)
    {
        var galaxy = RunStart.Generate(scenario, inputs ?? Inputs());
        var arena = new Zone(_items, _planetSettings, RunStart.GenerateArena(_items, _zoneSettings, _planetSettings, galaxy, scenario), galaxy.Entrance, galaxy);
        beforeStaging?.Invoke();
        var failures = new List<string>();
        var staged = RunStart.Stage(_items, arena, scenario, _startingHull, failures);
        return (galaxy, arena, staged, failures);
    }

    protected RunStart.Staged Stage(Zone zone, Scenario scenario)
    {
        var failures = new List<string>();
        var staged = RunStart.Stage(_items, zone, scenario, _startingHull, failures);
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.NotNull(staged);
        return staged;
    }

    // Staging that must fail: it returns null and admits nothing. Returns the failures.
    protected List<string> Refused(Zone zone, Scenario scenario)
    {
        var entities = zone.Entities.ToList();
        var agents = zone.Agents.ToList();
        var failures = new List<string>();
        Assert.Null(RunStart.Stage(_items, zone, scenario, _startingHull, failures));
        SafeAssert.Unchanged(zone, entities, agents);
        return failures;
    }

    // The fixture galaxy's arena, with or without its generated ships and turrets.
    protected Zone Arena(bool ambient) =>
        new Zone(_items, _planetSettings, RunStart.GenerateArena(_items, _zoneSettings, _planetSettings, _galaxy, new Scripted(ambient, _ => { })), _galaxy.Entrance, _galaxy);

    protected HullData Hull(string name) => _cache.GetAll<HullData>().Single(hull => hull.Name == name);

    // The first turret hull, by name, that a manufacturer makes: a real turret, not a fixture.
    protected HullData TurretHull() => _cache.GetAll<HullData>()
        .Where(hull => hull.HullType == HullType.Turret)
        .Where(hull => _cache.GetAll<FactionProductData>().Any(p => p.Design.Key.Equals(_cache.RefOf(hull).Key)))
        .OrderBy(hull => hull.Name, StringComparer.Ordinal)
        .First();

    // A loadout with only its hull, in memory.
    protected Loadout BareLoadout(HullData hull) =>
        new Loadout { Name = "bare " + hull.Name, Hull = _cache.RefOf(hull), WeaponGroups = new int[0][] };

    protected static int AgentsOf(Zone zone, Entity entity) => zone.Agents.Count(agent => agent.Ship == entity);

    // A heater is gear whose thermostat runs its heat only below a target: a low-pass thermotoggle, then heat.
    protected static bool IsHeater(EquippedItem item) =>
        item.Behaviors.OfType<Thermotoggle>().Any(t => !t.ThermotoggleData.HighPass) && item.Behaviors.OfType<Heat>().Any();

    // A main-sector galaxy: each station's gear must come from manufacturers its faction can reach, the makers its
    // allegiance names, present in the galaxy or not.
    protected Galaxy MainSectorGalaxy() =>
        new Galaxy(Authored.Read<SectorGenerationSettings>("SectorGenerationSettings"),
            Authored.Read<SectorBackgroundSettings>("SectorBackgroundSettings"),
            _cache, _ => { }, null, GalaxySeed);

    protected LoadoutGenerator PreludeGenerator() =>
        new LoadoutGenerator(ref _items.Random, _items, _galaxy, _galaxy.Entrance, _protagonist, .5f);

    protected bool Offered(LoadoutGenerator generator, EquippableItemData design) =>
        generator.RandomProducts<EquippableItemData>(1, 0, candidate => candidate == design).Length > 0;

    protected GearData ScratchGear(string name, HardpointType type, int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var design = new GearData { Name = name, Hardpoint = type, Shape = shape, Durability = 10, Mass = 10, Price = 1000 };
        _cache.Upsert(design);
        _cache.Upsert(new FactionProductData
        {
            Name = name, Design = new CultRecordRef<CraftedItemData>(_cache.RefOf(design).Key), Manufacturer = _cache.RefOf(_protagonist)
        });
        return design;
    }

    protected GearData ScratchGear(string name, HardpointType type, Shape shape)
    {
        var design = ScratchGear(name, type, 1, 1);
        design.Shape = shape;
        return design;
    }

    // A 2x1 design whose only cell is (1, 0): its origin lies one cell left of wherever it is placed.
    protected static Shape EdgeShape()
    {
        var edge = new Shape(2, 1);
        edge[int2(1, 0)] = true;
        return edge;
    }

    protected static HardpointData Mount(HardpointType type, int x, int y, Shape shape = null, float arc = 0,
        ItemRotation rotation = ItemRotation.None) =>
        new HardpointData { Type = type, Position = int2(x, y), Shape = shape ?? new Shape(), FiringArc = arc, Rotation = rotation };

    // An empty hull of this kind to equip into by hand.
    protected Entity BareHull(HullData hull) =>
        new Ship(_items, null, (EquippableItem) _items.CreateInstance(_cache.GetAll<FactionProductData>().First(p => p.Design.Key.Equals(_cache.RefOf(hull).Key))),
            _items.GameplaySettings.DefaultEntitySettings);

    protected HullData ScratchHull(string name, int size, params HardpointData[] hardpoints)
    {
        var shape = new Shape(size, size);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var hull = new HullData { Name = name, HullType = HullType.Ship, Shape = shape, Durability = 100, Mass = 1000, Price = 1 };
        hull.Hardpoints.AddRange(hardpoints);
        _cache.Upsert(hull);
        _cache.Upsert(new FactionProductData
        {
            Name = name, Design = new CultRecordRef<CraftedItemData>(_cache.RefOf(hull).Key), Manufacturer = _cache.RefOf(_protagonist)
        });
        return hull;
    }

    protected EquippableItem Instance(EquippableItemData design) =>
        (EquippableItem) _items.CreateInstance(_cache.GetAll<FactionProductData>().First(p => p.Design.Key.Equals(_cache.RefOf(design).Key)));

    protected IEnumerable<CraftedItemInstance> Held(Entity entity) => entity.CargoBays.SelectMany(bay => bay.Cargo.Keys).OfType<CraftedItemInstance>();

    protected int HeldOf(Entity entity, string design) => Held(entity).Count(item => _items.GetData(item).Name == design);
}
