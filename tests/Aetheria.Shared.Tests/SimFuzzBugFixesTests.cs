using System;
using System.Collections.Generic;
using System.Linq;
using GameCult.Njordr;
using Xunit;

public sealed class SimFuzzBugFixesTests
{
    private sealed class ScriptedBrain : IStrategicBrain
    {
        private readonly string _kind;
        private readonly Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> _fn;

        public ScriptedBrain(string kind, Func<StrategicFactsView, IReadOnlyList<StrategicOrderDraft>> fn)
        {
            _kind = kind;
            _fn = fn;
        }

        public string BrainKind => _kind;

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => _fn(facts);
    }

    private static StrategicOrderDraft MakeDraft(
        StrategicFactsView facts,
        uint index,
        StrategicOrderPayload payload,
        string tag)
    {
        var oid = new OrderId(facts.Office, $"{tag}-t{facts.Tick}", index);
        var ck = new CommitmentKey(facts.Actor, $"c-{tag}-t{facts.Tick}", index);
        return new StrategicOrderDraft(oid, ck, payload);
    }

    private static Dictionary<OfficeKey, IStrategicBrain> BuildOfficeBrainMap(
        AetheriaNjordrWorld world,
        LocalAuthorityGate gate,
        Func<int, IStrategicBrain> brainForSide)
    {
        var map = new Dictionary<OfficeKey, IStrategicBrain>();
        foreach (CellKey cell in world.AllCells)
        {
            for (int s = 0; s < world.SideCount; s++)
            {
                ActorKey actor = world.GetSideActor(s);
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
                if (gate.TryGetOffice(office, out _))
                {
                    map[office] = brainForSide(s);
                }
            }
        }
        return map;
    }

