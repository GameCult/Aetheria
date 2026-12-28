using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CultMath;
using GameCult.Caching;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;
using Random = CultMath.Random;

// Builds a deterministic living-zone sandbox over real GameData/Aetheria.cc + ZoneGenerator + Production.Advance.
// All crafted goods come from Production.Advance or LoadoutGenerator (no direct synthetic lot fabrication).
public static class LivingZoneSandboxBuilder
{
    public const int DefaultStartingCredits = 250000;
    private const uint ZeroSeedFallback = 0x9E3779B9u;
    private const float LowFacilityQuality = 0.25f;
    private const float EliteFacilityQuality = 0.94f;

    public sealed class SandboxWorld : IDisposable
    {
        private readonly string _scratchDir;
        private bool _disposed;

        public CultCache Cache { get; }
        public ItemManager ItemManager { get; }
        public Galaxy Galaxy { get; }
        public Zone Zone { get; }
        public IReadOnlyList<Ship> Players { get; }
        public Ship Player => Players[0];
        public int StartingCredits { get; }

        internal SandboxWorld(
            string scratchDir,
            CultCache cache,
            ItemManager itemManager,
            Galaxy galaxy,
            Zone zone,
            IReadOnlyList<Ship> players,
            int startingCredits)
        {
            _scratchDir = scratchDir;
            Cache = cache;
            ItemManager = itemManager;
            Galaxy = galaxy;
            Zone = zone;
            Players = players;
            StartingCredits = startingCredits;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Cache?.Dispose();
            if (!string.IsNullOrEmpty(_scratchDir))
            {
                try
                {
                    if (Directory.Exists(_scratchDir))
                        Directory.Delete(_scratchDir, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private sealed class LivingZoneSandboxScenario : Scenario
    {
        private readonly uint _seed;

        public LivingZoneSandboxScenario(uint seed) => _seed = seed != 0u ? seed : ZeroSeedFallback;

        public override string Name => "Living Zone Sandbox";
        public override string Id => "living-zone-sandbox";
        public override string Brief => "Headless living-zone Hamr sandbox.";
        public override uint Seed => _seed;
        public override bool Ambient => false;
        public override bool Saved => false;
        public override bool HasEntrancePreference => false;

        public override IReadOnlyList<EntranceStationOrder> EntranceStations { get; } = new[]
        {
            new EntranceStationOrder("Zhe", "mining"),
            new EntranceStationOrder("Zhe", "processing"),
            new EntranceStationOrder("Zhe", "fabrication"),
            new EntranceStationOrder("Zhe", "fabrication"),
            new EntranceStationOrder("Zhe", "depot")
        };

        public override Galaxy Generate(GalaxyStage stage)
        {
            var galaxy = stage.Cast(DemoTerminus.Cast);
            galaxy.PlaceGate(galaxy.ResolveFaction(DemoTerminus.Cast.AntagonistFaction));
            return galaxy;
        }

        public override void Stage(ScenarioStage stage) { }
    }

    public static SandboxWorld Build(AetheriaArenaAssets assets, int seed, int playerCount = 1)
    {
        if (assets == null) throw new ArgumentNullException(nameof(assets));
        if (playerCount < 1 || playerCount > 4)
            throw new ArgumentOutOfRangeException(nameof(playerCount), playerCount, "playerCount must be in [1, 4].");
        uint uSeed = seed == 0 ? ZeroSeedFallback : unchecked((uint)seed);

        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "aeth-living-zone-" + Guid.NewGuid().ToString("N"))).FullName;

        CultCache cache = null;
        try
        {
            cache = assets.OpenMatchCache(Path.Combine(scratchDir, "run.cc"));
            var itemManager = new ItemManager(
                uSeed,
                cache,
                new ProvenanceLedger(),
                assets.GameplaySettings,
                _ => { },
                assets.ModsRoot);

            var galaxyStage = new GalaxyStage(
                assets.SectorGenerationSettings,
                assets.SectorBackgroundSettings,
                assets.CastBackgroundSettings,
                cache,
                _ => { },
                clock: () => throw new InvalidOperationException("Wall clock access is forbidden inside LivingZoneSandboxBuilder."));

            var scenario = new LivingZoneSandboxScenario(uSeed);
            var galaxy = RunStart.Generate(scenario, galaxyStage);
            RunStart.GenerateArena(itemManager, assets.ZoneGenerationSettings, assets.PlanetSettings, galaxy, scenario);
            var zone = RunStart.BuildArena(itemManager, assets.PlanetSettings, galaxy);

            itemManager.Random = new Random(uSeed);

            var miningKind = StationKindData.KeyOf("mining");
            var processingKind = StationKindData.KeyOf("processing");
            var fabKind = StationKindData.KeyOf("fabrication");
            var depotKind = StationKindData.KeyOf("depot");
            var salvageKind = StationKindData.KeyOf("salvage");

            var stations = zone.Entities.OfType<OrbitalEntity>().Where(e => e.Kind.IsSet()).ToList();
            var miningStation = stations.FirstOrDefault(s => s.Kind.Key.Equals(miningKind))
                                ?? throw new InvalidOperationException("Sandbox zone missing mining station.");
            var refineryStation = stations.FirstOrDefault(s => s.Kind.Key.Equals(processingKind))
                                  ?? throw new InvalidOperationException("Sandbox zone missing processing station.");
            var fabStations = stations.Where(s => s.Kind.Key.Equals(fabKind)).ToList();
            if (fabStations.Count < 2)
                throw new InvalidOperationException("Sandbox zone requires two fabrication stations.");
            var fabAStation = fabStations[0];
            var fabBStation = fabStations[1];
            var salvageStation = stations.FirstOrDefault(s => s.Kind.Key.Equals(depotKind))
                                 ?? throw new InvalidOperationException("Sandbox zone missing depot station to outfit as salvage workshop.");

            ConvertDepotToSalvageWorkshop(cache, itemManager, salvageStation, salvageKind);

            // Reposition stations in a compact, well-free neighborhood so gravity wells do not trap ships.
            var clusterCenter = FindOpenClusterCenter(zone);
            PlaceStationCluster(cache, zone, clusterCenter, miningStation, refineryStation, fabAStation, fabBStation, salvageStation);

            var (playerLmgs, sleeperScattergun) = ProduceSandboxChains(
                cache, itemManager, galaxy, miningStation, refineryStation, fabAStation, fabBStation, playerCount);

            // Build player ship(s) (Djinni) with full thermal/power/sensor fit, 4x4+ Cargo Bay, Inspection Scanner, Tractor Beam, low-Q LMG, Ammo.
            var spawnOffsets = new[]
            {
                float2.zero,
                new float2(30f, 0f),
                new float2(-30f, 0f),
                new float2(0f, -30f)
            };
            var players = new List<Ship>(playerCount);
            for (int p = 0; p < playerCount; p++)
            {
                float2 spawnXz = clusterCenter + spawnOffsets[p];
                string playerName = p == 0 ? "Sandbox Player" : $"Sandbox Player {p + 1}";
                var ship = BuildPlayerShip(
                    cache, itemManager, galaxy, zone, spawnXz, playerName, playerLmgs[p], fabAStation, fabBStation, salvageStation);
                players.Add(ship);
            }

            for (int a = 0; a < players.Count; a++)
            {
                for (int b = a + 1; b < players.Count; b++)
                {
                    players[a].SetIff(players[b], false);
                    players[b].SetIff(players[a], false);
                }
            }

            // Build unarmed, lightly armored neutral hauler carrying the sleeper Charged Scattergun on a real HaulOrderData route.
            BuildNeutralHauler(cache, itemManager, galaxy, zone, sleeperScattergun, refineryStation, fabAStation, players[0].Position.xz);

            // Step warmup ticks (with a standard search radar ping once capacitor is online) so all 5 nearby stations
            // cross TargetDetectionInfoThreshold into player.VisibleEntities before the session opens.
            for (int i = 0; i < 90; i++)
            {
                if (i == 30)
                {
                    for (int p = 0; p < players.Count; p++)
                        players[p].Command.Ping();
                }
                zone.Update(1f / 30f);
            }

            for (int p = 0; p < players.Count; p++)
            {
                var player = players[p];
                var scannerEq = player.GetBehaviors<Scanner>().FirstOrDefault()?.Item
                                ?? throw new InvalidOperationException($"Player {p} Inspection Scanner missing.");
                if (!scannerEq.Active.Value)
                    throw new InvalidOperationException(
                        $"Player {p} Inspection Scanner is not active (Temp={scannerEq.Temperature:F1}K Thermal={scannerEq.ThermalOnline.Value} Durability={scannerEq.DurabilityOnline.Value}).");
                var tractorEq = player.GetBehaviors<Pickup>().FirstOrDefault()?.Item
                                ?? throw new InvalidOperationException($"Player {p} Tractor Beam missing.");
                if (!tractorEq.Active.Value)
                    throw new InvalidOperationException(
                        $"Player {p} Tractor Beam is not active (Temp={scannerEq.Temperature:F1}K/{tractorEq.Temperature:F1}K " +
                        $"Thermal={tractorEq.ThermalOnline.Value}({tractorEq.ThermalPerformance:F3}) " +
                        $"Dur={tractorEq.EquippableItem.Durability:F2}/{tractorEq.Data.Durability:F2} Wear={tractorEq.Wear:F4} Res={tractorEq.Data.ThermalResilience:F2}).");
            }

            return new SandboxWorld(scratchDir, cache, itemManager, galaxy, zone, players, DefaultStartingCredits);
        }
        catch
        {
            cache?.Dispose();
            try
            {
                if (Directory.Exists(scratchDir))
                    Directory.Delete(scratchDir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static float2 FindOpenClusterCenter(Zone zone)
    {
        float baseRadius = max(zone.PopulatedRadius + 1500f, 1800f);
        float2 best = new float2(baseRadius, 0f);
        float bestForce = float.PositiveInfinity;
        var scratch = new List<TargetCandidate>();

        for (int ring = 0; ring < 4; ring++)
        {
            float r = baseRadius + ring * 800f;
            for (int i = 0; i < 8; i++)
            {
                float a = i * (2f * PI / 8f);
                float2 cand = new float2(cos(a) * r, sin(a) * r);
                scratch.Clear();
                zone.Targets.Within(new TargetSearch(cand, 750f), scratch);
                bool hasChunk = false;
                for (int k = 0; k < scratch.Count; k++)
                {
                    if (scratch[k].Target.Chunk.HasValue && zone.ChunkExists(scratch[k].Target.Chunk.Value))
                    {
                        hasChunk = true;
                        break;
                    }
                }
                if (hasChunk) continue;

                float f = length(zone.GetForce(cand));
                if (f < bestForce)
                {
                    bestForce = f;
                    best = cand;
                    if (f < 0.25f) return best;
                }
            }
        }
        return best;
    }

    private static void PlaceStationCluster(
        CultCache cache,
        Zone zone,
        float2 clusterCenter,
        OrbitalEntity miningStation,
        OrbitalEntity refineryStation,
        OrbitalEntity fabAStation,
        OrbitalEntity fabBStation,
        OrbitalEntity salvageStation)
    {
        // Keep stations outside docking collision radii while staying in the player's forward sensor hemisphere & transit reach.
        // Update each station's OrbitData + Zone.Orbit so OrbitalEntity.Update does not snap stations back to distant rails.
        PinStationOrbit(cache, zone, miningStation, clusterCenter + new float2(-420f, 120f));
        PinStationOrbit(cache, zone, refineryStation, clusterCenter + new float2(-420f, 420f));
        PinStationOrbit(cache, zone, fabAStation, clusterCenter + new float2(420f, 120f));
        PinStationOrbit(cache, zone, fabBStation, clusterCenter + new float2(0f, 480f));
        PinStationOrbit(cache, zone, salvageStation, clusterCenter + new float2(380f, 440f));
    }

    private static void PinStationOrbit(CultCache cache, Zone zone, OrbitalEntity station, float2 xz)
    {
        if (station.OrbitData.IsSet() && zone.Orbits.TryGetValue(station.OrbitData, out var orbit))
        {
            orbit.Data.Parent = default;
            orbit.Data.Distance = 0f;
            orbit.Data.Phase = 0f;
            orbit.Data.FixedPosition = xz;
            orbit.Period = float.PositiveInfinity;
            orbit.Position = xz;
            orbit.PreviousPosition = xz;
            orbit.Velocity = float2.zero;
            cache.Upsert(orbit.Data);
        }
        station.Position = new float3(xz.x, station.RideHeight(xz), xz.y);
        station.Velocity = float2.zero;
    }

    private static void ConvertDepotToSalvageWorkshop(
        CultCache cache,
        ItemManager itemManager,
        OrbitalEntity station,
        CultRecordKey salvageKindKey)
    {
        var salvageKind = cache.Get<StationKindData>(salvageKindKey)
                          ?? throw new InvalidOperationException("Catalog missing salvage station kind.");
        var workshopDesign = cache.Get<EquippableItemData>(new CultRecordKey("facility:workshop"))
                             ?? throw new InvalidOperationException("Catalog missing facility:workshop design.");
        var workshopProduct = cache.Get<FactionProductData>(new CultRecordKey("product:facility:workshop"))
                              ?? ProductOf(cache, workshopDesign);

        bool wasActive = station.Active;
        if (wasActive) station.Deactivate();

        station.Kind = new CultRecordRef<StationKindData>(salvageKindKey);
        station.Name = salvageKind.Name;

        var workshopItem = (EquippableItem)itemManager.CreateInstance(workshopProduct);
        if (!station.TryEquip(workshopItem))
            throw new InvalidOperationException("Failed to equip facility:workshop on salvage station.");

        if (wasActive) station.Activate();
        if (WorkshopCommands.FindWorkshop(station) == null)
            throw new InvalidOperationException("Salvage station workshop failed operational check.");
    }

    private static (IReadOnlyList<EquippableItem> playerLmgs, EquippableItem sleeperScattergun) ProduceSandboxChains(
        CultCache cache,
        ItemManager itemManager,
        Galaxy galaxy,
        OrbitalEntity miningStation,
        OrbitalEntity refineryStation,
        OrbitalEntity fabAStation,
        OrbitalEntity fabBStation,
        int playerCount = 1)
    {
        // Prepare stations: ensure Ingredient/Product bays and clean Stock bays on fabA/fabB.
        var stockBayDesign = cache.GetAll<CargoBayData>()
            .Where(b => !(b is DockingBayData) && b.Role == BayRole.Stock && b.InteriorShape.Width >= 4 && b.InteriorShape.Height >= 4)
            .OrderByDescending(b => b.InteriorShape.Coordinates.Length)
            .ThenBy(b => b.Name, StringComparer.Ordinal)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Catalog has no >=4x4 BayRole.Stock CargoBayData.");

        PrepareProductionStation(cache, itemManager, galaxy, miningStation, stockBayDesign, isWeaponFab: false);
        PrepareProductionStation(cache, itemManager, galaxy, refineryStation, stockBayDesign, isWeaponFab: false);
        PrepareProductionStation(cache, itemManager, galaxy, fabAStation, stockBayDesign, isWeaponFab: false);
        PrepareProductionStation(cache, itemManager, galaxy, fabBStation, stockBayDesign, isWeaponFab: true);

        var stationByKind = new Dictionary<CultRecordKey, OrbitalEntity>
        {
            { StationKindData.KeyOf("mining"), miningStation },
            { StationKindData.KeyOf("processing"), refineryStation },
            { StationKindData.KeyOf("fabrication"), fabAStation }
        };

        // Locate recipe keys by output design name.
        var steelKey = NamedKey<ItemData>(cache, "Steel");
        var gunForgingKey = NamedKey<ItemData>(cache, "Gun Forging");
        var gunBarrelKey = NamedKey<ItemData>(cache, "Gun Barrel");
        var linedBarrelKey = NamedKey<ItemData>(cache, "Lined Barrel");
        var coilBarrelKey = NamedKey<ItemData>(cache, "Coil Barrel");
        var circuitBoardKey = NamedKey<ItemData>(cache, "Circuit Board");
        var actuatorKey = NamedKey<ItemData>(cache, "Actuator");
        var autoloaderKey = NamedKey<ItemData>(cache, "Autoloader Mechanism");
        var lmgKey = NamedKey<ItemData>(cache, "Light Machine Gun");
        var scattergunKey = NamedKey<ItemData>(cache, "Charged Scattergun");

        // Ensure Mining/Refinery/Fab facilities have both low-Q and elite units when needed.
        var rigDesign = cache.GetByName<EquippableItemData>("Extraction Rig")
                        ?? throw new InvalidOperationException("Catalog missing Extraction Rig design.");
        var rigProduct = ProductOf(cache, rigDesign);
        var lowRigItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(rigProduct, LowFacilityQuality));
        var eliteRigItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(rigProduct, EliteFacilityQuality));

        var refineryDesign = cache.GetByName<EquippableItemData>("Refinery")
                             ?? throw new InvalidOperationException("Catalog missing Refinery design.");
        var refineryProduct = ProductOf(cache, refineryDesign);
        var lowRefineryItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(refineryProduct, LowFacilityQuality));
        var eliteRefineryItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(refineryProduct, EliteFacilityQuality));

        var fabDesign = cache.GetByName<EquippableItemData>("Fabrication Line")
                        ?? throw new InvalidOperationException("Catalog missing Fabrication Line design.");
        var fabProduct = ProductOf(cache, fabDesign);
        var eliteFabItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(fabProduct, EliteFacilityQuality));
        var lowFabItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(fabProduct, LowFacilityQuality));

        SwapFacilityUnit(fabAStation, eliteFabItem);
        SwapFacilityUnit(fabBStation, lowFabItem);

        // --- 1. Low chain -> Player(s)' low-Q LMG(s) (Origin = Produced) ---
        SwapFacilityUnit(miningStation, lowRigItem);
        SwapFacilityUnit(refineryStation, lowRefineryItem);
        var playerLmgs = new List<EquippableItem>(playerCount);
        for (int p = 0; p < playerCount; p++)
        {
            var lowSteel = ProduceCompound(cache, refineryStation, steelKey, Array.Empty<ItemInstance>(), stationByKind);
            var lowGunForgingForLmg = ProduceCompound(cache, refineryStation, gunForgingKey, new[] { lowSteel }, stationByKind);
            var lowGunBarrel = ProduceCompound(cache, fabBStation, gunBarrelKey, new[] { lowGunForgingForLmg }, stationByKind);
            var lowBoardForLmg = ProduceCompound(cache, fabBStation, circuitBoardKey, Array.Empty<ItemInstance>(), stationByKind);
            var lowActuatorForLmg = ProduceMany(cache, fabBStation, actuatorKey, 2, new[] { lowBoardForLmg }, stationByKind);
            var lowAutoloaderForLmg = ProduceCompound(cache, fabBStation, autoloaderKey, lowActuatorForLmg, stationByKind);
            var playerLmg = ProduceEquippable(cache, fabBStation, lmgKey, new[] { lowGunBarrel, lowAutoloaderForLmg }, stationByKind);
            RemoveItemFromStationBays(fabBStation, playerLmg);
            playerLmgs.Add(playerLmg);
        }

        // --- 2. Elite chain A (>= 0.94) -> Fab A Offered elite Gun Barrel ---
        SwapFacilityUnit(miningStation, eliteRigItem);
        SwapFacilityUnit(refineryStation, eliteRefineryItem);
        var eliteSteelForBarrel = ProduceCompound(cache, refineryStation, steelKey, Array.Empty<ItemInstance>(), stationByKind);
        var eliteGunForging = ProduceCompound(cache, refineryStation, gunForgingKey, new[] { eliteSteelForBarrel }, stationByKind);
        var eliteGunBarrel = ProduceCompound(cache, fabAStation, gunBarrelKey, new[] { eliteGunForging }, stationByKind);
        // Leave produced elite Gun Barrel in fabAStation's ProductBay so StationServices.Offered exposes it for purchase.
        StoreInProductBay(fabAStation, eliteGunBarrel);

        // --- 3. Elite Fab A (Circuit Board -> Actuator -> Autoloader) + Low Fab B (Gun Forging -> Lined -> Coil Barrel) -> Sleeper 2x2 Charged Scattergun ---
        var eliteBoards = new List<ItemInstance>();
        for (int i = 0; i < 4; i++)
            eliteBoards.Add(ProduceCompound(cache, fabAStation, circuitBoardKey, Array.Empty<ItemInstance>(), stationByKind));
        var eliteActuators = new List<ItemInstance>();
        for (int i = 0; i < 4; i++)
            eliteActuators.Add(ProduceCompound(cache, fabAStation, actuatorKey, new[] { eliteBoards[i] }, stationByKind));
        var eliteAutoloaders = new List<ItemInstance>();
        for (int i = 0; i < 2; i++)
        {
            eliteAutoloaders.Add(ProduceCompound(
                cache, fabAStation, autoloaderKey,
                new[] { eliteActuators[i * 2], eliteActuators[i * 2 + 1] }, stationByKind));
        }

        SwapFacilityUnit(miningStation, lowRigItem);
        SwapFacilityUnit(refineryStation, lowRefineryItem);
        var lowGunForgings = new List<ItemInstance>();
        for (int i = 0; i < 4; i++)
        {
            var steel = ProduceCompound(cache, refineryStation, steelKey, Array.Empty<ItemInstance>(), stationByKind);
            lowGunForgings.Add(ProduceCompound(cache, refineryStation, gunForgingKey, new[] { steel }, stationByKind));
        }

        var lowLinedBarrels = new List<ItemInstance>();
        for (int i = 0; i < 4; i++)
            lowLinedBarrels.Add(ProduceCompound(cache, fabBStation, linedBarrelKey, new[] { lowGunForgings[i] }, stationByKind));

        var lowCoilBarrels = new List<ItemInstance>();
        for (int i = 0; i < 4; i++)
            lowCoilBarrels.Add(ProduceCompound(cache, fabBStation, coilBarrelKey, new[] { lowLinedBarrels[i] }, stationByKind));

        var sleeperInputs = new List<ItemInstance>();
        sleeperInputs.AddRange(lowCoilBarrels);
        sleeperInputs.AddRange(eliteAutoloaders);
        var sleeperScattergun = ProduceEquippable(cache, fabBStation, scattergunKey, sleeperInputs, stationByKind);
        RemoveItemFromStationBays(fabBStation, sleeperScattergun);

        // Clear leftover station ingredient residues so stations stay idle and do not consume offered elite Gun Barrel.
        ClearStationIngredients(miningStation);
        ClearStationIngredients(refineryStation);
        ClearStationIngredients(fabAStation);
        ClearStationIngredients(fabBStation);

        // Retool Fab A back to Gun Barrel (0 progress, idle) so station telemetry remains clean.
        var gunBarrelRecipe = cache.Get<RecipeData>(RecipeData.KeyOf(gunBarrelKey));
        Tooling.Tool(cache, eliteFabItem, gunBarrelRecipe);

        return (playerLmgs, sleeperScattergun);
    }

