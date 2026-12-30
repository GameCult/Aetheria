using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using GameCult.Njordr;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class ProfitsRisingMultiSeatHamrTests
{
    private const double Dt = 1.0 / 30.0;
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _root = TestCatalog.FindRepoRoot();

    private sealed class OneShotHaulBrain : IStrategicBrain
    {
        private readonly StrategicOrderDraft _draft;
        private bool _sent;
        public string BrainKind => "one-shot-haul";
        public OneShotHaulBrain(StrategicOrderDraft draft) => _draft = draft;
        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (_sent) return Array.Empty<StrategicOrderDraft>();
            _sent = true;
            return new[] { _draft };
        }
    }

    private sealed class TempSessionDir : IDisposable
    {
        public string Path { get; }

        public TempSessionDir(string prefix = "aeth-pr-hamr-test-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string SeatDir(string seatId) => System.IO.Path.Combine(Path, "seats", seatId);
        public string SeatFile(string seatId, string name) => System.IO.Path.Combine(Path, "seats", seatId, name);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static HamrSession CreateSession(AetheriaProfitsRisingHamrHost host, string sessionDir)
    {
        var opts = new HamrSessionOptions(sessionDir)
        {
            InitialSettleFrames = 0,
            WindowEndSettleFrames = 0,
            EnableVideoEncoding = false,
            IdleTimeoutSec = 60.0,
            DefaultCaptureFps = 10.0,
            DefaultCaptureMode = HamrCaptureMode.None
        };
        var session = new HamrSession(host, opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        session.BeginSession();
        return session;
    }

    private static void WriteCommand(TempSessionDir dir, string seatId, int step, string json)
    {
        string path = dir.SeatFile(seatId, $"cmd_{step:D4}.json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json, Utf8NoBom);
    }

    private static JsonDocument ReadState(TempSessionDir dir, string seatId, int step)
    {
        string path = dir.SeatFile(seatId, $"state_{step:D4}.json");
        Assert.True(File.Exists(path), $"Expected state file '{path}' to exist.");
        return JsonDocument.Parse(File.ReadAllText(path, Utf8NoBom));
    }

    private static string ExtractPrefixedEventPayload(JsonDocument stateDoc, string prefix)
    {
        Assert.True(stateDoc.RootElement.TryGetProperty("events", out JsonElement events));
        string found = null;
        foreach (JsonElement ev in events.EnumerateArray())
        {
            string s = ev.GetString();
            if (s != null && s.StartsWith(prefix, StringComparison.Ordinal))
                found = s.Substring(prefix.Length);
        }
        return found;
    }

    private static void AdvanceUntilIdle(HamrSession session, AetheriaProfitsRisingHamrHost host, int maxSteps = 20000)
    {
        int guard = 0;
        while (!host.ExitRequested &&
               session.Phase != HamrSessionPhase.IdleWaitingForCommand &&
               session.Phase != HamrSessionPhase.Done)
        {
            if (++guard > maxSteps)
                throw new TimeoutException($"HamrSession did not reach IdleWaitingForCommand (phase={session.Phase}).");

            if (session.Phase == HamrSessionPhase.RunningWindow)
            {
                session.StepProcessFrame(Dt);
                if (session.Phase == HamrSessionPhase.RunningWindow)
                    session.StepSimulationTick(Dt);
            }
            else
            {
                session.StepProcessFrame(0.02);
            }
        }
    }

    private static void StepOnceToPickUpCommands(HamrSession session, AetheriaProfitsRisingHamrHost host)
    {
        session.StepProcessFrame(0.02);
        AdvanceUntilIdle(session, host);
    }

    [Fact]
    public void MixedCadence_60sStrategicAutoHold_3sTacticalWindows_AndZeroDurationDrainEventsRefresh()
    {
        using var dir = new TempSessionDir();
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 11, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);
        var session = CreateSession(host, dir.Path);
        AdvanceUntilIdle(session, host);

        // Initial state_0000.json exists for both seats and has fresh state JSON.
        using (JsonDocument s0 = ReadState(dir, "strat0", 0))
        using (JsonDocument t0 = ReadState(dir, "tact0", 0))
        {
            Assert.NotNull(ExtractPrefixedEventPayload(s0, ProfitsRisingStrategicSeat.StateEventPrefix));
            Assert.NotNull(ExtractPrefixedEventPayload(t0, ProfitsRisingTacticalSeat.StateEventPrefix));
        }

        // Step 1: Strategic submits auto_hold_until_s: 60.0; Tactical submits duration_s: 3.0.
        WriteCommand(dir, "strat0", 1, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"auto_hold_until_s\":60.0}");
        WriteCommand(dir, "tact0", 1, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":3.0}");
        StepOnceToPickUpCommands(session, host);

        // Tactical wakes at ~3s; Strategic is still holding (no state_0001.json yet for strat0 unless alert fired).
        Assert.True(File.Exists(dir.SeatFile("tact0", "state_0001.json")));
        using (JsonDocument t1 = ReadState(dir, "tact0", 1))
        {
            double simTime = t1.RootElement.GetProperty("sim_time_s").GetDouble();
            Assert.InRange(simTime, 2.9, 3.2);
        }

        // Strategic stayed holding (no state_0001.json), so Tactical MUST be able to take a second 3s window
        // without Strategic submitting a new command!
        Assert.False(File.Exists(dir.SeatFile("strat0", "state_0001.json")));
        WriteCommand(dir, "tact0", 2, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":3.0}");
        StepOnceToPickUpCommands(session, host);
        Assert.True(File.Exists(dir.SeatFile("tact0", "state_0002.json")));
        using (JsonDocument t2 = ReadState(dir, "tact0", 2))
        {
            double simTime2 = t2.RootElement.GetProperty("sim_time_s").GetDouble();
            Assert.InRange(simTime2, 5.9, 6.2);
        }

        // Test duration_s=0 DrainEvents fresh snapshot rebuild on Strategic + Tactical in a fresh 2-seat session.
        using var dir0 = new TempSessionDir();
        using var host0 = new AetheriaProfitsRisingHamrHost(_root, options);
        var session0 = CreateSession(host0, dir0.Path);
        AdvanceUntilIdle(session0, host0);

        WriteCommand(dir0, "strat0", 1,
            "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":0.0,\"dev_ops\":[{\"custom_op\":\"{\\\"op\\\":\\\"focus_zone\\\",\\\"zone_index\\\":0}\"}]}");
        WriteCommand(dir0, "tact0", 1,
            "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":0.0,\"dev_ops\":[{\"custom_op\":\"observe\"}]}");
        StepOnceToPickUpCommands(session0, host0);

        using (JsonDocument s1 = ReadState(dir0, "strat0", 1))
        {
            string payload = ExtractPrefixedEventPayload(s1, ProfitsRisingStrategicSeat.StateEventPrefix);
            Assert.NotNull(payload);
            using var parsed = JsonDocument.Parse(payload);
            Assert.Equal(0, parsed.RootElement.GetProperty("focused_zone_index").GetInt32());
            Assert.Equal("focus_zone:ok:0", parsed.RootElement.GetProperty("last_action_result").GetString());
        }
        using (JsonDocument t1 = ReadState(dir0, "tact0", 1))
        {
            string payload = ExtractPrefixedEventPayload(t1, ProfitsRisingTacticalSeat.StateEventPrefix);
            Assert.NotNull(payload);
            using var parsed = JsonDocument.Parse(payload);
            Assert.Equal("observe:ok", parsed.RootElement.GetProperty("last_action_result").GetString());
        }
    }

    [Fact]
    public void Alerts_Priority_PerKind15sDebounce_DynamicEntityRx_AndZoneCooledDisposal()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        var warmPolicy = new WarmZonePolicy(warmTtlSec: 1.0, maxWarmZones: 8, deferCooldownDuringActiveCombatOrJump: false);
        var options = new ProfitsRisingHostOptions(seed: 12, seatSpecs: specs, teamCount: 2, warmZonePolicy: warmPolicy);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);

        var strat = (ProfitsRisingStrategicSeat)host.Seats[0];
        var tact = (ProfitsRisingTacticalSeat)host.Seats[1];

        // 1. Early < 15s alert fires immediately (debounce initialized to double.NegativeInfinity).
        strat.RaiseAlert(StrategicAlertMask.ShortageCritical, "shortage_critical", simTime: 2.0);
        Assert.True(strat.TryConsumeWakeAlert(out string earlyAlert));
        Assert.Equal("shortage_critical", earlyAlert);

        // 2. Same-kind alert within 15s is debounced; different-kind alert fires (cross-kind independence).
        strat.RaiseAlert(StrategicAlertMask.ShortageCritical, "shortage_critical", simTime: 5.0);
        Assert.False(strat.TryConsumeWakeAlert(out _));

        strat.RaiseAlert(StrategicAlertMask.ShipDestroyed, "ship_destroyed", simTime: 5.0);
        strat.RaiseAlert(StrategicAlertMask.StationUnderAttack, "station_under_attack", simTime: 5.0);
        // Priority order: station_under_attack > ship_destroyed.
        // Consuming the wake drains lower-priority pending alerts so they do not trigger a redundant 1-tick-later wake,
        // while preserving all drained names in alert_names.
        Assert.True(strat.TryConsumeWakeAlert(out string p1));
        Assert.Equal("station_under_attack", p1);
        Assert.False(strat.TryConsumeWakeAlert(out _));
        var wakeEv = new List<string>();
        strat.DrainEvents(wakeEv);
        string wakeJson = wakeEv
            .Last(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal))
            .Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length);
        using (var wakeDoc = System.Text.Json.JsonDocument.Parse(wakeJson))
        {
            Assert.Equal("station_under_attack", wakeDoc.RootElement.GetProperty("alert_name").GetString());
            var names = wakeDoc.RootElement.GetProperty("alert_names").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "station_under_attack", "ship_destroyed" }, names);
        }

        // 3. Same-kind alert fires again once >= 15s has elapsed.
        strat.RaiseAlert(StrategicAlertMask.ShortageCritical, "shortage_critical", simTime: 17.5);
        Assert.True(strat.TryConsumeWakeAlert(out string afterDebounce));
        Assert.Equal("shortage_critical", afterDebounce);

        // 4. Live Rx: ShotResolved(Hit), BlastDetonated, dynamic ObserveAdd HullDamage, and ZoneCooled disposal.
        ActorKey team0Actor = host.World.GetSideActor(0);
        PlaceKey team0Place = host.World.GetAllPlaces().First(p => host.World.GetStationOwner(p) == team0Actor);
        OrbitalEntity team0Station = host.World.GetStationEntity(team0Place);
        int stationZoneIdx = host.FindZoneIndex(team0Station.Zone);

        // Ensure station zone is warm, advance past debounce window (simTime > 25s).
        host.World.WarmZones.Touch(stationZoneIdx);
        host.World.WarmZones.AdvanceClockTo(30.0);

        // ShotResolved(Hit) triggers station_under_attack.
        team0Station.Zone.ShotResolved.OnNext(new ShotOutcome
        {
            Target = team0Station,
            Result = ShotResult.Hit
        });
        Assert.True(strat.TryConsumeWakeAlert(out string shotAlert));
        Assert.Equal("station_under_attack", shotAlert);

        // Advance past debounce and fire BlastDetonated.
        host.World.WarmZones.AdvanceClockTo(50.0);
        team0Station.Zone.BlastDetonated.OnNext(new BlastDetonation(
            center: float2.zero,
            radius: 10f,
            damage: 5f,
            damageType: default,
            isMine: false,
            source: null,
            target: team0Station,
            affectedEntities: new Entity[] { team0Station },
            affectedChunks: Array.Empty<ChunkId>()));
        Assert.True(strat.TryConsumeWakeAlert(out string blastAlert));
        Assert.Equal("station_under_attack", blastAlert);

        // Advance past debounce and trigger live Entity.Death on an own ship in a warm zone -> "ship_destroyed".
        Ship ownShipForDeath = host.World.Galaxy.Zones
            .Where(z => z.Contents != null)
            .SelectMany(z => z.Contents.Entities.OfType<Ship>())
            .First(s => ReferenceEquals(s.Faction, host.World.GetSideFaction(0)) && !ReferenceEquals(s, tact.AssignedShip));
        int deathShipZoneIdx = host.FindZoneIndex(ownShipForDeath.Zone);
        host.World.WarmZones.Touch(deathShipZoneIdx);
        host.World.WarmZones.AdvanceClockTo(70.0);
        ownShipForDeath.Hull.Durability = 0f;
        ownShipForDeath.HullDamage.OnNext(100f);
        Assert.True(strat.TryConsumeWakeAlert(out string deathAlert));
        Assert.Equal("ship_destroyed", deathAlert);
        Assert.False(host.IsShipAlive(ownShipForDeath));

        // Cool the zone (unpin if tact0 happens to be in the same zone) and verify Rx is disposed on ZoneCooled.
        if (host.World.WarmZones.GetPinnedZoneFor(tact.PinId) == stationZoneIdx)
        {
            Assert.True(host.TryBindTacticalSeat(tact, null, out _));
        }
        host.World.WarmZones.AdvanceClockTo(75.0);
        host.World.WarmZones.SweepCooldowns(); // sweeps cooldown for stationZoneIdx (TTL=1.0s) without triggering 60s NPC hauler re-warm
        Assert.False(host.World.WarmZones.IsWarm(stationZoneIdx));

        // Post-cool ShotResolved must NOT raise any alert because ZoneCooled disposed the Rx bundle.
        host.World.WarmZones.AdvanceClockTo(100.0);
        team0Station.Zone.ShotResolved.OnNext(new ShotOutcome
        {
            Target = team0Station,
            Result = ShotResult.Hit
        });
        Assert.False(strat.TryConsumeWakeAlert(out _));
    }

    [Fact]
    public void HaulRunCall_PreservesPilotedAuthority_AndWormholeTransferMigratesPinAndClearsScan()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        var warmPolicy = new WarmZonePolicy(warmTtlSec: 2.0, maxWarmZones: 8, deferCooldownDuringActiveCombatOrJump: true);
        var options = new ProfitsRisingHostOptions(seed: 13, seatSpecs: specs, teamCount: 2, warmZonePolicy: warmPolicy);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);

        var tact = (ProfitsRisingTacticalSeat)host.Seats[1];
        Ship possessed = tact.AssignedShip;
        Assert.NotNull(possessed);
        Assert.False(possessed.Zone.HasMinionAgent(possessed));

        // 1. Bind tact0 to a real Team 0 RegionLegs-seeded hauler, stock From output bay if needed, and invoke HaulRun.Call.
        //    Kills M1 (HaulRun.cs:193 piloted:true): possessed hauler must execute HaulRun.Call == true,
        //    keep HasMinionAgent == false after TryUndock, and preserve bay/ledger parity.
        Faction team0Faction = host.World.GetSideFaction(0);
        Ship team0Hauler = null;
        HaulOrderData haulerOrder = null;
        OrbitalEntity fromDepot = null;
        for (int z = 0; z < host.World.Galaxy.Zones.Length && team0Hauler == null; z++)
        {
            Zone zone = host.World.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            foreach (Ship candidate in zone.Entities.OfType<Ship>())
            {
                if (!ReferenceEquals(candidate.Faction, team0Faction) || !candidate.Haul.Key.IsSet())
                    continue;
                HaulOrderData order = host.World.Cache.Get<HaulOrderData>(candidate.Haul.Key);
                if (order == null || order.Goods == null || order.Goods.Count == 0)
                    continue;
                OrbitalEntity depot = HaulRun.Station(zone, order.From.Key);
                if (depot != null && depot.DockingBays.Any(b => b.DockedShip == null && !b.Cargo.Any()))
                {
                    team0Hauler = candidate;
                    haulerOrder = order;
                    fromDepot = depot;
                    break;
                }
            }
        }
        Assert.NotNull(team0Hauler);
        Assert.NotNull(haulerOrder);
        Assert.NotNull(fromDepot);

        // Possess the hauler with tact0 -> detaches Minion.
        Assert.True(host.TryBindTacticalSeat(tact, team0Hauler, out string bindErr), bindErr);
        possessed = tact.AssignedShip;
        Assert.Same(team0Hauler, possessed);
        Assert.False(possessed.Zone.HasMinionAgent(possessed));

        // Ensure From depot output bay has at least 1 unit of an order good so HaulRun.Call is guaranteed to dock+load+undock.
        int haulerZoneIdx = host.FindZoneIndex(possessed.Zone);
        bool stockedForCall = false;
        foreach (CultRecordRef<ItemData> goodRef in haulerOrder.Goods)
        {
            CultRecordKey goodKey = goodRef.Key;
            if (StationWants.OutputBays(fromDepot, goodKey)
                .SelectMany(b => b.Cargo.Keys)
                .OfType<ICommodityStack>()
                .Any(st => ((ItemInstance)st).Data.Key.Equals(goodKey)))
            {
                stockedForCall = true;
                break;
            }
            if (host.World.Cache.Get<ItemData>(goodKey) is SimpleCommodityData)
            {
                EquippedCargoBay outBay = StationWants.OutputBays(fromDepot, goodKey).FirstOrDefault();
                if (outBay != null && outBay.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(goodKey), Quantity = 1 }))
                {
                    host.World.SyncWarmZoneStock(haulerZoneIdx);
                    stockedForCall = true;
                    break;
                }
            }
        }
        Assert.True(stockedForCall, "Expected From depot output bay to hold or accept at least 1 unit of an order good.");

        possessed.Position = fromDepot.Position;
        bool called = HaulRun.Call(possessed, fromDepot);
        Assert.True(called, "Expected HaulRun.Call to dock, load, and undock the possessed hauler.");
        Assert.False(possessed.Zone.HasMinionAgent(possessed));
        host.World.SyncWarmZoneStock(haulerZoneIdx);
        host.World.VerifyBayLedgerParity();

        // Also explicitly verify an unpossessed Minion hauler retains its Minion agent.
        Ship minionHauler = null;
        for (int z = 0; z < host.World.Galaxy.Zones.Length && minionHauler == null; z++)
        {
            Zone zone = host.World.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            minionHauler = zone.Entities.OfType<Ship>()
                .FirstOrDefault(s => !ReferenceEquals(s, possessed) && s.Haul.Key.IsSet() && zone.HasMinionAgent(s));
        }
        Assert.NotNull(minionHauler);
        Assert.True(minionHauler.Zone.HasMinionAgent(minionHauler));

        // 2. Wormhole jump pin migration + ClearScanTarget + zero Minion spawn + vacated zone TTL cooling.
        int fromIdx = host.FindZoneIndex(possessed.Zone);
        int intoIdx = -1;
        for (int z = 0; z < host.World.Galaxy.Zones.Length; z++)
        {
            if (z != fromIdx && host.World.Galaxy.Zones[z].Contents != null)
            {
                intoIdx = z;
                break;
            }
        }
        Assert.True(intoIdx >= 0);

        Zone fromZone = possessed.Zone;
        GalaxyZone intoGalaxyZone = host.World.Galaxy.Zones[intoIdx];
        Zone intoZone = intoGalaxyZone.Contents;
        host.World.WarmZones.EnsureWarm(intoIdx);

        // Transfer ship between zones and notify Galaxy.ShipTransferred.
        fromZone.Remove(possessed);
        intoZone.Admit(possessed, piloted: false);
        host.World.Galaxy.NotifyShipTransferred(possessed, fromZone, intoZone);

        Assert.Equal(intoIdx, host.World.WarmZones.GetPinnedZoneFor(tact.PinId));
        Assert.False(intoZone.HasMinionAgent(possessed));
        Assert.False(tact.Adapter.TryGetScanStatus(out _, out _));

        // Advance past warmTtlSec (2.0s) and verify vacated fromZone cools while intoZone stays pinned.
        host.World.WarmZones.AdvanceClockTo(host.World.SimTime + 5.0);
        host.World.WarmZones.SweepCooldowns();
        Assert.False(host.World.WarmZones.IsWarm(fromIdx));
        Assert.True(host.World.WarmZones.IsWarm(intoIdx));
        Assert.True(host.World.WarmZones.IsPinned(intoIdx));
    }

    [Fact]
    public void AssignTacticalSeat_DockedLiveness_SwapUndocksOldShip_RejectsInvalid_AndUnassignsCleanly()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact1", 0, ProfitsRisingSeatRole.Tactical, 1)
        };
        var options = new ProfitsRisingHostOptions(seed: 14, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);

        var strat = (ProfitsRisingStrategicSeat)host.Seats[0];
        var tact0 = (ProfitsRisingTacticalSeat)host.Seats[1];
        var tact1 = (ProfitsRisingTacticalSeat)host.Seats[2];

        Ship ship0 = tact0.AssignedShip;
        Assert.NotNull(ship0);
        string ship0Id = tact0.AssignedShipId;

        // 1. Dock ship0 at a station in its zone and verify IsShipAlive stays true, seat stays pinned across ticks,
        //    AND docked own ship appears in strat0 profits_rising_state.ships[] with docked:true!
        OrbitalEntity station = ship0.Zone.Entities.OfType<OrbitalEntity>().FirstOrDefault(s => s.DockingBays.Count > 0);
        Assert.NotNull(station);
        ship0.Position = station.Position;
        EquippedDockingBay dockedBay = station.TryDock(ship0);
        Assert.NotNull(dockedBay);
        Assert.True(ship0.Parent is OrbitalEntity);
        Assert.True(host.IsShipAlive(ship0));

        host.AdvanceSimulationTick(Dt);
        Assert.True(host.IsShipAlive(ship0));
        Assert.NotNull(host.World.WarmZones.GetPinnedZoneFor(tact0.PinId));
        Assert.Same(ship0, tact0.AssignedShip);

        // Pin docked-ships-omitted: docked ship0 MUST appear in strat0 profits_rising_state.ships[] with docked=true.
        var dockedStateEvents = new List<string>();
        strat.DrainEvents(dockedStateEvents);
        string dockedStateJson = dockedStateEvents
            .Last(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal))
            .Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length);
        using (JsonDocument dockedDoc = JsonDocument.Parse(dockedStateJson))
        {
            JsonElement? foundDocked = null;
            foreach (JsonElement sElem in dockedDoc.RootElement.GetProperty("ships").EnumerateArray())
            {
                if (sElem.GetProperty("ship_id").GetString() == ship0Id)
                {
                    foundDocked = sElem;
                    break;
                }
            }
            Assert.True(foundDocked.HasValue, $"Expected docked ship '{ship0Id}' to appear in profits_rising_state.ships[].");
            Assert.True(foundDocked.Value.GetProperty("docked").GetBoolean());
            Assert.False(string.IsNullOrEmpty(foundDocked.Value.GetProperty("docked_station_id").GetString()));
        }

        // Pin old_ship_undock_blocked: putting cargo in the docking bay blocks TryUndock and refuses unassign cleanly.
        CultRecordKey blockerKey = host.World.Cache.GetAll<SimpleCommodityData>()
            .Select(d => host.World.Cache.RefOf(d).Key)
            .First();
        var blockerStack = new SimpleCommodity { Data = new CultRecordRef<ItemData>(blockerKey), Quantity = 1 };
        Assert.True(dockedBay.TryStore(blockerStack));
        Assert.False(host.TryBindTacticalSeat(tact0, null, out string blockedErr));
        Assert.Equal("old_ship_undock_blocked", blockedErr);
        Assert.Same(ship0, tact0.AssignedShip);
        dockedBay.Cargo.Clear();

        // 2. Reject duplicate assignment (assigning tact0's ship to tact1).
        strat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"assign_tactical_seat\",\"seat_id\":\"tact1\",\"ship_id\":\"{ship0Id}\"}}"
        });
        var events = new List<string>();
        strat.DrainEvents(events);
        Assert.Contains(events, e => e.Contains("assign_tactical_seat:refused:"));

        // 3. Reject rival ship assignment.
        Faction team1Faction = host.World.GetSideFaction(1);
        Ship rivalShip = host.World.Galaxy.Zones
            .Where(z => z.Contents != null)
            .SelectMany(z => z.Contents.Entities.OfType<Ship>())
            .FirstOrDefault(s => ReferenceEquals(s.Faction, team1Faction));
        if (rivalShip != null)
        {
            string rivalId = host.GetOrAssignShipId(rivalShip);
            Assert.False(host.TryBindTacticalSeat(tact0, rivalShip, out string rivalErr));
            Assert.Equal("not_team_ship", rivalErr);
        }

        // 4. Clean unassign (ship_id: null) undocks docked oldShip with piloted:true, restores Minion, disposes adapter, unpins.
        strat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "{\"op\":\"assign_tactical_seat\",\"seat_id\":\"tact0\",\"ship_id\":null}"
        });
        Assert.Null(tact0.AssignedShip);
        Assert.Null(tact0.Adapter);
        Assert.Null(host.World.WarmZones.GetPinnedZoneFor(tact0.PinId));
        Assert.False(ship0.Parent is OrbitalEntity);
        Assert.True(ship0.Zone.HasMinionAgent(ship0));

        // 5. Re-assigning ship0 back to tact0 detaches Minion and re-pins zone.
        strat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"assign_tactical_seat\",\"seat_id\":\"tact0\",\"ship_id\":\"{ship0Id}\",\"directive\":{{\"kind\":\"escort\",\"note\":\"hold the line\"}}}}"
        });
        Assert.Same(ship0, tact0.AssignedShip);
        Assert.False(ship0.Zone.HasMinionAgent(ship0));
        Assert.NotNull(tact0.CurrentDirective);
        Assert.Equal("escort", tact0.CurrentDirective.Kind);

        // Tactical seat rejects malformed, null, or mismatched directive_id before accepting omitted or matching id.
        long expectedDirectiveId = tact0.CurrentDirective.DirectiveId;
        Assert.NotEqual(expectedDirectiveId, tact0.AckedDirectiveId);
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = "{\"op\":\"ack_directive\",\"directive_id\":\"bad\"}" });
        Assert.NotEqual(expectedDirectiveId, tact0.AckedDirectiveId);
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = "{\"op\":\"ack_directive\",\"directive_id\":null}" });
        Assert.NotEqual(expectedDirectiveId, tact0.AckedDirectiveId);
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = $"{{\"op\":\"ack_directive\",\"directive_id\":{expectedDirectiveId + 1}}}" });
        Assert.NotEqual(expectedDirectiveId, tact0.AckedDirectiveId);

        // Tactical seat acknowledges directive.
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = $"{{\"op\":\"ack_directive\",\"directive_id\":{expectedDirectiveId}}}" });
        Assert.Equal(expectedDirectiveId, tact0.AckedDirectiveId);

        // Plain CustomOp verb + CustomPayload (the wire shape emitted by hamr_step.py).
        strat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "assign_tactical_seat",
            CustomPayload = $"{{\"seat_id\":\"tact0\",\"directive\":{{\"kind\":\"patrol\",\"note\":\"payload-ok\"}}}}"
        });
        Assert.NotNull(tact0.CurrentDirective);
        Assert.Equal("patrol", tact0.CurrentDirective.Kind);
        Assert.Equal("payload-ok", tact0.CurrentDirective.Note);

        // Malformed, non-object, empty, unknown-field, and wrong-typed payloads fail cleanly instead of returning ok.
        var stratEvents = new List<string>();
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "{not-json" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "[]" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "{}" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "{\"enemy_contact\":true}" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "{\"mask\":\"all\"}" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "set_alerts", CustomPayload = "{\"station_under_attack\":\"yes\"}" });
        strat.ApplyDevOp(new HamrDevOp { CustomOp = "assign_tactical_seat", CustomPayload = "{\"seat_id\":\"tact0\",\"directive\":\"patrol\"}" });
        strat.DrainEvents(stratEvents);
        Assert.Contains("custom_op:error:malformed_json", stratEvents);
        Assert.Contains("custom_op:error:invalid_json_object", stratEvents);
        Assert.Contains("custom_op:set_alerts:missing_args", stratEvents);
        Assert.Contains("custom_op:set_alerts:unknown_field:enemy_contact", stratEvents);
        Assert.Contains("custom_op:set_alerts:invalid_value:mask", stratEvents);
        Assert.Contains("custom_op:set_alerts:invalid_value:station_under_attack", stratEvents);
        Assert.Contains("custom_op:assign_tactical_seat:refused:invalid_directive", stratEvents);

        var tactEvents = new List<string>();
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = "ack_directive", CustomPayload = "{not-json" });
        tact0.ApplyDevOp(new HamrDevOp { CustomOp = "ack_directive" });
        tact0.DrainEvents(tactEvents);
        Assert.Contains("custom_op:error:malformed_json", tactEvents);
        Assert.Equal(tact0.CurrentDirective.DirectiveId, tact0.AckedDirectiveId);
    }

    [Fact]
    public void StrategicVerbs_CommitmentKey_PhysicalOnlyHaulRejection_AndHorizonGuard()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("strat1", 1, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        // Short horizon (60s = 1 minute) to verify !Driver.IsCompleted guard past horizon!
        var options = new ProfitsRisingHostOptions(seed: 15, seatSpecs: specs, teamCount: 2, maxSimSeconds: 60.0);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);

        var strat0 = (ProfitsRisingStrategicSeat)host.Seats[0];
        var strat1 = (ProfitsRisingStrategicSeat)host.Seats[1];
        ActorKey actor0 = host.World.GetSideActor(0);
        ActorKey actor1 = host.World.GetSideActor(1);

        List<PlaceKey> team0Places = host.World.GetAllPlaces().Where(p => host.World.GetStationOwner(p) == actor0).ToList();
        List<PlaceKey> team1Places = host.World.GetAllPlaces().Where(p => host.World.GetStationOwner(p) == actor1).ToList();
        Assert.NotEmpty(team0Places);
        Assert.NotEmpty(team1Places);

        PlaceKey p0 = team0Places[0];
        string s0Id = p0.Import.Record;
        CommodityKey comm = host.World.GetConfiguredMarkets(p0).First();
        string commRec = comm.Import.Record;

        // 1. Cross-team haul ownership uniform refusal (kills M3b) & haul-key-double-prefix round-trip.
        Assert.True(team0Places.Count >= 2, "Expected Team 0 to own at least 2 stations.");
        Assert.True(team1Places.Count >= 2, "Expected Team 1 to own at least 2 stations.");
        string s0bId = team0Places[1].Import.Record;
        string s1aId = team1Places[0].Import.Record;
        string s1bId = team1Places[1].Import.Record;

        // Undefined numeric enum strings and wrong-typed team IDs are rejected rather than accepted or silently nulled.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "post_obligation",
            CustomPayload = $"{{\"station_id\":\"{s0Id}\",\"quantity\":1,\"escrow_reward\":0,\"commitment_kind\":\"999\"}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "post_obligation",
            CustomPayload = $"{{\"station_id\":\"{s0Id}\",\"quantity\":1,\"escrow_reward\":0,\"counterparty_team_id\":\"1\"}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "settle_contract",
            CustomPayload = $"{{\"station_id\":\"{s0Id}\",\"final_status\":\"999\",\"paid_amount\":0}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "settle_contract",
            CustomPayload = $"{{\"station_id\":\"{s0Id}\",\"final_status\":\"Discharged\",\"paid_amount\":0,\"settled_by_team_id\":\"0\"}}"
        });
        var valEvents = new List<string>();
        strat0.DrainEvents(valEvents);
        Assert.Contains("custom_op:post_obligation:invalid_commitment_kind", valEvents);
        Assert.Contains("custom_op:post_obligation:invalid_counterparty", valEvents);
        Assert.Contains("custom_op:settle_contract:invalid_status", valEvents);
        Assert.Contains("custom_op:settle_contract:invalid_settled_by", valEvents);

        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"t0-order\",\"from_station_id\":\"{s0Id}\",\"to_station_id\":\"{s0bId}\",\"goods\":[\"{commRec}\"]}}"
        });
        HaulOrderData t0OrderBefore = host.World.Cache.Get<HaulOrderData>(HaulOrderData.KeyOf("t0-order"));
        Assert.NotNull(t0OrderBefore);
        CultRecordKey t0OrigFrom = t0OrderBefore.From.Key;

        // Team 1 trying to overwrite Team 0's order (both raw id and "haul-order:" prefixed key) gets uniform refusal and leaves Team 0's order untouched (kills M3b).
        strat1.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"t0-order\",\"from_station_id\":\"{s1aId}\",\"to_station_id\":\"{s1bId}\",\"goods\":[\"{commRec}\"]}}"
        });
        strat1.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"haul-order:t0-order\",\"from_station_id\":\"{s1aId}\",\"to_station_id\":\"{s1bId}\",\"goods\":[\"{commRec}\"]}}"
        });
        HaulOrderData t0OrderAfterOverwrite = host.World.Cache.Get<HaulOrderData>(HaulOrderData.KeyOf("t0-order"));
        Assert.NotNull(t0OrderAfterOverwrite);
        Assert.Equal(t0OrigFrom, t0OrderAfterOverwrite.From.Key);

        // Team 1 trying to cancel Team 0's order gets uniform refusal and does not mutate it.
        strat1.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "{\"op\":\"cancel_haul_order\",\"order_id\":\"t0-order\"}"
        });
        Assert.NotNull(host.World.Cache.Get<HaulOrderData>(HaulOrderData.KeyOf("t0-order")));

        var ev1 = new List<string>();
        strat1.DrainEvents(ev1);
        Assert.Contains(ev1, e => e.Contains("set_haul_order:refused:unauthorized_or_invalid_order"));
        Assert.Contains(ev1, e => e.Contains("cancel_haul_order:refused:unauthorized_or_unknown"));

        // Pin haul-key-double-prefix: read a RegionLegs-seeded "haul-order:..." order_key directly from strat0 profits_rising_state
        // and round-trip it into assign_ship_haul and cancel_haul_order without out-of-band prefix stripping!
        var s0StateEvents = new List<string>();
        strat0.DrainEvents(s0StateEvents);
        string s0StateJson = s0StateEvents
            .Last(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal))
            .Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length);
        string seededOrderKey = null;
        string ownShipId = null;
        using (JsonDocument s0Doc = JsonDocument.Parse(s0StateJson))
        {
            foreach (JsonElement ho in s0Doc.RootElement.GetProperty("haul_orders").EnumerateArray())
            {
                string k = ho.GetProperty("order_key").GetString();
                if (k != null && k.StartsWith("haul-order:region:", StringComparison.Ordinal))
                {
                    seededOrderKey = k;
                    break;
                }
            }
            foreach (JsonElement sh in s0Doc.RootElement.GetProperty("ships").EnumerateArray())
            {
                if (!sh.GetProperty("docked").GetBoolean())
                {
                    ownShipId = sh.GetProperty("ship_id").GetString();
                    break;
                }
            }
        }
        Assert.NotNull(seededOrderKey);
        Assert.NotNull(ownShipId);

        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"assign_ship_haul\",\"ship_id\":\"{ownShipId}\",\"order_id\":\"{seededOrderKey}\"}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"cancel_haul_order\",\"order_id\":\"{seededOrderKey}\"}}"
        });
        var s0HaulEvents = new List<string>();
        strat0.DrainEvents(s0HaulEvents);
        Assert.Contains(s0HaulEvents, e => e.Contains("assign_ship_haul:ok"));
        Assert.Contains(s0HaulEvents, e => e.Contains("cancel_haul_order:ok:"));
        Assert.Null(host.World.Cache.Get<HaulOrderData>(new CultRecordKey(seededOrderKey)));

        // Pin trade-ownership-gap: rival station trade returns uniform refusal identical to unknown station!
        strat1.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"trade\",\"station_id\":\"{s0Id}\",\"side\":\"buy\",\"commodity\":\"{commRec}\",\"quantity\":1,\"limit_price\":10}}"
        });
        var tradeRivalEv = new List<string>();
        strat1.DrainEvents(tradeRivalEv);
        string rivalTradeResult = tradeRivalEv.First(e => e.StartsWith("custom_op:trade:", StringComparison.Ordinal));

        strat1.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"trade\",\"station_id\":\"nonexistent-station-xyz\",\"side\":\"buy\",\"commodity\":\"{commRec}\",\"quantity\":1,\"limit_price\":10}}"
        });
        var tradeUnknownEv = new List<string>();
        strat1.DrainEvents(tradeUnknownEv);
        string unknownTradeResult = tradeUnknownEv.First(e => e.StartsWith("custom_op:trade:", StringComparison.Ordinal));

        Assert.Equal("custom_op:trade:refused:unauthorized_or_unknown_station", rivalTradeResult);
        Assert.Equal(unknownTradeResult, rivalTradeResult);

        // Own station trade succeeds with queued confirmation.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"trade\",\"station_id\":\"{s0Id}\",\"side\":\"buy\",\"commodity\":\"{commRec}\",\"quantity\":1,\"limit_price\":10}}"
        });
        var tradeOwnEv = new List<string>();
        strat0.DrainEvents(tradeOwnEv);
        Assert.Contains(tradeOwnEv, e => e.StartsWith("custom_op:trade:queued:", StringComparison.Ordinal));

        // Pin build_ship (exercising Loadouts.Capture fallback when a hull has no catalog Loadout).
        HullData fallbackHull = host.World.Cache.GetAll<HullData>()
            .Where(h => h.HullType == HullType.Ship &&
                        host.World.Cache.GetAll<FactionProductData>().Any(fp =>
                            fp.Design.Key.Equals(host.World.Cache.RefOf(h).Key) &&
                            LoadoutGenerator.IsOffered(host.World.Cache, fp)))
            .OrderBy(h => host.World.Cache.GetAll<Loadout>().Any(l => l != null && l.Hull.IsSet() && l.Hull.Key.Equals(host.World.Cache.RefOf(h).Key)) ? 1 : 0)
            .ThenBy(h => host.World.Cache.RefOf(h).Key.Value, StringComparer.Ordinal)
            .FirstOrDefault();
        Assert.NotNull(fallbackHull);
        CultRecordKey fallbackHullKey = host.World.Cache.RefOf(fallbackHull).Key;
        CultRecordKey billItemKey = host.World.Cache.GetAll<SimpleCommodityData>()
            .Select(d => host.World.Cache.RefOf(d).Key)
            .First();
        var fallbackBills = new Dictionary<CultRecordKey, BuildBill>
        {
            [fallbackHullKey] = new BuildBill(new[] { (billItemKey, 1) })
        };
        using (var buildHost = new AetheriaProfitsRisingHamrHost(_root, new ProfitsRisingHostOptions(
            seed: 15, seatSpecs: specs, teamCount: 2, maxSimSeconds: 60.0, fallbackBuildBills: fallbackBills)))
        {
            var buildStrat0 = (ProfitsRisingStrategicSeat)buildHost.Seats[0];
            PlaceKey bp0 = buildHost.World.GetAllPlaces().First(p => buildHost.World.GetStationOwner(p) == buildHost.World.GetSideActor(0));
            OrbitalEntity buildStation = buildHost.World.GetStationEntity(bp0);
            int buildZoneIdx = buildHost.FindZoneIndex(buildStation.Zone);
            EquippedCargoBay bay = buildStation.CargoBays.FirstOrDefault(b => b.TryStore(new SimpleCommodity { Data = new CultRecordRef<ItemData>(billItemKey), Quantity = 1 }));
            Assert.NotNull(bay);
            buildHost.World.SyncWarmZoneStock(buildZoneIdx);
            buildStrat0.ApplyDevOp(new HamrDevOp
            {
                CustomOp = $"{{\"op\":\"build_ship\",\"station_id\":\"{bp0.Import.Record}\",\"hull_design\":\"{fallbackHullKey.Value}\"}}"
            });
            var buildEv = new List<string>();
            buildStrat0.DrainEvents(buildEv);
            Assert.Contains(buildEv, e => e.StartsWith("custom_op:build_ship:ok:ship:", StringComparison.Ordinal));
            buildHost.World.VerifyBayLedgerParity();
        }

        // 2. Njordr verbs with explicit CommitmentKey threading (set_price_band, post_obligation, settle_contract, trade, set_alerts).
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_price_band\",\"station_id\":\"{s0Id}\",\"commodity\":\"{commRec}\",\"min_price\":10,\"max_price\":100,\"target_stock\":50,\"commitment_command_id\":\"explicit-band\",\"commitment_index\":7}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"post_obligation\",\"station_id\":\"{s0Id}\",\"commodity\":\"{commRec}\",\"quantity\":5,\"escrow_reward\":25,\"due_in_minutes\":5,\"commitment_command_id\":\"explicit-ob\",\"commitment_index\":3}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "{\"op\":\"set_alerts\",\"economy_tick\":true}"
        });
        Assert.True((strat0.AlertMask & StrategicAlertMask.EconomyTick) != 0);

        // 3. Structural instant HaulOrder rejection (allowInstantHaulOrders=false) via NjordrTickDriver.
        //    Advance past 60s (1 minute) AND past 120s (2 minutes > 60s horizon) to test !Driver.IsCompleted guard!
        host.World.WarmZones.AdvanceClockTo(60.0);
        host.AdvanceSimulationTick(Dt);
        Assert.True(host.Driver.IsCompleted);

        // Advancing past horizon (120s) must NOT throw!
        host.World.WarmZones.AdvanceClockTo(125.0);
        host.AdvanceSimulationTick(Dt);
        Assert.True(host.World.SimTime >= 125.0);

        // Verify instant HaulOrder is structurally rejected with UnsupportedTarget on a fresh host.
        // Guarantee a valid same-cell destination (no conditional skip) and step Driver.Step TWICE
        // because NjordrTickDriver admits O_0 on step 1 and executes O_0 on step 2.
        using (var haulHost = new AetheriaProfitsRisingHamrHost(_root, new ProfitsRisingHostOptions(seed: 15, seatSpecs: specs, teamCount: 2, maxSimSeconds: 180.0)))
        {
            PlaceKey haulOrigin = default;
            PlaceKey haulDest = default;
            CellKey haulCell = default;
            foreach (PlaceKey candidate in haulHost.World.GetAllPlaces().Where(p => haulHost.World.GetStationOwner(p) == actor0))
            {
                CellKey cell = haulHost.World.GetPlaceCell(candidate);
                IReadOnlyList<PlaceKey> inCell = haulHost.World.GetPlacesInCell(cell);
                PlaceKey other = inCell.FirstOrDefault(p => p != candidate);
                if (!other.IsEmpty)
                {
                    haulOrigin = candidate;
                    haulDest = other;
                    haulCell = cell;
                    break;
                }
            }
            if (haulDest.IsEmpty)
            {
                // Fallback if every Team 0 cell has only 1 station: use p0 -> team0Places[1] (ExecuteHaulOrder rejects !_allowInstantHaulOrders first).
                haulOrigin = team0Places[0];
                haulDest = team0Places[1];
                haulCell = haulHost.World.GetPlaceCell(haulOrigin);
            }

            var haulPayload = new HaulOrder(haulOrigin, haulDest, comm, 1L, null, Array.Empty<RecordId>());
            var office = AetheriaNjordrWorld.OfficeKeyFor(actor0, haulCell);
            var orderId = new OrderId(office, "test-instant-haul", 0u);
            var commitment = new CommitmentKey(actor0, "test-instant-haul", 0u);
            var draft = new StrategicOrderDraft(orderId, commitment, haulPayload);
            var brains = new Dictionary<OfficeKey, IStrategicBrain> { [office] = new OneShotHaulBrain(draft) };
            haulHost.Driver.Step(brains);
            haulHost.Driver.Step(brains);
            Assert.Contains(haulHost.World.LastTickRejections, r =>
                r.OrderKind == OrderKind.Haul && r.Refusal == StationCommandRefusal.UnsupportedTarget);
        }

        // 4. Fog-of-war check: Team 1's profits_rising_state JSON must contain ZERO Team 0 owned records
        //    (stations/ships/pins/haul_orders/open_obligations/non-MarketReport facts) and NO warm_zone_indices.
        //    MarketReport rows in a shared cell are intentionally visible via HasTeamPresenceInCell and carry place.
        var s1Events = new List<string>();
        strat1.DrainEvents(s1Events);
        string s1Json = s1Events.Last(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal))
            .Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length);
        using var s1Doc = JsonDocument.Parse(s1Json);
        Assert.False(s1Doc.RootElement.TryGetProperty("warm_zone_indices", out _));
        Assert.DoesNotContain("explicit-ob", s1Json, StringComparison.Ordinal);
        foreach (string privateArray in new[] { "tactical_pins", "stations", "ships", "haul_orders", "open_obligations" })
        {
            Assert.DoesNotContain(s0Id, s1Doc.RootElement.GetProperty(privateArray).GetRawText(), StringComparison.Ordinal);
        }
        foreach (JsonElement fact in s1Doc.RootElement.GetProperty("last_tick_facts").EnumerateArray())
        {
            if (fact.GetProperty("kind").GetString() != nameof(RecordPayloadKind.MarketReport))
            {
                Assert.DoesNotContain(s0Id, fact.GetRawText(), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Cli_ProfitsRisingMode_CrossModeFlagRejection_AndLiveQuitSession()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        // Cross-mode flag rejection: --league in profits-rising.
        int rc1 = HamrCommand.Run(
            new[] { "--mode", "profits-rising", "--league", "duelist-1v1", "--seed", "1", "--session-dir", "unused" },
            stdout, stderr, _root);
        Assert.Equal(2, rc1);

        // Cross-mode flag rejection: --teams in arena.
        int rc2 = HamrCommand.Run(
            new[] { "--mode", "arena", "--league", "duelist-1v1", "--teams", "2", "--seed", "1", "--session-dir", "unused" },
            stdout, stderr, _root);
        Assert.Equal(2, rc2);

        // Cross-mode flag rejection: --strategic-seat in sandbox.
        int rc3 = HamrCommand.Run(
            new[] { "--mode", "sandbox", "--strategic-seat", "0:s0", "--seed", "1", "--session-dir", "unused" },
            stdout, stderr, _root);
        Assert.Equal(2, rc3);

        // Live CLI session with --mode profits-rising that quits cleanly on step 1.
        using var dir = new TempSessionDir("aeth-pr-cli-");
        var cliTask = Task.Run(() => HamrCommand.Run(
            new[]
            {
                "--mode", "profits-rising",
                "--seed", "17",
                "--session-dir", dir.Path,
                "--teams", "2",
                "--strategic-seat", "0:s0",
                "--tactical-seat", "0:t0",
                "--ai-strategic", "passive",
                "--warm-ttl-s", "180",
                "--max-warm-zones", "8",
                "--scenario", "demo-terminus",
                "--idle-timeout-s", "30"
            },
            new StringWriter(),
            new StringWriter(),
            _root));

        // Wait for state_0000.json on both seats.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((!File.Exists(dir.SeatFile("s0", "state_0000.json")) ||
                !File.Exists(dir.SeatFile("t0", "state_0000.json"))) &&
               DateTime.UtcNow < deadline && !cliTask.IsCompleted)
        {
            Thread.Sleep(50);
        }

        Assert.True(File.Exists(dir.SeatFile("s0", "state_0000.json")));
        Assert.True(File.Exists(dir.SeatFile("t0", "state_0000.json")));

        WriteCommand(dir, "s0", 1, "{\"quit\":true}");
        WriteCommand(dir, "t0", 1, "{\"quit\":true}");

        Assert.True(cliTask.Wait(TimeSpan.FromSeconds(15)));
        Assert.Equal(0, cliTask.Result);
    }

    [Fact]
    public void StationDeath_LatchesNonTacticalDockedShipsAndRaisesShipDestroyed()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact0", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 14, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);

        var strat = (ProfitsRisingStrategicSeat)host.Seats[0];
        var tact = (ProfitsRisingTacticalSeat)host.Seats[1];
        Faction team0Faction = host.World.GetSideFaction(0);

        Ship dockedShip = host.World.Galaxy.Zones
            .Where(z => z.Contents != null)
            .SelectMany(z => z.Contents.Entities.OfType<Ship>())
            .First(s => ReferenceEquals(s.Faction, team0Faction) && !ReferenceEquals(s, tact.AssignedShip));
        OrbitalEntity station = dockedShip.Zone.Entities.OfType<OrbitalEntity>()
            .First(s => s.DockingBays.Count > 0);
        int zoneIdx = host.FindZoneIndex(station.Zone);
        host.World.WarmZones.Touch(zoneIdx);

        dockedShip.Position = station.Position;
        EquippedDockingBay bay = station.TryDock(dockedShip);
        Assert.NotNull(bay);
        Assert.Same(station, dockedShip.Parent);
        Assert.True(host.IsShipAlive(dockedShip));

        host.World.WarmZones.AdvanceClockTo(30.0);
        station.Hull.Durability = 0f;
        station.HullDamage.OnNext(100f);

        Assert.False(host.IsShipAlive(dockedShip));
        Assert.True(strat.TryConsumeWakeAlert(out string alert));
        Assert.Equal("ship_destroyed", alert);
    }

    [Fact]
    public void StrategicState_LastTickFacts_IncludeTypedMarketReportAndShortageFields()
    {
        using var dir = new TempSessionDir();
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat0", 0, ProfitsRisingSeatRole.Strategic, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 1, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(_root, options);
        var session = CreateSession(host, dir.Path);
        AdvanceUntilIdle(session, host);

        // Advance to t=60s so the first economy tick populates last_tick_facts.
        WriteCommand(dir, "strat0", 1, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":60.0}");
        StepOnceToPickUpCommands(session, host);

        using JsonDocument s1 = ReadState(dir, "strat0", 1);
        string stateJson = ExtractPrefixedEventPayload(s1, ProfitsRisingStrategicSeat.StateEventPrefix);
        Assert.NotNull(stateJson);

        using JsonDocument doc = JsonDocument.Parse(stateJson);
        Assert.True(doc.RootElement.GetProperty("economy_tick").GetInt64() >= 1, "Expected at least one economy tick by t=60s.");
        JsonElement facts = doc.RootElement.GetProperty("last_tick_facts");
        Assert.True(facts.GetArrayLength() > 0, "Expected non-empty last_tick_facts after economy tick 1.");

        int marketCount = 0;
        int shortageCount = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement fact in facts.EnumerateArray())
        {
            Assert.False(string.IsNullOrEmpty(fact.GetProperty("place").GetString()));
            Assert.True(seen.Add(fact.GetRawText()), $"Expected distinct last_tick_facts entry, got duplicate: {fact.GetRawText()}");
            string kind = fact.GetProperty("kind").GetString();
            if (kind == nameof(RecordPayloadKind.MarketReport))
            {
                marketCount++;
                Assert.False(string.IsNullOrEmpty(fact.GetProperty("commodity").GetString()));
                Assert.True(fact.TryGetProperty("reported_stock", out _));
                Assert.True(fact.TryGetProperty("buy_price", out _));
                Assert.True(fact.TryGetProperty("sell_price", out _));
                Assert.True(fact.TryGetProperty("settled_volume", out _));
            }
            else if (kind == nameof(RecordPayloadKind.Shortage))
            {
                shortageCount++;
                Assert.False(string.IsNullOrEmpty(fact.GetProperty("commodity").GetString()));
                Assert.True(fact.TryGetProperty("slot_ordinal", out _));
                Assert.True(fact.GetProperty("missing_units").GetInt64() > 0);
                Assert.False(string.IsNullOrEmpty(fact.GetProperty("reason_code").GetString()));
            }
        }

        Assert.True(marketCount > 0, "Expected at least one MarketReport fact with typed fields.");
        Assert.True(shortageCount > 0, "Expected at least one Shortage fact with typed fields.");
    }
}
