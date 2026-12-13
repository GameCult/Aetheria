using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using Xunit;

// The Inspection Scanner the catalog sells (campaign aetheria-release, cut scanner-catalog; rulings designs-are-tech-nodes,
// catalog-breadth-roles-and-components, sensor-stat-set, scan-held-beam, miss-terris-belongs-to-emily-r3), read from the shipped
// catalog and fitted to a shipped hull: what the design says, who sells it, and that a lot's roles move the figures they are
// authored on. The scanner's behaviour belongs to ScannerTests; this file owns the catalog's figures.
public sealed class InspectionScannerCatalogTests
{
    internal const string DesignName = "Inspection Scanner";
    private const string ScanArray = "scan array";
    private const string Discipline = "emission-discipline";

    private static GearData Design(CultCache cache) => Assert.Single(cache.GetAll<GearData>(), g => g.Name == DesignName);

    // The shipped hull with the scanner fitted before the ship goes live, from a lot minted at the product's own role means
    // (the mean is what the product's distribution is centred on; the roll's noise is not under test).
    private sealed class Rig : IDisposable
    {
        public readonly CultCache Cache = RestoredHullsTests.OpenCatalog();
        public readonly EquippedItem Scanner;

        public Rig(string maker)
        {
            var design = Design(Cache);
            var key = Cache.RefOf(design).Key;
            var product = Cache.GetAll<FactionProductData>().Single(p => p.Design.Key.Equals(key) && Cache.Get(p.Manufacturer).ShortName == maker);
            var hull = Cache.GetByName<HullData>("Longinus");
            var settings = RestoredHullsTests.Settings();
            var ledger = new ProvenanceLedger();
            ledger.Lots[1] = new Lot { Origin = new Attributed(), Quality = .5f };
            ledger.Lots[2] = new Lot
            {
                Origin = new Attributed(), Quality = 1f,
                Roles = product.Roles.Select(r => new RoleFill { Role = r.Role, Quality = r.Mean }).ToList(),
            };
            var items = new ItemManager(1u, Cache, ledger, settings, _ => { });
            var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "Test", Owner = null }, null);
            var ship = new Ship(items, zone, new EquippableItem { Data = Cache.RefOf<ItemData>(hull), Durability = hull.Durability, Lot = 1 }, settings.DefaultEntitySettings);
            Assert.True(ship.TryEquip(new EquippableItem { Data = Cache.RefOf<ItemData>(design), Durability = design.Durability, Lot = 2 }));
            zone.Admit(ship, piloted: false);
            zone.Update(0f);
            Scanner = ship.Equipment.Single(e => e.Data.Name == DesignName);
        }

        public void Dispose() => Cache.Dispose();

        public ScannerData Data => Assert.IsType<ScannerData>(Assert.Single(Scanner.Data.Behaviors));
        public float Read(Func<ScannerData, PerformanceStat> stat) => Scanner.Evaluate(stat(Data));
    }

    // Each figure reads the lot's quality for the role it is authored on, linearly (Range, ScanTime) or on the sensor curve
    // (InterceptFactor): the Finch lot (scan array .65, discipline .8) reads 480 and 7.4 s and an alpha of 1.5534, the Lucent lot
    // (.6, .2) 470, 7.6 s and .6168. A stat reading the wrong role, the wrong end or another curve lands elsewhere.
    [Theory]
    [InlineData("Finch", 480f, 7.4f, 1.5534f)]
    [InlineData("AU", 450f, 8f, 1f)]
    [InlineData("Lucent", 470f, 7.6f, .6168f)]
    public void AnInspectionScannersFiguresReadItsLotsRoles(string maker, float range, float scanTime, float alpha)
    {
        using var rig = new Rig(maker);

        Assert.Equal(range, rig.Read(d => d.Range), 2);
        Assert.Equal(scanTime, rig.Read(d => d.ScanTime), 2);
        Assert.Equal(alpha, rig.Read(d => d.InterceptFactor), 3);
    }

    [Fact]
    public void AQuietMakersLotIsHeardLessThanALoudMakersAtTheSameRange()
    {
        using var finch = new Rig("Finch");
        using var lucent = new Rig("Lucent");

        Assert.True(finch.Read(d => d.InterceptFactor) > lucent.Read(d => d.InterceptFactor), "alpha is how far it sees over how far it is heard: quiet is high");
    }
}
