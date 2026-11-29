using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;

// Economy content: what a gas giant's atmosphere holds (aetheria-living-world, cut facility-extraction; ruling economy-is-never-faked,
// auto-mining-is-off-screen-only). One record, atmosphere:gas-giant, read by Deposits for every gas giant that is not a sun and by
// the Volatiles Skimmer's raw recipes through it. Volatiles are not ore (FieldKinds.IsOre reads field kinds only). The abundances are
// sim-tuned knobs (ruling economy-numbers-are-sim-tuned-knobs): first draft Methane 3, Water 2, Ammonia 1. Writes only where the stored
// record differs by fields, so a rerun touches nothing.
public sealed class Atmospheres : EconomyBatch
{
    private static readonly (string Id, string Name, (string Good, float Abundance)[] Yields)[] Table =
    {
        (Deposits.GasGiantAtmosphere, "Gas Giant Atmosphere", new[] { ("Ammonia", 1f), ("Methane", 3f), ("Water", 2f) })
    };

    public override void Author(EconomyAuthor author)
    {
        var catalog = author.Catalog;
        foreach (var (id, name, yields) in Table)
        {
            var wanted = new AtmosphereData { Name = name };
            foreach (var (good, abundance) in yields)
            {
                var named = catalog.GetAll<SimpleCommodityData>().Where(commodity => commodity.Name == good).ToArray();
                if (named.Length != 1) throw new InvalidOperationException($"The catalog holds {named.Length} commodities named '{good}', and an atmosphere needs exactly one.");
                wanted.Yields.Add(new FieldYield { Commodity = new CultRecordRef<SimpleCommodityData>(catalog.RefOf(named[0]).Key), Abundance = abundance });
            }
            // A stored yield carries a cache-minted element id, so a record is compared by its fields, never by bytes.
            var key = AtmosphereData.KeyOf(id);
            var held = catalog.Get<AtmosphereData>(key);
            var same = held != null && held.Name == wanted.Name && held.Yields.Count == wanted.Yields.Count
                && held.Yields.Zip(wanted.Yields, (a, b) => a.Commodity.Key.Equals(b.Commodity.Key) && a.Abundance == b.Abundance && a.Regional == b.Regional).All(equal => equal);
            if (!same) author.Put(wanted, key);
        }
    }
}