    private static void PrepareProductionStation(
        CultCache cache,
        ItemManager itemManager,
        Galaxy galaxy,
        OrbitalEntity station,
        CargoBayData largeStockBay,
        bool isWeaponFab)
    {
        bool wasActive = station.Active;
        if (wasActive) station.Deactivate();

        // Remove random generated stock so weapon fabs have clean free Stock cells (no Stall.Room).
        foreach (var stockBay in StationWants.RoleBays(station, BayRole.Stock).ToArray())
        {
            foreach (var item in stockBay.Cargo.Keys.ToArray())
                stockBay.Remove(item);
        }

        if (isWeaponFab && StationWants.RoleBays(station, BayRole.Stock).Sum(b => b.Data.InteriorShape.Coordinates.Length) < 16)
        {
            foreach (var oldBay in StationWants.RoleBays(station, BayRole.Stock).ToArray())
                station.TryUnequip(oldBay);

            var bayItem = (EquippableItem)itemManager.CreateInstance(ProductOf(cache, largeStockBay));
            if (!station.TryEquip(bayItem))
            {
                var fallbackBay = cache.GetByName<CargoBayData>("Secure Cargo Bay")
                                  ?? cache.GetByName<CargoBayData>("Cargo Bay");
                if (fallbackBay != null)
                {
                    for (int i = 0; i < 2; i++)
                        station.TryEquip((EquippableItem)itemManager.CreateInstance(ProductOf(cache, fallbackBay)));
                }
            }
        }

        var ingredientBayDesign = cache.GetByName<IngredientBayData>("Ingredient Bay")
                                  ?? throw new InvalidOperationException("Catalog missing Ingredient Bay.");
        var productBayDesign = cache.GetByName<ProductBayData>("Product Bay")
                               ?? throw new InvalidOperationException("Catalog missing Product Bay.");

        while (StationWants.RoleBays(station, BayRole.Ingredients).Count() < 2)
        {
            if (!station.TryEquip((EquippableItem)itemManager.CreateInstance(ProductOf(cache, ingredientBayDesign))))
                break;
        }
        while (StationWants.RoleBays(station, BayRole.Products).Count() < 2)
        {
            if (!station.TryEquip((EquippableItem)itemManager.CreateInstance(ProductOf(cache, productBayDesign))))
                break;
        }

        if (wasActive) station.Activate();
    }

