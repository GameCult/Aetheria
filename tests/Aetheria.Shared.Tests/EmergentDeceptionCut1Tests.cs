using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Hamr;
using UniRx;
using Xunit;
using static CultMath.math;
using Al = Aetheria.Aetherlight;
using float3 = CultMath.float3;

public sealed class EmergentDeceptionCut1Tests
{
    private static (AetheriaProfitsRisingHamrHost Host, Faction Red, Faction Blue, Faction NeutralC) CreateThreeTeamHost(
        int seed = 42,
        ProfitsRisingSeatSpec[] seats = null)
    {
        seats ??= new[]
        {
            new ProfitsRisingSeatSpec("tact-red", 0, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-blue", 1, ProfitsRisingSeatRole.Tactical, 0),
            new ProfitsRisingSeatSpec("tact-c", 2, ProfitsRisingSeatRole.Tactical, 0),
        };
        var options = new ProfitsRisingHostOptions(seed: seed, seatSpecs: seats, teamCount: 3);
        var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        return (host, host.World.GetSideFaction(0), host.World.GetSideFaction(1), host.World.GetSideFaction(2));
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

    private static void ForceSameZoneAndTrack(AetheriaProfitsRisingHamrHost host, Ship observer, Ship target, float3 offset)
    {
        var zone = observer.Zone;
        Assert.NotNull(zone);
        var savedMode = target.TransponderMode;
        var savedClaim = target.ClaimedFaction;
        if (!ReferenceEquals(target.Zone, zone))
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

    [Fact]
    public void Transponder_Spoof_Fools_Telemetry_And_SupplyChainIntel_Without_Leaking_True_Faction()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        var redShip = FindTeamShip(host, red);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(neutralShip);

        // Make NeutralC hate Blue (via RuntimeFactionStandings only) so spoof triggers hostility via belief.
        host.World.Galaxy.Standings.SetDiplomacy(neutralC, blue, -80, embargoed: false);
        host.World.Galaxy.Standings.SetDiplomacy(neutralC, red, 0, embargoed: false);

        Assert.True(redShip.SetTransponder(TransponderMode.Spoof, blue));
        ForceSameZoneAndTrack(host, neutralShip, redShip, float3(50f, 0f, 0f));

        Assert.True(neutralShip.TryGetTelemetry(redShip, out var believed));
        Assert.Same(blue, believed);
        Assert.True(neutralShip.IsHostileTo(redShip));

        // Negative check: SupplyChainIntel.CaptureShip reports claimed faction (Blue), NOT true faction (Red).
        neutralShip.RecordInspection(redShip, forensicVerified: false);
        var intel = neutralShip.SupplyChainIntel?.GetShipIntel(redShip);
        Assert.True(intel.HasValue);
        var blueKey = host.World.Cache.RefOf(blue).Key.Value;
        var redKey = host.World.Cache.RefOf(red).Key.Value;
        Assert.Equal(blueKey, intel.Value.Faction.Key.Value);
        Assert.NotEqual(redKey, intel.Value.Faction.Key.Value);

        // Positive physical tell: hull & gear entries (including Maker/LotTag when crafted) remain unspoofed.
        Assert.True(intel.Value.Hull.IsSet());
        var craftedGear = redShip.Equipment
            .Where(e => e != redShip.EquippedHull && e?.EquippableItem is CraftedItemInstance c && c.Lot > 0)
            .Select(e => (CraftedItemInstance)e.EquippableItem)
            .FirstOrDefault();
        if (craftedGear != null)
        {
            var expectedLot = SupplyChainIntel.FormatLotTag(craftedGear.Lot);
            var (expectedMaker, _) = host.World.Items.Brand(craftedGear);
            var observedGear = intel.Value.Gear.FirstOrDefault(g => g.LotTag == expectedLot);
            Assert.Equal(expectedLot, observedGear.LotTag);
            if (expectedMaker != null)
                Assert.Equal(host.World.Cache.RefOf(expectedMaker).Key.Value, observedGear.Maker.Key.Value);
        }
    }

    [Fact]
    public void Transponder_Silent_Omits_Telemetry_And_Causes_No_Faction_Blame()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        var redShip = FindTeamShip(host, red);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(neutralShip);

        Assert.True(redShip.SetTransponder(TransponderMode.Silent));
        ForceSameZoneAndTrack(host, neutralShip, redShip, float3(40f, 0f, 0f));

        Assert.False(neutralShip.TryGetTelemetry(redShip, out Faction _));

        var redBefore = host.World.Galaxy.Standings.Get(neutralC, red);
        var blueBefore = host.World.Galaxy.Standings.Get(neutralC, blue);

        host.RecordWitnessedIncident(redShip, neutralShip, isKillOrStation: true);

        var redAfter = host.World.Galaxy.Standings.Get(neutralC, red);
        var blueAfter = host.World.Galaxy.Standings.Get(neutralC, blue);
        Assert.Equal(redBefore.Score, redAfter.Score);
        Assert.Equal(blueBefore.Score, blueAfter.Score);

        var neutralSubj = host.RunHost.LookupFaction(host.World.Cache, neutralC);
        var snap = host.RunHost.Observer.GetKnowledge(neutralSubj);
        Assert.DoesNotContain(snap.Knowledge, k =>
            k.ImportKey.HasValue && k.ImportKey.Value.RecordKey.StartsWith("scandal:", StringComparison.Ordinal));
    }

    private sealed class ForensicScannerFixture : ContactRevealFixture
    {
        public void RunDistantVsCloseForensicCheck()
        {
            var red = new Faction { Name = "RedSyndicate" };
            var blue = new Faction { Name = "BlueGuard" };
            _openCache.Upsert(red);
            _openCache.Upsert(blue);
            var redRef = _items.ItemData.RefOf(red);
            var blueRef = _items.ItemData.RefOf(blue);

            // Catalog "Scanner" has Range 200, ScanTime 2s, default ForensicRangeFraction 0.45 (90m).
            var (scout, target) = ScanOn(scanner: "Scanner", distance: 150f, info: 0.5f);
            scout.Faction = blue;
            target.Faction = red;
            Assert.True(target.SetTransponder(TransponderMode.Spoof, blue));

            var mismatchEvents = new List<TransponderMismatchEvent>();
            using var sub = _zone.TransponderMismatchDetected.Subscribe(mismatchEvents.Add);

            bool sawScanPaint = false;
            for (int i = 0; i < 16; i++)
            {
                Hold(scout, 1, target);
                if (target.IncomingPaints.Any(p => p.Mode == PaintMode.Scan))
                    sawScanPaint = true;
            }

            Assert.True(sawScanPaint, "Expected target to receive PaintMode.Scan warning during distant hold.");
            Assert.Empty(mismatchEvents);

            var distantIntel = scout.SupplyChainIntel?.GetShipIntel(target);
            Assert.True(distantIntel.HasValue);
            Assert.Equal(blueRef.Key.Value, distantIntel.Value.Faction.Key.Value);
            Assert.NotEqual(redRef.Key.Value, distantIntel.Value.Faction.Key.Value);

            // Second consecutive distant hold (still > 0.45x range) triggers sustainedSecondHold forensic detection!
            Hold(scout, 16, target);
            Assert.Single(mismatchEvents);
            var sustainedEv = mismatchEvents[0];
            Assert.Same(scout, sustainedEv.Observer);
            Assert.Same(target, sustainedEv.Subject);
            Assert.Same(blue, sustainedEv.ClaimedFaction);
            Assert.Same(red, sustainedEv.TrueFaction);
        }

        public void RunFirstHoldCloseRangeForensicCheck()
        {
            var red = new Faction { Name = "RedClose" };
            var blue = new Faction { Name = "BlueClose" };
            _openCache.Upsert(red);
            _openCache.Upsert(blue);

            // Close single hold (50m <= 200m * 0.45 = 90m) proves mismatch on the very first hold!
            var (scout, target) = ScanOn(scanner: "Scanner", distance: 50f, info: 0.5f);
            scout.Faction = blue;
            target.Faction = red;
            Assert.True(target.SetTransponder(TransponderMode.Spoof, blue));

            var mismatchEvents = new List<TransponderMismatchEvent>();
            using var sub = _zone.TransponderMismatchDetected.Subscribe(mismatchEvents.Add);

            Hold(scout, 16, target);

            Assert.Single(mismatchEvents);
            Assert.Same(blue, mismatchEvents[0].ClaimedFaction);
            Assert.Same(red, mismatchEvents[0].TrueFaction);
        }
    }

    [Fact]
    public void Scanner_Distant_Vs_Close_Forensic_Mismatch_And_Paint_Warning()
    {
        using var sustainedFixture = new ForensicScannerFixture();
        sustainedFixture.RunDistantVsCloseForensicCheck();

        using var closeFixture = new ForensicScannerFixture();
        closeFixture.RunFirstHoldCloseRangeForensicCheck();
    }

    [Fact]
    public void Spoof_Own_Faction_Is_Refused_Everywhere()
    {
        var (host, red, _, _) = CreateThreeTeamHost();
        using var _ = host;

        var redShip = FindTeamShip(host, red);
        Assert.NotNull(redShip);
        Assert.False(redShip.SetTransponder(TransponderMode.Spoof, red));
        Assert.Equal(TransponderMode.Normal, redShip.TransponderMode);
        Assert.Null(redShip.ClaimedFaction);

        Assert.True(host.TryGetTacticalSeat("tact-red", out var redSeat));
        var redKey = host.World.Cache.RefOf(red).Key.Value;
        redSeat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_transponder\",\"mode\":\"spoof\",\"faction_key\":\"{redKey}\"}}"
        });
        Assert.Equal(TransponderMode.Normal, redShip.TransponderMode);
        Assert.Null(redShip.ClaimedFaction);
    }

    [Fact]
    public void Clamped_Score_Rehabilitation_Restores_Exact_PreIncident_Score()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        var standings = host.World.Galaxy.Standings;
        standings.SetDiplomacy(neutralC, blue, -90, embargoed: false);
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);

        standings.RecordIncident("inc-clamped", neutralC, neutralC, blue, isKillOrStation: true);
        Assert.Equal(-100, standings.Get(neutralC, blue).Score);

        Assert.True(standings.ApplyVerifiedMismatch("inc-clamped", neutralC, blue, red));
        // Must restore exactly -90 (the 10 points actually deducted), NOT -55!
        Assert.Equal(-90, standings.Get(neutralC, blue).Score);
        // 1.5x of the 10-point applied delta = -15.
        Assert.Equal(-15, standings.Get(neutralC, red).Score);
    }

    [Fact]
    public void Lone_Victim_Real_Death_Event_Attributes_Kill_Blame_Before_Deactivate()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        var redShip = FindTeamShip(host, red);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(neutralShip);

        Assert.True(redShip.SetTransponder(TransponderMode.Spoof, blue));
        ForceSameZoneAndTrack(host, neutralShip, redShip, float3(40f, 0f, 0f));

        // Remove any other ships in the zone so neutralShip is the lone victim.
        var zone = neutralShip.Zone;
        foreach (var e in zone.Entities.ToList())
        {
            if (e is Ship s && !ReferenceEquals(s, neutralShip) && !ReferenceEquals(s, redShip))
                zone.Remove(s);
        }

        int blueBefore = host.World.Galaxy.Standings.Get(neutralC, blue).Score;
        int redBefore = host.World.Galaxy.Standings.Get(neutralC, red).Score;

        host.SetLastAttackerForTest(neutralShip, redShip);
        neutralShip.Hull.Durability = 0f;
        neutralShip.HullDamage.OnNext(1f);

        int blueAfter = host.World.Galaxy.Standings.Get(neutralC, blue).Score;
        int redAfter = host.World.Galaxy.Standings.Get(neutralC, red).Score;
        Assert.Equal(blueBefore + RuntimeFactionStandings.KillOrStationVictimDelta, blueAfter);
        Assert.Equal(redBefore, redAfter);
    }

    [Fact]
    public void Cross_Spoof_And_Silent_Mismatch_Do_Not_Leak_Or_Lock_Out_Unrelated_Incidents()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        var standings = host.World.Galaxy.Standings;
        standings.SetDiplomacy(neutralC, blue, 0, embargoed: false);
        standings.SetDiplomacy(neutralC, red, 0, embargoed: false);

        standings.RecordIncident("inc-blue-spoof", neutralC, neutralC, blue, isKillOrStation: true);
        int blueAfterIncident = standings.Get(neutralC, blue).Score;

        // Silent (null claim) mismatch MUST NOT reconcile or lock out the Blue spoof penalty.
        Assert.False(standings.ApplyVerifiedMismatch("inc-blue-spoof", neutralC, null, red));
        Assert.Equal(blueAfterIncident, standings.Get(neutralC, blue).Score);
        Assert.Equal(0, standings.Get(neutralC, red).Score);

        // Correct Blue claim still reconciles afterward.
        Assert.True(standings.ApplyVerifiedMismatch("inc-blue-spoof", neutralC, blue, red));
        Assert.Equal(0, standings.Get(neutralC, blue).Score);
        Assert.True(standings.Get(neutralC, red).Score < 0);
    }

    [Fact]
    public void RuntimeFactionStandings_Does_Not_Mutate_Catalog_Relations()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        Dictionary<string, FactionRelationship> SnapshotRelations(Faction f) =>
            f.Relations == null
                ? new Dictionary<string, FactionRelationship>(StringComparer.Ordinal)
                : f.Relations.ToDictionary(kv => kv.Key.Key.Value, kv => kv.Value, StringComparer.Ordinal);

        var redBefore = SnapshotRelations(red);
        var blueBefore = SnapshotRelations(blue);
        var cBefore = SnapshotRelations(neutralC);

        var standings = host.World.Galaxy.Standings;
        Assert.NotNull(standings);

        standings.RecordIncident("inc-catalog-check", neutralC, neutralC, blue, isKillOrStation: true);
        standings.ApplyVerifiedMismatch("inc-catalog-check", neutralC, blue, red);
        standings.SetDiplomacy(neutralC, red, -95, embargoed: true);

        Assert.Equal(redBefore, SnapshotRelations(red));
        Assert.Equal(blueBefore, SnapshotRelations(blue));
        Assert.Equal(cBefore, SnapshotRelations(neutralC));
    }

    [Fact]
    public void ProfitsRisingHamrHost_FalseFlag_Blames_Blue_In_Aetherlight_Then_Rehabilitates_On_Verified_Proof()
    {
        var (host, red, blue, neutralC) = CreateThreeTeamHost();
        using var _ = host;

        Assert.NotNull(host.RunHost);
        Assert.NotNull(host.Bridge);

        var redShip = FindTeamShip(host, red);
        var blueShip = FindTeamShip(host, blue);
        var neutralShip = FindTeamShip(host, neutralC);
        Assert.NotNull(redShip);
        Assert.NotNull(blueShip);
        Assert.NotNull(neutralShip);

        Assert.True(host.TryGetTacticalSeat("tact-red", out var redSeat));
        var blueKey = host.World.Cache.RefOf(blue).Key.Value;

        redSeat.ApplyDevOp(new HamrDevOp
        {
            CustomOp = $"{{\"op\":\"set_transponder\",\"mode\":\"spoof\",\"faction_key\":\"{blueKey}\"}}"
        });
        Assert.Equal(TransponderMode.Spoof, redShip.TransponderMode);
        Assert.Same(blue, redShip.ClaimedFaction);

        ForceSameZoneAndTrack(host, neutralShip, redShip, float3(50f, 0f, 0f));
        ForceSameZoneAndTrack(host, blueShip, redShip, float3(30f, 0f, 0f));

        var neutralToBlueBefore = host.World.Galaxy.Standings.Get(neutralC, blue).Score;
        var neutralToRedBefore = host.World.Galaxy.Standings.Get(neutralC, red).Score;
        var neutralTrustRedBefore = host.World.Galaxy.Standings.Get(neutralC, red).Trust;

        // Red strikes Neutral-C while spoofing Blue.
        host.RecordWitnessedIncident(redShip, neutralShip, isKillOrStation: true);

        var neutralToBlueAfterStrike = host.World.Galaxy.Standings.Get(neutralC, blue).Score;
        var neutralToRedAfterStrike = host.World.Galaxy.Standings.Get(neutralC, red).Score;
        Assert.True(neutralToBlueAfterStrike < neutralToBlueBefore,
            $"Expected Neutral-C standing toward Blue to drop ({neutralToBlueBefore} -> {neutralToBlueAfterStrike}).");
        Assert.Equal(neutralToRedBefore, neutralToRedAfterStrike);

        var neutralSubj = host.RunHost.LookupFaction(host.World.Cache, neutralC);
        var blueSubj = host.RunHost.LookupFaction(host.World.Cache, blue);
        var redSubj = host.RunHost.LookupFaction(host.World.Cache, red);

        var neutralSnap = host.RunHost.Observer.GetKnowledge(neutralSubj);
        string blueScandalNeedle = $":about:{blueSubj.Value:D}";
        Assert.Contains(neutralSnap.Knowledge, k =>
            k.ImportKey.HasValue &&
            k.ImportKey.Value.RecordKey.StartsWith("scandal:", StringComparison.Ordinal) &&
            k.ImportKey.Value.RecordKey.EndsWith(blueScandalNeedle, StringComparison.Ordinal) &&
            k.Confidence == Al.Confidence.Believed);

        // Blue close-scans Red ship -> forensic mismatch caught -> Aetherlight Certain scandal about Red.
        blueShip.RecordInspection(redShip, forensicVerified: true);

        var blueSnap = host.RunHost.Observer.GetKnowledge(blueSubj);
        string redMismatchNeedle = $":about:{redSubj.Value:D}";
        Assert.Contains(blueSnap.Knowledge, k =>
            k.ImportKey.HasValue &&
            k.ImportKey.Value.RecordKey.StartsWith("scandal:mismatch-", StringComparison.Ordinal) &&
            k.ImportKey.Value.RecordKey.EndsWith(redMismatchNeedle, StringComparison.Ordinal) &&
            k.Confidence == Al.Confidence.Certain);

        // Proof reaches Neutral-C (Cut 2 replaces direct call with Strategic share_intel).
        var incidentIds = host.GetIncidentIdsForAttacker(redShip);
        Assert.NotEmpty(incidentIds);
        string incidentId = incidentIds[0];

        Assert.True(host.ApplyVerifiedMismatchToFaction(incidentId, neutralC, blue, red));
        var neutralToBlueAfterProof = host.World.Galaxy.Standings.Get(neutralC, blue).Score;
        var neutralToRedAfterProof = host.World.Galaxy.Standings.Get(neutralC, red).Score;
        var neutralTrustRedAfterProof = host.World.Galaxy.Standings.Get(neutralC, red).Trust;

        Assert.Equal(neutralToBlueBefore, neutralToBlueAfterProof);
        Assert.True(neutralToRedAfterProof < neutralToRedBefore - Math.Abs(neutralToBlueAfterStrike - neutralToBlueBefore),
            $"Expected 1.5x penalty on Red ({neutralToRedBefore} -> {neutralToRedAfterProof}).");
        Assert.True(neutralTrustRedAfterProof < neutralTrustRedBefore);

        // Idempotency: applying the same proof a second time returns false and does not double-penalize Red.
        Assert.False(host.ApplyVerifiedMismatchToFaction(incidentId, neutralC, blue, red));
        Assert.Equal(neutralToRedAfterProof, host.World.Galaxy.Standings.Get(neutralC, red).Score);
    }
}
