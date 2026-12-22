/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GameCult.Caching;

// Authors normalized 7-band emission profiles across the 54 shipped emitter records (and flat ReactorData.Visibility)
// in GameData/Aetheria.cc (campaign aetheria-ew, cut ew-spectrum-profiles; rulings signature-is-a-shaped-spectrum and
// ew-reactor-spectral-reveal). Idempotent and dry-run by default: records that already match are skipped, and apply
// commits via batch.ExpectUnchanged() so non-emitter records keep identical bytes.
public static class SpectrumProfilesCatalog
{
    public readonly struct ReactorRow
    {
        public readonly string Name;
        public readonly float Visibility;
        public readonly Spectrum Spectrum;

        public ReactorRow(string name, float visibility, Spectrum spectrum)
        {
            Name = name;
            Visibility = visibility;
            Spectrum = spectrum;
        }
    }

    public readonly struct ShapeRow
    {
        public readonly string Name;
        public readonly Spectrum Spectrum;

        public ShapeRow(string name, Spectrum spectrum)
        {
            Name = name;
            Spectrum = spectrum;
        }
    }

    private static Spectrum S(float tl, float th, float r, float p, float f, float c, float b) =>
        new Spectrum(tl, th, r, p, f, c, b);

    public static readonly ReactorRow[] Reactors =
    {
        new("Compact Reactor", 4f, S(0.35f, 0.15f, 0f, 0f, 0f, 0.50f, 0f)),
        new("Station Reactor", 10f, S(0.35f, 0.15f, 0f, 0f, 0f, 0.50f, 0f)),
        new("Heavy Reactor", 8f, S(0.20f, 0.20f, 0f, 0f, 0f, 0.60f, 0f)),
        new("Heavy Station Reactor", 18f, S(0.20f, 0.20f, 0f, 0f, 0f, 0.60f, 0f)),
        new("High-Yield Reactor", 12f, S(0.10f, 0.45f, 0f, 0f, 0f, 0.45f, 0f)),
        new("High-Yield Station Reactor", 24f, S(0.10f, 0.45f, 0f, 0f, 0f, 0.45f, 0f)),
        new("Ring Reactor", 10f, S(0.15f, 0.10f, 0f, 0f, 0f, 0.75f, 0f)),
        new("Ring Station Reactor", 22f, S(0.15f, 0.10f, 0f, 0f, 0f, 0.75f, 0f)),
        new("Muon Fusion Reactor", 6f, S(0.05f, 0.05f, 0f, 0f, 0f, 0.90f, 0f)),
        new("Muon Fusion Station Reactor", 14f, S(0.05f, 0.05f, 0f, 0f, 0f, 0.90f, 0f)),
    };

    public static readonly ShapeRow[] Thrusters =
    {
        new("Small Drive", S(0.15f, 0.15f, 0f, 0.70f, 0f, 0f, 0f)),
        new("Medium Drive", S(0.10f, 0.20f, 0f, 0.70f, 0f, 0f, 0f)),
        new("Large Drive", S(0.05f, 0.25f, 0f, 0.65f, 0.05f, 0f, 0f)),
        new("Rugged Drive", S(0.20f, 0.25f, 0f, 0.55f, 0f, 0f, 0f)),
        new("Burn Drive", S(0f, 0.35f, 0f, 0.45f, 0.20f, 0f, 0f)),
        new("High-Thrust Drive", S(0.05f, 0.15f, 0f, 0.75f, 0.05f, 0f, 0f)),
        new("Racing Drive", S(0f, 0.10f, 0f, 0.60f, 0.30f, 0f, 0f)),
    };

    public static readonly ShapeRow[] Radiators =
    {
        new("Radiator", S(0.25f, 0.75f, 0f, 0f, 0f, 0f, 0f)),
        new("Long Radiator", S(0.40f, 0.60f, 0f, 0f, 0f, 0f, 0f)),
        new("Adaptive Radiator", S(0.15f, 0.85f, 0f, 0f, 0f, 0f, 0f)),
        new("Heat Pump", S(0.55f, 0.45f, 0f, 0f, 0f, 0f, 0f)),
        new("Cryogenic Heat Pump", S(0.70f, 0.30f, 0f, 0f, 0f, 0f, 0f)),
    };