    private static void SwapFacilityUnit(OrbitalEntity station, EquippableItem newUnit)
    {
        bool wasActive = station.Active;
        if (wasActive) station.Deactivate();

        var existing = station.Equipment.FirstOrDefault(eq =>
            StationKinds.IsRecipeFacility(station.ItemManager.GetData(eq.EquippableItem)));
        if (existing == null)
            throw new InvalidOperationException($"Station '{station.Name}' has no recipe facility slot.");

        var partIndex = existing.PartIndex;
        var pos = existing.Position;
        var rot = existing.EquippableItem.Rotation;
        if (station.TryUnequip(existing) == null)
            throw new InvalidOperationException($"Failed to unequip existing facility on '{station.Name}'.");

        newUnit.Rotation = rot;
        if (!station.TryEquip(newUnit, partIndex, pos))
            throw new InvalidOperationException($"Failed to equip replacement facility on '{station.Name}'.");

        if (wasActive) station.Activate();
    }

    private static ItemInstance ProduceCompound(
        CultCache cache,
        OrbitalEntity station,
        CultRecordKey outputKey,
        IReadOnlyList<ItemInstance> preProducedInputs,
        IReadOnlyDictionary<CultRecordKey, OrbitalEntity> stationByKind)
    {
        var recipe = cache.Get<RecipeData>(RecipeData.KeyOf(outputKey))
                     ?? throw new InvalidOperationException($"Missing recipe for '{outputKey.Value}'.");
        foreach (var input in preProducedInputs)
        {
            if (input != null)
                StoreInIngredientBay(station, input);
        }

        EnsureRecipeInputs(cache, station, recipe, stationByKind);
        RunSingleCycle(cache, station, recipe);
        return TakeLatestOutput(station, outputKey);
    }

