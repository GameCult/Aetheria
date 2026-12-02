using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GameCult.Caching;

// What a station's intake and drain look like in the demo run of one seed (ruling station-intake-few-sorties: a station takes ore
// for a few sorties, then fills, and installed facilities work it down). Measurement only: it reads a booted copy of the catalog,
// fills the two demo stations with the holds the base loop's sorties mined (a faulted sortie is reported and left out) through the shipped sale (StationServices.TrySellOre), then reads
// the drain twice. On screen for a bounded window, stepping the arena; and by RegionClock spans on inactive copies for the
// window (which must agree with the steps: H-drain-sim) and for the long horizon (the same rule, FacilityProductionTests.
// OneSpanEqualsManySteps). Writes no catalog, changes no setting: every record it touches is in the booted scratch.

// One bay of a station before any sale: its usable cells, the free ones, and the units of each wanted ore it takes at that ore's MaxStack.
public sealed class BayIntake
{
    public string Name;
    public BayRole Role;
    public int Cells, Free;
    // Units of wanted ore the bay holds after the fill.
    public int Taken;
    public List<(string Ore, int Units)> Capacity = new List<(string, int)>();
}

// One sortie's hold offered to the station through the shipped sale.
public sealed class SortieSale
{
    // The ores of the hold as mined, with units; Held is what the station wants of them (the offer), Sold what its bays took.
    public string Hold;
    public int Held, Sold;
    public int Refused => Held - Sold;
}

public sealed class FacilityDrain
{
    public string Name;
    // One line per recipe the facility runs: output, cycle, inputs.
    public List<string> RunList = new List<string>();
    // Steps of the on-screen window per Stall, and the Stall the last span of the horizon ended in.
    public SortedDictionary<Stall, int> WindowSteps = new SortedDictionary<Stall, int>();
    public Stall HorizonEnd;
    // The ores some recipe of this facility draws that the station still holds when the horizon ends.
    public List<string> OresLeft = new List<string>();
    // The products of this facility that stand at their share of the silo when the horizon ends: no cycle of theirs can start.
    public List<string> Saturated = new List<string>();
}

public sealed class OreDrain
{
    public string Ore;
    // Units held after the fill and after each sim hour of the horizon (index 0 is the fill).
    public List<int> Hourly = new List<int>();
    // Sim seconds until none is held, or null with the facilities' last Stall.
    public double? EmptyAt;
    public string NeverBecause = "";
}

public sealed class OutputPile
{
    public string Metal;
    public List<int> Hourly = new List<int>();
}

// What a station's crew quarters asked of the hold over the horizon, by commodity (occupants x rate x time), and the spans their step went
// short in: the crew's draw read apart from the facilities' (finding crew-draw-unmeasured). The hold is shared, so what was taken is
// the asked less what the short spans dropped.
public sealed class CrewDrain
{
    public string Name;
    public int Occupants;
    public double Seconds;
    public int Spans, ShortSpans;
    public Dictionary<string, double> Asked = new Dictionary<string, double>();
}

public sealed class StationDrain
{
    public string Role, Name, Kind;
    public List<BayIntake> Bays = new List<BayIntake>();
    // The sorties to the first refusal, or all of them when the cap on sorties ended it.
    public List<SortieSale> Sorties = new List<SortieSale>();
    public bool Filled;
    public List<FacilityDrain> Facilities = new List<FacilityDrain>();
    public List<CrewDrain> Crew = new List<CrewDrain>();
    public List<OreDrain> Ores = new List<OreDrain>();
    public List<OutputPile> Outputs = new List<OutputPile>();
    // Sim seconds into the horizon at the end of the first span any facility ended stalled Room, or null.
    public double? FirstRoomStall;
    // With the supply on: sim seconds into the horizon when a product first stood at its share, and the count of wanted ores at the start and end.
    public double? FirstSaturated;
    public int WantedStart, WantedEnd;
    // Where the window by steps and by spans part: units held of a design, a facility's run progress, the sim time of its first Room stall.
    public List<string> WindowDisagreements = new List<string>();
}

