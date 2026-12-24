using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using GameCult.Njordr;
using GameCult.Valhalla;
using Xunit;
using Al = Aetheria.Aetherlight;
using Als = Aetheria.Aetherlight.Sifter;
using Nj = GameCult.Njordr;

public sealed class FullStackWorldSoakTests
{
    static FullStackWorldSoakTests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private static string RepoRoot => TestCatalog.FindRepoRoot();

    [Fact]
    public void UnifiedDemoTerminus_RunSaveJournalReplayParity_AtTick24()
    {
        var options = new NarrativeSoakOptions(
            seeds: new[] { 1 },
            ticks: 48,
            format: "json",
            reloadAt: 24);

        NarrativeSoakReport report = NarrativeCiCommand.RunSoakSuite(options, RepoRoot);

        Assert.True(report.Passed, string.Join("; ", report.FailureReasons));
        Assert.True(report.JournalReplayParityOk);
        Assert.True(report.ConservationOk);
        Assert.Equal(0, report.NjordrRejections);
        Assert.Equal(0, report.NanCount);
        Assert.Equal(0, report.EpistemicViolations);
        Assert.Equal(0, report.RebuildDriftCount);
        Assert.Equal(0L, report.EvictedPartials);
        Assert.Equal(0L, report.EvictedThreads);
        Assert.Equal(0, report.FallbackTokenLeaks);
        Assert.Equal(0, report.BystanderLeaks);
        Assert.Equal(0, report.PeacefulScanLeverageCount);
        Assert.True(report.WovenBeats > 0);
        Assert.True(report.MaxPerSourcePressure <= AetherlightTickBridge.MaxStrategicSqueezePressure);

        Assert.Equal(5, report.PatternCounts.Count);
        Assert.All(report.PatternCounts.Values, count => Assert.True(count > 0u));

        Assert.Equal("sim-driven", report.PatternSources[StarterPatternIds.PredatorySqueezeEscalation.Value]);
        Assert.Equal("sim-driven", report.PatternSources[StarterPatternIds.FavorCalledOrEvaporating.Value]);
        Assert.Equal("sim-driven", report.PatternSources[StarterPatternIds.DiscretionOrCapabilityStreak.Value]);
        Assert.Equal("explicit-pilot-action", report.PatternSources[StarterPatternIds.DangerousKnowledgeLeverage.Value]);
        Assert.Equal("explicit-pilot-action", report.PatternSources[StarterPatternIds.BlownCoverCareerRuin.Value]);
    }

    [Fact]
    public void UnifiedDemoTerminus_60TickRun_DeterminismAndMetrics()
    {
        var options = new NarrativeSoakOptions(
            seeds: new[] { 1 },
            ticks: 60,
            format: "json",
            reloadAt: 24);

        NarrativeSoakReport reportA = NarrativeCiCommand.RunSoakSuite(options, RepoRoot);
        NarrativeSoakReport reportB = NarrativeCiCommand.RunSoakSuite(options, RepoRoot);

        Assert.True(reportA.Passed, string.Join("; ", reportA.FailureReasons));
        Assert.Equal(reportA.DeterminismDigest, reportB.DeterminismDigest);
        Assert.StartsWith("sha256:", reportA.DeterminismDigest, StringComparison.Ordinal);
        Assert.Equal(7 + 64, reportA.DeterminismDigest.Length);
        Assert.All(reportA.PatternCounts.Values, count => Assert.True(count > 0u));
    }