    private static IReadOnlyList<ItemInstance> ProduceMany(
        CultCache cache,
        OrbitalEntity station,
        CultRecordKey outputKey,
        int cycles,
        IReadOnlyList<ItemInstance> preProducedInputs,
        IReadOnlyDictionary<CultRecordKey, OrbitalEntity> stationByKind)
    {
        var recipe = cache.Get<RecipeData>(RecipeData.KeyOf(outputKey))
                     ?? throw new InvalidOperationException($"Missing recipe for '{outputKey.Value}'.");
        foreach (var input in preProducedInputs)
        {
            if (input != null)
                StoreInIngredientBay(station, input);
        }

        var produced = new List<ItemInstance>(cycles);
        for (int c = 0; c < cycles; c++)
        {
            EnsureRecipeInputs(cache, station, recipe, stationByKind);
            RunSingleCycle(cache, station, recipe);
            produced.Add(TakeLatestOutput(station, outputKey));
        }
        return produced;
    }

    private static EquippableItem ProduceEquippable(
        CultCache cache,
        OrbitalEntity station,
        CultRecordKey outputKey,
        IReadOnlyList<ItemInstance> preProducedInputs,
        IReadOnlyDictionary<CultRecordKey, OrbitalEntity> stationByKind)
    {
        var recipe = cache.Get<RecipeData>(RecipeData.KeyOf(outputKey))
                     ?? throw new InvalidOperationException($"Missing recipe for '{outputKey.Value}'.");
        foreach (var input in preProducedInputs)
        {
            if (input != null)
                StoreInIngredientBay(station, input);
        }
        EnsureRecipeInputs(cache, station, recipe, stationByKind);
        RunSingleCycle(cache, station, recipe);

        var produced = StationWants.OutputBays(station, outputKey)
            .SelectMany(b => b.Cargo.Keys)
            .OfType<EquippableItem>()
            .LastOrDefault(i => i.Data.Key.Equals(outputKey))
            ?? throw new InvalidOperationException($"Production of '{outputKey.Value}' produced no EquippableItem in Stock bays.");
        return produced;
    }