public sealed class DrainSample
{
    public uint Seed;
    // The base loop's sorties of this seed: the usable ones fill the stations, the rest are faults and left out of the count.
    public int Usable;
    public List<LoopSample> Excluded = new List<LoopSample>();
    // Haulers taken out of the arena before anything else: the harness measures facilities, so no haul moves on screen or in the spans.
    public int Parked;
    public double WindowSeconds, HorizonHours;
    // The wanted ores were topped up through the landing rule every SupplySpan of the horizon.
    public bool Supplied;
    public List<StationDrain> Stations = new List<StationDrain>();
}

public static class EconomyDrain
{
    public const string HStall = "H-drain-stall", HSim = "H-drain-sim", HSortie = "H-drain-sortie", HSaturated = "H-drain-saturated";
    public const double DefaultWindowSeconds = 1200, DefaultHorizonHours = 24;
    // How often the supplied horizon brings the wanted ores again, in sim seconds (a multiple of RegionClock.Span): the resolution of the first-saturated time.
    private const double SupplySpan = 600;
    private const int MaxSorties = 500;
    // Stepped and spanned run progress differ by float rounding only; a skew of one step (0.02 s) is far outside this. A cycle that ends on a
    // span boundary is met by the steps one or two steps later, as their sum falls just short of it.
    private const double ProgressTolerance = 1e-3;

