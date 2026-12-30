using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using CultMath;
using GameCult.Caching;
using GameCult.Hamr;
using GameCult.Njordr;
using Xunit;
using static CultMath.math;
using Al = Aetheria.Aetherlight;
using float3 = CultMath.float3;

public sealed class EmergentDeceptionCut2Tests
{
    private static (AetheriaProfitsRisingHamrHost Host, Faction Red, Faction Blue, Faction NeutralC) CreateThreeTeamStrategicHost(
        int seed = 77,
        bool includeNeutralStrategicSeat = true)
    {
        var seats = new List<ProfitsRisingSeatSpec>
        {
            new ProfitsRisingSeatSpec("strat-red", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-red", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("strat-blue", 1, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("tact-blue", 1, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-c", 2, ProfitsRisingSeatRole.Tactical, 0),
        };
        if (includeNeutralStrategicSeat)
        {
            seats.Add(new ProfitsRisingSeatSpec("strat-c", 2, ProfitsRisingSeatRole.Strategic, 0));
        }

        var options = new ProfitsRisingHostOptions(
            seed: seed,
            seatSpecs: seats.ToArray(),
            teamCount: 3,
            aiStrategicKind: "scheme");
        var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        return (host, host.World.GetSideFaction(0), host.World.GetSideFaction(1), host.World.GetSideFaction(2));
    }

    private static bool TryGetStrategicSeat(AetheriaProfitsRisingHamrHost host, string seatId, out ProfitsRisingStrategicSeat seat)
    {
        seat = host.Seats.OfType<ProfitsRisingStrategicSeat>().FirstOrDefault(s => s.SeatId == seatId);
        return seat != null;
    }

    private static string ApplyStrategicOp(AetheriaProfitsRisingHamrHost host, string seatId, string jsonOp)
    {
        Assert.True(TryGetStrategicSeat(host, seatId, out var seat));
        seat.ApplyDevOp(new HamrDevOp { CustomOp = jsonOp });
        using JsonDocument doc = ReadStateJson(seat);
        return doc.RootElement.GetProperty("last_action_result").GetString() ?? string.Empty;
    }

    private static JsonDocument ReadStateJson(ProfitsRisingStrategicSeat seat)
    {
        var events = new List<string>();
        seat.DrainEvents(events);
        string payload = events.LastOrDefault(e => e.StartsWith(ProfitsRisingStrategicSeat.StateEventPrefix, StringComparison.Ordinal));
        Assert.NotNull(payload);
        string json = payload.Substring(ProfitsRisingStrategicSeat.StateEventPrefix.Length);
        return JsonDocument.Parse(json);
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

    private static string FindOwnedStationId(ProfitsRisingStrategicSeat seat)
    {
        using JsonDocument doc = ReadStateJson(seat);
        JsonElement stations = doc.RootElement.GetProperty("stations");
        Assert.True(stations.GetArrayLength() > 0, "Expected at least one owned station.");
        return stations[0].GetProperty("station_id").GetString();
    }

    private static void ForceSameZoneAndTrack(Ship observer, Ship target, float3 offset)
    {
        var zone = observer.Zone;
        Assert.NotNull(zone);
        var savedMode = target.TransponderMode;
        var savedClaim = target.ClaimedFaction;
        if (!zone.Entities.Contains(target))
        {
            target.Zone?.Remove(target);
            zone.Admit(target, piloted: false);
        }
        target.Position = observer.Position + offset;
        observer.EntityInfoGathered[target] = 0.6f;
        if (!observer.VisibleEntities.Contains(target))
            observer.VisibleEntities.Add(target);
        target.SetTransponder(savedMode, savedClaim);
    }

    private static string TriggerRealForensicMismatch(
        AetheriaProfitsRisingHamrHost host,
        Ship scout,
        Ship spoofer,
        Faction claimedFaction)
    {
        Assert.True(spoofer.SetTransponder(TransponderMode.Spoof, claimedFaction));
        ForceSameZoneAndTrack(scout, spoofer, float3(40f, 0f, 0f));

        // Trigger the real forensic inspection path (Entity.RecordInspection -> Zone.TransponderMismatchDetected -> HamrHost.OnTransponderMismatch).
        scout.RecordInspection(spoofer, forensicVerified: true);

        Assert.True(host.TryGetTacticalSeat("tact-blue", out var blueTact));
        var events = new List<string>();
        blueTact.DrainEvents(events);
        Assert.True(TryGetStrategicSeat(host, "strat-blue", out var blueStrat));
        using JsonDocument doc = ReadStateJson(blueStrat);
        JsonElement evidence = doc.RootElement.GetProperty("held_evidence");
        for (int i = 0; i < evidence.GetArrayLength(); i++)
        {
            JsonElement item = evidence[i];
            if (item.GetProperty("verified").GetBoolean() &&
                item.GetProperty("confidence").GetString() == Al.Confidence.Certain.ToString())
            {
                return item.GetProperty("fact_id").GetString();
            }
        }

        throw new InvalidOperationException("Expected verified Confidence.Certain mismatch fact in Blue held_evidence.");
    }

    [Fact]
    public void ShareIntel_Fabricated_Vs_Verified_Weights_By_Sender_Trust()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamStrategicHost();
        using var _host = host;

        var standings = host.World.Galaxy.Standings;
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);
        standings.SetDiplomacy(neutralC, blue, 0, embargoed: false);
        Assert.Equal(RuntimeFactionStandings.DefaultTrust, standings.Get(neutralC, red).Trust);

