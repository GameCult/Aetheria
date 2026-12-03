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

    // The mining sortie the balance harness flies (EconomyLoop) and the demo refinery is tooled and sized for: the ship is held 40 units off each
    // rock of a belt in index order and fires on it until it breaks or SortieRockSeconds pass, until SortieSeconds end the sortie or the hold is
    // full. These are the harness's rig parameters and the one place they are written. The rest are balance knobs measured from that harness
    // (ruling economy-numbers-are-sim-tuned-knobs) on the starter's gear: a rock is seen at SortieInfoPerVisibility x its visibility at that
    // distance (Entity.ChunkInfo, saturated at 1); the lasers wear it SortieLaserWear a second times the hit chance FireControl.PSensor gives that
    // info at the targeting computer's SortieResolution; the guided missiles add SortieMissileWear only on a rock seen fully (a lock); SortieHold
    // is the units the hold takes before the first floats. A dim belt (Carbonaceous, Basaltic) is mined slowly, which is why a sortie there
    // brings home a tenth of what a Metallic belt does. RunStartTests pins the model against the harness belt by belt, and each constant against
    // the live player.
    public const float SortieSeconds = 150f;
    public const float SortieRockSeconds = 60f;
    public const float SortieInfoPerVisibility = 1f / 30f;
    public const float SortieResolution = 2f;
    public const float SortieLaserWear = 4.5f;
    public const float SortieMissileWear = 8f;
    public const int SortieHold = 132;

    // The wear a second the starter's guns put on a rock of this visibility at the harness's holding distance.
    public static float SortieWear(float visibility, GameplaySettings gameplay)
    {
        var info = Math.Min(1f, visibility * SortieInfoPerVisibility);
        var threshold = gameplay.TargetDetectionInfoThreshold;
        var hit = Math.Max(0f, Math.Min(1f, (info - threshold) / ((1f - threshold) / SortieResolution)));
        return SortieLaserWear * hit + (info >= 1f ? SortieMissileWear : 0f);
    }

    // The ores a rock pays by weight, read by FireControl.Extract for each unit it draws and by Sortie for what a sortie expects: the
    // belt's yields for the province, each scaled by exp(variance x g), g a stable hash of (field, index, ore) in [-1, 1).
    public static float[] RockWeights(Zone zone, CultRecordKey field, int index, (CultRecordKey Ore, float Amount)[] ores)
    {
        var site = zone.AsteroidBelts[field].Data.SiteOr(field);
        var weights = new float[ores.Length];
        for (var i = 0; i < ores.Length; i++)
        {
            var g = $"{site}:{index}:{ores[i].Ore.Value}".StableHash() / 2147483648.0 - 1.0;
            weights[i] = ores[i].Amount * (float) Math.Exp(zone.Settings.ChunkCompositionVariance * g);
        }
        return weights;
    }

    // The ore units a sortie to each belt of the zone mines, averaged over the belts (a sortie flies one), per ore in design-key order, zero
    // dropped. This, not Of's total rock mass, is what the first sorties bring home.
    public static (CultRecordKey design, float amount)[] Sortie(Zone zone, CultCache catalog, GameplaySettings gameplay)
    {
        if (zone == null || zone.AsteroidBelts.Count == 0) return Array.Empty<(CultRecordKey, float)>();
        var mined = new Dictionary<string, (CultRecordKey design, double amount)>(StringComparer.Ordinal);
        foreach (var belt in zone.AsteroidBelts.Keys)
            foreach (var (ore, units) in SortieOf(zone, belt, catalog, gameplay))
            {
                mined.TryGetValue(ore.Value, out var before);
                mined[ore.Value] = (ore, before.amount + units / zone.AsteroidBelts.Count);
            }
        return mined.Values.Where(entry => entry.amount > 0).OrderBy(entry => entry.design.Value, StringComparer.Ordinal)
            .Select(entry => (entry.design, (float) entry.amount)).ToArray();
    }

    // One sortie to one belt: Extract's own arithmetic (a rock pays its whole yield over its hitpoints, split by RockWeights) over the rocks
    // the sortie works, in index order, at the wear a rock of its visibility takes.
    public static (CultRecordKey ore, double units)[] SortieOf(Zone zone, CultRecordKey belt, CultCache catalog, GameplaySettings gameplay)
    {
        var data = zone.AsteroidBelts[belt].Data;
        var ores = FieldKinds.Yield(data.Kind, zone.GalaxyZone?.Province?.Type ?? default, catalog).Select(ore => (ore.Commodity.Key, ore.Amount)).ToArray();
        var mined = new double[ores.Length];
        double seconds = SortieSeconds, room = SortieHold;
        for (var index = 0; ores.Length > 0 && index < data.Asteroids.Length && seconds > 0 && room > 0; index++)
        {
            var wear = SortieWear(zone.ChunkVisibility(new ChunkId(belt, index)), gameplay);
            if (!(wear > 0f)) continue;
            var size = data.Asteroids[index].Size;
            var hitpoints = zone.Settings.AsteroidHitpoints.Evaluate(size);
            var spent = Math.Min(Math.Min(SortieRockSeconds, hitpoints / wear), seconds);
            var units = Math.Min(zone.Settings.AsteroidYield.Evaluate(size) * spent * wear / hitpoints, room);
            seconds -= spent;
            room -= units;
            var weights = RockWeights(zone, belt, index, ores);
            var total = weights.Sum();
            for (var i = 0; i < ores.Length; i++) mined[i] += units * weights[i] / total;
        }
        return ores.Select((ore, i) => (ore.Key, mined[i])).ToArray();
    }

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
