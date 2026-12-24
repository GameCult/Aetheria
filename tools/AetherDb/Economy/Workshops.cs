using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;

// Economy content: the Workshop station plant (aetheria-living-world, cut hamr-living-zone-ultimate-weapon).
// A 2x2 GearData on a Facility mount holding WorkshopData { MaxQuality = 1f }, sold by a NotOffered product
// with Assembly { Mean = 0.95f, StandardDeviation = 0.02f }, and fitted to 'salvage' and 'shipyard' station kinds.
// Leaving trade-hub (Zenith, 2 Facility rows both occupied) untouched avoids StationFacilityRoomFaults and DemoTerminus RNG drift.
public sealed class Workshops : EconomyBatch
{
    private const string Id = "workshop";
    private const string Name = "Workshop";
    private const string Description = "Bays, jigs, and calibration benches for stripping, retrofitting, and reassembling ship modules.";
    private static readonly string[] Kinds = { "salvage", "shipyard" };

    public override void Author(EconomyAuthor author)
    {
        var catalog = author.Catalog;
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(ItemData).Assembly);
        var designKey = new CultRecordKey("facility:" + Id);
        var shape = new Shape(2, 2);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;

        if (!(catalog.Get(designKey) is GearData held && held.Name == Name && held.Description == Description && held.Hardpoint == HardpointType.Facility
              && held.Durability == 100 && held.Mass == 250 && held.Price == 1000 && held.Shape.Width == 2 && held.Shape.Height == 2 && held.Shape.Coordinates.Length == 4
              && held.Behaviors.Count == 1 && held.Behaviors[0] is WorkshopData workshop && workshop.MaxQuality == 1f
              && held.MinimumTemperature == Facilities.ThermalMin && held.MaximumTemperature == Facilities.ThermalMax
              && held.OptimalTemperature == Facilities.ThermalOptimal && held.PlateauWidth == Facilities.ThermalPlateau))
        {
            author.Put(new GearData
            {
                Name = Name,
                Description = Description,
                Hardpoint = HardpointType.Facility,
                Shape = shape,
                Durability = 100,
                Mass = 250,
                Price = 1000,
                Behaviors = { new WorkshopData { MaxQuality = 1f } },
                MinimumTemperature = Facilities.ThermalMin,
                MaximumTemperature = Facilities.ThermalMax,
                OptimalTemperature = Facilities.ThermalOptimal,
                PlateauWidth = Facilities.ThermalPlateau
            }, designKey);
        }

        var maker = Facilities.MakerOf(catalog, StationKindData.KeyOf(Kinds[0]).Value);
        var product = new FactionProductData
        {
            Name = $"{maker.Faction.Name} {Name}",
            Description = Description,
            Design = new CultRecordRef<CraftedItemData>(designKey),
            Manufacturer = new CultRecordRef<Faction>(maker.Key),
            Assembly = new AssemblyDistribution { Mean = 0.95f, StandardDeviation = 0.02f },
            NotOffered = true
        };
        var productKey = new CultRecordKey("product:facility:" + Id);
        var heldProduct = catalog.Get(productKey) as FactionProductData;
        if (heldProduct == null || !MessagePackSerializer.Serialize(heldProduct, options).SequenceEqual(MessagePackSerializer.Serialize(product, options)))
            author.Put(product, productKey);

        foreach (var kindId in Kinds)
        {
            var kindKey = StationKindData.KeyOf(kindId);
            var kind = catalog.Get<StationKindData>(kindKey)
                       ?? throw new InvalidOperationException($"Station kind '{kindId}' is not in the catalog.");
            if (!kind.Facilities.Any(facility => facility.Key.Equals(designKey)))
            {
                kind.Facilities = (kind.Facilities ?? new List<CultRecordRef<ItemData>>())
                    .Concat(new[] { new CultRecordRef<ItemData>(designKey) })
                    .ToList();
                author.Put(kind, kindKey);
            }
        }
    }
}