    // sorties are the base loop's samples of this seed (EconomyLoop.Sorties). A measured one that mined something fills the
    // stations with the ore it carried as mined; any other (ammunition out, the rig measured nothing) is reported as a fault by
    // Report and is not a sortie of the fill count. beforeWindow sees the arena after the fill and before the window is read by steps
    // or by spans (a test makes room or switches a facility off there); onStep sees it before each on-screen step (a test skews time).
    public static DrainSample Run(string root, uint seed, double windowSeconds, double horizonHours, IReadOnlyList<LoopSample> sorties,
        Action<DemoArena> beforeWindow = null, Action<DemoArena, int> onStep = null, bool supplied = false)
    {
        if (!double.IsFinite(windowSeconds) || windowSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(windowSeconds), "the window must be a positive, finite number of sim seconds");
        if (!double.IsFinite(horizonHours) || horizonHours <= 0) throw new ArgumentOutOfRangeException(nameof(horizonHours), "the horizon must be a positive, finite number of sim hours");
        using var demo = EconomyLoop.Boot(root, seed);
        var catalog = demo.Cache;
        // Parked in both paths: taken out of the arena before the fill, the window and the spans (DemoArena.ParkHaulers).
        var parked = demo.ParkHaulers();
        var usable = sorties.Where(s => s.Measured && s.Mined.Count > 0).ToList();
        var sample = new DrainSample { Seed = seed, Parked = parked, Usable = usable.Count, Excluded = sorties.Except(usable).ToList(), WindowSeconds = windowSeconds, HorizonHours = horizonHours, Supplied = supplied };
        var stations = new[] { ("processing", demo.Processing), ("trade-hub", demo.Zenith) };
        var runs = new List<StationRun>();
        foreach (var (role, station) in stations)
        {
            var drain = new StationDrain { Role = role, Name = station.Name, Kind = station.Kind.Key.Value };
            var ores = WantedOres(demo, station);
            foreach (var bay in station.CargoBays) drain.Bays.Add(Intake(demo, station, bay, ores));
            Fill(demo, station, usable, drain);
            for (var at = 0; at < drain.Bays.Count; at++)
                drain.Bays[at].Taken = station.CargoBays.ElementAt(at).Cargo.Keys.OfType<ICommodityStack>().Where(stack => ores.Contains(((ItemInstance) stack).Data.Key)).Sum(stack => stack.Quantity);
            sample.Stations.Add(drain);
            runs.Add(new StationRun(demo, station, drain, ores));
        }
        beforeWindow?.Invoke(demo);
        foreach (var run in runs) run.Copy();

        // The window on screen: the arena steps, every facility's Stall is read after each step, and the first Room is timed.
        var steps = (int) Math.Round(windowSeconds / EconomyLoop.Step);
        foreach (var run in runs)
        {
            run.Live = run.Station.Equipment.SelectMany(unit => unit.Behaviors.OfType<Facility>().Select(facility => (unit, facility))).ToArray();
            run.LiveRoom = new double?[run.Live.Length];
        }
        for (var step = 0; step < steps; step++)
        {
            onStep?.Invoke(demo, step);
            demo.Arena.Update(EconomyLoop.Step);
            foreach (var run in runs)
                for (var at = 0; at < run.Live.Length; at++)
                {
                    var tally = run.Drain.Facilities[at].WindowSteps;
                    var stall = run.Live[at].facility.Stall;
                    tally[stall] = tally.TryGetValue(stall, out var n) ? n + 1 : 1;
                    if (stall == Stall.Room && run.LiveRoom[at] == null) run.LiveRoom[at] = (step + 1) * (double) EconomyLoop.Step;
                }
        }
        // The same window by spans on the copy: the units held, each facility's run (recipe and progress) and the time of its first Room
        // must read as the steps did, to the span for the time. Held counts alone are blind to a facility that stalls Room. So is the run
        // progress: a Room-stalled facility holds at its Cycle whatever the time, so a skew there is caught only through its first-Room
        // time, within one span, and not at all after.
        foreach (var run in runs)
        {
            var spanRoom = new double?[run.Live.Length];
            run.Spans(run.WindowCopy, steps * (double) EconomyLoop.Step, (at, stalls) =>
            {
                for (var i = 0; i < stalls.Length; i++)
                    if (stalls[i] == Stall.Room && spanRoom[i] == null) spanRoom[i] = at;
            });
            var onScreen = Held(run.Station);
            var spanned = Held(run.WindowCopy);
            foreach (var design in onScreen.Keys.Union(spanned.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                onScreen.TryGetValue(design, out var a);
                spanned.TryGetValue(design, out var b);
                if (a != b) run.Drain.WindowDisagreements.Add($"{Name(catalog, design)} held {a} by steps against {b} by spans");
            }
            var copied = StationRun.Units(run.WindowCopy);
            for (var i = 0; i < run.Live.Length; i++)
            {
                var name = run.Drain.Facilities[i].Name;
                var (live, copy) = (run.Live[i].unit.EquippableItem.Run, copied[i].Run);
                var (liveRecipe, copyRecipe) = (live?.Recipe.Key.Value, copy?.Recipe.Key.Value);
                var (liveProgress, copyProgress) = (live?.Progress ?? 0, copy?.Progress ?? 0);
                if (liveRecipe != copyRecipe || Math.Abs(liveProgress - copyProgress) > ProgressTolerance)
                    run.Drain.WindowDisagreements.Add($"{name} run {liveRecipe ?? "idle"} at {liveProgress:0.###} s by steps against {copyRecipe ?? "idle"} at {copyProgress:0.###} s by spans");
                var (steppedRoom, spannedRoom) = (run.LiveRoom[i], spanRoom[i]);
                if (steppedRoom.HasValue != spannedRoom.HasValue || (steppedRoom.HasValue && !(steppedRoom.Value > spannedRoom.Value - RegionClock.Span - ProgressTolerance && steppedRoom.Value <= spannedRoom.Value + 2 * EconomyLoop.Step)))
                    run.Drain.WindowDisagreements.Add($"{name} first Room at {(steppedRoom.HasValue ? steppedRoom.Value.ToString("0.##", CultureInfo.InvariantCulture) : "never")} s by steps against {(spannedRoom.HasValue ? spannedRoom.Value.ToString("0.##", CultureInfo.InvariantCulture) : "never")} s by spans");
            }
        }

        // The horizon by spans on a copy of the filled station, sampled each sim hour.
        foreach (var run in runs) run.Horizon(horizonHours, supplied);
        return sample;
    }

    // The faults of a set of samples: a facility that ends the horizon stalled with ore it draws still held, and a window that steps
    // and spans read differently.
    public static List<EconomyFault> Report(IReadOnlyList<DrainSample> samples)
    {
        var faults = new List<EconomyFault>();
        foreach (var sample in samples)
        {
            foreach (var excluded in sample.Excluded)
                faults.Add(new EconomyFault(HSortie, $"seed {sample.Seed} belt {excluded.Belt + 1} of {excluded.Belts}", $"the base sortie is {excluded.Outcome} after {excluded.SimSeconds:0.#} s ({excluded.Units} units mined{(string.IsNullOrEmpty(excluded.Note) ? "" : ", " + excluded.Note)}): it is left out of the fill count."));
            foreach (var station in sample.Stations)
            {
                var where = $"seed {sample.Seed} {station.Role}";
                foreach (var facility in station.Facilities.Where(f => sample.Supplied && f.Saturated.Count > 0 && f.HorizonEnd == Stall.Room))
                    faults.Add(new EconomyFault(HSaturated, where, $"{facility.Name} ends the {sample.HorizonHours:0.##} h horizon stalled Room with {string.Join(", ", facility.Saturated)} at their share of the silo (first at {(station.FirstSaturated ?? 0) / 3600:0.##} h) and nothing taking them out: the station buys {station.WantedEnd} of the {station.WantedStart} goods it wanted and cannot use the ore it holds. Outflow is follow-up demo-fabricator-region and region-haul-legs."));
                foreach (var facility in station.Facilities.Where(f => !(sample.Supplied && f.Saturated.Count > 0 && f.HorizonEnd == Stall.Room) && f.OresLeft.Count > 0 && (f.HorizonEnd == Stall.Room || f.HorizonEnd == Stall.Inputs)))
                    faults.Add(new EconomyFault(HStall, where, facility.HorizonEnd == Stall.Inputs
                        ? $"{facility.Name} ends the {sample.HorizonHours:0.##} h horizon stalled Inputs holding {string.Join(", ", facility.OresLeft)}: no recipe that takes them can start, because a partner input has not arrived (supply-bound; the station is not failing to drain)."
                        : $"{facility.Name} ends the {sample.HorizonHours:0.##} h horizon stalled {facility.HorizonEnd} with {string.Join(", ", facility.OresLeft)} still held: the station does not drain what it took."));
                if (station.WindowDisagreements.Count > 0)
                    faults.Add(new EconomyFault(HSim, where, $"the {sample.WindowSeconds:0.##} s window by steps and by spans disagree: {string.Join("; ", station.WindowDisagreements)}."));
            }
        }
        return faults;
    }

    public static void Print(DrainSample sample, TextWriter output)
    {
        var inv = CultureInfo.InvariantCulture;
        output.WriteLine(string.Format(inv, "\nStation drain, seed {0} (window {1:0.##} s on screen and by spans; horizon {2:0.##} h by spans of {3:0} s{4})", sample.Seed, sample.WindowSeconds, sample.HorizonHours, RegionClock.Span, sample.Supplied ? ", wanted ores topped up every 600 s" : ""));
        output.WriteLine($"  haulers parked: {sample.Parked} (no haul moves on screen or in the spans: this block measures facilities; haul throughput is follow-up drain-haul-throughput, off-screen hauling region-haul-legs)");        output.WriteLine("  window compares units held, run progress and first-Room time; a Room-stalled facility holds at its cycle whatever the time, so a skew there shows only as first-Room time within one span");
        output.WriteLine("  window compares units held, run progress and first-Room time; a Room-stalled facility holds at its cycle whatever the time, so a skew there shows only as first-Room time within one span");
        output.WriteLine($"  sorties usable {sample.Usable} of {sample.Usable + sample.Excluded.Count}" + string.Concat(sample.Excluded.Select(x => $"; excluded belt {x.Belt + 1}/{x.Belts} {x.BeltKind} {x.Outcome} at {x.SimSeconds:0.#} s")));
        foreach (var station in sample.Stations)
        {
            output.WriteLine($"  {station.Role} {station.Name} ({station.Kind})");
            foreach (var bay in station.Bays)
                output.WriteLine($"    bay {bay.Name} | {bay.Role.ToString().ToLowerInvariant()} | cells {bay.Cells} | free {bay.Free} | ore units at MaxStack: {(bay.Capacity.Count == 0 ? "none wanted" : string.Join("; ", bay.Capacity.GroupBy(c => c.Units).Select(g => $"{g.Key} each of {string.Join(", ", g.Select(c => c.Ore))}")))} | wanted ore held after the fill: {bay.Taken}");
            output.WriteLine(station.Sorties.Count == 0
                ? "    sorties to fill: none (no usable sortie)"
                : $"    sorties to fill: {station.Sorties.Count}{(station.Filled ? "" : "+ (the station took the whole hold of the last one or the cap on sorties ended it)")} | per sortie (hold as mined | wanted sold refused): {string.Join("; ", station.Sorties.Select(s => $"{s.Hold} | {s.Held} {s.Sold} {s.Refused}"))}");
            foreach (var facility in station.Facilities)
            {
                output.WriteLine($"    facility {facility.Name}: {facility.RunList.Count} recipes");
                foreach (var line in facility.RunList) output.WriteLine("      " + line);
                var total = facility.WindowSteps.Values.Sum();
                output.WriteLine($"      window stalls: {(total == 0 ? "no steps" : string.Join(", ", facility.WindowSteps.Select(kv => string.Format(inv, "{0} {1:0.#}%", kv.Key, 100.0 * kv.Value / total))))} | horizon ends {facility.HorizonEnd}");
            }
            foreach (var crew in station.Crew.Where(c => c.Spans > 0))
                output.WriteLine(string.Format(inv, "    crew {0} ({1} occupants): per sim hour asked {2} | short in {3} of {4} spans", crew.Name, crew.Occupants,
                    string.Join(", ", crew.Asked.Select(kv => string.Format(inv, "{0} {1:0.##}", kv.Key, kv.Value * 3600 / crew.Seconds))), crew.ShortSpans, crew.Spans));
            output.WriteLine(station.WindowDisagreements.Count == 0
                ? "    window by steps and by spans: units held, run progress and first Room time agree"
                : $"    window by steps and by spans: DISAGREE: {string.Join("; ", station.WindowDisagreements)}");
            foreach (var ore in station.Ores)
            {
                var drained = ore.Hourly[0] - ore.Hourly[ore.Hourly.Count - 1];
                var hours = (ore.EmptyAt ?? sample.HorizonHours * 3600) / 3600;
                output.WriteLine(string.Format(inv, "    ore {0}: {1} held after the fill, {2:0.##} per sim hour drained, full to empty {3} | per hour {4}", ore.Ore, ore.Hourly[0], hours > 0 ? drained / hours : 0,
                    ore.EmptyAt.HasValue ? ore.EmptyAt.Value.ToString("0", inv) + " sim s (" + (ore.EmptyAt.Value / 3600).ToString("0.##", inv) + " h)" : "never (" + ore.NeverBecause + ")", string.Join(" ", ore.Hourly)));
            }
            foreach (var pile in station.Outputs.Where(p => p.Hourly.Any(units => units > 0)))
                output.WriteLine($"    output {pile.Metal}: units held per hour {string.Join(" ", pile.Hourly)}");
            var empty = station.Outputs.Where(p => p.Hourly.All(units => units == 0)).Select(p => p.Metal).ToList();
            if (empty.Count > 0) output.WriteLine($"    outputs held at 0 all horizon: {string.Join(", ", empty)}");
            if (sample.Supplied && station.Outputs.Count > 0)
                output.WriteLine(station.FirstSaturated.HasValue
                    ? string.Format(inv, "    supplied: first product at its share at {0:0} sim s ({1:0.##} h); wanted goods {2} -> {3}; at the horizon saturated: {4}", station.FirstSaturated.Value, station.FirstSaturated.Value / 3600, station.WantedStart, station.WantedEnd,
                        string.Join(", ", station.Facilities.SelectMany(f => f.Saturated).Distinct()))
                    : string.Format(inv, "    supplied: no product reached its share in the horizon; wanted goods {0} -> {1}", station.WantedStart, station.WantedEnd));
            if (station.Outputs.Count > 0)
                output.WriteLine(station.FirstRoomStall.HasValue
                    ? string.Format(inv, "    first Room stall at {0:0} sim s ({1:0.##} h)", station.FirstRoomStall.Value, station.FirstRoomStall.Value / 3600)
                    : "    no Room stall in the horizon");
        }
    }

    // The ores the station wants, in key order: what a sortie can bring that it will take.
    private static List<CultRecordKey> WantedOres(DemoArena demo, Entity station) =>
        StationWants.Of(station).Where(key => FieldKinds.IsOre(demo.Cache, demo.Cache.Get<ItemData>(key))).OrderBy(key => key.Value, StringComparer.Ordinal).ToList();

    private static string Name(CultCache catalog, string key) => catalog.Get<ItemData>(new CultRecordKey(key))?.Name ?? key;

    // One bay as it is booted: capacity for each wanted ore is measured on an inactive copy of the station, so the sale below
    // never moves it.
    private static BayIntake Intake(DemoArena demo, Entity station, EquippedCargoBay bay, List<CultRecordKey> ores)
    {
        var shape = bay.Data.InteriorShape;
        var cells = shape.AllCoordinates.Count(v => shape[v]);
        var used = shape.AllCoordinates.Count(v => shape[v] && bay.Occupancy[v.x, v.y] != null);
        var intake = new BayIntake { Name = bay.Name, Role = bay.Data.Role, Cells = cells, Free = cells - used };
        var at = station.CargoBays.ToList().IndexOf(bay);
        foreach (var ore in ores)
        {
            var copy = Copy(demo, station).CargoBays.ElementAt(at);
            var maxStack = demo.Cache.Get<SimpleCommodityData>(ore).MaxStack;
            var units = 0;
            while (copy.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = maxStack })) units += maxStack;
            // The last, partial stack: halve the quantity until one fits.
            for (var quantity = maxStack / 2; quantity >= 1; quantity /= 2)
                while (copy.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = quantity })) units += quantity;
            intake.Capacity.Add((demo.Cache.Get<ItemData>(ore).Name, units));
        }
        return intake;
    }