    private static readonly Spectrum BallisticLight = S(0.05f, 0.15f, 0f, 0.05f, 0.75f, 0f, 0f);
    private static readonly Spectrum BallisticMedium = S(0.05f, 0.20f, 0f, 0.10f, 0.65f, 0f, 0f);
    private static readonly Spectrum SlugRifleShape = S(0f, 0.15f, 0f, 0.15f, 0.70f, 0f, 0f);
    private static readonly Spectrum LaserLight = S(0f, 0.10f, 0.10f, 0f, 0.80f, 0f, 0f);
    private static readonly Spectrum LaserLong = S(0f, 0.05f, 0.15f, 0f, 0.80f, 0f, 0f);
    private static readonly Spectrum LaserHeavy = S(0f, 0.20f, 0.10f, 0f, 0.70f, 0f, 0f);
    private static readonly Spectrum CellBlasterShape = S(0.05f, 0.10f, 0.05f, 0f, 0.80f, 0f, 0f);
    private static readonly Spectrum ChargedBlasterShape = S(0f, 0.20f, 0.05f, 0f, 0.70f, 0.05f, 0f);
    private static readonly Spectrum LightningShape = S(0f, 0.10f, 0.15f, 0f, 0.65f, 0.10f, 0f);
    private static readonly Spectrum ScattergunShape = S(0.05f, 0.25f, 0f, 0.15f, 0.55f, 0f, 0f);
    private static readonly Spectrum MissileShape = S(0f, 0.15f, 0f, 0.60f, 0.25f, 0f, 0f);
    private static readonly Spectrum RocketShape = S(0f, 0.25f, 0f, 0.50f, 0.25f, 0f, 0f);
    private static readonly Spectrum MineLauncherShape = S(0.25f, 0.20f, 0.10f, 0.05f, 0.40f, 0f, 0f);

    public static readonly ShapeRow[] Weapons =
    {
        new("Light Machine Gun", BallisticLight),
        new("Point Defense Gun", BallisticLight),
        new("Autocannon", BallisticMedium),
        new("Flak Gun", BallisticMedium),
        new("Cluster Cannon", BallisticMedium),
        new("Slug Rifle", SlugRifleShape),
        new("Long Slug Rifle", SlugRifleShape),
        new("Light Laser", LaserLight),
        new("Point Defense Laser", LaserLight),
        new("Smoke Proximity", LaserLight),
        new("Smoke Delayed", LaserLight),
        new("Smoke Refused", LaserLight),
        new("Smoke Refused Beam", LaserLight),
        new("Long Laser", LaserLong),
        new("Heavy Beam Laser", LaserHeavy),
        new("Cell Blaster", CellBlasterShape),
        new("Charged Blaster", ChargedBlasterShape),
        new("Charged Scatter Blaster", ChargedBlasterShape),
        new("Smoke Refused Charge", ChargedBlasterShape),
        new("Lightning Projector", LightningShape),
        new("Charged Scattergun", ScattergunShape),
        new("Guided Missile Launcher", MissileShape),
        new("Short-Range Missile Rack", MissileShape),
        new("Long-Range Missile Rack", MissileShape),
        new("Swarm Rocket Pod", RocketShape),
        new("Incendiary Rocket Pod", RocketShape),
        new("Mine Launcher", MineLauncherShape),
    };

    private static readonly Spectrum LonginusHullShape = S(0.75f, 0.05f, 0.20f, 0f, 0f, 0f, 0f);

    public static readonly ShapeRow[] Hulls =
    {
        new("Longinus", LonginusHullShape),
        new("Smoke Test Hull", LonginusHullShape),
        new("Djinni", S(0.65f, 0.15f, 0.20f, 0f, 0f, 0f, 0f)),
        new("Zenith", S(0.60f, 0.10f, 0.30f, 0f, 0f, 0f, 0f)),
        new("Turret", S(0.55f, 0.20f, 0.25f, 0f, 0f, 0f, 0f)),
    };

    private static bool IsFlat(PerformanceStat stat, float value) =>
        stat != null && stat.Min == value && stat.Max == value && (stat.Terms == null || stat.Terms.Count == 0);

