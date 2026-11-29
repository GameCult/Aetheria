using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using Newtonsoft.Json;

// What a gas giant's atmosphere holds before its province weights it: a catalog record, keyed atmosphere:<id>. Its yields are
// read by Deposits through FieldKinds.Yield, as a field kind's are. Volatiles are not ore: FieldKinds.IsOre never reads this.
[CultDocument("aetheria.atmospheredata", "1"), MessagePackObject, JsonObject(MemberSerialization.OptIn)]
public class AtmosphereData
{
    [CultName, JsonProperty("name"), Key(0)]
    public string Name = "";

    [JsonProperty("yields"), Key(1)]
    public List<FieldYield> Yields = new List<FieldYield>();

    public static CultRecordKey KeyOf(string id) => new CultRecordKey("atmosphere:" + id);
}

// The one owner of what a zone's ground holds (ruling auto-mining-is-off-screen-only): the goods an ore rig mines or a skimmer
// skims, in units, derived from the zone's bodies and never stored. Production.Advance picks its raw recipes by it off screen,
// and an ore rig on screen works the rocks of the ore Production.Pick names from it.
public static class Deposits
{
    // The atmosphere every gas giant draws on, until a giant authors its own.
    public const string GasGiantAtmosphere = "gas-giant";

    // Each good's amount, in design-key order, zero dropped; empty for a null zone. A belt adds its kind's yields in this
    // province (FieldKinds.Yield) as shares of one, times what its rocks pay a miner once fully worn (the sum of
    // Settings.AsteroidYield over their sizes, the units FireControl.Extract splits by the same yields). A gas giant that is not
    // a sun adds the atmosphere's yields the same way, as shares of one times one.
    public static (CultRecordKey design, float amount)[] Of(Zone zone, CultCache catalog)
    {
        if (zone == null) return Array.Empty<(CultRecordKey, float)>();
        var province = zone.GalaxyZone?.Province?.Type ?? default;
        var held = new Dictionary<string, (CultRecordKey design, double amount)>(StringComparer.Ordinal);

        void Add((CultRecordRef<SimpleCommodityData> Commodity, float Amount)[] yields, double scale)
        {
            var total = yields.Sum(yield => (double) yield.Amount);
            if (!(total > 0) || !(scale > 0)) return;
            foreach (var yield in yields)
            {
                var key = yield.Commodity.Key;
                held.TryGetValue(key.Value, out var before);
                held[key.Value] = (key, before.amount + yield.Amount / total * scale);
            }
        }

        foreach (var belt in zone.AsteroidBelts.OrderBy(entry => entry.Value.Data.SiteOr(entry.Key), StringComparer.Ordinal))
        {
            var rocks = belt.Value.Data.Asteroids.Sum(rock => (double) zone.Settings.AsteroidYield.Evaluate(rock.Size));
            Add(FieldKinds.Yield(belt.Value.Data.Kind, province, catalog), rocks);
        }

        var giants = zone.Planets.Values.Count(body => body is GasGiantData && !(body is SunData));
        var atmosphere = catalog.Get<AtmosphereData>(AtmosphereData.KeyOf(GasGiantAtmosphere));
        if (giants > 0 && atmosphere != null) Add(FieldKinds.Yield(atmosphere.Yields, province, catalog), giants);

        return held.Values.Where(entry => entry.amount > 0).OrderBy(entry => entry.design.Value, StringComparer.Ordinal)
            .Select(entry => (entry.design, (float) entry.amount)).ToArray();
    }
}