    private static void SetStationStalled(OrbitalEntity station, bool stalled)
    {
        var setter = typeof(Facility).GetProperty(nameof(Facility.Stall))?.GetSetMethod(nonPublic: true)
            ?? throw new InvalidOperationException("Facility.Stall setter not found.");
        int updated = 0;
        foreach (EquippedItem unit in station.Equipment)
        {
            foreach (Behavior behavior in unit.Behaviors)
            {
                if (behavior is Facility facility)
                {
                    setter.Invoke(facility, new object[] { stalled ? Stall.Inputs : Stall.None });
                    updated++;
                }
                else if (behavior is Habitation habitation && !stalled)
                {
                    if (habitation.BasicShortfall is System.Collections.IList list)
                    {
                        list.Clear();
                    }
                    else
                    {
                        var field = typeof(Habitation).GetField("<BasicShortfall>k__BackingField",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                        if (field != null && field.FieldType.IsArray)
                        {
                            field.SetValue(habitation, Array.CreateInstance(field.FieldType.GetElementType()!, 0));
                        }
                    }
                }
            }
        }

        if (updated == 0)
        {
            throw new InvalidOperationException("Expected station to contain at least one Facility behavior.");
        }
    }

    private static void InvokeAccumulateWelfareRatios(AetheriaNjordrWorld world)
    {
        var method = typeof(AetheriaNjordrWorld).GetMethod(
            "AccumulateWelfareRatios",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("AccumulateWelfareRatios method not found.");
        method.Invoke(world, null);
    }

    private static double GetWelfareSum(AetheriaNjordrWorld world, int sideId)
    {
        return world.GetSideMetrics(sideId)["welfare_ratio"] * world.TickCount;
    }

    private static bool HasFacilityBehavior(OrbitalEntity station)
    {
        foreach (EquippedItem unit in station.Equipment)
        {
            foreach (Behavior behavior in unit.Behaviors)
            {
                if (behavior is Facility)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int CountContestedControlledBy(AetheriaNjordrWorld world, int sideId)
    {
        ActorKey actor = world.GetSideActor(sideId);
        int count = 0;
        foreach (CellKey cell in world.ContestedCells)
        {
            int total = 0;
            int owned = 0;
            foreach (PlaceKey place in world.GetAllPlaces())
            {
                if (world.GetPlaceCell(place) != cell) continue;
                total++;
                if (world.GetStationOwner(place) == actor) owned++;
            }
            if (total > 0 && owned * 2 > total) count++;
        }
        return count;
    }

    private static ProfitsRisingSeatSpec[] BuildExhibitionSeats() => new[]
    {
        new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
        new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0),
    };

    [Fact]
    public void Bug15_NearStalledGift_WithinGraceWindow_DoesNotDepressWelfareRatio()
    {
        var seats = new[]
        {
            new ProfitsRisingSeatSpec("strat-0", 0, ProfitsRisingSeatRole.Strategic, 0),
            new ProfitsRisingSeatSpec("strat-1", 1, ProfitsRisingSeatRole.Strategic, 0),
        };
        var options = new ProfitsRisingHostOptions(
            seed: 77,
            seatSpecs: seats,
            teamCount: 3,
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);

        PlaceKey giftPlace = default;
        bool found = false;
        foreach (PlaceKey p in world.GetAllPlaces())
        {
            if (world.GetStationOwner(p) != side1) continue;
            if (!HasFacilityBehavior(world.GetStationEntity(p))) continue;
            giftPlace = p;
            found = true;
            break;
        }
        Assert.True(found, "Expected side 1 to own at least one station with a Facility behavior.");

        OrbitalEntity giftStation = world.GetStationEntity(giftPlace);
        SetStationStalled(giftStation, stalled: false);
        CellKey giftCell = world.GetPlaceCell(giftPlace);

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, 77UL);
        var side1Brain = new ScriptedBrain("bug15-s1", f =>
            f.Tick == 1 && f.Cell == giftCell
                ? new[] { MakeDraft(f, 0, new TransferOwnershipOrder(giftPlace, side0, null), "near-stall-gift") }
                : Array.Empty<StrategicOrderDraft>());
        var brainMap = BuildOfficeBrainMap(world, gate, s => s == 1 ? side1Brain : PassiveBaselineBrain.Instance);

        // Tick 1: admit transfer of unstalled station. Tick 2: execute transfer.
        driver.Step(brainMap);
        driver.Step(brainMap);
        Assert.Equal(side0, world.GetStationOwner(giftPlace));

        // Verify BUG-15 immunity is active immediately after an UNSTALLED transfer (grace window).
        var immuneField = typeof(AetheriaNjordrWorld).GetField(
            "_stalledGiftImmune",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_stalledGiftImmune field not found.");
        var immuneDict = (System.Collections.IDictionary)immuneField.GetValue(world)!;
        Assert.True(immuneDict.Contains(giftPlace),
            "Expected unstalled incoming transfer to be granted grace-window immunity.");

        // Inside grace window, an unstalled pass must NOT clear immunity early.
        SetStationStalled(giftStation, stalled: false);
        InvokeAccumulateWelfareRatios(world);
        Assert.True(immuneDict.Contains(giftPlace),
            "Expected immunity to remain active throughout StalledGiftGraceTicks.");

        // Inside grace window, a near-stalled tick keeps immunity active.
        SetStationStalled(giftStation, stalled: true);
        InvokeAccumulateWelfareRatios(world);
        Assert.True(immuneDict.Contains(giftPlace),
            "Expected near-stalled gift to remain immune during grace window.");

        // Advance past StalledGiftGraceTicks with giftStation unstalled so immunity expires cleanly.
        SetStationStalled(giftStation, stalled: false);
        for (int i = 0; i <= AetheriaNjordrWorld.StalledGiftGraceTicks + 1; i++)
        {
            driver.Step(brainMap);
        }
        SetStationStalled(giftStation, stalled: false);
        InvokeAccumulateWelfareRatios(world); // clean unstalled pass past grace window clears immunity.
        Assert.False(immuneDict.Contains(giftPlace),
            "Expected immunity to expire cleanly after an unstalled tick past StalledGiftGraceTicks.");

        // After expiry, stalling giftStation MUST depress side 0's welfare_ratio delta.
        double beforeExpiryHealthy = GetWelfareSum(world, 0);
        InvokeAccumulateWelfareRatios(world);
        double expiryHealthyDelta = GetWelfareSum(world, 0) - beforeExpiryHealthy;

        SetStationStalled(giftStation, stalled: true);
        double beforeExpiryStalled = GetWelfareSum(world, 0);
        InvokeAccumulateWelfareRatios(world);
        double expiryStalledDelta = GetWelfareSum(world, 0) - beforeExpiryStalled;

        Assert.True(
            expiryStalledDelta < expiryHealthyDelta - 1e-9,
            $"Expected expired gift immunity to allow welfare_ratio drop after healthy grace window (healthy={expiryHealthyDelta}, stalled={expiryStalledDelta}).");
    }

    [Fact]
    public void Bug16_StalledGift_ToGenesisDominantSide_DoesNotUnlockDomination()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);

        // Find a rival-owned station with a Facility behavior.
        PlaceKey giftPlace = default;
        int donorSide = -1;
        for (int s = 1; s < world.SideCount && donorSide < 0; s++)
        {
            ActorKey actor = world.GetSideActor(s);
            foreach (PlaceKey p in world.GetAllPlaces())
            {
                if (world.GetStationOwner(p) != actor) continue;
                if (!HasFacilityBehavior(world.GetStationEntity(p))) continue;
                giftPlace = p;
                donorSide = s;
                break;
            }
        }
        Assert.True(donorSide >= 1, "Expected a rival side to own a station with a Facility behavior.");

        SetStationStalled(world.GetStationEntity(giftPlace), stalled: true);
        CellKey giftCell = world.GetPlaceCell(giftPlace);

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, 42UL);
        var donorBrain = new ScriptedBrain("bug16-stalled-donor", f =>
            f.Tick == 1 && f.Cell == giftCell
                ? new[] { MakeDraft(f, 0, new TransferOwnershipOrder(giftPlace, side0, null), "stalled-gift") }
                : Array.Empty<StrategicOrderDraft>());
        var brainMap = BuildOfficeBrainMap(world, gate, s => s == donorSide ? donorBrain : PassiveBaselineBrain.Instance);

        driver.Step(brainMap); // tick 1: admit
        driver.Step(brainMap); // tick 2: execute stalled gift to genesis-dominant side 0
        Assert.Equal(side0, world.GetStationOwner(giftPlace));
        Assert.False(world.CheckDomination(out int? winner, out byte reason),
            $"Stalled gift unlocked domination (winner={winner}, reason={reason}).");
    }

    [Fact]
    public void Bug16_TrivialNonExpandingGift_ToGenesisDominantSide_DoesNotUnlockDomination()
    {
        var options = new ProfitsRisingHostOptions(
            seed: 42,
            seatSpecs: BuildExhibitionSeats(),
            teamCount: 6,
            scenarioId: "main-galaxy",
            aiStrategicKind: "scheme");
        using var host = new AetheriaProfitsRisingHamrHost(TestCatalog.FindRepoRoot(), options);
        AetheriaNjordrWorld world = host.World;
        ActorKey side0 = world.GetSideActor(0);
        ActorKey side1 = world.GetSideActor(1);

        int genesisContested = CountContestedControlledBy(world, 0);

        // Pick a station owned by side 0 and round-trip it (0 -> 1 -> 0) so side 0 receives
        // an unstalled incoming transfer that does NOT increase contested zones beyond genesis.
        PlaceKey giftPlace = default;
        bool found = false;
        foreach (PlaceKey p in world.GetAllPlaces())
        {
            if (world.GetStationOwner(p) != side0) continue;
            giftPlace = p;
            found = true;
            break;
        }
        Assert.True(found, "Expected side 0 to own at least one station.");

        if (HasFacilityBehavior(world.GetStationEntity(giftPlace)))
        {
            SetStationStalled(world.GetStationEntity(giftPlace), stalled: false);
        }
        CellKey giftCell = world.GetPlaceCell(giftPlace);

        LocalAuthorityGate gate = world.CreateInitialGate();
        var driver = new NjordrTickDriver(world, gate, 42UL);
        OfficeKey side1Office = AetheriaNjordrWorld.OfficeKeyFor(side1, giftCell);
        OfficeKey side0Office = AetheriaNjordrWorld.OfficeKeyFor(side0, giftCell);
        OfficeKey? side1Recv = gate.TryGetOffice(side1Office, out _) ? side1Office : null;
        OfficeKey? side0Recv = gate.TryGetOffice(side0Office, out _) ? side0Office : null;

        var side0Brain = new ScriptedBrain("bug16-roundtrip-s0", f =>
            f.Tick == 1 && f.Cell == giftCell
                ? new[] { MakeDraft(f, 0, new TransferOwnershipOrder(giftPlace, side1, side1Recv), "give-to-s1") }
                : Array.Empty<StrategicOrderDraft>());
        bool side1SubmittedReturn = false;
        var side1Brain = new ScriptedBrain("bug16-roundtrip-s1", f =>
        {
            if (f.Tick >= 3 && f.Cell == giftCell && world.GetStationOwner(giftPlace) == side1)
            {
                side1SubmittedReturn = true;
                return new[] { MakeDraft(f, 0, new TransferOwnershipOrder(giftPlace, side0, side0Recv), "give-back-s0") };
            }
            return Array.Empty<StrategicOrderDraft>();
        });
        var brainMap = BuildOfficeBrainMap(world, gate, s =>
            s == 0 ? side0Brain : (s == 1 ? side1Brain : PassiveBaselineBrain.Instance));

        driver.Step(brainMap); // tick 1: side 0 admits gift to side 1
        driver.Step(brainMap); // tick 2: side 1 owns giftPlace
        Assert.Equal(side1, world.GetStationOwner(giftPlace));

        // Step until gate grants side 1's office in giftCell, admits return gift, and executes it.
        for (int step = 0; step < 6 && world.GetStationOwner(giftPlace) != side0; step++)
        {
            var refreshedMap = BuildOfficeBrainMap(world, gate, s =>
                s == 0 ? side0Brain : (s == 1 ? side1Brain : PassiveBaselineBrain.Instance));
            driver.Step(refreshedMap);
        }

        Assert.True(side1SubmittedReturn, "Expected side 1 to submit return TransferOwnershipOrder for round-trip gift.");
        Assert.Equal(side0, world.GetStationOwner(giftPlace));
        Assert.Equal(genesisContested, CountContestedControlledBy(world, 0));
        Assert.False(world.CheckDomination(out int? winner, out byte reason),
            $"Round-trip non-expanding gift unlocked genesis domination (winner={winner}, reason={reason}).");
    }
}