        // 1. Fabricated allegation from Red with Trust=50 -> mild -6 nudge (NOT Hostile!).
        string fab1 = ApplyStrategicOp(
            host,
            "strat-red",
            "{\"op\":\"share_intel\",\"target_team_id\":2,\"about_team_id\":1,\"claim_kind\":\"raid\",\"note\":\"Blue hit our lane\"}");
        Assert.StartsWith("share_intel:ok:alleged:", fab1, StringComparison.Ordinal);

        string mintedGuidStr = fab1.Substring("share_intel:ok:alleged:".Length);
        var mintedFactId = new Al.EntityId(Guid.Parse(mintedGuidStr));
        Assert.True(host.RunHost.TryGetFactStanding(mintedFactId, out _, out Al.Confidence? conf, out _));
        Assert.Equal(Al.Confidence.Doubted, conf);
        Assert.Equal(-6, standings.Get(neutralC, blue).Score);
        Assert.NotEqual(FactionRelationship.Hostile, standings.Get(neutralC, blue).Relationship);

        // 2. Drop Neutral-C's trust in Red below 25 (via verified mismatches), then fabricate again.
        var redShip = FindTeamShip(host, red);
        var blueShip = FindTeamShip(host, blue);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(blueShip);
        Assert.NotNull(neutralShip);

        standings.RecordIncident("inc-real-spoof", neutralC, neutralC, blue, isKillOrStation: true);
        standings.ApplyVerifiedMismatch("inc-fake-trust-drop", neutralC, null, red);
        // Trust dropped from 50 to 25 (strictly positive trust drop proved non-vacuously!).
        Assert.Equal(25, standings.Get(neutralC, red).Trust);
        standings.ApplyVerifiedMismatch("inc-fake-trust-drop-2", neutralC, null, red);
        Assert.True(standings.Get(neutralC, red).Trust < 25);

        // Negative check: low-trust sender's unbacked fabricated accusation moves score by 0.
        int blueBeforeLowTrust = standings.Get(neutralC, blue).Score;
        string fab2 = ApplyStrategicOp(
            host,
            "strat-red",
            "{\"op\":\"share_intel\",\"target_team_id\":2,\"about_team_id\":1,\"claim_kind\":\"raid\",\"note\":\"Trust me again\"}");
        Assert.StartsWith("share_intel:ok:alleged:", fab2, StringComparison.Ordinal);
        Assert.Equal(blueBeforeLowTrust, standings.Get(neutralC, blue).Score);

