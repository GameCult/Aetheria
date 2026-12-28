/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CultMath;
using GameCult.Caching;

// Economy content, cut-hull-metagame-expansion:
// 1. Two new Shield GearData designs: Skirmish Shield Projector (1x1 fast-cycle) and Bastion Shield Projector (2x2 deep-reserve).
// 2. Two new Sensor GearData designs: Silent Listening Sensor (1x1 passive high-sensitivity narrow-beam) and Long-Range Search Array (2x2 omni active radar).
// 3. Four Fabrication Station role RecipeData bills for the four designs (derived prices via EconomyCommand.Author).
public sealed class HullMetagameGearExpansion : EconomyBatch
{
    private EconomyAuthor _a;

    private static CultRecordKey DesignKey(string name) =>
        new(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("hull-metagame:" + name)).AsSpan(0, 16)).ToString("N"));

    public override void Author(EconomyAuthor author)
    {
        _a = author;
        AuthorDesigns();
        AuthorBills();
    }

    private void AuthorDesigns()
    {
        const string ShieldEmitter = "emitter";
        const string ShieldReservoir = "reservoir";
        const string ShieldRegulator = "regulator";

        // 1. Skirmish Shield Projector (1x1 fast-cycle)
        PutDesign(new GearData
        {
            Name = "Skirmish Shield Projector",
            Description = "Lightweight rapid-cycle field projector built for interceptors and skirmishers: shallow reserve, quick recovery between passes.",
            Hardpoint = HardpointType.Shield,
            Shape = Rect(1, 1),
            Mass = 95f,
            Durability = 90f,
            Price = 1,
            SpecificHeat = 2f,
            Conductivity = 4f,
            ThermalResilience = 8f,
            MinimumTemperature = 173.15f,
            MaximumTemperature = 573.15f,
            OptimalTemperature = 258.15f,
            PlateauWidth = 84f,
            Roles = Roles((ShieldEmitter, 1), (ShieldReservoir, 1), (ShieldRegulator, 1)),
            Behaviors = new List<BehaviorData>
            {
                new ShieldData
                {
                    Efficiency = Linear(0.05f, 0.14f, ShieldEmitter),
                    EnergyUsage = Linear(7f, 3.5f, ShieldRegulator),
                    Capacity = Linear(110f, 320f, ShieldReservoir),
                    RefillDuration = Linear(8f, 4f, ShieldRegulator),
                    RestoreDuration = Linear(10f, 5f, ShieldRegulator),
                },
            },
        });

        // 2. Bastion Shield Projector (2x2 deep-reserve)
        PutDesign(new GearData
        {
            Name = "Bastion Shield Projector",
            Description = "Reinforced dual-aperture projector paired with twin field reservoirs for escorts and heavy hulls that anchor sustained fire.",
            Hardpoint = HardpointType.Shield,
            Shape = Rect(2, 2),
            Mass = 540f,
            Durability = 320f,
            Price = 1,
            SpecificHeat = 2f,
            Conductivity = 4f,
            ThermalResilience = 8f,
            MinimumTemperature = 173.15f,
            MaximumTemperature = 573.15f,
            OptimalTemperature = 258.15f,
            PlateauWidth = 84f,
            Roles = Roles((ShieldEmitter, 2), (ShieldReservoir, 2), (ShieldRegulator, 1)),
            Behaviors = new List<BehaviorData>
            {
                new ShieldData
                {
                    Efficiency = Linear(0.06f, 0.22f, ShieldEmitter),
                    EnergyUsage = Linear(7.5f, 3f, ShieldRegulator),
                    Capacity = Linear(700f, 1950f, ShieldReservoir),
                    RefillDuration = Linear(44f, 24f, ShieldRegulator),
                    RestoreDuration = Linear(52f, 28f, ShieldRegulator),
                },
            },
        });

        var sensorCurve = new BezierCurve
        {
            Keys = new[]
            {
                new float4(0f, 1f, 0f, 0f),
                new float4(1f, 0f, -1.7656243f, -1.7656243f),
            }
        };
        float alphaExp = MathF.Log(3f) / MathF.Log(2f);

        // 3. Silent Listening Sensor (1x1 passive high-sensitivity narrow-beam)
        PutDesign(new GearData
        {
            Name = "Silent Listening Sensor",
            Description = "High-gain passive receiver assembly with a narrow 45-degree directional ping cone for covert reconnaissance and ambush pickets.",
            Hardpoint = HardpointType.Sensors,
            Shape = Rect(1, 1),
            Mass = 140f,
            Durability = 45f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 1f,
            MinimumTemperature = 200f,
            MaximumTemperature = 400f,
            OptimalTemperature = 251f,
            PlateauWidth = 24f,
            Roles = Roles(("receiver", 2), ("emitter", 1), ("emission-discipline", 2)),
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Ranged(0.60f, 2.40f, "receiver", 1.5f, heat: 0.4f, dur: 0.4f),
                    SensitivityCurve = sensorCurve,
                    PingBoost = Ranged(4f, 10f, "emitter", 2f, heat: 0.0625f, dur: 0.125f),
                    PingEnergy = Ranged(70f, 40f, "emitter", 2f, heat: 0.25f, dur: 0.25f),
                    PingRange = Ranged(600f, 1800f, "emitter", 2f, heat: 0.125f, dur: 0.25f),
                    PingCooldown = Ranged(24f, 10f, "emitter", 2f, heat: 0.125f, dur: 0.125f),
                    PingDuration = 2f,
                    PingRadiusExponent = 0.5f,
                    BeamWidth = FlatNoTerms(45f),
                    InterceptFactor = Ranged(0.5f, 2f, "emission-discipline", alphaExp),
                }
            }
        });

        // 4. Long-Range Search Array (2x2 long-range omni active radar)
        PutDesign(new GearData
        {
            Name = "Long-Range Search Array",
            Description = "High-power omnidirectional active pulse array built to illuminate wide sectors at long reach at the cost of heavy power draw.",
            Hardpoint = HardpointType.Sensors,
            Shape = Rect(2, 2),
            Mass = 420f,
            Durability = 90f,
            Price = 1,
            SpecificHeat = 1f,
            Conductivity = 1f,
            ThermalResilience = 1f,
            MinimumTemperature = 200f,
            MaximumTemperature = 400f,
            OptimalTemperature = 251f,
            PlateauWidth = 24f,
            Roles = Roles(("receiver", 1), ("emitter", 2), ("emission-discipline", 1)),
            Behaviors = new List<BehaviorData>
            {
                new SensorData
                {
                    Sensitivity = Ranged(0.20f, 1.10f, "receiver", 1.5f, heat: 0.4f, dur: 0.4f),
                    SensitivityCurve = sensorCurve,
                    PingBoost = Ranged(22f, 48f, "emitter", 2f, heat: 0.0625f, dur: 0.125f),
                    PingEnergy = Ranged(240f, 150f, "emitter", 2f, heat: 0.25f, dur: 0.25f),
                    PingRange = Ranged(3000f, 11000f, "emitter", 2f, heat: 0.125f, dur: 0.25f),
                    PingCooldown = Ranged(12f, 4f, "emitter", 2f, heat: 0.125f, dur: 0.125f),
                    PingDuration = 2f,
                    PingRadiusExponent = 0.5f,
                    BeamWidth = FlatNoTerms(360f),
                    InterceptFactor = Ranged(0.5f, 2f, "emission-discipline", alphaExp),
                }
            }
        });
    }

    private void AuthorBills()
    {
        Bill("Skirmish Shield Projector", 42,
            "Compact fast-discharge shield emitters, shallow capacitors and quick-cycling regulators assembled for light combat hulls.",
            ("emitter", 1), ("reservoir", 1), ("regulator", 1));
        Bill("Bastion Shield Projector", 110,
            "Paired heavy shield emitters, twin deep-reserve capacitors and a regulated bus built to hold under sustained fire.",
            ("emitter", 2), ("reservoir", 2), ("regulator", 1));
        Bill("Silent Listening Sensor", 48,
            "Dual high-sensitivity receivers, a tight-beam emitter and twin emission-discipline baffles calibrated for quiet listening.",
            ("receiver", 2), ("emitter", 1), ("emission-discipline", 2));
        Bill("Long-Range Search Array", 85,
            "Dual high-output active emitters, a wide-band receiver and a baffling housing built for sector-wide pulse sweeps.",
            ("receiver", 1), ("emitter", 2), ("emission-discipline", 1));
    }

    private void PutDesign(EquippableItemData design)
    {
        var key = DesignKey(design.Name);
        CultRecordRefs.Validate(design);
        _a.Put(design, key);
    }

    private void Bill(string designName, int workforce, string lore, params (string Role, int Count)[] counts)
    {
        var matched = _a.Catalog.GetAll<CraftedItemData>().Where(i => i.Name == designName).ToArray();
        if (matched.Length != 1)
            throw new InvalidOperationException($"{matched.Length} CraftedItemData records are named '{designName}'; expected exactly one.");
        var item = matched[0];
        var key = _a.Catalog.RefOf(item).Key;
        foreach (var (role, count) in counts)
        {
            var entry = item.Roles.SingleOrDefault(r => r.Name == role)
                ?? throw new InvalidOperationException($"'{designName}' declares no role '{role}'.");
            entry.Count = count;
        }
        _a.Put(item, key);

        _a.Put(new RecipeData
        {
            Output = new CultRecordRef<ItemData>(key),
            OutputCount = 1,
            Inputs = new List<CommodityCount>(),
            RoleInputs = new List<ItemRole>(),
            Cycle = 1800f,
            Workforce = workforce,
            Upkeep = new List<CommodityCount>(),
            StationKind = new CultRecordRef<StationKindData>(StationKindData.KeyOf("fabrication")),
            Facility = Facilities.Of(_a.Catalog, "fabrication"),
            LoreHook = lore,
            Fills = new List<string>(),
        }, RecipeData.KeyOf(key));
    }

    private static Shape Rect(int width, int height)
    {
        var shape = new Shape(width, height);
        foreach (var cell in shape.AllCoordinates) shape[cell] = true;
        return shape;
    }

    private static List<ItemRole> Roles(params (string Name, int Count)[] roles) =>
        roles.Select(r => new ItemRole { Name = r.Name, Count = r.Count }).ToList();

    private static PerformanceStat Linear(float min, float max, string role) => new()
    {
        Min = min,
        Max = max,
        Terms = new List<StatTerm> { new StatTerm { Source = StatSource.Quality, Exponent = 1f, Role = role } },
    };

    private static PerformanceStat FlatNoTerms(float value) => new()
    {
        Min = value,
        Max = value,
        Terms = new List<StatTerm>(),
    };

    private static PerformanceStat Ranged(float min, float max, string role, float exp,
        float heat = 0f, float dur = 0f, float power = 0f)
    {
        var terms = new List<StatTerm>();
        if (heat > 0f) terms.Add(new StatTerm { Source = StatSource.Heat, Exponent = heat });
        if (dur > 0f) terms.Add(new StatTerm { Source = StatSource.Durability, Exponent = dur });
        terms.Add(new StatTerm { Source = StatSource.Quality, Exponent = exp, Role = role });
        if (power > 0f) terms.Add(new StatTerm { Source = StatSource.PowerSupply, Exponent = power });
        return new PerformanceStat { Min = min, Max = max, Terms = terms };
    }
}
