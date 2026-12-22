using System.Collections.Generic;
using System.Linq;
using static CultMath.math;
using Xunit;

// Ruling ballistics-real-ammo: generation stocks combatants with rounds, because a magazine weapon reloads from cargo and a ship with
// no crates fires one magazine and goes quiet. Measured on ships the production generator returns, over the shipped catalog.
public sealed class AmmunitionStockingTests : RunStartFixture
{
    // Every generated ship whose weapons draw an ammunition type carries crates of each such type; a ship whose weapons draw none
    // carries none of an ammunition commodity it does not draw. Kills: generation that stocks nothing (every NPC gun dies after one magazine),
    // that stocks only one of several types, or that stocks ships with no use for them.
    [Fact]
    public void GeneratedShipsCarryTheAmmunitionTheirWeaponsDraw()
    {
        var generator = new LoadoutGenerator(ref _items.Random, _items, _galaxy, _galaxy.Entrance, _protagonist, .5f);
        var shipHulls = LoadoutGenerator.SoldHulls(_cache).Where(h => h.HullType == HullType.Ship).Select(h => h.Name).ToList();
        var ammunition = _cache.GetAll<WeaponItemData>().SelectMany(i => i.Behaviors.OfType<WeaponData>()).Where(w => w.AmmoType.IsSet())
            .Select(w => w.AmmoType.Key).Distinct().ToArray();
        Assert.NotEmpty(ammunition);
        var fed = 0;
        foreach (var name in shipHulls)
            for (var i = 0; i < 12; i++)
            {
                var pack = generator.GenerateShipLoadout(h => h.Name == name);
                if (pack == null) continue;
                var ship = EntitySerializer.Unpack(_items, null, pack);
                var drawn = ship.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key).Distinct().ToArray();
                foreach (var key in drawn)
                {
                    Assert.True(ship.CountItemsInCargo(key) > 0, $"{name}: a weapon draws {key.Value} and the hold has none");
                    Assert.Equal(Loadouts.AmmunitionCratesFor(ship, key), ship.CountItemsInCargo(key));
                }
                foreach (var key in ammunition.Except(drawn))
                    Assert.True(ship.CountItemsInCargo(key) == 0, $"{name}: no weapon draws {key.Value} and the hold carries it");
                if (drawn.Length > 0) fed++;
            }
        Assert.True(fed > 0, "fixture: some generated ship carries an ammunition-fed weapon");
    }

    // A generated turret reloads from its own hold like a ship: every ammunition type its weapons draw has crates in it. Kills: a turret
    // path that skips StockAmmunition, which leaves an ammo-fed turret quiet after one magazine.
    [Fact]
    public void GeneratedTurretsCarryTheAmmunitionTheirWeaponsDraw()
    {
        var generator = new LoadoutGenerator(ref _items.Random, _items, _galaxy, _galaxy.Entrance, _protagonist, .5f);
        var fed = 0;
        for (var i = 0; i < 60; i++)
        {
            var turret = EntitySerializer.Unpack(_items, null, generator.GenerateTurretLoadout());
            foreach (var key in turret.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key).Distinct())
            {
                fed++;
                Assert.Equal(Loadouts.AmmunitionCratesFor(turret, key), turret.CountItemsInCargo(key));
            }
        }
        Assert.True(fed > 0, "fixture: some generated turret carries an ammunition-fed weapon");
    }

    private static int[] FedTypesStocked(Entity ship, out int fed)
    {
        var keys = ship.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key).Distinct().ToArray();
        fed = keys.Length;
        return keys.Select(key => ship.CountItemsInCargo(key)).ToArray();
    }

    // A test hull, a one-cell ammunition-fed gun (a magazine of none, so the single-round rule is in play) and a bay,
    // in the shared catalog: the smallest authored ship that can carry crates.
    private (string Hull, (string, CultMath.int2, ItemRotation)[] Slots) FedFit(bool bay)
    {
        var shape = new Shape(7, 7);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        var hullData = new HullData { Name = "Fed Hull", HullType = HullType.Ship, Shape = shape, Durability = 10, Mass = 100 };
        _cache.Upsert(hullData);
        var rounds = _cache.Upsert(new SimpleCommodityData { Name = "Fed Rounds", Shape = new Shape(), Price = 1, MaxStack = 100 });
        _cache.Upsert(new WeaponItemData
        {
            Name = "Fed Gun", Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 1,
            Behaviors = { new InstantWeaponData { AmmoType = rounds, MagazineSize = 0 } }
        });
        _cache.Upsert(new WeaponItemData
        {
            Name = "Plain Gun", Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 1,
            Behaviors = { new InstantWeaponData { MagazineSize = 0 } }
        });
        var interior = new Shape(4, 4);
        foreach (var cell in interior.AllCoordinates) interior[cell] = true;
        _cache.Upsert(new CargoBayData { Name = "Fed Bay", Shape = new Shape(), InteriorShape = interior, Price = 20, Durability = 4 });
        var slots = new List<(string, CultMath.int2, ItemRotation)> { ("Fed Gun", int2(3, 3), ItemRotation.None) };
        if (bay) slots.Add(("Fed Bay", int2(4, 3), ItemRotation.None));
        return ("Fed Hull", slots.ToArray());
    }

    // A ship a scenario fits slot by slot (stage.Fit, no generator) that carries a bay and an ammunition-fed weapon ends with the crates that
    // weapon draws, and its own Reserve reads them. Kills: Materialize returning the entity unstocked (the authored ship fires one magazine).
    [Fact]
    public void AScenarioFitWithAFedWeaponAndABayCarriesItsCrates()
    {
        var (hull, slots) = FedFit(bay: true);
        var (_, _, staged, failures) = Launch(new Scripted(false, stage => stage.Player(stage.Fit(hull, slots), float2(0, 0))), Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var weapon = Assert.Single(staged.Player.Weapons);
        Assert.True(weapon.WeaponData.AmmoType.IsSet(), "fixture: the gun draws ammunition");
        Assert.Equal(LoadoutGenerator.AmmunitionCrates, weapon.Reserve);
    }

    // A ship summoned into a running zone is stocked like one a run start stages: a fed fit carries the crates its weapon draws,
    // and one whose scenario authored its cargo keeps exactly that. Kills: Summon skipping StockUnauthoredAmmunition.
    [Fact]
    public void ASummonedFedShipCarriesItsCrates()
    {
        var (hull, slots) = FedFit(bay: true);
        var (_, arena, staged, failures) = Launch(new Scripted(false, stage => stage.Player(stage.Bare("Djinni"), float2(0, 0))), Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));

        var summoned = ZoneStage.Summon(_items, arena, stage =>
        {
            stage.Place(stage.Fit(hull, slots), float2(300, 0));
            var authored = stage.Place(stage.Fit(hull, slots), float2(-300, 0));
            stage.Cargo(authored);
        }, failures);

        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.Equal(LoadoutGenerator.AmmunitionCrates, Assert.Single(summoned[0].Weapons).Reserve);
        Assert.Equal(0, Assert.Single(summoned[1].Weapons).Reserve);
    }

    // The Loadout path with the DEFAULT stocking argument (what the boss in ZoneGenerator and the console `fly` call): a ship built from a
    // Loadout holds the crates its fed weapon draws, and one whose only weapon draws nothing holds none. Kills: Materialize
    // dropping its default StockAmmunition (every Loadout-built armed ship fires one magazine).
    [Theory]
    [InlineData("Fed Gun", LoadoutGenerator.AmmunitionCrates)]
    [InlineData("Plain Gun", 0)]
    public void ALoadoutBuiltShipIsStockedByDefaultWithWhatItsWeaponsDraw(string gun, int crates)
    {
        var (hull, _) = FedFit(bay: true);
        EquippableItemData Design(string name) => _cache.GetAll<EquippableItemData>().Single(item => item.Name == name);
        var loadout = new Loadout { Name = "default stock", Hull = _cache.RefOf(_cache.GetAll<HullData>().Single(h => h.Name == hull)), WeaponGroups = new int[0][] };
        loadout.Slots.Add(new LoadoutSlot { Position = int2(3, 3), Rotation = ItemRotation.None, Design = _cache.RefOf(Design(gun)) });
        loadout.Slots.Add(new LoadoutSlot { Position = int2(4, 3), Rotation = ItemRotation.None, Design = _cache.RefOf(Design("Fed Bay")) });
        var failures = new List<string>();
        var ship = Loadouts.Materialize(_items, null, loadout, _ => null, failures);
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        var weapon = Assert.Single(ship.Weapons);
        Assert.Equal(gun == "Fed Gun", weapon.WeaponData.AmmoType.IsSet());
        Assert.Equal(crates, ship.CargoBays.Sum(bay => bay.Cargo.Keys.OfType<SimpleCommodity>().Sum(c => c.Quantity)));
    }

    // A scenario that authors a fit's cargo (stage.Cargo) gets exactly that cargo: its author named what the hold holds, so no crates are added.
    // Kills: stocking that ignores authored cargo and puts missiles into a scenario whose check counts what the hold carries.
    [Fact]
    public void AScenarioFitWhoseCargoIsAuthoredIsNotStocked()
    {
        var (hull, slots) = FedFit(bay: true);
        var (_, _, staged, failures) = Launch(new Scripted(false, stage =>
            stage.Cargo(stage.Player(stage.Fit(hull, slots), float2(0, 0)), "Fed Gun")), Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.Equal(0, Assert.Single(staged.Player.Weapons).Reserve);
    }

    // With no hold to put crates in there are none, and the fit still builds: stocking is bounded by what the ship can carry, never a failure.
    [Fact]
    public void AScenarioFitWithNoBayCarriesNoCratesAndStillBuilds()
    {
        var (hull, slots) = FedFit(bay: false);
        var (_, _, staged, failures) = Launch(new Scripted(false, stage => stage.Player(stage.Fit(hull, slots), float2(0, 0))), Inputs(() => GalaxySeed));
        Assert.True(failures.Count == 0, string.Join("; ", failures));
        Assert.Equal(0, Assert.Single(staged.Player.Weapons).Reserve);
    }

    // The new run's player ship (stage.Generated at the starting hull) and every ship the shipped main-galaxy scenario generates carry the crates
    // their weapons draw: nothing that reaches play with ammunition-fed weapons is left to one magazine.
    [Fact]
    public void ANewRunPlayerShipCarriesTheCratesItsWeaponsDraw()
    {
        var fed = 0;
        for (uint seed = GalaxySeed; seed < GalaxySeed + 8; seed++)
        {
            var (_, _, staged, failures) = Launch(new Scripted(false, stage => stage.Player(stage.Generated(stage.StartingHull), float2(0, 0)), seed),
                Inputs(() => seed));
            Assert.True(failures.Count == 0, string.Join("; ", failures));
            foreach (var key in staged.Player.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key).Distinct())
            {
                Assert.Equal(Loadouts.AmmunitionCratesFor(staged.Player, key), staged.Player.CountItemsInCargo(key));
                fed++;
            }
        }
        Assert.True(fed > 0, "fixture: some new-run player ship carries an ammunition-fed weapon");
    }

    // The HUD's ammunition label (Weapon.AmmoReadout): a magazine gun reads "magazine/reserve", a beam that names an AmmoType has no magazine (it
    // draws a crate per interval) and reads its reserve alone, a weapon that draws nothing reads empty. Kills: a label that prints the beam's
    // never-filled magazine as "0/N", or one that drops the magazine from a gun's.
    [Fact]
    public void TheAmmoLabelShowsAMagazineOnlyForAWeaponThatHasOne()
    {
        var (hull, _) = FedFit(bay: true);
        var rounds = _cache.GetAll<WeaponItemData>().Single(item => item.Name == "Fed Gun").Behaviors.OfType<WeaponData>().Single().AmmoType;
        _cache.Upsert(new WeaponItemData
        {
            Name = "Fed Beam", Hardpoint = HardpointType.Tool, Shape = new Shape(), Durability = 1,
            Behaviors = { new ConstantWeaponData { AmmoType = rounds } }
        });
        EquippableItemData Design(string name) => _cache.GetAll<EquippableItemData>().Single(item => item.Name == name);
        var loadout = new Loadout { Name = "label", Hull = _cache.RefOf(_cache.GetAll<HullData>().Single(h => h.Name == hull)), WeaponGroups = new int[0][] };
        foreach (var (name, x) in new[] { ("Fed Gun", 3), ("Fed Beam", 2), ("Plain Gun", 1), ("Fed Bay", 4) })
            loadout.Slots.Add(new LoadoutSlot { Position = int2(x, 3), Rotation = ItemRotation.None, Design = _cache.RefOf(Design(name)) });
        var failures = new List<string>();
        var ship = Loadouts.Materialize(_items, null, loadout, _ => null, failures);
        Assert.True(failures.Count == 0, string.Join("; ", failures));

        string Label(string name) => ship.Weapons.Single(weapon => _items.GetData(weapon.Item.EquippableItem).Name == name).AmmoReadout;
        var reserve = Loadouts.AmmunitionCratesFor(ship, rounds.Key);
        Assert.Equal(reserve.ToString(), Label("Fed Beam"));
        Assert.Equal($"{ship.Weapons.Single(w => _items.GetData(w.Item.EquippableItem).Name == "Fed Gun").Ammo}/{reserve}", Label("Fed Gun"));
        Assert.Equal("", Label("Plain Gun"));
        // The HUD shows the label (not the infinite-ammunition icon) exactly for the weapons that read something.
        bool Shown(string name) => ship.Weapons.Single(weapon => _items.GetData(weapon.Item.EquippableItem).Name == name).ShowsAmmoReadout;
        Assert.True(Shown("Fed Gun"));
        Assert.True(Shown("Fed Beam"));
        Assert.False(Shown("Plain Gun"));
    }

    private Ship BuildShipWithDistinctAmmoWeapons(ItemManager items, string hullName, string bayName, int ammoTypesWanted)
    {
        var hullData = _cache.GetAll<HullData>().Single(h => h.Name == hullName);
        var hull = (EquippableItem)items.CreateInstance(items.CreateLot(hullData, default, Loadouts.UnbrandedQuality));
        var ship = new Ship(items, null, hull, items.GameplaySettings.DefaultEntitySettings);

        if (bayName != null)
        {
            var bayData = _cache.GetAll<CargoBayData>().Single(b => b.Name == bayName);
            var bay = (EquippableItem)items.CreateInstance(items.CreateLot(bayData, default, Loadouts.UnbrandedQuality));
            Assert.True(ship.TryEquip(bay), $"{hullName}: failed to equip {bayName}");
        }

        var equippedTypes = new HashSet<GameCult.Caching.CultRecordKey>();
        foreach (var weaponData in _cache.GetAll<WeaponItemData>().OrderBy(w => w.Name, System.StringComparer.Ordinal))
        {
            var ammo = weaponData.Behaviors.OfType<WeaponData>().Select(b => b.AmmoType).FirstOrDefault(t => t.IsSet());
            if (!ammo.IsSet() || equippedTypes.Contains(ammo.Key)) continue;
            var weapon = (EquippableItem)items.CreateInstance(items.CreateLot(weaponData, default, Loadouts.UnbrandedQuality));
            if (ship.TryEquip(weapon))
            {
                equippedTypes.Add(ammo.Key);
                if (equippedTypes.Count >= ammoTypesWanted) break;
            }
        }
        Assert.Equal(ammoTypesWanted, equippedTypes.Count);
        return ship;
    }

    // Djinni (Durability=1000) rolling Small Cargo Bay (4 cells) with 2 distinct ammo types splits available cells
    // fairly across both types instead of exhausting the bay on the first type and dropping the second.
    [Theory]
    [InlineData(false, 10, 10)]
    [InlineData(true, 10, 5)]
    public void DjinniWithSmallCargoBaySplitsFreeCellsFairlyAcrossAmmoTypes(bool prefillOneCellConsumable, int expectedFirst, int expectedSecond)
    {
        var logs = new List<string>();
        var items = new ItemManager(1u, _cache, new ProvenanceLedger(), _items.GameplaySettings, logs.Add);
        var ship = BuildShipWithDistinctAmmoWeapons(items, "Djinni", "Small Cargo Bay", ammoTypesWanted: 2);

        if (prefillOneCellConsumable)
        {
            var consumableData = _cache.GetAll<ConsumableItemData>()
                .OrderBy(c => c.Name, System.StringComparer.Ordinal)
                .First(c => c.Shape.Coordinates.Length == 1);
            var consumable = items.CreateInstance(items.CreateLot(consumableData, default, Loadouts.UnbrandedQuality));
            Assert.True(ship.CargoBays.Any(b => b.TryStore(consumable)));
        }

        Loadouts.StockAmmunition(items, ship);

        Assert.DoesNotContain(logs, log => log.Contains("no room for"));
        var keys = ship.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key)
            .Distinct().OrderBy(k => k.Value, System.StringComparer.Ordinal).ToArray();
        Assert.Equal(2, keys.Length);
        Assert.Equal(expectedFirst, ship.CountItemsInCargo(keys[0]));
        Assert.Equal(expectedSecond, ship.CountItemsInCargo(keys[1]));
        foreach (var key in keys)
            Assert.Equal(Loadouts.AmmunitionCratesFor(ship, key), ship.CountItemsInCargo(key));
    }

    // Capital hulls (Nakovalnya, Durability=8000) scale up to a bounded cap (15 crates/type, never uncapped 96)
    // within Cargo Bay / Secure Cargo Bay capacity with zero overflow, and 0-bay hulls skip stocking without noise.
    [Theory]
    [InlineData("Cargo Bay", 15)]
    [InlineData("Secure Cargo Bay", 15)]
    [InlineData(null, 0)]
    public void NakovalnyaScalesWithinCapAndNeverOverflows(string bayName, int expectedCratesPerType)
    {
        var logs = new List<string>();
        var items = new ItemManager(1u, _cache, new ProvenanceLedger(), _items.GameplaySettings, logs.Add);
        var ship = BuildShipWithDistinctAmmoWeapons(items, "Nakovalnya", bayName, ammoTypesWanted: 1);
        Assert.Equal(8000f, ((HullData)items.GetData(ship.Hull)).Durability);

        Loadouts.StockAmmunition(items, ship);

        Assert.DoesNotContain(logs, log => log.Contains("no room for"));
        var keys = ship.Weapons.Select(w => w.WeaponData.AmmoType).Where(t => t.IsSet()).Select(t => t.Key).Distinct().ToArray();
        Assert.Single(keys);
        foreach (var key in keys)
        {
            Assert.Equal(expectedCratesPerType, ship.CountItemsInCargo(key));
            Assert.Equal(Loadouts.AmmunitionCratesFor(ship, key), ship.CountItemsInCargo(key));
        }
    }
}