    private static void EnsureRecipeInputs(
        CultCache cache,
        OrbitalEntity station,
        RecipeData recipe,
        IReadOnlyDictionary<CultRecordKey, OrbitalEntity> stationByKind)
    {
        void Ensure(CultRecordRef<ItemData> itemRef, int count)
        {
            if (!itemRef.IsSet() || count <= 0) return;
            var itemData = cache.Get<ItemData>(itemRef.Key);
            var hold = new EntityHold(station);
            int held = hold.Held(itemRef.Key);
            if (held >= count) return;

            if (itemData is SimpleCommodityData)
            {
                StoreInIngredientBay(station, new SimpleCommodity { Data = itemRef, Quantity = count - held });
                return;
            }

            if (itemData is CompoundCommodityData)
            {
                var subRecipe = cache.Get<RecipeData>(RecipeData.KeyOf(itemRef.Key))
                                ?? throw new InvalidOperationException($"Missing sub-recipe for '{itemData.Name}'.");
                OrbitalEntity subStation = subRecipe.StationKind.Key.Equals(station.Kind.Key)
                    ? station
                    : stationByKind.TryGetValue(subRecipe.StationKind.Key, out var mapped)
                        ? mapped
                        : throw new InvalidOperationException(
                            $"No sandbox station registered for kind '{subRecipe.StationKind.Key.Value}' needed by '{itemData.Name}'.");
                while (hold.Held(itemRef.Key) < count)
                {
                    var produced = ProduceCompound(cache, subStation, itemRef.Key, Array.Empty<ItemInstance>(), stationByKind);
                    StoreInIngredientBay(station, produced);
                }
            }
        }

        if (recipe.Inputs != null)
            foreach (var input in recipe.Inputs)
                Ensure(input.Commodity, input.Count);
        if (recipe.Upkeep != null)
            foreach (var upkeep in recipe.Upkeep)
                Ensure(upkeep.Commodity, upkeep.Count);
    }