        // 3. Verified proof from Blue (even if Neutral-C's trust in Red is already low!) reverses blame and hammers Red.
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);
        Assert.Equal(0, standings.Get(neutralC, red).Score);
        string proofFactId = TriggerRealForensicMismatch(host, blueShip, redShip, blue);
        ForceSameZoneAndTrack(neutralShip, redShip, float3(40f, 0f, 0f));
        host.RecordWitnessedIncident(redShip, neutralShip, isKillOrStation: true);
        int blueAfterSpoof = standings.Get(neutralC, blue).Score;
        Assert.True(blueAfterSpoof < blueBeforeLowTrust);

        string shareProof = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"share_intel\",\"target_team_id\":2,\"fact_id\":\"{proofFactId}\"}}");
        Assert.StartsWith("share_intel:ok:verified:", shareProof, StringComparison.Ordinal);

        int blueAfterVerify = standings.Get(neutralC, blue).Score;
        int redAfterVerify = standings.Get(neutralC, red).Score;
        int redTrustAfterVerify = standings.Get(neutralC, red).Trust;
        Assert.Equal(blueBeforeLowTrust, blueAfterVerify);
        Assert.True(redAfterVerify < 0);

        // P0 #2 regression check: replaying the same verified fact_id is strictly idempotent (no double penalty!).
        string replayProof = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"share_intel\",\"target_team_id\":2,\"fact_id\":\"{proofFactId}\"}}");
        Assert.StartsWith("share_intel:ok:verified:", replayProof, StringComparison.Ordinal);
        Assert.Equal(blueAfterVerify, standings.Get(neutralC, blue).Score);
        Assert.Equal(redAfterVerify, standings.Get(neutralC, red).Score);
        Assert.Equal(redTrustAfterVerify, standings.Get(neutralC, red).Trust);
    }

    [Fact]
    public void BroadcastAllegation_Unbacked_Cannot_Forge_Certain_Confidence()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamStrategicHost(includeNeutralStrategicSeat: false);
        using var _host = host;

        var standings = host.World.Galaxy.Standings;
        standings.SetDiplomacy(blue, red, 0, embargoed: false);
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);
        standings.SetDiplomacy(neutralC, blue, 0, embargoed: false);

        string res = ApplyStrategicOp(
            host,
            "strat-red",
            "{\"op\":\"broadcast_allegation\",\"about_team_id\":1,\"claim_kind\":\"spoof\",\"note\":\"Baseless claim\"}");
        Assert.StartsWith("broadcast_allegation:ok:doubted:", res, StringComparison.Ordinal);

        string factGuidStr = res.Substring("broadcast_allegation:ok:doubted:".Length);
        var factId = new Al.EntityId(Guid.Parse(factGuidStr));
        Assert.True(host.RunHost.TryGetFactStanding(factId, out _, out Al.Confidence? conf, out _));
        Assert.Equal(Al.Confidence.Doubted, conf);
        Assert.NotEqual(Al.Confidence.Certain, conf);

        // Neutral-C starts at Trust=50 toward Red -> mild -6 delta, never Hostile.
        Assert.Equal(-6, standings.Get(neutralC, blue).Score);

        // P0 #3 regression check: spamming another fabricated broadcast in the same minute moves score by 0.
        string spamRes = ApplyStrategicOp(
            host,
            "strat-red",
            "{\"op\":\"broadcast_allegation\",\"about_team_id\":1,\"claim_kind\":\"spoof\",\"note\":\"Spam claim\"}");
        Assert.StartsWith("broadcast_allegation:ok:doubted:", spamRes, StringComparison.Ordinal);
        Assert.Equal(-6, standings.Get(neutralC, blue).Score);

        // P0 #3 regression check: redirecting an unverified scandal fact about Blue to accuse team 2 is refused.
        string redirectRes = ApplyStrategicOp(
            host,
            "strat-red",
            $"{{\"op\":\"broadcast_allegation\",\"about_team_id\":2,\"fact_id\":\"{factGuidStr}\"}}");
        Assert.Equal("broadcast_allegation:refused:fact_about_mismatch", redirectRes);

        // P0 #4 regression check: unverified Doubted rumor MUST NOT make Neutral-C AI target Blue!
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        StrategicSchemeBrain neutralBrain = host.GetAiSchemeBrainForTeam(2);
        Assert.NotNull(neutralBrain);
        Assert.Null(neutralBrain.PreferredHostileTarget);
    }

    [Fact]
    public void SetDiplomacy_Embargo_Blocks_Trade_And_Updates_State_Json()
    {
        var (host, red, blue, _) = CreateThreeTeamStrategicHost(includeNeutralStrategicSeat: false);
        using var _host = host;

        // Negative check: self-target refused.
        string selfRef = ApplyStrategicOp(
            host,
            "strat-blue",
            "{\"op\":\"set_diplomacy\",\"target_team_id\":1,\"stance\":\"embargo\",\"embargo\":true}");
        Assert.StartsWith("set_diplomacy:refused:", selfRef, StringComparison.Ordinal);

        // Embargo Red from Blue.
        string ok = ApplyStrategicOp(
            host,
            "strat-blue",
            "{\"op\":\"set_diplomacy\",\"target_team_id\":0,\"stance\":\"embargo\",\"embargo\":true}");
        Assert.StartsWith("set_diplomacy:ok:0:embargo:embargo=true", ok, StringComparison.Ordinal);

        var row = host.World.Galaxy.Standings.Get(blue, red);
        Assert.True(row.Embargoed);
        Assert.True(row.Score <= RuntimeFactionStandings.StanceEmbargoScore);

        // Verify StrategicSchemeBrain refuses trade with embargoed actor.
        StrategicSchemeBrain brain = host.GetAiSchemeBrainForTeam(2);
        Assert.NotNull(brain);
        var pol = new StrategicSchemeBrain.StrategicPoliticalView();
        ActorKey redActor = host.World.GetSideActor(0);
        pol.Standings[redActor] = (row.Score, row.Trust, row.Embargoed, row.Relationship);
        brain.SetPoliticalView(pol);
        Assert.False(brain.IsTradeAllowedWith(redActor));

        // Verify fog-of-war state JSON exposes standings, diplomacy, held_evidence, open_bounties.
        Assert.True(TryGetStrategicSeat(host, "strat-blue", out var blueSeat));
        using JsonDocument doc = ReadStateJson(blueSeat);
        Assert.True(doc.RootElement.TryGetProperty("standings", out _));
        Assert.True(doc.RootElement.TryGetProperty("held_evidence", out _));
        Assert.True(doc.RootElement.TryGetProperty("open_bounties", out _));
        var embargoedArr = doc.RootElement.GetProperty("diplomacy").GetProperty("embargoed_team_ids");
        Assert.Contains(0, embargoedArr.EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public void PostBounty_Uses_Real_Njordr_PostObligation_Escrow()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamStrategicHost(includeNeutralStrategicSeat: false);
        using var _host = host;

        Assert.True(TryGetStrategicSeat(host, "strat-blue", out var blueSeat));
        string blueStation = FindOwnedStationId(blueSeat);

        // Negative check: escrow_reward <= 0 refused with zero bounty facts created.
        string badEscrow = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"post_bounty\",\"station_id\":\"{blueStation}\",\"target_team_id\":0,\"escrow_reward\":0,\"note\":\"freebie\"}}");
        Assert.StartsWith("post_bounty:refused:", badEscrow, StringComparison.Ordinal);
        Assert.Empty(host.GetOpenBounties());

        // Negative check: unowned station refused.
        Assert.True(TryGetStrategicSeat(host, "strat-red", out var redSeat));
        string redStation = FindOwnedStationId(redSeat);
        string badStation = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"post_bounty\",\"station_id\":\"{redStation}\",\"target_team_id\":0,\"escrow_reward\":200,\"note\":\"stolen\"}}");
        Assert.StartsWith("post_bounty:refused:", badStation, StringComparison.Ordinal);
        Assert.Empty(host.GetOpenBounties());

        // P0 #1 regression check: unfunded bounty (escrow exceeds Sol balance) must NOT promote or announce!
        string unfunded = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"post_bounty\",\"station_id\":\"{blueStation}\",\"target_team_id\":0,\"escrow_reward\":999999999,\"due_in_minutes\":15,\"note\":\"fake-rich\"}}");
        Assert.StartsWith("post_bounty:queued:", unfunded, StringComparison.Ordinal);
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        Assert.Empty(host.GetOpenBounties());
        Al.SubjectId blueSubjCheck = host.RunHost.LookupFaction(host.World.Cache, blue);
        Assert.DoesNotContain(host.RunHost.Observer.GetKnowledge(blueSubjCheck).Knowledge, k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("bounty:", StringComparison.Ordinal));

        // Positive: real Njordr PostObligationOrder escrow.
        string ok = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"post_bounty\",\"station_id\":\"{blueStation}\",\"target_team_id\":0,\"escrow_reward\":200,\"due_in_minutes\":15,\"note\":\"raider-hunt\"}}");
        Assert.StartsWith("post_bounty:queued:", ok, StringComparison.Ordinal);

        // Step 3 economy minutes so Njordr locks escrow, promotes the bounty, and Neutral-C AI reads it.
        host.World.Galaxy.Standings.SetDiplomacy(neutralC, red, 0, embargoed: false);
        host.AdvanceSimulationTick(RegionClock.Span * 3.0 + 0.1);

        ActorKey blueActor = host.World.GetSideActor(1);
        ActorKey redActor = host.World.GetSideActor(0);
        Assert.NotEmpty(host.World.GetOpenObligations(blueActor));

        using JsonDocument doc = ReadStateJson(blueSeat);
        JsonElement bounties = doc.RootElement.GetProperty("open_bounties");
        Assert.True(bounties.GetArrayLength() >= 1);
        Assert.Equal(0, bounties[0].GetProperty("target_team_id").GetInt32());
        Assert.Equal(200, bounties[0].GetProperty("escrow_reward").GetInt64());

        // Aetherlight holds the bounty:...:about:<red-guid> announcement.
        Al.SubjectId redSubj = host.RunHost.LookupFaction(host.World.Cache, red);
        Al.SubjectId blueSubj = host.RunHost.LookupFaction(host.World.Cache, blue);
        var snap = host.RunHost.Observer.GetKnowledge(blueSubj);
        Assert.Contains(snap.Knowledge, k =>
            host.RunHost.TryGetFactStanding(k.Fact, out _, out _, out string key) &&
            key != null &&
            key.StartsWith("bounty:", StringComparison.Ordinal) &&
            key.EndsWith($":about:{redSubj.Value:D}", StringComparison.Ordinal));

        // Neutral-C AI StrategicSchemeBrain adopts Red as PreferredHostileTarget.
        StrategicSchemeBrain neutralBrain = host.GetAiSchemeBrainForTeam(2);
        Assert.NotNull(neutralBrain);
        Assert.Equal(redActor, neutralBrain.PreferredHostileTarget);
    }

    [Fact]
    public void Emergent_FalseFlag_ProxyEmbargo_And_CounterIntel_Flip_In_MainGalaxy()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamStrategicHost(includeNeutralStrategicSeat: false);
        using var _ = host;

        var redShip = FindTeamShip(host, red);
        var blueShip = FindTeamShip(host, blue);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(blueShip);
        Assert.NotNull(neutralShip);

        ActorKey redActor = host.World.GetSideActor(0);
        ActorKey blueActor = host.World.GetSideActor(1);
        var standings = host.World.Galaxy.Standings;
        standings.SetDiplomacy(neutralC, blue, 0, embargoed: false);
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);

        // 1. Red spoofs Blue and attacks/kills Neutral-C ship.
        Assert.True(redShip.SetTransponder(TransponderMode.Spoof, blue));
        ForceSameZoneAndTrack(neutralShip, redShip, float3(40f, 0f, 0f));
        host.RecordWitnessedIncident(redShip, neutralShip, isKillOrStation: true);

        Assert.True(standings.Get(neutralC, blue).Score <= -25);
        Assert.Equal(FactionRelationship.Hostile, standings.Get(neutralC, blue).Relationship);

        // 2. Step economy minute: Neutral-C AI StrategicSchemeBrain blames Blue and refuses trade with Blue.
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        StrategicSchemeBrain neutralBrain = host.GetAiSchemeBrainForTeam(2);
        Assert.NotNull(neutralBrain);
        Assert.Equal(blueActor, neutralBrain.PreferredHostileTarget);
        Assert.False(neutralBrain.IsTradeAllowedWith(blueActor));

        // 3. Blue scout catches Red with forensic close-range scan -> Confidence.Certain factId.
        string proofFactId = TriggerRealForensicMismatch(host, blueShip, redShip, blue);

        // 4. Blue Valkyrja shares the verified mismatch proof privately with Neutral-C.
        string shared = ApplyStrategicOp(
            host,
            "strat-blue",
            $"{{\"op\":\"share_intel\",\"target_team_id\":2,\"fact_id\":\"{proofFactId}\"}}");
        Assert.StartsWith("share_intel:ok:verified:", shared, StringComparison.Ordinal);

        // Verify standing flip: Blue rehabilitated, Red slammed 1.5x + trust dropped!
        Assert.Equal(0, standings.Get(neutralC, blue).Score);
        Assert.True(standings.Get(neutralC, red).Score <= -60);
        Assert.True(standings.Get(neutralC, red).Trust < RuntimeFactionStandings.DefaultTrust);

        // 5. Next economy minute: Neutral-C's StrategicSchemeBrain flips PreferredHostileTarget to Red!
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        Assert.Equal(redActor, neutralBrain.PreferredHostileTarget);
        Assert.True(neutralBrain.IsTradeAllowedWith(blueActor));
        Assert.False(neutralBrain.IsTradeAllowedWith(redActor));

        // P1 #6 regression check: when Red goes Silent (no telemetry/perception), AI FocusFire MUST NOT target Red via raw s.Faction!
        neutralShip.Zone.ClearOrder(neutralShip);
        Assert.True(redShip.SetTransponder(TransponderMode.Silent));
        host.AdvanceSimulationTick(RegionClock.Span + 0.1);
        Assert.Null(neutralShip.Zone.OrderOf(neutralShip));
    }
}