    // Sorties to fill: the usable sorties of the seed in turn, each hold as it was mined, sold through the shipped sale until a sortie
    // sells less than the station wanted of it. The hold is the player's own; what the sale leaves aboard is put away.
    private static void Fill(DemoArena demo, Entity station, List<LoopSample> usable, StationDrain drain)
    {
        if (usable.Count == 0) return;
        var player = demo.Player;
        for (var sortie = 0; sortie < MaxSorties; sortie++)
        {
            var mined = usable[sortie % usable.Count];
            foreach (var (ore, units) in mined.Mined)
            {
                var maxStack = demo.Cache.Get<SimpleCommodityData>(ore).MaxStack;
                for (var left = units; left > 0;)
                {
                    var quantity = Math.Min(left, maxStack);
                    if (!player.CargoBays.Any(bay => bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = quantity })))
                        throw new InvalidOperationException($"seed {drain.Name}: the player's hold cannot take back the {units} units of {ore.Value} its sortie mined");
                    left -= quantity;
                }
            }
            var credits = 0;
            var result = StationServices.TrySellOre(player.CargoBays, station, ref credits);
            drain.Sorties.Add(new SortieSale { Hold = string.Join(", ", mined.Mined.Select(m => $"{m.Units} {demo.Cache.Get<ItemData>(m.Ore).Name}")), Held = result.Offered, Sold = result.Sold });
            foreach (var bay in player.CargoBays)
                foreach (var stack in bay.Cargo.Keys.OfType<SimpleCommodity>().Where(s => mined.Mined.Any(m => m.Ore.Equals(s.Data.Key))).ToList())
                    bay.Remove(stack);
            if (result.Offered == 0) return;
            if (result.Sold < result.Offered) { drain.Filled = true; return; }
        }
    }

    // An inactive copy of a station as it stands, through the bytes a save would hold: Pack alone shares the stack objects with the
    // live station, so a copy's sale or take would move the original's units.
    public static Entity Copy(DemoArena demo, Entity station) =>
        EntitySerializer.Unpack(demo.Items, demo.Arena, EntitySerializer.Copy(EntitySerializer.Pack(station)));

    private static Dictionary<string, int> Held(Entity entity)
    {
        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var bay in entity.CargoBays)
            foreach (var stack in bay.Cargo.Keys.OfType<ICommodityStack>())
            {
                var key = ((ItemInstance) stack).Data.Key.Value;
                held[key] = held.TryGetValue(key, out var n) ? n + stack.Quantity : stack.Quantity;
            }
        return held;
    }

    // One station through the window and the horizon: the live one on screen, and inactive copies of it as it stood after the fill.
    private sealed class StationRun
    {
        public readonly DemoArena Demo;
        public readonly Entity Station;
        public readonly StationDrain Drain;
        public readonly List<CultRecordKey> Ores;
        public Entity WindowCopy, HorizonCopy;
        public (EquippedItem unit, Facility facility)[] Live = Array.Empty<(EquippedItem, Facility)>();
        // The sim second each live facility first stalled Room on screen, null while it has not.
        public double?[] LiveRoom = Array.Empty<double?>();

        public StationRun(DemoArena demo, Entity station, StationDrain drain, List<CultRecordKey> ores)
        {
            Demo = demo;
            Station = station;
            Drain = drain;
            Ores = ores;
        }

        public void Copy()
        {
            WindowCopy = EconomyDrain.Copy(Demo, Station);
            HorizonCopy = EconomyDrain.Copy(Demo, Station);
            foreach (var unit in Crews(Station))
                Drain.Crew.Add(new CrewDrain { Name = Demo.Items.GetData(unit.EquippableItem).Name, Occupants = unit.Behaviors.Select(b => b.Data).OfType<HabitationData>().First().Capacity });
            foreach (var (unit, facility) in Facilities(Station))
            {
                var design = Demo.Items.GetData(unit.EquippableItem);
                var drain = new FacilityDrain { Name = design.Name };
                foreach (var recipe in Production.RunList(Demo.Cache, Demo.Cache.RefOf(design).Key))
                    drain.RunList.Add($"{Demo.Cache.Get(recipe.Output).Name} x{recipe.OutputCount} | cycle {recipe.Cycle:0.##} s | takes {string.Join(", ", Production.Draws(Demo.Cache, recipe).Select(key => Name(Demo.Cache, key.Value)))}");
                Drain.Facilities.Add(drain);
            }
        }

        // The facility gear of an entity, in equipment order: the order every per-facility list here is indexed in.
        public static EquippableItem[] Units(Entity entity) =>
            entity.Equipment.Where(unit => unit.Behaviors.OfType<Facility>().Any()).Select(unit => unit.EquippableItem).ToArray();

        // The habitation units of an entity, in equipment order: the order Drain.Crew is indexed in.
        private static EquippedItem[] Crews(Entity entity) => entity.Equipment.Where(unit => unit.Behaviors.OfType<Habitation>().Any()).ToArray();

        private static IEnumerable<(EquippedItem unit, Facility facility)> Facilities(Entity entity) =>
            entity.Equipment.SelectMany(unit => unit.Behaviors.OfType<Facility>().Select(facility => (unit, facility)));

        // The copy's facilities and crew quarters, each advanced through `seconds` of sim time in spans of RegionClock.Span by the off-screen
        // step the game ships (RegionClock.AdvanceInstalled), in equipment order. Returns the Stall each facility ended in; each sees the sim
        // time and the stalls after every span. With a tally, each span adds what the crew asked of the hold (the unit's Habitants.Size, Capacity before its first step, x rate x span) and
        // whether a quarters' step went short (Habitation.Shortfall), indexed as Drain.Crew.
        public Stall[] Spans(Entity copy, double seconds, Action<double, Stall[]> each = null, IReadOnlyList<CrewDrain> tally = null)
        {
            var facilities = Facilities(copy).Select(f => f.facility).ToArray();
            var crews = Crews(copy);
            var last = new Stall[facilities.Length];
            for (var at = 0.0; at < seconds - 1e-9;)
            {
                var span = Math.Min(RegionClock.Span, seconds - at);
                RegionClock.AdvanceInstalled(copy, span);
                for (var i = 0; i < facilities.Length; i++) last[i] = facilities[i].Stall;
                for (var c = 0; tally != null && c < crews.Length; c++)
                {
                    var habitation = crews[c].Behaviors.OfType<Habitation>().First();
                    var data = (HabitationData) habitation.Data;
                    tally[c].Spans++;
                    tally[c].Seconds += span;
                    if (habitation.Shortfall.Count > 0) tally[c].ShortSpans++;
                    foreach (var row in data.Table)
                    {
                        var name = Name(Demo.Cache, row.Commodity.Key.Value);
                        tally[c].Asked[name] = tally[c].Asked.GetValueOrDefault(name) + (crews[c].EquippableItem.Habitants?.Size ?? data.Capacity) * row.PerOccupantHour * span / 3600;
                    }
                }
                at += span;
                each?.Invoke(at, last);
            }
            return last;
        }

        public void Horizon(double hours, bool supplied = false)
        {
            var catalog = Demo.Cache;
            var hold = new EntityHold(HorizonCopy);
            var facilities = Facilities(HorizonCopy).Select(f => f.unit).ToArray();
            var outputs = facilities.SelectMany(unit => Production.RunList(catalog, unit.EquippableItem.Data.Key)).Select(r => r.Output.Key).Distinct().OrderBy(k => k.Value, StringComparer.Ordinal).ToList();
            var oreKeys = Ores.Where(ore => supplied || hold.Held(ore) > 0).ToList();
            Drain.WantedStart = StationWants.Of(HorizonCopy).Count;
            var recipes = facilities.SelectMany(unit => Production.RunList(catalog, unit.EquippableItem.Data.Key)).GroupBy(r => r.Output.Key).Select(g => g.First()).ToList();
            List<RecipeData> Full() => recipes.Where(recipe => StationWants.Room(HorizonCopy, recipe.Output.Key) < recipe.OutputCount).ToList();
            foreach (var ore in oreKeys) Drain.Ores.Add(new OreDrain { Ore = Name(catalog, ore.Value) });
            foreach (var metal in outputs) Drain.Outputs.Add(new OutputPile { Metal = Name(catalog, metal.Value) });
            void Sample()
            {
                for (var i = 0; i < oreKeys.Count; i++) Drain.Ores[i].Hourly.Add(hold.Held(oreKeys[i]));
                for (var i = 0; i < outputs.Count; i++) Drain.Outputs[i].Hourly.Add(hold.Held(outputs[i]));
            }
            // The shipped sale's landing, as a seller bringing the ore again every span: each ore into the bays that may hold it, to their room.
            void TopUp()
            {
                foreach (var ore in Ores)
                {
                    var maxStack = catalog.Get<SimpleCommodityData>(ore).MaxStack;
                    foreach (var (bays, room) in StationWants.Landing(HorizonCopy, ore).ToArray())
                    {
                        var left = room;
                        for (var quantity = maxStack; quantity >= 1; quantity /= 2)
                            while (left >= quantity && bays.Any(bay => bay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(ore), Quantity = quantity }))) left -= quantity;
                    }
                }
            }
            if (supplied) TopUp();
            Sample();
            var nextHour = 3600.0;
            var nextSupply = SupplySpan;
            var ends = Spans(HorizonCopy, hours * 3600, (at, stalls) =>
            {
                if (!Drain.FirstRoomStall.HasValue && stalls.Any(stall => stall == Stall.Room)) Drain.FirstRoomStall = at;
                if (supplied && at >= nextSupply - 1e-9)
                {
                    if (!Drain.FirstSaturated.HasValue && Full().Count > 0) Drain.FirstSaturated = at;
                    TopUp();
                    nextSupply += SupplySpan;
                }
                for (var i = 0; i < oreKeys.Count; i++)
                    if (!Drain.Ores[i].EmptyAt.HasValue && hold.Held(oreKeys[i]) == 0) Drain.Ores[i].EmptyAt = at;
                if (at >= nextHour - 1e-9) { Sample(); nextHour += 3600; }
            }, Drain.Crew);
            Drain.WantedEnd = StationWants.Of(HorizonCopy).Count;
            var saturated = Full().Select(recipe => Name(catalog, recipe.Output.Key.Value)).ToList();
            HashSet<CultRecordKey> Draws(EquippedItem unit) => Production.RunList(catalog, unit.EquippableItem.Data.Key).SelectMany(recipe => Production.Draws(catalog, recipe)).ToHashSet();
            for (var i = 0; i < ends.Length; i++)
            {
                var draws = Draws(facilities[i]);
                Drain.Facilities[i].HorizonEnd = ends[i];
                Drain.Facilities[i].Saturated = saturated;
                Drain.Facilities[i].OresLeft = oreKeys.Where(ore => draws.Contains(ore) && hold.Held(ore) > 0).Select(ore => Name(catalog, ore.Value)).ToList();
            }
            for (var i = 0; i < oreKeys.Count; i++)
            {
                if (Drain.Ores[i].EmptyAt.HasValue) continue;
                var drawers = Enumerable.Range(0, facilities.Length).Where(f => Draws(facilities[f]).Contains(oreKeys[i])).ToList();
                Drain.Ores[i].NeverBecause = drawers.Count == 0 ? "no facility draws it" : string.Join("/", drawers.Select(f => ends[f]).Distinct());
            }
        }
    }
}