    private static void RunSingleCycle(CultCache cache, OrbitalEntity station, RecipeData recipe)
    {
        var facilityEq = station.Equipment.FirstOrDefault(eq =>
            StationKinds.IsRecipeFacility(cache.Get<ItemData>(eq.EquippableItem.Data)))
            ?? throw new InvalidOperationException($"Station '{station.Name}' has no recipe facility.");

        if (Tooling.IsRawDesign(cache, facilityEq.EquippableItem.Data.Key))
        {
            var rawHold = new RawDepositHold(station, recipe.Output.Key);
            var (nextRun, rawStall) = Production.Advance(
                cache,
                new[] { recipe },
                facilityEq.EquippableItem.Run,
                recipe.Cycle,
                rawHold,
                facilityEq.EquippableItem.Lot);
            facilityEq.EquippableItem.Run = nextRun;
            if (rawStall != Stall.None)
                throw new InvalidOperationException($"Sandbox raw extraction of '{recipe.Output.Key.Value}' on '{station.Name}' stalled: {rawStall}.");
            return;
        }

        var facility = facilityEq.GetBehavior<Facility>()
                       ?? throw new InvalidOperationException($"Facility behavior missing on '{station.Name}'.");

        Tooling.Tool(cache, facilityEq.EquippableItem, recipe);
        facility.Span(recipe.Cycle);
        if (facility.Stall != Stall.None)
            throw new InvalidOperationException($"Sandbox production of '{recipe.Output.Key.Value}' on '{station.Name}' stalled: {facility.Stall}.");
    }

    private sealed class RawDepositHold : IGradedProductionHold
    {
        private readonly EntityHold _inner;
        private readonly CultRecordKey _rawKey;

        public RawDepositHold(Entity station, CultRecordKey rawKey)
        {
            _inner = new EntityHold(station);
            _rawKey = rawKey;
        }

        public ItemManager ItemManager => _inner.ItemManager;
        public ProductionOrigin OriginOf(int facilityLot) => _inner.OriginOf(facilityLot);
        public int Held(CultRecordKey design) => _inner.Held(design);
        public bool TryTake(IReadOnlyList<(CultRecordKey design, int units)> units) => _inner.TryTake(units);
        public bool TryPut(CultRecordKey design, int units) => _inner.TryPut(design, units);
        public int Room(CultRecordKey design) => _inner.Room(design);
        public float Deposit(CultRecordKey design) => design.Equals(_rawKey) ? 1f : 0f;
        public bool CanPutOutput(CultRecordKey design, int count) => _inner.CanPutOutput(design, count);
        public bool TryTakeGraded(
            IReadOnlyList<(string role, CultRecordKey design, int units)> slots,
            out List<(string role, CultRecordKey design, int lot, int units)> consumed) => _inner.TryTakeGraded(slots, out consumed);
        public bool TryPutLot(CultRecordKey design, int count, int lot) => _inner.TryPutLot(design, count, lot);
    }

    private static ItemInstance TakeLatestOutput(OrbitalEntity station, CultRecordKey outputKey)
    {
        var bay = StationWants.OutputBays(station, outputKey)
            .FirstOrDefault(b => b.Cargo.Keys.Any(i => i.Data.Key.Equals(outputKey)))
            ?? throw new InvalidOperationException($"Missing produced '{outputKey.Value}' on '{station.Name}'.");
        var item = bay.Cargo.Keys.Last(i => i.Data.Key.Equals(outputKey));
        return bay.Remove(item, item is ICommodityStack s ? s.Quantity : 1);
    }

    private static void StoreInIngredientBay(OrbitalEntity station, ItemInstance item)
    {
        foreach (var bay in StationWants.RoleBays(station, BayRole.Ingredients))
            if (bay.TryStore(item)) return;
        throw new InvalidOperationException($"No room in IngredientBay on '{station.Name}' for '{item.Data.Key.Value}'.");
    }

    private static void StoreInProductBay(OrbitalEntity station, ItemInstance item)
    {
        foreach (var bay in StationWants.RoleBays(station, BayRole.Products))
            if (bay.TryStore(item)) return;
        throw new InvalidOperationException($"No room in ProductBay on '{station.Name}' for '{item.Data.Key.Value}'.");
    }

    private static void RemoveItemFromStationBays(OrbitalEntity station, ItemInstance item)
    {
        foreach (var bay in station.CargoBays)
        {
            if (bay.Cargo.ContainsKey(item))
            {
                bay.Remove(item);
                return;
            }
        }
    }

    private static void ClearStationIngredients(OrbitalEntity station)
    {
        foreach (var bay in StationWants.RoleBays(station, BayRole.Ingredients))
            foreach (var item in bay.Cargo.Keys.ToArray())
                bay.Remove(item);
    }

    private static Ship BuildPlayerShip(
        CultCache cache,
        ItemManager itemManager,
        Galaxy galaxy,
        Zone zone,
        float2 spawnXz,
        string name,
        EquippableItem producedLowLmg,
        OrbitalEntity fabAStation,
        OrbitalEntity fabBStation,
        OrbitalEntity salvageStation)
    {
        var djinniHull = cache.GetByName<HullData>("Djinni")
                         ?? throw new InvalidOperationException("Catalog missing Djinni ship hull.");
        var hullProduct = ProductOf(cache, djinniHull);
        var hull = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(hullProduct, 0.55f));
        var player = new Ship(itemManager, zone, hull, itemManager.GameplaySettings.DefaultEntitySettings)
        {
            Name = name,
            IsPlayerShip = true,
            Faction = null
        };