    private static string Format(Spectrum s) =>
        $"({s.ThermalLow:0.##},{s.ThermalHigh:0.##},{s.Reflected:0.##},{s.Plume:0.##},{s.Flash:0.##},{s.Core:0.##},{s.Bio:0.##})";

    private static T SingleByName<T>(IEnumerable<T> items, string name, Func<T, string> getName)
    {
        var matches = items.Where(i => getName(i) == name).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException($"{typeof(T).Name} \"{name}\": expected 1 record, found {matches.Length}.");
        return matches[0];
    }

    public static int Run(CultCache cache, bool apply, TextWriter output)
    {
        var gears = cache.GetAll<GearData>().ToArray();
        var weapons = cache.GetAll<WeaponItemData>().ToArray();
        var hulls = cache.GetAll<HullData>().ToArray();

        var edits = new List<(EquippableItemData Document, CultRecordKey Key, Action Apply, string Line)>();

        foreach (var row in Reactors)
        {
            var gear = SingleByName(gears, row.Name, g => g.Name);
            var reactor = gear.Behaviors.OfType<ReactorData>().Single();
            if (IsFlat(reactor.Visibility, row.Visibility) && reactor.Spectrum == row.Spectrum) continue;
            var key = cache.RefOf(gear).Key;
            edits.Add((gear, key, () =>
            {
                reactor.Visibility = new PerformanceStat { Min = row.Visibility, Max = row.Visibility };
                reactor.Spectrum = row.Spectrum;
            }, $"  Reactor  {gear.Name,-28} vis={row.Visibility:0.##} {Format(row.Spectrum)}"));
        }

        foreach (var row in Thrusters)
        {
            var gear = SingleByName(gears, row.Name, g => g.Name);
            var thruster = gear.Behaviors.OfType<ThrusterData>().Single();
            if (thruster.Spectrum == row.Spectrum) continue;
            var key = cache.RefOf(gear).Key;
            edits.Add((gear, key, () => thruster.Spectrum = row.Spectrum,
                $"  Thruster {gear.Name,-28} {Format(row.Spectrum)}"));
        }

        foreach (var row in Radiators)
        {
            var gear = SingleByName(gears, row.Name, g => g.Name);
            var radiator = gear.Behaviors.OfType<RadiatorData>().Single();
            if (radiator.Spectrum == row.Spectrum) continue;
            var key = cache.RefOf(gear).Key;
            edits.Add((gear, key, () => radiator.Spectrum = row.Spectrum,
                $"  Radiator {gear.Name,-28} {Format(row.Spectrum)}"));
        }

        foreach (var row in Weapons)
        {
            var item = SingleByName(weapons, row.Name, w => w.Name);
            var weapon = item.Behaviors.OfType<WeaponData>().Single();
            if (weapon.Spectrum == row.Spectrum) continue;
            var key = cache.RefOf(item).Key;
            edits.Add((item, key, () => weapon.Spectrum = row.Spectrum,
                $"  Weapon   {item.Name,-28} {Format(row.Spectrum)}"));
        }

        foreach (var row in Hulls)
        {
            var hull = SingleByName(hulls, row.Name, h => h.Name);
            if (hull.Spectrum == row.Spectrum) continue;
            var key = cache.RefOf(hull).Key;
            edits.Add((hull, key, () => hull.Spectrum = row.Spectrum,
                $"  Hull     {hull.Name,-28} {Format(row.Spectrum)}"));
        }

        if (edits.Count == 0)
        {
            output.WriteLine("All 54 emitter spectrum profiles already match; nothing to do.");
            return 0;
        }

        foreach (var edit in edits) output.WriteLine(edit.Line);

        if (!apply)
        {
            output.WriteLine($"\nDry run. Pass \"apply\" to update {edits.Count} emitter records.");
            return 0;
        }

        foreach (var edit in edits) edit.Apply();
        foreach (var edit in edits) CultRecordRefs.Validate(edit.Document);

        if (!cache.Commit(batch =>
        {
            batch.ExpectUnchanged();
            foreach (var edit in edits) batch.Upsert(edit.Document.GetType(), edit.Document, edit.Key);
        }))
            throw new InvalidOperationException("The catalog changed while spectrum profiles were being authored; nothing was written. Run it again.");

        output.WriteLine($"\nWrote {edits.Count} emitter records to Aetheria.cc");
        return 0;
    }
}
