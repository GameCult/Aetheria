using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using CultMath;
using GameCult.Hamr;
using GameCult.Njordr;
using Xunit;
using Al = Aetheria.Aetherlight;
using static CultMath.math;
using float3 = CultMath.float3;

public sealed class ExhibitionFixesTests
{
    private static ProfitsRisingSeatSpec[] BuildExhibitionTenSeats() => new[]
    {
        new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
        new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
        new ProfitsRisingSeatSpec("tact-0b", 0, ProfitsRisingSeatRole.Tactical, 1),
        new ProfitsRisingSeatSpec("tact-0c", 0, ProfitsRisingSeatRole.Tactical, 2),
        new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0),
        new ProfitsRisingSeatSpec("tact-1a", 1, ProfitsRisingSeatRole.Tactical, 0),
        new ProfitsRisingSeatSpec("tact-1b", 1, ProfitsRisingSeatRole.Tactical, 1),
        new ProfitsRisingSeatSpec("tact-1c", 1, ProfitsRisingSeatRole.Tactical, 2),
    };

    private static JsonDocument ReadStrategicState(ProfitsRisingStrategicSeat seat, out List<string> rawEvents)
    {
        rawEvents = new List<string>();
        seat.DrainEvents(rawEvents);
        string payload = rawEvents.LastOrDefault(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal));
        Assert.NotNull(payload);
        return JsonDocument.Parse(payload.Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length));
    }

    private static JsonDocument ReadTacticalState(ProfitsRisingTacticalSeat seat, out List<string> rawEvents)
    {
        rawEvents = new List<string>();
        seat.DrainEvents(rawEvents);
        string payload = rawEvents.LastOrDefault(e => e.StartsWith(ProfitsRisingTacticalSeat.StateEventPrefix, StringComparison.Ordinal));
        Assert.NotNull(payload);
        return JsonDocument.Parse(payload.Substring(ProfitsRisingTacticalSeat.StateEventPrefix.Length));
    }

    private static void ForceSameZoneAndTrack(Ship observer, Ship target, float3 offset)
    {
        var zone = observer.Zone;
        Assert.NotNull(zone);
        if (!zone.Entities.Contains(target))
        {
            target.Zone?.Remove(target);
            zone.Admit(target, piloted: false);
        }
        target.Position = observer.Position + offset;
        observer.EntityInfoGathered[target] = 0.6f;
        if (!observer.VisibleEntities.Contains(target))
            observer.VisibleEntities.Add(target);
    }

    private static Ship FindTeamShip(AetheriaProfitsRisingHamrHost host, Faction faction)
    {
        for (int z = 0; z < host.World.Galaxy.Zones.Length; z++)
        {
            var zone = host.World.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            foreach (var entity in zone.Entities)
            {
                if (entity is Ship ship && ReferenceEquals(ship.Faction, faction) && host.IsShipAlive(ship))
                    return ship;
            }
        }
        return null;
    }

    [Fact]
    public void Bug14_MainGalaxy_Does_Not_End_On_Tick1_With_Zero_Transfers()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionTenSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        Assert.False(host.World.CheckDomination(out _));
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        Assert.False(host.MatchEnded, $"Match ended prematurely on tick 1 with winner={host.WinnerTeamId}");
        Assert.False(host.World.CheckDomination(out _));

        // Unrelated side transfer counter must NOT unlock genesis-dominant side 0.
        host.World.RecordTransferApplied(1);
        host.World.RecordTransferApplied(2);
        Assert.False(host.World.CheckDomination(out _));
    }

    [Fact]
    public void PostBounty_Accepts_PlaceKey_Promotes_Funded_And_Emits_Failure_On_Unfunded()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionTenSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");
        string orbitKey;
        string stationId;
        using (var initDoc = ReadStrategicState(strat0, out _))
        {
            var stations = initDoc.RootElement.GetProperty("stations");
            Assert.True(stations.GetArrayLength() > 0);
            stationId = stations[0].GetProperty("station_id").GetString();
            orbitKey = stations[0].GetProperty("orbit_key").GetString();
        }

        // Funded bounty using place_key = orbit_key.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"post_bounty\",\"place_key\":\"{orbitKey}\",\"target_team_id\":1,\"escrow_reward\":200,\"due_in_minutes\":15,\"note\":\"orbit-bounty\"}}"
        });

        // Unfunded bounty using station_id.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"post_bounty\",\"station_id\":\"{stationId}\",\"target_team_id\":1,\"escrow_reward\":999999999,\"due_in_minutes\":15,\"note\":\"too-rich\"}}"
        });

        // NjordrTickDriver admits orders on tick 1 and executes them on tick 2.
        host.AdvanceSimulationTick(RegionClock.Span * 2.0 + 0.1);

        using var afterDoc = ReadStrategicState(strat0, out var events);
        var openBounties = afterDoc.RootElement.GetProperty("open_bounties");
        var openObs = afterDoc.RootElement.GetProperty("open_obligations");
        Assert.True(openBounties.GetArrayLength() >= 1,
            $"Expected funded bounty to promote by tick 2. Events: {string.Join(" | ", events)}");
        Assert.True(openObs.GetArrayLength() >= 1, "Expected open_obligations to include locked bounty escrow.");
        Assert.Contains(events, e => e.StartsWith("post_bounty:failed:", StringComparison.Ordinal));
    }

    [Fact]
    public void Tactical_Weapon_Hydration_At_T0_And_Strategic_Ship_Stats()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionTenSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");
        using (var sDoc = ReadStrategicState(strat0, out _))
        {
            var ships = sDoc.RootElement.GetProperty("ships");
            Assert.True(ships.GetArrayLength() > 0);
            foreach (var shipEl in ships.EnumerateArray())
            {
                Assert.True(shipEl.TryGetProperty("hull_name", out var hn));
                Assert.False(string.IsNullOrWhiteSpace(hn.GetString()));
                Assert.True(shipEl.TryGetProperty("can_fire", out _));
                Assert.True(shipEl.TryGetProperty("max_weapon_range", out _));
                Assert.True(shipEl.TryGetProperty("max_speed", out var ms) && ms.GetSingle() >= 0f);
            }
        }

        bool sawArmedAtT0 = false;
        foreach (var tact in host.Seats.OfType<ProfitsRisingTacticalSeat>())
        {
            if (tact.AssignedShip == null) continue;
            bool hasWeapon = tact.AssignedShip.Weapons.Any(w => w.Item != null && !w.Item.EquippableItem.IsDestroyed);
            if (!hasWeapon) continue;
            var obs = tact.Actor.Observe();
            Assert.True(obs.Self.CanFire, $"Armed ship on {tact.SeatId} reported can_fire=false at t=0");
            Assert.True(obs.Self.MaxWeaponRange > 0f, $"Armed ship on {tact.SeatId} reported max_weapon_range=0 at t=0");
            Assert.True(obs.Self.PreferredRange > 0f, $"Armed ship on {tact.SeatId} reported preferred_range=0 at t=0");
            // Disabling all weapons must report can_fire=false in both tactical Observe() and strategic ships[].
            foreach (var w in tact.AssignedShip.Weapons)
                if (w.Item != null) w.Item.Enabled.Value = false;
            var disabledObs = tact.Actor.Observe();
            Assert.False(disabledObs.Self.CanFire, $"Disabled ship on {tact.SeatId} reported can_fire=true");
            Assert.Equal(0f, disabledObs.Self.MaxWeaponRange);
            foreach (var w in tact.AssignedShip.Weapons)
                if (w.Item != null) w.Item.Enabled.Value = true;
            sawArmedAtT0 = true;
        }
        Assert.True(sawArmedAtT0, "Expected at least one armed tactical seat at t=0.");
    }

    [Fact]
    public void ScanTarget_NonMismatch_Exposes_LastScan_In_TacticalState()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1", 1, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        Assert.True(host.TryGetTacticalSeat("tact-0", out var tact0));
        var observer = tact0.AssignedShip;
        var target = FindTeamShip(host, host.World.GetSideFaction(1));
        Assert.NotNull(observer);
        Assert.NotNull(target);
        Assert.Equal(TransponderMode.Normal, target.TransponderMode);

        ForceSameZoneAndTrack(observer, target, float3(40f, 0f, 0f));
        host.AdvanceSimulationTick(0.1);
        tact0.Adapter.Observe();
        Assert.True(tact0.Adapter.TryGetContactHandle(new PilotView.ContactId(target), out ulong handle));
        Assert.True(tact0.Adapter.SetScanTarget(handle));

        // Simulate a completed clean (non-mismatch) scan.
        observer.RecordInspection(target, forensicVerified: true);
        tact0.Actor.Observe();

        using var doc = ReadTacticalState(tact0, out var events);
        Assert.Contains(events, e => e == $"scan_completed:{handle}");
        var lastScan = doc.RootElement.GetProperty("last_scan");
        Assert.Equal(JsonValueKind.Object, lastScan.ValueKind);
        Assert.Equal(handle, lastScan.GetProperty("target_handle_id").GetUInt64());
        Assert.True(lastScan.GetProperty("forensic_verified").GetBoolean());
        Assert.False(lastScan.GetProperty("mismatch").GetBoolean());
        Assert.True(lastScan.TryGetProperty("maker_tells", out var makers) && makers.ValueKind == JsonValueKind.Array);
        Assert.True(lastScan.TryGetProperty("lot_tags", out var lots) && lots.ValueKind == JsonValueKind.Array);
        Assert.True(lastScan.TryGetProperty("sim_time_s", out _));

        // A mismatch notice for a DIFFERENT ship (Ship B) must NOT stamp innocent Ship A's last_scan.
        var shipB = FindTeamShip(host, host.World.GetSideFaction(2));
        Assert.NotNull(shipB);
        Assert.True(shipB.SetTransponder(TransponderMode.Spoof, host.World.GetSideFaction(1)));
        ForceSameZoneAndTrack(observer, shipB, float3(60f, 0f, 0f));
        host.AdvanceSimulationTick(0.1);
        tact0.Adapter.Observe();
        Assert.True(tact0.Adapter.TryGetContactHandle(new PilotView.ContactId(shipB), out ulong handleB));
        observer.RecordInspection(shipB, forensicVerified: true);
        tact0.Actor.Observe();
        using (var afterNoticeOnly = ReadTacticalState(tact0, out _))
        {
            var lsAfter = afterNoticeOnly.RootElement.GetProperty("last_scan");
            Assert.Equal(handle, lsAfter.GetProperty("target_handle_id").GetUInt64());
            Assert.False(lsAfter.GetProperty("mismatch").GetBoolean());
        }

        // Scanning spoofed Ship B directly MUST set last_scan.target_handle_id == handleB and mismatch == true.
        Assert.True(tact0.Adapter.SetScanTarget(handleB));
        host.AdvanceSimulationTick(0.1);
        observer.RecordInspection(shipB, forensicVerified: true);
        tact0.Actor.Observe();
        using (var scanBDoc = ReadTacticalState(tact0, out _))
        {
            var lsB = scanBDoc.RootElement.GetProperty("last_scan");
            Assert.Equal(handleB, lsB.GetProperty("target_handle_id").GetUInt64());
            Assert.True(lsB.GetProperty("mismatch").GetBoolean());
        }
    }

    [Fact]
    public void HeldEvidence_Coalesces_NonKill_Hits_And_AlertName_Populated()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1", 1, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-2", 2, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var s0 = FindTeamShip(host, host.World.GetSideFaction(0));
        var s1 = FindTeamShip(host, host.World.GetSideFaction(1));
        var s2 = FindTeamShip(host, host.World.GetSideFaction(2));
        Assert.NotNull(s0);
        Assert.NotNull(s1);
        Assert.NotNull(s2);

        ForceSameZoneAndTrack(s0, s1, float3(50f, 0f, 0f));
        ForceSameZoneAndTrack(s0, s2, float3(80f, 0f, 0f));
        if (!s2.VisibleEntities.Contains(s1)) s2.VisibleEntities.Add(s1);

        Al.SubjectId subj0 = host.RunHost.LookupFaction(host.World.Cache, host.World.GetSideFaction(0));

        // Unwitnessed hit #1 (no witness tracks attacker) must NOT poison the coalescing bucket for a later witnessed hit #2.
        s0.VisibleEntities.Remove(s1);
        s2.VisibleEntities.Remove(s1);
        host.RecordWitnessedIncident(s1, s0, isKillOrStation: false);
        int afterUnwitnessedCount = host.RunHost.Observer.GetKnowledge(subj0).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:", StringComparison.Ordinal));
        Assert.Equal(0, afterUnwitnessedCount);
        s0.VisibleEntities.Add(s1);
        s2.VisibleEntities.Add(s1);

        // Fire 10 witnessed non-kill hits in the same economy minute: must coalesce to 1 scandal fact.
        for (int i = 0; i < 10; i++)
        {
            host.RecordWitnessedIncident(s1, s0, isKillOrStation: false);
        }

        int nonKillCount = host.RunHost.Observer.GetKnowledge(subj0).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:", StringComparison.Ordinal));
        Assert.Equal(1, nonKillCount);

        // A kill/station hit must always emit immediately even in the same minute.
        host.RecordWitnessedIncident(s1, s0, isKillOrStation: true);
        int afterKillCount = host.RunHost.Observer.GetKnowledge(subj0).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:", StringComparison.Ordinal));
        Assert.Equal(2, afterKillCount);

        // Alert name must be populated after TryConsumeWakeAlert.
        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");
        strat0.RaiseAlert(StrategicAlertMask.ShipDestroyed, "ship_destroyed", host.World.SimTime + 20.0);
        Assert.True(strat0.TryConsumeWakeAlert(out string alertName));
        Assert.Equal("ship_destroyed", alertName);
        using var doc = ReadStrategicState(strat0, out _);
        Assert.Equal("ship_destroyed", doc.RootElement.GetProperty("alert_name").GetString());
    }

    [Fact]
    public void Repro_MainGalaxy_WarmZone_Redeploy_And_Simultaneous_Evidence_Sharing()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionTenSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");
        var strat1 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-1");

        // Trigger eyewitness scandals + redeploy all 6 tactical seats across warm zones + share evidence in same barrier.
        for (int step = 0; step < 3; step++)
        {
            var s0 = FindTeamShip(host, host.World.GetSideFaction(0));
            var s1 = FindTeamShip(host, host.World.GetSideFaction(1));
            var s2 = FindTeamShip(host, host.World.GetSideFaction(2));
            if (s0 != null && s1 != null && s2 != null)
            {
                ForceSameZoneAndTrack(s0, s1, float3(40f, 0f, 0f));
                ForceSameZoneAndTrack(s0, s2, float3(60f, 0f, 0f));
                host.RecordWitnessedIncident(s2, s0, isKillOrStation: step == 2);
                host.RecordWitnessedIncident(s2, s1, isKillOrStation: step == 2);
            }

            // Share held evidence both ways in the same barrier.
            using (var doc0 = ReadStrategicState(strat0, out _))
            {
                var ev0 = doc0.RootElement.GetProperty("held_evidence");
                if (ev0.GetArrayLength() > 0)
                {
                    string factId = ev0[ev0.GetArrayLength() - 1].GetProperty("fact_id").GetString();
                    strat0.ApplyDevOp(new HamrDevOp
                    {
                        CustomOp = $"{{\"op\":\"share_intel\",\"target_team_id\":1,\"fact_id\":\"{factId}\"}}"
                    });
                }
            }
            using (var doc1 = ReadStrategicState(strat1, out _))
            {
                var ev1 = doc1.RootElement.GetProperty("held_evidence");
                if (ev1.GetArrayLength() > 0)
                {
                    string factId = ev1[ev1.GetArrayLength() - 1].GetProperty("fact_id").GetString();
                    strat1.ApplyDevOp(new HamrDevOp
                    {
                        CustomOp = $"{{\"op\":\"share_intel\",\"target_team_id\":0,\"fact_id\":\"{factId}\"}}"
                    });
                }
            }

            // Redeploy tactical seats across available team ships (warming/cooling zones).
            using (var doc0 = ReadStrategicState(strat0, out _))
            {
                var ships0 = doc0.RootElement.GetProperty("ships");
                if (ships0.GetArrayLength() >= 3)
                {
                    string[] tactIds = { "tact-0a", "tact-0b", "tact-0c" };
                    for (int i = 0; i < 3; i++)
                    {
                        int shipIdx = (i + step) % ships0.GetArrayLength();
                        string shipId = ships0[shipIdx].GetProperty("ship_id").GetString();
                        strat0.ApplyDevOp(new HamrDevOp
                        {
                            CustomOp = $"{{\"op\":\"assign_tactical_seat\",\"seat_id\":\"{tactIds[i]}\",\"ship_id\":\"{shipId}\"}}"
                        });
                    }
                }
            }

            host.AdvanceSimulationTick(5.0);
        }
    }
}