        // Fit hardpoints (leaving Ballistic slots for our produced LMG).
        EquipHardpointDesign(cache, itemManager, player, HardpointType.ControlModule, "Cockpit 2x2", 0.60f);
        EquipHardpointDesign(cache, itemManager, player, HardpointType.Reactor, "Muon Fusion Reactor", 0.75f, "Compact Reactor");
        EquipHardpointDesign(cache, itemManager, player, HardpointType.Sensors, "Sensor Array", 0.80f, "Compact Sensor");
        EquipHardpointDesign(cache, itemManager, player, HardpointType.Shield, "Light Shield Projector", 0.60f);

        while (EquipHardpointDesign(cache, itemManager, player, HardpointType.Thruster, "Medium Drive", 0.65f, "High-Bypass Ion Drive")) { }
        while (EquipHardpointDesign(cache, itemManager, player, HardpointType.Radiator, "Thermal Sink", 0.70f, "Radiator")) { }

        // Equip produced low-Q LMG in the first Ballistic hardpoint.
        if (!TryEquipOnFirstMatchingHardpoint(cache, player, producedLowLmg, HardpointType.Ballistic))
            throw new InvalidOperationException("Failed to equip produced Light Machine Gun on player Djinni.");

        // Interior: 4x4+ Cargo Bay, Inspection Scanner, Tractor Beam, Heater, Capacitor, Targeting Computer.
        EquipInteriorDesign(cache, itemManager, player, "Large Cargo Bay", 0.60f, "Secure Cargo Bay", "Cargo Bay");
        EquipInteriorDesign(cache, itemManager, player, "Inspection Scanner", 0.75f);
        EquipInteriorDesign(cache, itemManager, player, "Tractor Beam", 0.70f);
        EquipInteriorDesign(cache, itemManager, player, "Industrial Thermostatic Heater", 0.70f);
        EquipInteriorDesign(cache, itemManager, player, "Capacitor", 0.70f);
        EquipInteriorDesign(cache, itemManager, player, "Targeting Computer", 0.70f);

