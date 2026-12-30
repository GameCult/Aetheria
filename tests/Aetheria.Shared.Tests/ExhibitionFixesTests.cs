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

    [Fact]
    public void PatchMismatch_ToString_Prints_Fields_And_MultiWitness_Incident_Does_Not_Collide()
    {
        var mismatch = new Al.PatchMismatch(
            kind: "duplicate_import_key",
            handle: new Al.DraftHandle("fact:0"),
            position: 2u,
            expected: Al.PatchRefKind.Entity(Al.EntityKind.Fact),
            actual: Al.PatchRefKind.Subject(Al.SubjectKind.Institution),
            detailJson: "{\"key\":\"scandal:inc-1\"}");
        string formatted = mismatch.ToString();
        Assert.DoesNotContain("Aetheria.Aetherlight.PatchMismatch", formatted);
        Assert.Contains("Kind=duplicate_import_key", formatted);
        Assert.Contains("Handle=fact:0", formatted);
        Assert.Contains("Position=2", formatted);
        Assert.Contains("Expected=Entity(Fact)", formatted);
        Assert.Contains("Actual=Subject(Institution)", formatted);
        Assert.Contains("Detail={\"key\":\"scandal:inc-1\"}", formatted);

        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1", 1, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 77,
            seatSpecs: seats,
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var s0 = FindTeamShip(host, host.World.GetSideFaction(0));
        var s1 = FindTeamShip(host, host.World.GetSideFaction(1));
        var s2 = FindTeamShip(host, host.World.GetSideFaction(2));
        var s3 = FindTeamShip(host, host.World.GetSideFaction(3));
        Assert.NotNull(s0);
        Assert.NotNull(s1);
        Assert.NotNull(s2);
        Assert.NotNull(s3);

        // Keep victim (s3) in its own zone so s3.Zone is the shared zone for all witnesses (s0, s1) and attacker (s2).
        ForceSameZoneAndTrack(s3, s0, float3(10f, 0f, 20f));
        ForceSameZoneAndTrack(s3, s1, float3(-10f, 0f, 20f));
        ForceSameZoneAndTrack(s3, s2, float3(40f, 0f, 0f));
        ForceSameZoneAndTrack(s0, s2, float3(30f, 0f, -20f));
        ForceSameZoneAndTrack(s1, s2, float3(50f, 0f, -20f));
        Assert.True(s2.SetTransponder(TransponderMode.Normal));
        host.AdvanceSimulationTick(0.5);

        // Ensure both team 0 and team 1 witnesses hold telemetry for s2 before triggering incident.
        Assert.True(s0.TryGetTelemetry(s2, out Faction s0Attr) && ReferenceEquals(s0Attr, s2.Faction));
        Assert.True(s1.TryGetTelemetry(s2, out Faction s1Attr) && ReferenceEquals(s1Attr, s2.Faction));

        // Previously threw AetherlightException: patch rejected (1 mismatch(es)) due to reused eventRef across witnesses.
        host.RecordWitnessedIncident(s2, s3, isKillOrStation: false);

        Al.SubjectId subj0 = host.RunHost.LookupFaction(host.World.Cache, host.World.GetSideFaction(0));
        Al.SubjectId subj1 = host.RunHost.LookupFaction(host.World.Cache, host.World.GetSideFaction(1));
        int count0 = host.RunHost.Observer.GetKnowledge(subj0).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:inc-", StringComparison.Ordinal));
        int count1 = host.RunHost.Observer.GetKnowledge(subj1).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:inc-", StringComparison.Ordinal));
        Assert.Equal(1, count0);
        Assert.Equal(1, count1);
    }

    [Fact]
    public void ScanTarget_LiveTacticalStep_Populates_LastScan_Without_Direct_RecordInspection()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1a", 1, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 77,
            seatSpecs: seats,
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        Assert.True(host.TryGetTacticalSeat("tact-0a", out var tact0));
        var observer = tact0.AssignedShip;
        var target = FindTeamShip(host, host.World.GetSideFaction(1));
        Assert.NotNull(observer);
        Assert.NotNull(target);
        Assert.True(observer.GetBehaviors<Scanner>().Any(s => s.Item != null && s.Item.Active.Value),
            "Expected tactical seat ship to have an active Scanner equipped.");

        ForceSameZoneAndTrack(observer, target, float3(50f, 0f, 0f));
        host.AdvanceSimulationTick(0.2);
        tact0.Actor.Observe();
        Assert.True(tact0.Adapter.TryGetContactHandle(new PilotView.ContactId(target), out ulong handle));

        // Issue scan_target through the live custom_op path.
        tact0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"scan_target\",\"handle_id\":{handle}}}"
        });
        using (var issuedDoc = ReadTacticalState(tact0, out _))
        {
            Assert.Equal("scan_target:ok", issuedDoc.RootElement.GetProperty("last_action_result").GetString());
        }

        // Run a real 30s tactical physics loop with Hold intent (NO direct RecordInspection call).
        var holdIntent = new GameCult.Einherjar.TacticalIntent(
            GameCult.Einherjar.TacticalIntentKind.Hold,
            targetHandle: handle);
        var collectedEvents = new List<string>();
        for (int i = 0; i < 300; i++)
        {
            tact0.Actor.Execute(in holdIntent);
            host.AdvanceSimulationTick(0.1);
            tact0.Actor.Observe();
            using var stepDoc = ReadTacticalState(tact0, out var stepEvents);
            collectedEvents.AddRange(stepEvents);
            if (stepDoc.RootElement.GetProperty("last_scan").ValueKind == JsonValueKind.Object)
                break;
        }

        using var finalDoc = ReadTacticalState(tact0, out var events);
        collectedEvents.AddRange(events);
        var lastScan = finalDoc.RootElement.GetProperty("last_scan");
        Assert.Equal(JsonValueKind.Object, lastScan.ValueKind);
        Assert.Equal(handle, lastScan.GetProperty("target_handle_id").GetUInt64());
        Assert.True(lastScan.GetProperty("forensic_verified").GetBoolean());
        Assert.Contains(collectedEvents, e => e == $"scan_completed:{handle}");
    }

    [Fact]
    public void ScanTarget_Refuses_When_Ship_Has_No_Active_Scanner()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 77,
            seatSpecs: seats,
            teamCount: 3,
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        Assert.True(host.TryGetTacticalSeat("tact-0a", out var tact0));
        var observer = tact0.AssignedShip;
        var target = FindTeamShip(host, host.World.GetSideFaction(1));
        Assert.NotNull(observer);
        Assert.NotNull(target);

        foreach (var scanner in observer.GetBehaviors<Scanner>())
        {
            if (scanner.Item != null)
            {
                scanner.Item.Enabled.Value = false;
            }
        }

        ForceSameZoneAndTrack(observer, target, float3(50f, 0f, 0f));
        host.AdvanceSimulationTick(0.1);
        tact0.Actor.Observe();
        Assert.True(tact0.Adapter.TryGetContactHandle(new PilotView.ContactId(target), out ulong handle));

        tact0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"scan_target\",\"handle_id\":{handle}}}"
        });

        using var doc = ReadTacticalState(tact0, out _);
        Assert.Equal("scan_target:no_scanner", doc.RootElement.GetProperty("last_action_result").GetString());
    }

    [Fact]
    public void HeldEvidence_Coalesces_MultiShip_Hits_From_Same_Attributed_Faction()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 77,
            seatSpecs: seats,
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var victim = FindTeamShip(host, host.World.GetSideFaction(0));
        var attackers = new List<Ship>();
        var team2Faction = host.World.GetSideFaction(2);
        for (int z = 0; z < host.World.Galaxy.Zones.Length && attackers.Count < 3; z++)
        {
            var zone = host.World.Galaxy.Zones[z].Contents;
            if (zone == null) continue;
            foreach (var e in zone.Entities)
            {
                if (e is Ship s && ReferenceEquals(s.Faction, team2Faction) && host.IsShipAlive(s) && !attackers.Contains(s))
                {
                    attackers.Add(s);
                    if (attackers.Count >= 3) break;
                }
            }
        }
        Assert.NotNull(victim);
        Assert.True(attackers.Count >= 2, $"Expected at least 2 ships for team 2, found {attackers.Count}");

        for (int i = 0; i < attackers.Count; i++)
        {
            ForceSameZoneAndTrack(victim, attackers[i], float3(40f + i * 10f, 0f, 0f));
            Assert.True(attackers[i].SetTransponder(TransponderMode.Normal));
        }
        host.AdvanceSimulationTick(0.2);

        // Multiple distinct ships from team 2 hitting the same victim in the same economy minute must coalesce to 1 scandal fact.
        for (int i = 0; i < attackers.Count; i++)
        {
            host.RecordWitnessedIncident(attackers[i], victim, isKillOrStation: false);
        }

        Al.SubjectId victimSubj = host.RunHost.LookupFaction(host.World.Cache, victim.Faction);
        int scandalCount = host.RunHost.Observer.GetKnowledge(victimSubj).Knowledge.Count(k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("scandal:", StringComparison.Ordinal));
        Assert.Equal(1, scandalCount);
    }

    [Fact]
    public void AlertName_Populated_On_HostAlert_And_Cleared_On_Next_NonAlert_Step()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 2, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");

        string sessionDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aeth-ex3-alert-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(sessionDir);
        try
        {
            var hamrOpts = new HamrSessionOptions(sessionDir)
            {
                InitialSettleFrames = 0,
                WindowEndSettleFrames = 0,
                EnableVideoEncoding = false,
                IdleTimeoutSec = 60.0,
                DefaultCaptureFps = 10.0,
                DefaultCaptureMode = HamrCaptureMode.None,
            };
            var session = new HamrSession(host, hamrOpts, GameCult.Einherjar.EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
            session.BeginSession();

            string seatDir = System.IO.Path.Combine(sessionDir, "seats", "strat-0");
            const double fixedDt = 0.1;
            void PumpUntilIdle()
            {
                int guard = 0;
                while (!host.ExitRequested && session.Phase != HamrSessionPhase.IdleWaitingForCommand && session.Phase != HamrSessionPhase.Done)
                {
                    Assert.True(++guard <= 5000, $"HamrSession failed to return to idle (phase={session.Phase}).");
                    session.StepProcessFrame(fixedDt);
                }
            }

            JsonDocument RunStep(int stepIdx, string cmdJson)
            {
                PumpUntilIdle();
                System.IO.File.WriteAllText(System.IO.Path.Combine(seatDir, $"cmd_{stepIdx:D4}.json"), cmdJson);
                int guard = 0;
                while (!host.ExitRequested && session.NextStepIndex == stepIdx && session.Phase != HamrSessionPhase.Done)
                {
                    Assert.True(++guard <= 5000, $"HamrSession step {stepIdx} timed out (phase={session.Phase}).");
                    if (session.Phase == HamrSessionPhase.RunningWindow)
                    {
                        session.StepProcessFrame(fixedDt);
                        if (session.Phase == HamrSessionPhase.RunningWindow)
                            session.StepSimulationTick(fixedDt);
                    }
                    else
                    {
                        session.StepProcessFrame(0.02);
                    }
                }
                string statePath = System.IO.Path.Combine(seatDir, $"state_{stepIdx:D4}.json");
                Assert.True(System.IO.File.Exists(statePath), $"Missing {statePath}");
                return JsonDocument.Parse(System.IO.File.ReadAllText(statePath));
            }

            string ReadRoleStateAlertName(JsonDocument stepDoc)
            {
                foreach (var ev in stepDoc.RootElement.GetProperty("events").EnumerateArray())
                {
                    string s = ev.GetString();
                    if (s != null && s.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal))
                    {
                        using var roleDoc = JsonDocument.Parse(s.Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length));
                        var prop = roleDoc.RootElement.GetProperty("alert_name");
                        return prop.ValueKind == JsonValueKind.Null ? null : prop.GetString();
                    }
                }
                Assert.Fail("Missing profits_rising_state event in step state.");
                return null;
            }

            // Step 1: host_alert wake -> alert_name must be populated.
            strat0.RaiseAlert(StrategicAlertMask.StationUnderAttack, "station_under_attack", host.World.SimTime + 20.0);
            using (var doc1 = RunStep(1, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":5.0}"))
            {
                Assert.Equal("host_alert", doc1.RootElement.GetProperty("window_end_reason").GetString());
                Assert.Equal("station_under_attack", doc1.RootElement.GetProperty("alert_triggered").GetString());
                Assert.Equal("station_under_attack", ReadRoleStateAlertName(doc1));
            }

            // Step 2: immediate zero_duration step -> alert_name must be null (no stale leak).
            using (var doc2 = RunStep(2, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":0.0}"))
            {
                Assert.Equal("zero_duration", doc2.RootElement.GetProperty("window_end_reason").GetString());
                Assert.True(!doc2.RootElement.TryGetProperty("alert_triggered", out var at2) || at2.ValueKind == JsonValueKind.Null);
                Assert.Null(ReadRoleStateAlertName(doc2));
            }

            // Step 3: subsequent duration_elapsed step -> alert_name must remain null.
            using (var doc3 = RunStep(3, "{\"mode\":\"intent\",\"intent\":{\"kind\":\"hold\"},\"duration_s\":0.5}"))
            {
                Assert.Equal("duration_elapsed", doc3.RootElement.GetProperty("window_end_reason").GetString());
                Assert.True(!doc3.RootElement.TryGetProperty("alert_triggered", out var at3) || at3.ValueKind == JsonValueKind.Null);
                Assert.Null(ReadRoleStateAlertName(doc3));
            }
        }
        finally
        {
            try { if (System.IO.Directory.Exists(sessionDir)) System.IO.Directory.Delete(sessionDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SetDiplomacy_Hostile_And_Ally_Preserve_More_Extreme_Standings()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var f0 = host.World.GetSideFaction(0);
        var f1 = host.World.GetSideFaction(1);
        var f2 = host.World.GetSideFaction(2);
        var standings = host.World.Galaxy.Standings;

        // Already Hated (-100): setting hostile must NOT raise it upward to -55.
        standings.SetDiplomacy(f0, f1, -100, embargoed: false);
        Assert.Equal("set_diplomacy:ok:1:hostile:embargo=true", host.SetDiplomacy(0, 1, "hostile", true));
        Assert.Equal(-100, standings.Get(f0, f1).Score);
        Assert.Equal(FactionRelationship.Hated, standings.Get(f0, f1).Relationship);
        Assert.True(standings.Get(f0, f1).Embargoed);

        // Neutral (0): setting hostile drops to -55.
        standings.SetDiplomacy(f0, f2, 0, embargoed: false);
        Assert.Equal("set_diplomacy:ok:2:hostile:embargo=true", host.SetDiplomacy(0, 2, "hostile", true));
        Assert.Equal(RuntimeFactionStandings.StanceHostileScore, standings.Get(f0, f2).Score);

        // Already Beloved (+80): setting ally must NOT lower it to +50.
        standings.SetDiplomacy(f0, f1, 80, embargoed: false);
        Assert.Equal("set_diplomacy:ok:1:ally:embargo=false", host.SetDiplomacy(0, 1, "ally", null));
        Assert.Equal(80, standings.Get(f0, f1).Score);

        // Neutral (0): setting ally raises to +50.
        standings.SetDiplomacy(f0, f2, 0, embargoed: true);
        Assert.Equal("set_diplomacy:ok:2:ally:embargo=false", host.SetDiplomacy(0, 2, "ally", null));
        Assert.Equal(RuntimeFactionStandings.StanceAllyScore, standings.Get(f0, f2).Score);
        Assert.False(standings.Get(f0, f2).Embargoed);
    }

    [Fact]
    public void LastTickFacts_Exposes_MarketReport_And_Shortage_Typed_Fields()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: seats,
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        // Run 2 economy minutes so Njordr publishes MarketReport/Shortage facts.
        host.AdvanceSimulationTick(RegionClock.Span * 2.0 + 0.1);

        var strat0 = host.Seats.OfType<ProfitsRisingStrategicSeat>().First(s => s.SeatId == "strat-0");
        using var doc = ReadStrategicState(strat0, out _);
        var facts = doc.RootElement.GetProperty("last_tick_facts");
        Assert.True(facts.GetArrayLength() > 0, "Expected at least one visible fact in last_tick_facts after 2 economy minutes.");

        bool sawMarketReport = false;
        foreach (var el in facts.EnumerateArray())
        {
            string kind = el.GetProperty("kind").GetString();
            if (kind == nameof(RecordPayloadKind.MarketReport))
            {
                sawMarketReport = true;
                Assert.True(el.TryGetProperty("commodity", out var c) && !string.IsNullOrWhiteSpace(c.GetString()));
                Assert.True(el.TryGetProperty("reported_stock", out var rs) && rs.GetInt64() >= 0);
                Assert.True(el.TryGetProperty("buy_price", out var bp) && bp.GetInt64() >= 0);
                Assert.True(el.TryGetProperty("sell_price", out var sp) && sp.GetInt64() >= 0);
                Assert.True(el.TryGetProperty("settled_volume", out var sv) && sv.GetInt64() >= 0);
            }
            else if (kind == nameof(RecordPayloadKind.Shortage))
            {
                Assert.True(el.TryGetProperty("commodity", out var c) && !string.IsNullOrWhiteSpace(c.GetString()));
                Assert.True(el.TryGetProperty("slot_ordinal", out _));
                Assert.True(el.TryGetProperty("missing_units", out var mu) && mu.GetInt64() > 0);
                Assert.True(el.TryGetProperty("reason_code", out var rc) && !string.IsNullOrWhiteSpace(rc.GetString()));
            }
        }
        Assert.True(sawMarketReport, "Expected at least one MarketReport fact with enriched fields.");
    }

    [Fact]
    public void Tactical_Observation_TeamId_Matches_ZeroBased_RoleState_TeamId()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1a", 1, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        foreach (var strat in host.Seats.OfType<ProfitsRisingStrategicSeat>())
        {
            using var doc = ReadStrategicState(strat, out _);
            uint roleTeamId = (uint)doc.RootElement.GetProperty("team_id").GetInt32();
            Assert.Equal(roleTeamId, strat.Actor.Observe().Tick.TeamId);
        }

        foreach (var tact in host.Seats.OfType<ProfitsRisingTacticalSeat>())
        {
            using var doc = ReadTacticalState(tact, out _);
            uint roleTeamId = (uint)doc.RootElement.GetProperty("team_id").GetInt32();
            Assert.Equal(roleTeamId, tact.Actor.Observe().Tick.TeamId);
        }
    }

    [Fact]
    public void OrbitOrFlank_Accepts_Unknown_Contact_Handle_Without_Firing_Or_Designating()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-1a", 1, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        Assert.True(host.TryGetTacticalSeat("tact-0a", out var tact0));
        var observer = tact0.AssignedShip;
        var unknownShip = FindTeamShip(host, host.World.GetSideFaction(1));
        Assert.NotNull(observer);
        Assert.NotNull(unknownShip);

        ForceSameZoneAndTrack(observer, unknownShip, float3(120f, 0f, 0f));
        host.AdvanceSimulationTick(0.1);
        var obs = tact0.Actor.Observe();

        Assert.True(tact0.Adapter.TryGetContactHandle(new PilotView.ContactId(unknownShip), out ulong handle));
        bool foundUnknown = false;
        for (int i = 0; i < obs.Contacts.Length; i++)
        {
            if (obs.Contacts[i].HandleId == handle)
            {
                foundUnknown = obs.Contacts[i].Kind == GameCult.Einherjar.EinheriContactKind.Unknown;
                break;
            }
        }
        Assert.True(foundUnknown, "Expected non-hostile living-zone contact to have kind=Unknown.");

        var orbitIntent = new GameCult.Einherjar.TacticalIntent(
            GameCult.Einherjar.TacticalIntentKind.OrbitOrFlank,
            targetHandle: handle,
            targetPosition: new System.Numerics.Vector3(observer.Position.x + 120f, observer.LayerHeight, observer.Position.z + 80f),
            secondaryPosition: new System.Numerics.Vector3(unknownShip.Position.x, observer.LayerHeight, unknownShip.Position.z),
            speedScale: 1f,
            firePolicy: GameCult.Einherjar.EinheriFirePolicy.FireAtWill);

        var est = tact0.Actor.EstimateAffordance(in orbitIntent);
        Assert.True(est.IsExecutable, $"Expected EstimateAffordance IsExecutable=true for OrbitOrFlank on Unknown contact, got reason={est.Reason}, conf={est.Confidence}");
        Assert.Equal(GameCult.Einherjar.EinheriFailureReason.None, est.Reason);
        Assert.Equal(1f, est.Confidence);

        var fb = tact0.Actor.Execute(in orbitIntent);
        Assert.Equal(GameCult.Einherjar.EinheriIntentStatus.InProgress, fb.Status);
        Assert.Equal(GameCult.Einherjar.EinheriFailureReason.None, fb.FailureReason);
        Assert.Equal(handle, fb.TargetHandle);
        // Must not designate or fire on non-hostile unknown contact.
        Assert.Equal(TargetRef.None, observer.Target.Value);
    }

    [Fact]
    public void SetHaulOrder_Accepts_NumericOrderId_And_ObjectGoods_And_Reports_Specific_Refusals()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 19, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);

        var strat0 = (ProfitsRisingStrategicSeat)host.Seats[0];
        var team0Actor = host.World.GetSideActor(0);
        var team1Actor = host.World.GetSideActor(1);
        var team0Places = host.World.GetAllPlaces().Where(p => host.World.GetStationOwner(p) == team0Actor).ToList();
        var team1Places = host.World.GetAllPlaces().Where(p => host.World.GetStationOwner(p) == team1Actor).ToList();
        Assert.True(team0Places.Count >= 2);
        Assert.True(team1Places.Count >= 1);

        string s0a = team0Places[0].Import.Record;
        string s0b = team0Places[1].Import.Record;
        string s1a = team1Places[0].Import.Record;
        string commRec = host.World.Cache.GetAll<ItemData>()
            .Where(Recipes.IsCommodity)
            .Select(d => host.World.Cache.RefOf(d).Key.Value)
            .First(k => !string.IsNullOrWhiteSpace(k));

        // 1. Numeric order_id + object goods with "commodity" (no quantity) succeeds.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":1,\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s0b}\",\"goods\":[{{\"commodity\":\"{commRec}\"}}]}}"
        });
        Assert.NotNull(host.World.Cache.Get<HaulOrderData>(HaulOrderData.KeyOf("1")));

        // 2. String order_id + object goods with "commodity_key" (no quantity) succeeds.
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"obj-order\",\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s0b}\",\"goods\":[{{\"commodity_key\":\"{commRec}\"}}]}}"
        });
        Assert.NotNull(host.World.Cache.Get<HaulOrderData>(HaulOrderData.KeyOf("obj-order")));

        // 3. FoW non-oracle refusal for stations + honest schema refusals (including quantity_unsupported).
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"bad-from\",\"from_station_id\":\"no-such-station\",\"to_station_id\":\"{s0b}\",\"goods\":[\"{commRec}\"]}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"unauth-st\",\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s1a}\",\"goods\":[\"{commRec}\"]}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"qty-order\",\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s0b}\",\"goods\":[{{\"commodity\":\"{commRec}\",\"quantity\":5}}]}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"bad-comm\",\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s0b}\",\"goods\":[{{\"commodity\":\"not_a_real_commodity\"}}]}}"
        });
        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_haul_order\",\"order_id\":\"empty-goods\",\"from_station_id\":\"{s0a}\",\"to_station_id\":\"{s0b}\",\"goods\":[]}}"
        });

        var ev = new List<string>();
        strat0.DrainEvents(ev);
        Assert.Contains(ev, e => e.Contains("set_haul_order:ok:1"));
        Assert.Contains(ev, e => e.Contains("set_haul_order:ok:obj-order"));
        Assert.Contains(ev, e => e.Contains("set_haul_order:refused:unauthorized_or_invalid_station"));
        Assert.Contains(ev, e => e.Contains("set_haul_order:refused:quantity_unsupported"));
        Assert.Contains(ev, e => e.Contains("set_haul_order:refused:unknown_commodity:not_a_real_commodity"));
        Assert.Contains(ev, e => e.Contains("set_haul_order:refused:invalid_goods"));
    }

    [Fact]
    public void TryConsumeWakeAlert_Drains_All_Pending_SameTick_Alerts()
    {
        var specs = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 21, seatSpecs: specs, teamCount: 2);
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        var strat0 = (ProfitsRisingStrategicSeat)host.Seats[0];

        strat0.ApplyDevOp(new HamrDevOp
        {
            CustomOp = "{\"op\":\"set_alerts\",\"shortage_critical\":true,\"economy_tick\":true}"
        });
        strat0.RaiseAlert(StrategicAlertMask.EconomyTick, "economy_tick", simTime: 120.0);
        strat0.RaiseAlert(StrategicAlertMask.ShortageCritical, "shortage_critical", simTime: 120.0);

        // Higher-priority shortage_critical wins AND economy_tick from the same tick is drained without double-waking.
        // Both drained names are preserved in alert_names (priority-ordered) and cleared on paused DrainEvents.
        Assert.True(strat0.TryConsumeWakeAlert(out string alertName));
        Assert.Equal("shortage_critical", alertName);
        Assert.False(strat0.TryConsumeWakeAlert(out _));

        // Host starts paused: first DrainEvents emits both drained names (priority-ordered) and clears them atomically.
        using (var doc = ReadStrategicState(strat0, out _))
        {
            Assert.Equal("shortage_critical", doc.RootElement.GetProperty("alert_name").GetString());
            var alertNames = doc.RootElement.GetProperty("alert_names").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { "shortage_critical", "economy_tick" }, alertNames);
        }

        // Next paused DrainEvents sees both alert_name and alert_names cleared.
        using (var docCleared = ReadStrategicState(strat0, out _))
        {
            Assert.Equal(JsonValueKind.Null, docCleared.RootElement.GetProperty("alert_name").ValueKind);
            Assert.Empty(docCleared.RootElement.GetProperty("alert_names").EnumerateArray());
        }
    }

    [Fact]
    public void MaxWeaponRange_At_Tick0_Uses_Quality_Evaluated_Range_Not_RatedMax()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-0a", 0, ProfitsRisingSeatRole.Tactical, 0)
        };
        var options = new ProfitsRisingHostOptions(seed: 77, seatSpecs: seats, teamCount: 3, aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        Assert.True(host.TryGetTacticalSeat("tact-0a", out var tact0));
        var strat0 = (ProfitsRisingStrategicSeat)host.Seats[0];
        var ship = tact0.AssignedShip;
        Assert.NotNull(ship);

        float t0Range = tact0.Actor.Observe().Self.MaxWeaponRange;
        using (var stratDoc = ReadStrategicState(strat0, out _))
        {
            float stratRange = stratDoc.RootElement.GetProperty("ships").EnumerateArray()
                .First(s => s.GetProperty("tactical_seat_id").GetString() == "tact-0a")
                .GetProperty("max_weapon_range").GetSingle();
            Assert.Equal(t0Range, stratRange, precision: 3);
        }
        host.AdvanceSimulationTick(1.0 / 30.0);
        float t1Range = tact0.Actor.Observe().Self.MaxWeaponRange;

        Assert.True(t0Range > 0f, "Expected positive max_weapon_range at t=0.");
        Assert.True(t1Range > 0f, "Expected positive max_weapon_range after first tick.");
        // Before first tick, weapon.Range == 0 must not fall back to un-qualified RatedRange (Range.Max).
        // Quality and durability match t=1; only ThermalPerformance (cold-start deviation from optimal plateau) can differ slightly.
        float relDiff = System.MathF.Abs(t0Range - t1Range) / System.MathF.Max(t0Range, t1Range);
        Assert.True(relDiff < 0.15f, $"Expected t=0 max_weapon_range ({t0Range:F1}) to match tick-1 evaluated range ({t1Range:F1}) within 15%, got {relDiff:P1}.");
    }
}