    [Fact]
    public void Cli_NarrativeSoak_JsonAndDeterminism()
    {
        var outA = new StringWriter();
        var errA = new StringWriter();
        int exitA = NarrativeCiCommand.Run(
            new[] { "soak", "--seeds", "1", "--ticks", "48", "--reload-at", "24", "--format", "json" },
            outA,
            errA,
            RepoRoot,
            registerResolver: false);

        var outB = new StringWriter();
        var errB = new StringWriter();
        int exitB = NarrativeCiCommand.Run(
            new[] { "soak", "--seeds", "1", "--ticks", "48", "--reload-at", "24", "--format", "json" },
            outB,
            errB,
            RepoRoot,
            registerResolver: false);

        Assert.Equal(0, exitA);
        Assert.Equal(0, exitB);
        Assert.Equal(string.Empty, errA.ToString());
        Assert.Equal(string.Empty, errB.ToString());
        Assert.Equal(Encoding.UTF8.GetBytes(outA.ToString()), Encoding.UTF8.GetBytes(outB.ToString()));

        using JsonDocument doc = JsonDocument.Parse(outA.ToString());
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("journal_replay_parity_ok").GetBoolean());
    }

    [Fact]
    public void Negative_ExternalClockLock_AndCapturePendingQueueGuard()
    {
        using var fixture = CreateMiniDemoFixture(seed: 1);

        Faction employerFaction = fixture.World.GetSideFaction(1);
        int employerZoneIndex = Array.IndexOf(
            fixture.World.Galaxy.Zones,
            fixture.World.Galaxy.HomeZones[employerFaction]);

        var seeds = new[]
        {
            new RunPilotSeed("player", "Kael", fixture.World.GetSideFaction(0), zoneIndex: employerZoneIndex),
            new RunPilotSeed("rival", "Vex", employerFaction, zoneIndex: employerZoneIndex, office: new OfficeName("berth_factor")),
        };

        using var runHost = AetherlightRunHost.CreateForRun(
            fixture.World.Cache,
            fixture.World.Galaxy,
            pilots: seeds,
            resources: new[] { "Berth 1A" },
            extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

        using (AetherlightTickBridge bridge = AetherlightTickBridge.AttachToRunHost(runHost, fixture.World, NarrativeCiCommand.VoiceForFaction))
        {
            Assert.True(runHost.HasExternalClock);
            Assert.Throws<InvalidOperationException>(() => runHost.AdvanceTime(1u));
            Assert.Throws<InvalidOperationException>(() => runHost.SubmitPlay(NarrativeCommand.AdvanceTime(1u)));

            // Same-host and wrong-Now ReattachRunHost fail cleanly without breaking old lock.
            Assert.Throws<ArgumentException>(() => bridge.ReattachRunHost(runHost, fixture.World, bridge.SnapshotRecords()));
            using var otherHost = AetherlightRunHost.CreateForRun(
                fixture.World.Cache,
                fixture.World.Galaxy,
                extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());
            otherHost.AdvanceTime(5u);
            Assert.Throws<InvalidOperationException>(() => bridge.ReattachRunHost(otherHost, fixture.World, bridge.SnapshotRecords()));
            Assert.True(runHost.HasExternalClock);
            Assert.False(otherHost.HasExternalClock);
        }

        // Clock lock released on bridge.Dispose().
        Assert.False(runHost.HasExternalClock);
        runHost.AdvanceTime(1u);

        SubjectId playerId = runHost.LookupPilot("player");
        SubjectId rivalId = runHost.LookupPilot("rival");
        SubjectId rivalFactionId = runHost.LookupFaction(fixture.World.Cache, fixture.World.GetSideFaction(1));

        // Guardrail 2: DeclareScandalFact with deliverTo=null defaults to [author] so reporter holds factId.
        EntityId scandal = runHost.DeclareScandalFact(
            author: playerId,
            implicated: rivalId,
            eventRef: "seal-tamper",
            label: "Seal Tampering",
            statement: new Statement("Customs manifest tampered."));

        runHost.ReportExposedIntel(playerId, scandal, rivalFactionId, channelId: null);
        Assert.Throws<InvalidOperationException>(() => runHost.CaptureRunState());

        runHost.FlushPendingNarrativeOutcomes();
        AetherlightRunState captured = runHost.CaptureRunState();
        Assert.NotEmpty(captured.JournalBytes);
    }

    [Fact]
    public void Negative_PeacefulScanEmitsZeroLeverage_CrossZoneExposureRefused_AndAboutKeyValidated()
    {
        using var fixture = CreateMiniDemoFixture(seed: 1);
        Zone zone0 = fixture.World.Galaxy.Zones[0].Contents;
        Faction f0 = fixture.World.GetSideFaction(0);
        Faction f1 = fixture.World.GetSideFaction(1);
        int otherZone = fixture.World.Galaxy.Zones.Length > 1 ? 1 : 0;

        var seeds = new[]
        {
            new RunPilotSeed("scanner", "Scanner", f0, zoneIndex: 0),
            new RunPilotSeed("target", "Target", f1, zoneIndex: 0, office: new OfficeName("port_factor")),
            new RunPilotSeed("bystander", "Bystander", f0, zoneIndex: otherZone),
        };

        using var host = AetherlightRunHost.CreateForRun(
            fixture.World.Cache,
            fixture.World.Galaxy,
            pilots: seeds);

        SubjectId scannerId = host.LookupPilot("scanner");
        SubjectId targetId = host.LookupPilot("target");
        SubjectId bystanderId = host.LookupPilot("bystander");
        SubjectId targetFactionId = host.LookupFaction(fixture.World.Cache, f1);

        HullData hull = fixture.World.Cache.GetAll<HullData>().First(h => h.HullType == HullType.Ship);
        Ship scannerShip = new Ship(fixture.World.Items, zone0, (EquippableItem)fixture.World.Items.CreateInstance(fixture.World.Items.CreateLot(hull, fixture.World.Cache.RefOf(f0), 0.5f)), new EntitySettings())
        {
            Name = "Scanner",
            Faction = f0,
        };
        Ship targetShip = new Ship(fixture.World.Items, zone0, (EquippableItem)fixture.World.Items.CreateInstance(fixture.World.Items.CreateLot(hull, fixture.World.Cache.RefOf(f1), 0.5f)), new EntitySettings())
        {
            Name = "Target",
            Faction = f1,
        };
        zone0.Admit(scannerShip, piloted: false);
        zone0.Admit(targetShip, piloted: false);

        host.Attach(zone0);
        host.BindEntity(scannerShip, scannerId);
        host.BindEntity(targetShip, targetId);

        scannerShip.RecordInspection(targetShip);

        uint leverageCount = host.PatternCounts.TryGetValue(StarterPatternIds.DangerousKnowledgeLeverage, out uint lc) ? lc : 0u;
        Assert.Equal(0u, leverageCount);

        // Self-scandal refused.
        Assert.Throws<ArgumentException>(() => host.DeclareScandalFact(
            author: scannerId,
            implicated: scannerId,
            eventRef: "self",
            label: "Self",
            statement: new Statement("Invalid.")));

        // Cross-zone ReportExposedIntel refused (bystander in Zone 1 vs targetFaction in Zone 0).
        if (otherZone != 0)
        {
            EntityId bystanderScandal = host.DeclareScandalFact(
                author: bystanderId,
                implicated: targetId,
                eventRef: "remote-leak",
                label: "Remote Leak",
                statement: new Statement("Observed remote irregularity."));
            Assert.Throws<InvalidOperationException>(() =>
                host.ReportExposedIntel(bystanderId, bystanderScandal, targetFactionId, channelId: null));

            EntityId zone0Channel = host.LookupZoneChannel(0);
            Assert.Throws<InvalidOperationException>(() =>
                host.ReportExposedIntel(bystanderId, bystanderScandal, targetFactionId, channelId: zone0Channel));
        }

        // Guardrail 4: TryParseAboutSubject bounds & canonical lowercase 'D' checks.
        Guid sampleGuid = new Guid("12345678-1234-1234-1234-123456789abc");
        Assert.True(ParsedFactKey.TryParseAboutSubject($"scandal:ok-ref:about:{sampleGuid:D}", out SubjectId parsedSubj));
        Assert.Equal(new SubjectId(sampleGuid), parsedSubj);
        Assert.False(ParsedFactKey.TryParseAboutSubject($"scandal::about:{sampleGuid:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"scandal:   :about:{sampleGuid:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"scandal:{new string('a', 150)}:about:{sampleGuid:D}", out _));
        Assert.False(ParsedFactKey.TryParseAboutSubject($"scandal:ok-ref:about:{sampleGuid.ToString("D").ToUpperInvariant()}", out _));
    }

    [Fact]
    public void Negative_CollidingNjordrRecordId_AndForgetRemovesSubjectKnownFacts()
    {
        using var fixture = CreateMiniDemoFixture(seed: 1);

        using var runHost = AetherlightRunHost.CreateForRun(
            fixture.World.Cache,
            fixture.World.Galaxy,
            extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());
        using AetherlightTickBridge bridge = AetherlightTickBridge.AttachToRunHost(runHost, fixture.World, NarrativeCiCommand.VoiceForFaction);

        var driver = new NjordrTickDriver(fixture.World, bridge, 42UL, Nj.TickMinutes.OneMinute, new NjordrMatchRules(120L, 0.75));
        driver.Step(new Dictionary<OfficeKey, IStrategicBrain>());

        var collidingPlace = new Nj.PlaceKey("scan:bad");
        using var fixture2 = CreateMiniDemoFixture(seed: 1);
        using var runHost2 = AetherlightRunHost.CreateForRun(
            fixture2.World.Cache,
            fixture2.World.Galaxy,
            extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());
        using AetherlightTickBridge bridge2 = AetherlightTickBridge.AttachToRunHost(runHost2, fixture2.World, NarrativeCiCommand.VoiceForFaction);
        var collidingAtTick1 = StrategicRecord.CreateOrigin(
            new Nj.RecordId(collidingPlace, new Nj.FictionalMinutes(1), 1u),
            issuerActor: null,
            originCell: fixture2.World.AllCells[0],
            confidence: 1.0,
            source: KnowledgeSource.Witnessed(),
            payload: new ShortageRecord(new CommodityKey(new Nj.ImportKey("aetheria.item", "ore")), slotOrdinal: null, missingUnits: 10L, reasonCode: "shortage"));
        var driver2 = new NjordrTickDriver(new InjectingRecordWorld(fixture2.World, collidingAtTick1), bridge2, 42UL, Nj.TickMinutes.OneMinute, new NjordrMatchRules(120L, 0.75));
        Assert.Throws<ArgumentException>(() => driver2.Step(new Dictionary<OfficeKey, IStrategicBrain>()));

        // Guardrail 3: ForgetOp removes (subject, fact) from SiftProjection._subjectKnownFacts.
        var placeKey = Al.PlaceKey.Installation("forget-test-station");
        var placeImportKey = new Al.ImportKey("aetheria.installation", "forget-test-station");
        var subKey = new Al.ImportKey("aetheria.pilot", "forget-pilot");
        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Forget Test",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("p"), "Station", key: placeKey),
                GenesisDeclaration.Subject(new DraftHandle("s"), "Pilot", SubjectKind.Person, position: Ref<EntityId>.Draft(new DraftHandle("p")), importKey: subKey),
            });

        using Al.AetherlightSystemBridge sys = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new AetherlightDeltaSifter(StarterPatterns.CreateAll());
        sifter.Drain(sys);

        SubjectId subjId = ((ImportKeyTarget.SubjectTarget)sys.LookupImportKey(subKey).Found).Id;
        EntityId placeId = ((ImportKeyTarget.PlaceTarget)sys.LookupImportKey(placeImportKey).Found).Id;

        ulong rev = sys.Observer.GetHead().Revision;
        sys.Submit(rev++, NarrativeCommand.DeclareFactsBatch(new[]
        {
            new FactBatchItem(
                "econ-Shortage",
                new Statement("Economy shortage recorded."),
                FactBatchStanding.Canonical("njordr:forget-1"),
                Confidence.Certain,
                key: FactKey.EconomyRecord("forget-1"),
                evidence: new[] { "njordr:forget-1" },
                witnessAt: placeId),
        }));
        sifter.Drain(sys);

        Assert.True(sifter.Projection.TryGetKnownFacts(subjId, out IReadOnlyCollection<EntityId> knownBefore));
        EntityId factId = Assert.Single(knownBefore);
        Assert.True(sifter.Projection.HasKnowledge(subjId, factId));

        sys.Submit(rev++, NarrativeCommand.ForgetKnowledge(subjId, factId));
        sifter.Drain(sys);

        Assert.False(sifter.Projection.HasKnowledge(subjId, factId));
        Assert.False(sifter.Projection.TryGetKnownFacts(subjId, out _));
    }

    private sealed class InjectingRecordWorld : INjordrWorld
    {
        private readonly INjordrWorld _inner;
        private readonly StrategicRecord _injected;

        public InjectingRecordWorld(INjordrWorld inner, StrategicRecord injected)
        {
            _inner = inner;
            _injected = injected;
        }

        public WorldTickResult Step(
            long tick,
            Nj.FictionalMinutes now,
            Nj.TickMinutes tickSpan,
            System.Collections.ObjectModel.ReadOnlyCollection<StrategicOrder> admittedOrders,
            ulong tickSeed)
        {
            WorldTickResult res = _inner.Step(tick, now, tickSpan, admittedOrders, tickSeed);
            var combined = new List<StrategicRecord>(res.FactsOut.Count + 1);
            combined.AddRange(res.FactsOut);
            combined.Add(_injected);
            combined.Sort((a, b) => a.Id.CompareTo(b.Id));
            return new WorldTickResult(combined, res.EconomyDigest);
        }
    }

    private sealed class MiniDemoFixture : IDisposable
    {
        public string ScratchDir { get; }
        public AetheriaNjordrWorld World { get; }

        public MiniDemoFixture(string scratchDir, AetheriaNjordrWorld world)
        {
            ScratchDir = scratchDir;
            World = world;
        }

        public void Dispose()
        {
            World?.Dispose();
            try
            {
                if (Directory.Exists(ScratchDir))
                {
                    Directory.Delete(ScratchDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static MiniDemoFixture CreateMiniDemoFixture(int seed)
    {
        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"aetheria-soak-test-{Guid.NewGuid():N}")).FullName;
        string composedCatalogPath = AetherDb.ComposeBooted(RepoRoot, scratchDir);
        string runCcPath = Path.Combine(scratchDir, $"mini-run-{seed}.cc");

        var sides = new[]
        {
            new SideSpec("contender", 1),
            new SideSpec("contender", 1),
        };
        var bots = new[] { "scheme-0", "scheme-1" };
        var fixture = new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, bots);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
        var rules = new NjordrMatchRules(120L, 0.75);

        var world = new AetheriaNjordrWorld(
            RepoRoot,
            composedCatalogPath,
            runCcPath,
            fixture,
            rootSeed,
            AuthoredSettings.Load(RepoRoot),
            AetheriaNjordrWorld.ReadStartingHullName(RepoRoot),
            rules,
            AetheriaGateConfig.Closed,
            activeZoneIndex: 0);

        return new MiniDemoFixture(scratchDir, world);
    }
}