        // Stock Ammo for Light Machine Gun.
        var ammoKey = NamedKey<SimpleCommodityData>(cache, "Ammo");
        var ammoData = cache.Get<SimpleCommodityData>(ammoKey);
        var bay = player.CargoBays.FirstOrDefault(b => b.Data.InteriorShape.Width >= 4 && b.Data.InteriorShape.Height >= 4)
                  ?? player.CargoBays.FirstOrDefault()
                  ?? throw new InvalidOperationException("Player ship has no cargo bay.");
        for (int i = 0; i < 3; i++)
            bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ammoKey), Quantity = ammoData.MaxStack });

        player.Position = new float3(spawnXz.x, player.RideHeight(spawnXz), spawnXz.y);
        player.Direction = new float2(0f, 1f);
        player.GenerateWeaponGroups();

        zone.Admit(player, piloted: false);

        // Verify required capabilities are fitted.
        if (player.Weapons.Count() != 1)
            throw new InvalidOperationException($"Expected 1 player weapon, got {player.Weapons.Count()}.");
        if (!player.GetBehaviors<Scanner>().Any())
            throw new InvalidOperationException("Player Inspection Scanner is not fitted.");
        if (!player.GetBehaviors<Pickup>().Any())
            throw new InvalidOperationException("Player Tractor Beam is not fitted.");
        if (!player.CargoBays.Any(b => b.Data.InteriorShape.Width >= 4 && b.Data.InteriorShape.Height >= 4))
            throw new InvalidOperationException("Player does not have a >=4x4 CargoBay.");

        return player;
    }

    private static Ship BuildNeutralHauler(
        CultCache cache,
        ItemManager itemManager,
        Galaxy galaxy,
        Zone zone,
        EquippableItem sleeperScattergun,
        OrbitalEntity fromStation,
        OrbitalEntity toStation,
        float2 playerPos)
    {
        var hullDesign = cache.GetByName<HullData>("Djinni")
                         ?? throw new InvalidOperationException("Catalog missing Djinni ship hull.");
        var hullProduct = ProductOf(cache, hullDesign);
        var hull = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(hullProduct, 0.40f));
        var haulerFaction = galaxy.ResolveFaction("Aero");
        var hauler = new Ship(itemManager, zone, hull, itemManager.GameplaySettings.DefaultEntitySettings)
        {
            Name = "Neutral Freight Hauler",
            Faction = haulerFaction
        };

        EquipHardpointDesign(cache, itemManager, hauler, HardpointType.ControlModule, "Cockpit 2x2", 0.50f);
        EquipHardpointDesign(cache, itemManager, hauler, HardpointType.Reactor, "Compact Reactor", 0.50f);
        EquipHardpointDesign(cache, itemManager, hauler, HardpointType.Sensors, "Compact Sensor", 0.50f);
        while (EquipHardpointDesign(cache, itemManager, hauler, HardpointType.Thruster, "Small Drive", 0.50f, "Medium Drive")) { }
        while (EquipHardpointDesign(cache, itemManager, hauler, HardpointType.Radiator, "Radiator", 0.50f)) { }

        EquipInteriorDesign(cache, itemManager, hauler, "Large Cargo Bay", 0.50f, "Secure Cargo Bay");
        EquipInteriorDesign(cache, itemManager, hauler, "Industrial Thermostatic Heater", 0.50f);
        EquipInteriorDesign(cache, itemManager, hauler, "Capacitor", 0.50f);

        var cargoBay = hauler.CargoBays.FirstOrDefault(b => b.Data.InteriorShape.Width >= 4 && b.Data.InteriorShape.Height >= 4)
                       ?? hauler.CargoBays.FirstOrDefault()
                       ?? throw new InvalidOperationException("Hauler missing >=4x4 CargoBay.");
        if (!cargoBay.TryStore(sleeperScattergun))
            throw new InvalidOperationException("Failed to store sleeper Charged Scattergun in neutral hauler CargoBay.");

        // Lightly armor hauler for Hamr combat pacing (2.3s vs 71.8s single-side starter-LMG TTK on Djinni).
        ScaleShipArmor(hauler, factor: 0.05f, hullDurabilityCap: 20f);

        var orderId = "sandbox-freight-route";
        var gunForgingKey = NamedKey<ItemData>(cache, "Gun Forging");
        var orderRes = StationCommands.SetHaulOrder(cache, fromStation, toStation, new[] { gunForgingKey }, orderId, "sandbox");
        if (!orderRes.Succeeded)
            throw new InvalidOperationException($"Failed to set sandbox haul order: {orderRes.Message}");

        // Place hauler along route near player so covert scanning engages immediately without long transit.
        var toDir = normalize(toStation.Position.xz - playerPos);
        var spawnXz = playerPos + new float2(80f, 140f);
        hauler.Position = new float3(spawnXz.x, hauler.RideHeight(spawnXz), spawnXz.y);
        hauler.Direction = lengthsq(toDir) > 1e-4f ? toDir : new float2(1f, 0f);
        hauler.GenerateWeaponGroups();

        zone.Admit(hauler, piloted: true);
        var assignRes = StationCommands.AssignShipHaul(cache, zone, hauler, HaulOrderData.KeyOf(orderId));
        if (!assignRes.Succeeded)
            throw new InvalidOperationException($"Failed to assign sandbox haul order: {assignRes.Message}");

        return hauler;
    }

    private static void ScaleShipArmor(Ship ship, float factor, float hullDurabilityCap)
    {
        if (ship.Hull != null && ship.Hull.Durability > hullDurabilityCap)
            ship.Hull.Durability = hullDurabilityCap;

        if (ship.Parts == null) return;
        for (int p = 0; p < ship.Parts.Length; p++)
        {
            var part = ship.Parts[p];
            if (part.OuterArmor != null && part.MaxOuterArmor != null)
            {
                for (int x = 0; x < part.OuterArmor.GetLength(0); x++)
                    for (int y = 0; y < part.OuterArmor.GetLength(1); y++)
                    {
                        part.OuterArmor[x, y] *= factor;
                        part.MaxOuterArmor[x, y] *= factor;
                    }
            }
            if (part.IsTwoSided && part.InnerArmor != null && part.MaxInnerArmor != null)
            {
                for (int x = 0; x < part.InnerArmor.GetLength(0); x++)
                    for (int y = 0; y < part.InnerArmor.GetLength(1); y++)
                    {
                        part.InnerArmor[x, y] *= factor;
                        part.MaxInnerArmor[x, y] *= factor;
                    }
            }
        }
    }

    private static bool EquipHardpointDesign(
        CultCache cache,
        ItemManager itemManager,
        Ship ship,
        HardpointType hardpointType,
        string primaryDesignName,
        float quality,
        string fallbackDesignName = null)
    {
        var design = cache.GetByName<EquippableItemData>(primaryDesignName)
                     ?? (fallbackDesignName != null ? cache.GetByName<EquippableItemData>(fallbackDesignName) : null);
        if (design == null) return false;
        var product = ProductOf(cache, design);
        var item = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(product, quality));
        if (TryEquipOnFirstMatchingHardpoint(cache, ship, item, hardpointType))
            return true;

        if (fallbackDesignName != null && !string.Equals(fallbackDesignName, primaryDesignName, StringComparison.Ordinal))
        {
            var fb = cache.GetByName<EquippableItemData>(fallbackDesignName);
            if (fb != null)
            {
                var fbItem = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(ProductOf(cache, fb), quality));
                return TryEquipOnFirstMatchingHardpoint(cache, ship, fbItem, hardpointType);
            }
        }
        return false;
    }

    private static bool TryEquipOnFirstMatchingHardpoint(CultCache cache, Ship ship, EquippableItem item, HardpointType hardpointType)
    {
        var data = cache.Get<EquippableItemData>(item.Data.Key);
        var hullData = cache.Get<HullData>(ship.Hull.Data.Key);
        if (data == null || hullData == null) return false;

        if (hullData.Hardpoints != null)
        {
            foreach (var hp in hullData.Hardpoints)
            {
                if (hp.Type != hardpointType || !hp.Takes(data)) continue;
                item.Rotation = hp.Rotation;
                var turned = hp.Rotation == ItemRotation.Clockwise || hp.Rotation == ItemRotation.CounterClockwise
                    ? new int2(data.Shape.Height, data.Shape.Width)
                    : new int2(data.Shape.Width, data.Shape.Height);
                for (int x = 1 - turned.x; x < hp.Shape.Width; x++)
                    for (int y = 1 - turned.y; y < hp.Shape.Height; y++)
                    {
                        if (ship.TryEquip(item, 0, hp.Position + new int2(x, y)))
                            return true;
                    }
            }
        }
        return false;
    }

    private static void EquipInteriorDesign(
        CultCache cache,
        ItemManager itemManager,
        Ship ship,
        string designName,
        float quality,
        params string[] fallbacks)
    {
        var candidates = new List<string> { designName };
        if (fallbacks != null) candidates.AddRange(fallbacks);

        foreach (var name in candidates)
        {
            var design = cache.GetByName<EquippableItemData>(name);
            if (design == null) continue;
            var empty = ship.UnoccupiedSpace;
            if (!design.Shape.FitsWithin(empty, out var rot, out var pos)) continue;
            var item = (EquippableItem)itemManager.CreateInstance(itemManager.CreateLot(ProductOf(cache, design), quality));
            item.Rotation = rot;
            if (ship.TryEquip(item, pos))
                return;
        }
        throw new InvalidOperationException($"Failed to equip interior design '{designName}' on '{ship.Name}'.");
    }

    private static FactionProductData ProductOf(CultCache cache, EquippableItemData design)
    {
        var key = cache.RefOf(design).Key;
        return cache.GetAll<FactionProductData>()
                   .Where(p => p.Design.Key.Equals(key))
                   .OrderBy(p => p.Name, StringComparer.Ordinal)
                   .FirstOrDefault()
               ?? throw new InvalidOperationException($"Design '{design.Name}' has no FactionProductData.");
    }

    private static CultRecordKey NamedKey<T>(CultCache cache, string name) where T : ItemData
    {
        var named = cache.GetAll<T>().Where(i => string.Equals(i.Name, name, StringComparison.Ordinal)).ToArray();
        if (named.Length != 1)
            throw new InvalidOperationException($"Expected 1 {typeof(T).Name} named '{name}', found {named.Length}.");
        return cache.RefOf(named[0]).Key;
    }
}
