using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Caching;
using static CultMath.math;
using float2 = CultMath.float2;

public sealed class ProfitsRising : Scenario
{
    public static readonly CultRecordKey LonginusHullKey = new CultRecordKey("c4b20032-8cd3-4206-807f-97b296797425");
    public static readonly CultRecordKey DjinniHullKey = new CultRecordKey("bb5d9f73-612f-4060-8fb4-f72d6b93b616");
    public static readonly CultRecordKey TargetingComputerKey = new CultRecordKey("c07ea205005d423bb70d3bed899fdedd");
    public static readonly CultRecordKey CapacitorKey = new CultRecordKey("34b15c33-c01f-4712-ac75-5fcf779f0685");
    public static readonly CultRecordKey SmallCargoBayKey = new CultRecordKey("ae05f4cb-0dd5-4f37-af96-cc61c9d61e1f");
    public static readonly CultRecordKey FireControlArrayKey = new CultRecordKey("106179618b054e8da61650bbec486c18");

    public static readonly CultRecordKey SteelKey = new CultRecordKey("commodity:steel");
    public static readonly CultRecordKey IronKey = new CultRecordKey("commodity:iron");
    public static readonly CultRecordKey TitaniumKey = new CultRecordKey("commodity:titanium");

    private static readonly AprScenarioSpec Spec = new AprScenarioSpec(
        AprWaveSchedule.Default,
        new Dictionary<CultRecordKey, BuildBill>
        {
            [LonginusHullKey] = new BuildBill(new[] { (SteelKey, 4), (IronKey, 2) }),
            [DjinniHullKey] = new BuildBill(new[] { (SteelKey, 6), (TitaniumKey, 3) }),
            [TargetingComputerKey] = new BuildBill(new[] { (SteelKey, 1), (IronKey, 1) }),
            [CapacitorKey] = new BuildBill(new[] { (SteelKey, 1), (TitaniumKey, 1) }),
            [SmallCargoBayKey] = new BuildBill(new[] { (SteelKey, 2) }),
            [FireControlArrayKey] = new BuildBill(new[] { (SteelKey, 2), (TitaniumKey, 1) })
        },
        new[] { LonginusHullKey, DjinniHullKey },
        new[] { TargetingComputerKey, CapacitorKey, SmallCargoBayKey, FireControlArrayKey });

    public override string Name => "Profits Rising";
    public override string Id => "profits-rising";
    public override string Brief => "Defend the Pirates processing station against escalating Zhestokost raid waves.";
    public override uint Seed => 1;
    public override bool Ambient => false;
    public override bool Saved => false;
    public override AprScenarioSpec AprSpec => Spec;

    public override IReadOnlyList<EntranceStationOrder> EntranceStations { get; } = new[]
    {
        new EntranceStationOrder(DemoTerminus.Cast.ProtagonistFaction, "processing")
    };

    public override Galaxy Generate(GalaxyStage stage) => stage.Cast(DemoTerminus.Cast);

    public override void Stage(ScenarioStage stage)
    {
        var galaxy = stage.Galaxy;
        var pirates = galaxy.ResolveFaction(DemoTerminus.Cast.ProtagonistFaction);
        if (pirates != null) galaxy.FactionRelationships[pirates] = FactionRelationship.Friendly;
        var zhe = galaxy.ResolveFaction(DemoTerminus.Cast.AntagonistFaction);
        if (zhe != null) galaxy.FactionRelationships[zhe] = FactionRelationship.Hated;
        var luc = galaxy.ResolveFaction(DemoTerminus.Cast.BufferFaction);
        if (luc != null) galaxy.FactionRelationships[luc] = FactionRelationship.Neutral;
        foreach (var neutral in DemoTerminus.Cast.NeutralFactions)
        {
            var nf = galaxy.ResolveFaction(neutral);
            if (nf != null) galaxy.FactionRelationships[nf] = FactionRelationship.Neutral;
        }

        var homeStation = stage.Station("processing");
        var stationPos = homeStation != null ? homeStation.Position.xz : float2.zero;

        var player = stage.Player(DemoTerminus.Starter(stage), stationPos + float2(0f, -65f), float2(0f, 1f));
        if (player == null || homeStation == null) return;

        player.Faction = homeStation.Faction;
        player.SetIff(homeStation, false);
        homeStation.SetIff(player, false);

        var escort = stage.Place(
            stage.Generated("Longinus", homeStation.Faction),
            stationPos + float2(55f, -45f),
            float2(0f, 1f),
            piloted: true) as Ship;
        if (escort != null)
        {
            escort.Faction = homeStation.Faction;
            escort.SetIff(homeStation, false);
            homeStation.SetIff(escort, false);
            escort.SetIff(player, false);
            player.SetIff(escort, false);
        }

        SeedStockBay(homeStation, SteelKey, 12);
        SeedStockBay(homeStation, IronKey, 8);
        SeedStockBay(homeStation, TitaniumKey, 6);
    }

    private static void SeedStockBay(OrbitalEntity station, CultRecordKey commodityKey, int quantity)
    {
        var data = station.ItemManager.ItemData.Get<SimpleCommodityData>(commodityKey);
        if (data == null || quantity <= 0) return;

        var stockBays = StationWants.RoleBays(station, BayRole.Stock).ToArray();
        int maxStack = Math.Max(1, data.MaxStack);
        int stored = 0;
        while (stored < quantity)
        {
            int chunk = Math.Min(maxStack, quantity - stored);
            var stack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(commodityKey), Quantity = chunk };
            bool put = false;
            for (int b = 0; b < stockBays.Length; b++)
            {
                if (stockBays[b].TryStore(stack))
                {
                    put = true;
                    break;
                }
            }
            if (!put) break;
            stored += chunk;
        }
    }
}
