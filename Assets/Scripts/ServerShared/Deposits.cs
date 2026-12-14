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

    // The mining sortie the balance harness flies (EconomyLoop) and the demo refinery is tooled and sized for: the ship is held SortieHoldDistance
    // off each rock of a belt in index order and fires on it until it breaks or SortieRockSeconds pass, until SortieSeconds end the sortie or
    // the hold is full. These are the harness's rig parameters and the one place they are written.
    //
    // What a sortie mines is one function of the ship's gear, SortieOf over a SortieRig read from the staged ship (RigOf): the generator's
    // tooling and bay sizing read it, and the harness reads it beside the sortie it flies (LoopSample.Modeled). The rig is the guns' rated
    // damage a second (the lasers' at the holding distance), the targeting computer's resolution and the cargo cells; retuning any of them moves the model
    // and the harness together. A rock is seen at SortieInfoPerVisibility x its visibility at that distance (Entity.ChunkInfo, saturated at 1,
    // the starter's compact sensor); the lasers wear it at SortieLaserShare of their rated damage a second times the hit chance
    // FireControl.PSensor gives that info at the rig's resolution; the guided missiles add SortieMissileShare of theirs only on a rock seen fully
    // (a lock). The two shares are what a held gun of the live ship lands of its rated damage (its hull and power multipliers, heat, mount and
    // spread): balance knobs measured from the harness on the starter (ruling economy-numbers-are-sim-tuned-knobs) and pinned against it belt
    // by belt. A dim belt (Carbonaceous, Basaltic) is mined slowly, which is why a sortie there brings home a tenth of what a Metallic belt does.
    public const float SortieSeconds = 150f;
    public const float SortieRockSeconds = 60f;
    public const float SortieHoldDistance = 40f;
    public const float SortieInfoPerVisibility = 1f / 30f;
    public const float SortieLaserShare = 0.05625f;
    public const float SortieMissileShare = 4.2857f;

    // The gear a sortie is flown with, read from the staged ship: the rated damage a second of its guns that mine (at the holding distance) and of its guided missiles, its targeting computer's resolution (1 unaided) and its cargo cells.
    public readonly struct SortieRig
    {
        public readonly float LaserDps, MissileDps, Resolution;
        public readonly int Cells;

        public SortieRig(float laserDps, float missileDps, float resolution, int cells)
        {
            LaserDps = laserDps;
            MissileDps = missileDps;
            Resolution = resolution;
            Cells = cells;
        }
    }

    // The ship's rig. Rates the guns and the targeting computer first, so an unticked ship reads its nominal stats as a ticked one reads its own.
    public static SortieRig RigOf(Entity player)
    {
        float laser = 0f, missile = 0f;
        foreach (var weapon in player.Equipment.SelectMany(item => item.Behaviors).OfType<Weapon>())
        {
            weapon.Rate();
            if (weapon is LockWeapon) missile += weapon.DamagePerSecond; // a fused round bursts on the rock: its minimum range does not gate it
            else if (weapon.CanMine) laser += weapon.RangeDamagePerSecond(SortieHoldDistance);
        }
        var targeting = player.GetBehavior<TargetingSystem>();
        targeting?.Execute(0f);
        return new SortieRig(laser, missile, targeting?.Resolution ?? 1f, player.CargoBays.Sum(bay => bay.Data.InteriorShape.Coordinates.Length));
    }

    // The wear a second the rig's guns put on a rock of this visibility at the holding distance.
    public static float SortieWear(float visibility, GameplaySettings gameplay, SortieRig rig)
    {
        var info = Math.Min(1f, visibility * SortieInfoPerVisibility);
        var threshold = gameplay.TargetDetectionInfoThreshold;
        var hit = Math.Max(0f, Math.Min(1f, (info - threshold) / ((1f - threshold) / rig.Resolution)));
        return SortieLaserShare * rig.LaserDps * hit + (info >= 1f ? SortieMissileShare * rig.MissileDps : 0f);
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

    // The ore units a sortie to each belt of the zone mines, averaged over the belts a sortie can fly (a belt whose rocks the rig cannot wear
    // is no sortie: the harness faults it), per ore in design-key order, zero dropped. This, not Of's total rock mass, is what the first
    // sorties bring home.
    public static (CultRecordKey design, float amount)[] Sortie(Zone zone, CultCache catalog, GameplaySettings gameplay, SortieRig rig)
    {
        if (zone == null || zone.AsteroidBelts.Count == 0) return Array.Empty<(CultRecordKey, float)>();
        var flown = zone.AsteroidBelts.Keys.Select(belt => SortieOf(zone, belt, catalog, gameplay, rig)).Where(sortie => sortie.Sum(ore => ore.units) > 0).ToArray();
        var mined = new Dictionary<string, (CultRecordKey design, double amount)>(StringComparer.Ordinal);
        foreach (var sortie in flown)
            foreach (var (ore, units) in sortie)
            {
                mined.TryGetValue(ore.Value, out var before);
                mined[ore.Value] = (ore, before.amount + units / flown.Length);
            }
        return mined.Values.Where(entry => entry.amount > 0).OrderBy(entry => entry.design.Value, StringComparer.Ordinal)
            .Select(entry => (entry.design, (float) entry.amount)).ToArray();
    }

    // One sortie to one belt: Extract's own arithmetic (a rock pays its whole yield over its hitpoints, split by RockWeights) over the rocks
    // the sortie works, in index order, at the wear a rock of its visibility takes.
    public static (CultRecordKey ore, double units)[] SortieOf(Zone zone, CultRecordKey belt, CultCache catalog, GameplaySettings gameplay, SortieRig rig)
    {
        var data = zone.AsteroidBelts[belt].Data;
        var ores = FieldKinds.Yield(data.Kind, zone.GalaxyZone?.Province?.Type ?? default, catalog).Select(ore => (ore.Commodity.Key, ore.Amount)).ToArray();
        var mined = new double[ores.Length];
        // The hold takes its cells of the least stack among the belt's ores.
        double seconds = SortieSeconds, room = rig.Cells * ores.Select(ore => catalog.Get<SimpleCommodityData>(ore.Key)?.MaxStack ?? 1).DefaultIfEmpty(1).Min();
        for (var index = 0; ores.Length > 0 && index < data.Asteroids.Length && seconds > 0 && room > 0; index++)
        {
            var wear = SortieWear(zone.ChunkVisibility(new ChunkId(belt, index)), gameplay, rig);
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
