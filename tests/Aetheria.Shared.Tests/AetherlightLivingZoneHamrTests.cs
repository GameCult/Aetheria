using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Hamr;
using UniRx;
using Xunit;

public sealed class AetherlightLivingZoneHamrTests : IClassFixture<ArenaAssetsFixture>
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    static AetherlightLivingZoneHamrTests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private readonly AetheriaArenaAssets _assets;

    public AetherlightLivingZoneHamrTests(ArenaAssetsFixture fixture)
    {
        _assets = fixture.Assets;
    }

    private sealed class TempSessionDir : IDisposable
    {
        public string Path { get; }

        public TempSessionDir(string prefix = "aeth-al7b-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string Child(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class TestCastScenario : Scenario
    {
        private static readonly GalaxyCast SmallCast = new GalaxyCast
        {
            ProtagonistFaction = "Pirates",
            AntagonistFaction = "Zhe",
            BufferFaction = "Luc",
            NeutralFactions = new[] { "Aero" },
            QuestFaction = null,
            ZoneCount = 16,
            LinkDensity = 0.5f,
            InfluenceScale = 0.5f,
        };

        public override string Name => "AL7b Narrative Test";
        public override string Id => "al7b-narrative-test";
        public override string Brief => "Test galaxy";
        public override uint Seed => 42u;
        public override bool Ambient => false;
        public override bool Saved => false;
        public override bool HasEntrancePreference => false;
        public override Galaxy Generate(GalaxyStage stage) => stage.Cast(SmallCast);
        public override void Stage(ScenarioStage stage) { }
    }

    private sealed class NarrativeRunFixture : IDisposable
    {
        private readonly TempSessionDir _dir;

        public CultCache Cache { get; }
        public Galaxy Galaxy { get; }
        public Faction ZheFaction { get; }
        public Faction AeroFaction { get; }
        public int ZheZoneIndex { get; }
        public string RunPath { get; }

        public NarrativeRunFixture(AetheriaArenaAssets assets)
        {
            _dir = new TempSessionDir("aeth-al7b-run-");
            RunPath = _dir.Child("run.cc");
            Cache = assets.OpenMatchCache(RunPath);
            var galaxyStage = new GalaxyStage(
                assets.SectorGenerationSettings,
                assets.SectorBackgroundSettings,
                assets.CastBackgroundSettings,
                Cache,
                _ => { });
            Galaxy = RunStart.Generate(new TestCastScenario(), galaxyStage);
            ZheFaction = Galaxy.ResolveFaction("Zhe");
            AeroFaction = Galaxy.ResolveFaction("Aero");
            ZheZoneIndex = Array.IndexOf(Galaxy.Zones, Galaxy.HomeZones[ZheFaction]);
            if (ZheZoneIndex < 0)
            {
                ZheZoneIndex = 0;
            }
        }

        public void Dispose()
        {
            Cache?.Dispose();
            _dir.Dispose();
        }
    }

    private static HamrSession CreateHeadlessSession(AetheriaLivingZoneHamrHost host, string sessionDir)
    {
        var opts = new HamrSessionOptions(sessionDir)
        {
            InitialSettleFrames = 0,
            WindowEndSettleFrames = 0,
            MaxObservationContacts = 32,
            EnableVideoEncoding = false,
            IdleTimeoutSec = 60.0,
            DefaultCaptureFps = 10.0,
        };
        var session = new HamrSession(host, opts, EinherjarRegistry.Default, new FfmpegFrameRecorder(probeOnInit: false));
        session.BeginSession();
        return session;
    }

    private static JsonDocument RunSessionCommand(AetheriaLivingZoneHamrHost host, HamrSession session, int stepIndex, string cmdJson)
    {
        string cmdPath = Path.Combine(session.SessionDir, $"cmd_{stepIndex:D4}.json");
        File.WriteAllText(cmdPath, cmdJson, Utf8NoBom);

        double fixedDt = SimClock.GameStep;
        int guard = 0;
        while (!host.ExitRequested && session.NextStepIndex == stepIndex && session.Phase != HamrSessionPhase.Done)
        {
            if (++guard > 30000)
            {
                throw new TimeoutException($"HamrSession step {stepIndex} exceeded 30000 iterations (phase={session.Phase}).");
            }

            if (session.Phase == HamrSessionPhase.RunningWindow)
            {
                session.StepProcessFrame(fixedDt);
                if (session.Phase == HamrSessionPhase.RunningWindow)
                {
                    session.StepSimulationTick(fixedDt);
                }
            }
            else
            {
                session.StepProcessFrame(0.02);
            }
        }

        string statePath = Path.Combine(session.SessionDir, $"state_{stepIndex:D4}.json");
        return ReadPureAsciiJson(statePath);
    }

    private static JsonDocument ReadPureAsciiJson(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.InRange(bytes[i], (byte)0x09, (byte)0x7E);
        }

        return JsonDocument.Parse(bytes);
    }

    private static JsonElement ExtractSingleLivingZoneState(JsonDocument stateDoc)
    {
        JsonElement? found = null;
        int count = 0;
        foreach (JsonElement ev in stateDoc.RootElement.GetProperty("events").EnumerateArray())
        {
            string s = ev.GetString() ?? "";
            if (s.StartsWith("living_zone_state:", StringComparison.Ordinal))
            {
                count++;
                using var doc = JsonDocument.Parse(s.Substring("living_zone_state:".Length));
                found = doc.RootElement.Clone();
            }
        }

        Assert.Equal(1, count);
        Assert.True(found.HasValue, "Expected living_zone_state event in state JSON.");
        return found.Value;
    }

    private static bool HasEventPrefix(JsonDocument stateDoc, string prefix)
    {
        foreach (JsonElement ev in stateDoc.RootElement.GetProperty("events").EnumerateArray())
        {
            string s = ev.GetString() ?? "";
            if (s.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string CustomOpCmd(object opPayload, double durationS = 0.0)
    {
        string opJson = JsonSerializer.Serialize(opPayload);
        return JsonSerializer.Serialize(new
        {
            duration_s = durationS,
            dev_ops = new[] { new { custom_op = opJson } },
            intent = new { kind = "Hold" },
        });
    }

    private static string IntentCmd(string kind, double durationS, float[] targetPos = null)
    {
        var intent = new Dictionary<string, object> { ["kind"] = kind };
        if (targetPos != null)
        {
            intent["position"] = targetPos;
        }

        return JsonSerializer.Serialize(new
        {
            duration_s = durationS,
            intent,
        });
    }

    [Fact]
    public void NullNarrativeHost_KeepsLivingZoneStateNarrativeNullAndFfiFree()
    {
        using var dir = new TempSessionDir();
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42);
        Assert.Null(host.Adapter.Narrative);

        HamrSession session = CreateHeadlessSession(host, dir.Path);
        using (JsonDocument initDoc = ReadPureAsciiJson(dir.Child("state_0000.json")))
        {
            JsonElement lz = ExtractSingleLivingZoneState(initDoc);
            Assert.Equal(JsonValueKind.Null, lz.GetProperty("narrative").ValueKind);
        }

        int step = 1;
        using (JsonDocument qDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "narrative_query", surface = "contract_board" })))
        {
            JsonElement lz = ExtractSingleLivingZoneState(qDoc);
            Assert.Equal("narrative_query:unavailable", lz.GetProperty("last_action_result").GetString());
            Assert.Equal(JsonValueKind.Null, lz.GetProperty("narrative").ValueKind);
        }

        using (JsonDocument aDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = "sha256:0000",
            action_id = "respond_to_favor",
            expected_revision = 0UL,
        })))
        {
            JsonElement lz = ExtractSingleLivingZoneState(aDoc);
            Assert.Equal("narrative_act:unavailable", lz.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument dDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "narrative_deliver_hails" })))
        {
            JsonElement lz = ExtractSingleLivingZoneState(dDoc);
            Assert.Equal("narrative_deliver_hails:unavailable", lz.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument hDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "narrative_hail", text = "hello in null mode" })))
        {
            JsonElement lz = ExtractSingleLivingZoneState(hDoc);
            Assert.Equal("narrative_hail:unavailable", lz.GetProperty("last_action_result").GetString());
            Assert.Equal(JsonValueKind.Null, lz.GetProperty("narrative").ValueKind);
        }

        VerifyNullModeZeroAetherlightDllLoad();
    }

    private sealed class FfiGuardLoadContext : AssemblyLoadContext
    {
        private readonly string _baseDir;
        public int AetherlightLoadRequests { get; private set; }

        public FfiGuardLoadContext(string baseDir) : base(isCollectible: true)
        {
            _baseDir = baseDir;
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            string candidate = Path.Combine(_baseDir, assemblyName.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            if (unmanagedDllName.Contains("aetherlight", StringComparison.OrdinalIgnoreCase))
            {
                AetherlightLoadRequests++;
                throw new InvalidOperationException($"Unexpected native DLL load in FFI-free null mode: {unmanagedDllName}");
            }

            return IntPtr.Zero;
        }
    }

    private static void VerifyNullModeZeroAetherlightDllLoad()
    {
        string repoRoot = TestCatalog.FindRepoRoot();
        var alc = new FfiGuardLoadContext(AppContext.BaseDirectory);
        try
        {
            Assembly aetherDbAsm = alc.LoadFromAssemblyName(new AssemblyName("AetherDb"));
            Type assetsType = aetherDbAsm.GetType("AetheriaArenaAssets", throwOnError: true);
            Type hostType = aetherDbAsm.GetType("AetheriaLivingZoneHamrHost", throwOnError: true);
            Type devOpType = alc.LoadFromAssemblyName(new AssemblyName("GameCult.Hamr"))
                .GetType("GameCult.Hamr.HamrDevOp", throwOnError: true);

            object isolatedAssets = assetsType.GetMethod("Load", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, new object[] { repoRoot });
            try
            {
                ConstructorInfo hostCtor = hostType.GetConstructors()
                    .Single(c => c.GetParameters().Length >= 2);
                object[] args = hostCtor.GetParameters()
                    .Select((p, idx) => idx == 0 ? isolatedAssets : idx == 1 ? (object)42 : p.DefaultValue)
                    .ToArray();
                object isolatedHost = hostCtor.Invoke(args);
                try
                {
                    MethodInfo syncPause = hostType.GetMethod("SyncPauseState");
                    MethodInfo applyDevOp = hostType.GetMethod("ApplyDevOp");
                    MethodInfo drainEvents = hostType.GetMethod("DrainEvents");

                    syncPause.Invoke(isolatedHost, new object[] { true });

                    object op = Activator.CreateInstance(devOpType);
                    devOpType.GetProperty("CustomOp").SetValue(op, "{\"op\":\"narrative_hail\",\"text\":\"isolated null hail\"}");
                    applyDevOp.Invoke(isolatedHost, new[] { op });

                    var events = new List<string>();
                    drainEvents.Invoke(isolatedHost, new object[] { events });
                    string lzRaw = events.Single(e => e.StartsWith("living_zone_state:", StringComparison.Ordinal))
                        .Substring("living_zone_state:".Length);
                    using JsonDocument doc = JsonDocument.Parse(lzRaw);
                    Assert.Equal("narrative_hail:unavailable", doc.RootElement.GetProperty("last_action_result").GetString());
                    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("narrative").ValueKind);
                    Assert.Equal(0, alc.AetherlightLoadRequests);
                }
                finally
                {
                    ((IDisposable)isolatedHost).Dispose();
                }
            }
            finally
            {
                ((IDisposable)isolatedAssets).Dispose();
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void NarrativeBinding_EnforcesSingleBoundSubjectBoundary()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("vex", "Vex", run.AeroFaction, zoneIndex: run.ZheZoneIndex),
            });

        SubjectId playerId = narrativeHost.LookupPilot("player");
        SubjectId vexId = narrativeHost.LookupPilot("vex");

        Assert.Throws<ArgumentException>(() => new AetheriaNarrativeBinding(default, narrativeHost));
        Assert.Throws<ArgumentNullException>(() => new AetheriaNarrativeBinding(playerId, null));

        var playerBinding = new AetheriaNarrativeBinding(playerId, narrativeHost);
        var vexBinding = new AetheriaNarrativeBinding(vexId, narrativeHost);
        Assert.Equal(playerId, playerBinding.Subject);
        Assert.Equal(narrativeHost.HeadRevision, playerBinding.HeadRevision);

        narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
            vexId,
            playerId,
            CommitmentKind.Obligation,
            new FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Clear berth manifest.")));
        narrativeHost.AdvanceTime(15u);

        WovenContractOffer vexOffer = Assert.Single(vexBinding.QueryContracts());
        Assert.Throws<ArgumentException>(() => playerBinding.ExecuteAction(vexOffer.Action, playerBinding.HeadRevision));

        // Forged/unoffered actions with matching Observer == playerId must be rejected without advancing HeadRevision.
        ObserverSnapshot playerSnap = narrativeHost.Observer.GetKnowledge(playerId);
        var speakAff = playerSnap.Affordances.First(a => a.Kind.Value == "speak");
        var acceptAff = playerSnap.Affordances.First(a => a.Kind.Value == "accept_contract");
        ulong revBeforeForged = narrativeHost.HeadRevision;

        var forgedSpeak = new ProposedWeaverAction(
            observer: playerId,
            actionId: "forged_unoffered_speak",
            label: "Forged Speak",
            affordanceId: speakAff.Id,
            affordanceKind: speakAff.Kind,
            bindings: Array.Empty<RoleBinding>(),
            proposedEffects: Array.Empty<ProposedEffect>(),
            requiresOrderPayload: false,
            commitment: null,
            speech: new Statement("Unoffered forged speech through binding."),
            renderPath: speakAff.RenderPath);

        var forgedOrder = new ProposedWeaverAction(
            observer: playerId,
            actionId: "forged_unoffered_order",
            label: "Forged Order",
            affordanceId: acceptAff.Id,
            affordanceKind: acceptAff.Kind,
            bindings: Array.Empty<RoleBinding>(),
            proposedEffects: Array.Empty<ProposedEffect>(),
            requiresOrderPayload: true,
            commitment: null,
            speech: null,
            renderPath: acceptAff.RenderPath);

        Assert.Throws<InvalidOperationException>(() => playerBinding.ExecuteAction(forgedSpeak, revBeforeForged));
        Assert.Throws<InvalidOperationException>(() =>
            playerBinding.ExecuteAction(forgedOrder, revBeforeForged, Encoding.UTF8.GetBytes("spoofed-order")));
        Assert.Equal(revBeforeForged, narrativeHost.HeadRevision);
    }

    [Fact]
    public void LiveHamrZone_ScanLowersClaimedFact_QueryZeroLeak_AndExpectedRevisionRace()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var dir = new TempSessionDir();

        using var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("einheri", "Einheri Pilot", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("vex", "Vex", run.AeroFaction, zoneIndex: run.ZheZoneIndex),
            },
            resources: new[] { "Dockside 4B" });

        SubjectId playerId = narrativeHost.LookupPilot("player");
        SubjectId einheriId = narrativeHost.LookupPilot("einheri");
        SubjectId vexId = narrativeHost.LookupPilot("vex");

        // Secret reputation streak known ONLY to vex (must never leak into einheri's narrative_query or living_zone_state.narrative).
        for (int i = 1; i <= 3; i++)
        {
            narrativeHost.DeclareClaimedReputation(
                vexId,
                ReputationAspect.Discretion,
                $"secret-stash-{i}",
                $"Secret Stash {i}",
                new Statement($"concealed vault key 99{i}"),
                deliverTo: new[] { vexId });
        }
        Assert.NotEmpty(narrativeHost.WeaveFor(vexId, DeliverySurface.ContractBoard));

        // Shared commitment so einheri has a live ContractBoard beat and races with player.
        narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
            einheriId,
            playerId,
            CommitmentKind.Obligation,
            new FictionalMinutes(10),
            null,
            Array.Empty<BoundPrecondition>(),
            new Statement("Deliver fuel invoice.")));
        narrativeHost.AdvanceTime(15u);

        using var hamrHost = new AetheriaLivingZoneHamrHost(
            _assets,
            seed: 42,
            narrativeHost: narrativeHost,
            playerNarrativeSubject: einheriId,
            narrativeBinder: (nh, world) =>
            {
                Ship hauler = world.Zone.Entities.OfType<Ship>()
                    .First(s => !ReferenceEquals(s, world.Player));
                nh.BindEntity(hauler, vexId);
            });

        Assert.NotNull(hamrHost.Adapter.Narrative);
        Assert.Equal(einheriId, hamrHost.Adapter.Narrative.Subject);

        HamrSession session = CreateHeadlessSession(hamrHost, dir.Path);
        int step = 1;
        JsonElement lzState;
        using (JsonDocument initDoc = ReadPureAsciiJson(dir.Child("state_0000.json")))
        {
            lzState = ExtractSingleLivingZoneState(initDoc);
        }

        // Verify initial ContractBoard narrative projection and zero leak of vex's secret.
        JsonElement initialNarrative = lzState.GetProperty("narrative");
        Assert.Equal("contract_board", initialNarrative.GetProperty("last_surface").GetString());
        Assert.Equal(narrativeHost.HeadRevision, initialNarrative.GetProperty("head_revision").GetUInt64());
        Assert.Single(initialNarrative.GetProperty("beats").EnumerateArray());
        Assert.DoesNotContain("concealed vault key 991", initialNarrative.GetRawText(), StringComparison.Ordinal);

        // Covertly scan the neutral hauler via Hamr scan_target -> Claimed fact for einheriId only.
        ulong haulerHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("entity_kind").GetString(), "ship", StringComparison.Ordinal) &&
                        !c.GetProperty("hostile").GetBoolean())
            .GetProperty("handle_id").GetUInt64();

        ulong revBeforeScan = narrativeHost.HeadRevision;
        using (JsonDocument scanStart = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "scan_target", handle_id = haulerHandle })))
        {
            lzState = ExtractSingleLivingZoneState(scanStart);
            Assert.Equal("scan_target:ok", lzState.GetProperty("last_action_result").GetString());
        }

        bool scanDone = false;
        for (int w = 0; w < 25; w++)
        {
            using JsonDocument holdDoc = RunSessionCommand(hamrHost, session, step++, IntentCmd("Hold", 1.0));
            lzState = ExtractSingleLivingZoneState(holdDoc);
            if (HasEventPrefix(holdDoc, $"scan_completed:{haulerHandle}"))
            {
                scanDone = true;
                break;
            }
        }
        Assert.True(scanDone, "Expected Hamr scan of neutral hauler to complete.");
        // Bound clean recon emits both the Claimed scan observation (+1) and Discretion reputation (+1, Cut S5).
        Assert.Equal(revBeforeScan + 2UL, narrativeHost.HeadRevision);

        ObserverSnapshot einheriSnap = narrativeHost.Observer.GetKnowledge(einheriId);
        Assert.Contains(einheriSnap.Knowledge, k =>
            k.Standing is FactStandingView.ClaimedStanding claimed &&
            claimed.By == einheriId &&
            k.Statement.Value.Contains("Scanned ship", StringComparison.Ordinal));
        ObserverSnapshot vexSnap = narrativeHost.Observer.GetKnowledge(vexId);
        Assert.DoesNotContain(vexSnap.Knowledge, k =>
            k.Statement.Value.Contains("Scanned ship", StringComparison.Ordinal));

        // Switch surface via narrative_query and verify invalid_surface rejection.
        using (JsonDocument badQuery = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_query", surface = "omniscient_sifter" })))
        {
            lzState = ExtractSingleLivingZoneState(badQuery);
            Assert.Equal("narrative_query:invalid_surface", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument radioQuery = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_query", surface = "zone_radio" })))
        {
            lzState = ExtractSingleLivingZoneState(radioQuery);
            Assert.Equal("narrative_query:ok", lzState.GetProperty("last_action_result").GetString());
            Assert.Equal("zone_radio", lzState.GetProperty("narrative").GetProperty("last_surface").GetString());
            Assert.DoesNotContain("concealed vault key 991", lzState.GetProperty("narrative").GetRawText(), StringComparison.Ordinal);
        }

        using (JsonDocument boardQuery = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_query", surface = "contract_board" })))
        {
            lzState = ExtractSingleLivingZoneState(boardQuery);
            Assert.Equal("contract_board", lzState.GetProperty("narrative").GetProperty("last_surface").GetString());
        }

        // Player vs Einheri expectedRevision optimistic concurrency race.
        ulong raceRev = narrativeHost.HeadRevision;
        WovenContractOffer einheriOffer = Assert.Single(hamrHost.Adapter.Narrative.QueryContracts());
        WovenContractOffer playerOffer = Assert.Single(narrativeHost.QueryContracts(playerId));

        // Player commits first -> succeeds and advances HeadRevision.
        SubmitReceipt playerReceipt = narrativeHost.ExecuteAction(playerId, playerOffer.Action, raceRev);
        Assert.Equal(raceRev + 1UL, playerReceipt.ResultingRevision);

        // Einheri binding fails with RevisionMismatch on stale raceRev.
        var raceEx = Assert.Throws<AetherlightException>(() =>
            hamrHost.Adapter.Narrative.ExecuteAction(einheriOffer.Action, raceRev));
        Assert.Equal(AlStatus.RevisionMismatch, raceEx.Status);

        // Same race via Hamr custom_op narrative_act returns narrative_act:revision_mismatch cleanly.
        string threadId = lzState.GetProperty("narrative").GetProperty("beats")[0].GetProperty("thread_id").GetString();
        using (JsonDocument staleAct = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = threadId,
            action_id = "respond_to_favor",
            expected_revision = raceRev,
        })))
        {
            lzState = ExtractSingleLivingZoneState(staleAct);
            Assert.Equal("narrative_act:revision_mismatch", lzState.GetProperty("last_action_result").GetString());
        }
    }

    [Fact]
    public void NarrativeAct_DisambiguatesByThreadId_AndValidatesOrderPayload()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var dir = new TempSessionDir();

        var customDefs = new List<StoryletDefinition>(StarterStorylets.CreateDefaultDefinitions());
        customDefs.Add(new StoryletDefinition(
            new StoryletId("custom_order_board"),
            1u,
            StarterPatternIds.DiscretionOrCapabilityStreak,
            DeliverySurface.ContractBoard,
            FactionVoiceTag.Default,
            SiftRole.Subject,
            new[]
            {
                new RoleRequirement(SiftRole.Subject, RoleValueKind.Subject),
                new RoleRequirement(SiftRole.Aspect, RoleValueKind.Aspect),
                new RoleRequirement(SiftRole.EvidenceFact1, RoleValueKind.Entity),
            },
            "Sealed Order: {subject}",
            "{subject} qualifies for sealed order ({evidence_fact_1}).",
            cooldownMinutes: 120UL,
            repeatability: StoryletRepeatability.OncePerThread,
            specificityBonus: 5,
            actions: new[]
            {
                new StoryletActionSpec(
                    actionId: "accept_contract",
                    labelTemplate: "Accept Sealed Order",
                    affordanceKindName: new AffordanceKindName("accept_contract"),
                    requiresOrderPayload: true),
            }));

        using var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("vex", "Vex", run.AeroFaction, (run.ZheZoneIndex + 1) % run.Galaxy.Zones.Length),
                new RunPilotSeed("broker", "Broker", run.AeroFaction, (run.ZheZoneIndex + 1) % run.Galaxy.Zones.Length),
            },
            storylets: new StoryletCatalog(customDefs));

        SubjectId playerId = narrativeHost.LookupPilot("player");
        SubjectId vexId = narrativeHost.LookupPilot("vex");
        SubjectId brokerId = narrativeHost.LookupPilot("broker");

        // Create TWO distinct commitments for player -> two ContractBoard threads both offering "respond_to_favor",
        // plus one private commitment between vex and broker that player must never be able to act on.
        narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
            playerId, brokerId, CommitmentKind.Obligation, new FictionalMinutes(5),
            null, Array.Empty<BoundPrecondition>(), new Statement("First marker.")));
        narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
            playerId, brokerId, CommitmentKind.Obligation, new FictionalMinutes(6),
            null, Array.Empty<BoundPrecondition>(), new Statement("Second marker.")));
        narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
            vexId, brokerId, CommitmentKind.Obligation, new FictionalMinutes(5),
            null, Array.Empty<BoundPrecondition>(), new Statement("Vex-Broker private marker.")));
        narrativeHost.AdvanceTime(15u);

        string[] playerThreadIds = narrativeHost.WeaveFor(playerId, DeliverySurface.ContractBoard)
            .Select(b => b.CausalReceipt.ThreadId.ToString())
            .ToArray();
        string vexPrivateThread = narrativeHost.WeaveFor(vexId, DeliverySurface.ContractBoard)
            .First(b => !playerThreadIds.Contains(b.CausalReceipt.ThreadId.ToString(), StringComparer.Ordinal))
            .CausalReceipt.ThreadId.ToString();

        // Trigger DiscretionOrCapabilityStreak (3 reputation facts) so custom_order_board (RequiresOrderPayload=true) also fires.
        for (int i = 1; i <= 3; i++)
        {
            narrativeHost.DeclareClaimedReputation(
                playerId,
                ReputationAspect.Capability,
                $"cap-{i}",
                $"Cap {i}",
                new Statement($"clean run {i}"),
                deliverTo: new[] { playerId });
        }

        using var hamrHost = new AetheriaLivingZoneHamrHost(
            _assets,
            seed: 42,
            narrativeHost: narrativeHost,
            playerNarrativeSubject: playerId);
        HamrSession session = CreateHeadlessSession(hamrHost, dir.Path);

        int step = 1;
        JsonElement lzState;
        using (JsonDocument initDoc = ReadPureAsciiJson(dir.Child("state_0000.json")))
        {
            lzState = ExtractSingleLivingZoneState(initDoc);
        }

        JsonElement[] beats = lzState.GetProperty("narrative").GetProperty("beats").EnumerateArray().ToArray();
        JsonElement[] favorBeats = beats
            .Where(b => b.GetProperty("actions").EnumerateArray().Any(a => a.GetProperty("action_id").GetString() == "respond_to_favor"))
            .ToArray();
        Assert.Equal(2, favorBeats.Length);

        string secondFavorThread = favorBeats[1].GetProperty("thread_id").GetString();
        JsonElement orderBeat = beats.Single(b => b.GetProperty("storylet_id").GetString() == "custom_order_board");
        string orderThread = orderBeat.GetProperty("thread_id").GetString();
        Assert.True(orderBeat.GetProperty("actions")[0].GetProperty("requires_order_payload").GetBoolean());

        // Reject missing/unknown thread_id or action_id.
        using (JsonDocument notFoundDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = "sha256:ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
        })))
        {
            lzState = ExtractSingleLivingZoneState(notFoundDoc);
            Assert.Equal("narrative_act:not_found", lzState.GetProperty("last_action_result").GetString());
        }

        // Reject order_payload_base64 on non-order action (including empty and whitespace strings).
        using (JsonDocument extraPayloadDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = secondFavorThread,
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
        })))
        {
            lzState = ExtractSingleLivingZoneState(extraPayloadDoc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument emptyOnNonOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = secondFavorThread,
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = "",
        })))
        {
            lzState = ExtractSingleLivingZoneState(emptyOnNonOrderDoc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument wsOnNonOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = secondFavorThread,
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = "   ",
        })))
        {
            lzState = ExtractSingleLivingZoneState(wsOnNonOrderDoc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        // Reject private 3rd-party cross-actor thread_id, cross-surface action_id, and invalid expected_revision JSON types.
        using (JsonDocument crossActorDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = vexPrivateThread,
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
        })))
        {
            lzState = ExtractSingleLivingZoneState(crossActorDoc);
            Assert.Equal("narrative_act:not_found", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument crossSurfaceDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            surface = "zone_radio",
            thread_id = secondFavorThread,
            action_id = "respond_to_favor",
            expected_revision = narrativeHost.HeadRevision,
        })))
        {
            lzState = ExtractSingleLivingZoneState(crossSurfaceDoc);
            Assert.Equal("narrative_act:not_found", lzState.GetProperty("last_action_result").GetString());
        }

        foreach (object badRev in new object[] { -1, 1.5, "1" })
        {
            using JsonDocument badRevDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
            {
                op = "narrative_act",
                thread_id = secondFavorThread,
                action_id = "respond_to_favor",
                expected_revision = badRev,
            }));
            lzState = ExtractSingleLivingZoneState(badRevDoc);
            Assert.Equal("narrative_act:missing_expected_revision", lzState.GetProperty("last_action_result").GetString());
        }

        // Disambiguate and execute the second favor thread cleanly (action + flushed capability outcome).
        ulong revBeforeFavor = narrativeHost.HeadRevision;
        using (JsonDocument okFavorDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = secondFavorThread,
            action_id = "respond_to_favor",
            expected_revision = revBeforeFavor,
        })))
        {
            lzState = ExtractSingleLivingZoneState(okFavorDoc);
            Assert.Equal($"narrative_act:ok:rev={revBeforeFavor + 1UL}", lzState.GetProperty("last_action_result").GetString());
            Assert.Equal(revBeforeFavor + 2UL, narrativeHost.HeadRevision);
            Assert.NotEmpty(narrativeHost.CaptureRunState().JournalBytes);
        }

        // Order action rejects missing and malformed Base64 payloads, then accepts valid Base64 payload.
        using (JsonDocument missingOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = orderThread,
            action_id = "accept_contract",
            expected_revision = narrativeHost.HeadRevision,
        })))
        {
            lzState = ExtractSingleLivingZoneState(missingOrderDoc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument badB64Doc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = orderThread,
            action_id = "accept_contract",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = "!!!not-base64!!!",
        })))
        {
            lzState = ExtractSingleLivingZoneState(badB64Doc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument wsOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = orderThread,
            action_id = "accept_contract",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = "   ",
        })))
        {
            lzState = ExtractSingleLivingZoneState(wsOrderDoc);
            Assert.Equal("narrative_act:invalid_order_payload", lzState.GetProperty("last_action_result").GetString());
        }

        using (JsonDocument oversizedOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = orderThread,
            action_id = "accept_contract",
            expected_revision = narrativeHost.HeadRevision,
            order_payload_base64 = Convert.ToBase64String(new byte[5000]),
        })))
        {
            lzState = ExtractSingleLivingZoneState(oversizedOrderDoc);
            Assert.Equal("narrative_act:rejected:action_rejected", lzState.GetProperty("last_action_result").GetString());
        }

        ulong revBeforeOrder = narrativeHost.HeadRevision;
        using (JsonDocument okOrderDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new
        {
            op = "narrative_act",
            thread_id = orderThread,
            action_id = "accept_contract",
            expected_revision = revBeforeOrder,
            order_payload_base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("order-manifest-42")),
        })))
        {
            lzState = ExtractSingleLivingZoneState(okOrderDoc);
            Assert.Equal($"narrative_act:ok:rev={revBeforeOrder + 1UL}", lzState.GetProperty("last_action_result").GetString());
            Assert.Equal(revBeforeOrder + 2UL, narrativeHost.HeadRevision);
            Assert.NotEmpty(narrativeHost.CaptureRunState().JournalBytes);
        }
    }

    [Fact]
    public void NarrativeHail_GuardsDockedAndBlank_AndDeliverHailsPersistsAcrossResetAndRunSave()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var dir = new TempSessionDir();

        using (var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("vex", "Vex", run.AeroFaction, zoneIndex: run.ZheZoneIndex),
            }))
        {
            SubjectId playerId = narrativeHost.LookupPilot("player");
            SubjectId vexId = narrativeHost.LookupPilot("vex");

            // Give vex a FavorCalledOrEvaporating InterceptHail beat.
            narrativeHost.SubmitPlay(NarrativeCommand.CreateCommitment(
                vexId,
                playerId,
                CommitmentKind.Obligation,
                new FictionalMinutes(5),
                null,
                Array.Empty<BoundPrecondition>(),
                new Statement("Settle freight escrow.")));
            narrativeHost.AdvanceTime(15u);

            Ship boundHauler = null;
            int binderCalls = 0;

            using var hamrHost = new AetheriaLivingZoneHamrHost(
                _assets,
                seed: 42,
                narrativeHost: narrativeHost,
                playerNarrativeSubject: playerId,
                narrativeBinder: (nh, world) =>
                {
                    binderCalls++;
                    boundHauler = world.Zone.Entities.OfType<Ship>()
                        .First(s => !ReferenceEquals(s, world.Player));
                    nh.BindEntity(boundHauler, vexId);
                });

            Assert.Equal(1, binderCalls);
            Ship initialPlayer = hamrHost.Player;
            Ship initialHauler = boundHauler;
            Assert.True(narrativeHost.TryGetBoundSubject(initialPlayer, out _));
            Assert.True(narrativeHost.TryGetBoundSubject(initialHauler, out _));

            // Test HamrDevOp.Reset: detaches old zone, evicts stale bindings, invokes narrativeBinder, preserves narrativeHost.
            hamrHost.ApplyDevOp(new HamrDevOp { Reset = true });
            Assert.Equal(2, binderCalls);
            Assert.False(narrativeHost.TryGetBoundSubject(initialPlayer, out _));
            Assert.False(narrativeHost.TryGetBoundSubject(initialHauler, out _));
            Assert.True(narrativeHost.TryGetBoundSubject(hamrHost.Player, out SubjectId reboundPlayer));
            Assert.Equal(playerId, reboundPlayer);
            Assert.True(narrativeHost.TryGetBoundSubject(boundHauler, out SubjectId reboundHauler));
            Assert.Equal(vexId, reboundHauler);

            HamrSession session = CreateHeadlessSession(hamrHost, dir.Path);
            int step = 1;
            JsonElement lzState;

            // Blank hail is refused.
            using (JsonDocument blankHail = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_hail", text = "   \t " })))
            {
                lzState = ExtractSingleLivingZoneState(blankHail);
                Assert.Equal("narrative_hail:blank_text", lzState.GetProperty("last_action_result").GetString());
            }

            // Undocked hail returns narrative_hail:pending_tick, then lowers once on next tick without feedback loops.
            ulong revBeforeHail = narrativeHost.HeadRevision;
            using (JsonDocument pendingHail = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_hail", text = "  Hold position, hauler.  " })))
            {
                lzState = ExtractSingleLivingZoneState(pendingHail);
                Assert.Equal("narrative_hail:pending_tick", lzState.GetProperty("last_action_result").GetString());
                Assert.Equal(revBeforeHail, narrativeHost.HeadRevision);
            }

            using (JsonDocument tickDoc = RunSessionCommand(hamrHost, session, step++, IntentCmd("Hold", 0.2)))
            {
                ExtractSingleLivingZoneState(tickDoc);
            }
            Assert.Equal(revBeforeHail + 1UL, narrativeHost.HeadRevision);
            Assert.Contains("Hold position, hauler.", hamrHost.Player.Messages.Keys);

            // Further ticks do not re-trigger PilotHailed.
            using (JsonDocument tickDoc2 = RunSessionCommand(hamrHost, session, step++, IntentCmd("Hold", 0.2)))
            {
                ExtractSingleLivingZoneState(tickDoc2);
            }
            Assert.Equal(revBeforeHail + 1UL, narrativeHost.HeadRevision);

            // Docked guard: dock player ship to nearest station, then narrative_hail refuses with narrative_hail:docked.
            OrbitalEntity station = hamrHost.Zone.Entities.OfType<OrbitalEntity>().First(s => s.DockingBays.Count > 0);
            Assert.NotNull(station.TryDock(hamrHost.Player));
            using (JsonDocument dockedHail = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_hail", text = "Docked hail" })))
            {
                lzState = ExtractSingleLivingZoneState(dockedHail);
                Assert.Equal("narrative_hail:docked", lzState.GetProperty("last_action_result").GetString());
            }
            Assert.True(station.TryUndock(hamrHost.Player, piloted: false));

            // narrative_deliver_hails delivers InterceptHail via Entity.SetMessage to bound NPC ship (excluding player) without firing PilotHailed.
            int pilotHailedEvents = 0;
            using IDisposable hailSub = hamrHost.Zone.PilotHailed.Subscribe(_ => pilotHailedEvents++);
            ulong revBeforeDeliver = narrativeHost.HeadRevision;

            using (JsonDocument deliverDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_deliver_hails" })))
            {
                lzState = ExtractSingleLivingZoneState(deliverDoc);
                Assert.Equal("narrative_deliver_hails:ok:count=1", lzState.GetProperty("last_action_result").GetString());
            }
            Assert.NotEmpty(boundHauler.Messages);
            Assert.Equal(0, pilotHailedEvents);
            Assert.Equal(revBeforeDeliver, narrativeHost.HeadRevision);

            // Second call returns count=0 (OncePerThread).
            using (JsonDocument deliverAgainDoc = RunSessionCommand(hamrHost, session, step++, CustomOpCmd(new { op = "narrative_deliver_hails" })))
            {
                lzState = ExtractSingleLivingZoneState(deliverAgainDoc);
                Assert.Equal("narrative_deliver_hails:ok:count=0", lzState.GetProperty("last_action_result").GetString());
            }

            // Persist AetherlightRunState via RunSave.Commit (narrativeHost outlives hamrHost).
            var emptyGame = new SavedGame
            {
                Factions = new[] { run.Cache.RefOf(run.ZheFaction) },
                HomeZones = new Dictionary<int, int> { { 0, 0 } },
                BossZones = new Dictionary<int, int>(),
                DiscoveredZones = new[] { 0 },
                VisitedZones = new[] { 0 },
                ActionBarBindings = Array.Empty<SavedActionBarBinding>(),
                Exit = -1,
                Seed = 42u,
            };
            RunSave.Commit(run.Cache, emptyGame, Array.Empty<SavedZone>(), new ProvenanceLedger(), narrativeHost.CaptureRunState());
        }

        // Reload in a fresh CultCache + AetherlightRunHost + AetheriaLivingZoneHamrHost: OncePerThread survives!
        using var reloadedCache = _assets.OpenMatchCache(run.RunPath);
        using var reloadedHost = AetherlightRunHost.Load(reloadedCache, run.Galaxy);
        SubjectId reloadedPlayerId = reloadedHost.LookupPilot("player");
        SubjectId reloadedVexId = reloadedHost.LookupPilot("vex");
        Ship reloadedHauler = null;

        using var dir2 = new TempSessionDir("aeth-al7b-reload-");
        using var reloadedHamr = new AetheriaLivingZoneHamrHost(
            _assets,
            seed: 42,
            narrativeHost: reloadedHost,
            playerNarrativeSubject: reloadedPlayerId,
            narrativeBinder: (nh, world) =>
            {
                reloadedHauler = world.Zone.Entities.OfType<Ship>()
                    .First(s => !ReferenceEquals(s, world.Player));
                nh.BindEntity(reloadedHauler, reloadedVexId);
            });
        HamrSession session2 = CreateHeadlessSession(reloadedHamr, dir2.Path);

        using (JsonDocument deliverAfterLoad = RunSessionCommand(reloadedHamr, session2, 1, CustomOpCmd(new { op = "narrative_deliver_hails" })))
        {
            JsonElement lz2 = ExtractSingleLivingZoneState(deliverAfterLoad);
            Assert.Equal("narrative_deliver_hails:ok:count=0", lz2.GetProperty("last_action_result").GetString());
        }
        Assert.Empty(reloadedHauler.Messages);
    }

    [Fact]
    public void DockedResetAndDispose_EvictAllBoundShipsAndPreserveCallerNarrativeHost()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: run.ZheZoneIndex),
                new RunPilotSeed("vex", "Vex", run.AeroFaction, zoneIndex: run.ZheZoneIndex),
            });

        SubjectId playerId = narrativeHost.LookupPilot("player");
        SubjectId vexId = narrativeHost.LookupPilot("vex");
        Ship boundHauler = null;
        int binderCalls = 0;

        var hamrHost = new AetheriaLivingZoneHamrHost(
            _assets,
            seed: 42,
            narrativeHost: narrativeHost,
            playerNarrativeSubject: playerId,
            narrativeBinder: (nh, world) =>
            {
                binderCalls++;
                boundHauler = world.Zone.Entities.OfType<Ship>()
                    .First(s => !ReferenceEquals(s, world.Player));
                nh.BindEntity(boundHauler, vexId);
            });

        try
        {
            hamrHost.SyncPauseState(true);
            hamrHost.ApplyDevOp(new HamrDevOp { CustomOp = "{\"op\":\"narrative_query\",\"surface\":\"zone_radio\"}" });
            var drainList = new List<string>();
            hamrHost.DrainEvents(drainList);

            List<OrbitalEntity> stations = hamrHost.Zone.Entities.OfType<OrbitalEntity>()
                .Where(s => s.DockingBays.Count > 0)
                .ToList();
            Ship oldPlayer = hamrHost.Player;
            Ship oldHauler = boundHauler;
            Assert.NotNull(stations[0].TryDock(oldPlayer));
            Assert.NotNull(stations[Math.Min(1, stations.Count - 1)].TryDock(oldHauler));

            // Reset while both player and bound NPC ship are docked.
            hamrHost.ApplyDevOp(new HamrDevOp { Reset = true });
            Assert.Equal(2, binderCalls);
            Assert.False(narrativeHost.TryGetBoundSubject(oldPlayer, out _));
            Assert.False(narrativeHost.TryGetBoundSubject(oldHauler, out _));
            Assert.True(narrativeHost.TryGetBoundSubject(hamrHost.Player, out SubjectId reboundPlayer));
            Assert.Equal(playerId, reboundPlayer);
            Assert.True(narrativeHost.TryGetBoundSubject(boundHauler, out SubjectId reboundHauler));
            Assert.Equal(vexId, reboundHauler);

            drainList.Clear();
            hamrHost.DrainEvents(drainList);
            string lzRaw = drainList.Single(e => e.StartsWith("living_zone_state:", StringComparison.Ordinal))
                .Substring("living_zone_state:".Length);
            using (JsonDocument doc = JsonDocument.Parse(lzRaw))
            {
                Assert.Equal("contract_board", doc.RootElement.GetProperty("narrative").GetProperty("last_surface").GetString());
            }

            // Dispose while player is docked again; caller-owned narrativeHost survives.
            Ship finalPlayer = hamrHost.Player;
            Ship finalHauler = boundHauler;
            OrbitalEntity dockStation = hamrHost.Zone.Entities.OfType<OrbitalEntity>().First(s => s.DockingBays.Count > 0);
            Assert.NotNull(dockStation.TryDock(finalPlayer));
            hamrHost.Dispose();

            Assert.False(narrativeHost.TryGetBoundSubject(finalPlayer, out _));
            Assert.False(narrativeHost.TryGetBoundSubject(finalHauler, out _));
            Assert.NotEmpty(narrativeHost.CaptureRunState().JournalBytes);
        }
        finally
        {
            hamrHost.Dispose();
        }
    }

    [Fact]
    public void BlownCoverDispossessionHail_DeliversWithoutFeedbackLoopsAndSurvivesReset()
    {
        using var run = new NarrativeRunFixture(_assets);
        using var dir = new TempSessionDir("aeth-al7b-bc-");

        using var narrativeHost = AetherlightRunHost.CreateForRun(
            run.Cache,
            run.Galaxy,
            pilots: new[]
            {
                new RunPilotSeed("player", "Kael", run.ZheFaction, zoneIndex: (run.ZheZoneIndex + 1) % run.Galaxy.Zones.Length),
                new RunPilotSeed("victim", "Mira", run.ZheFaction, zoneIndex: run.ZheZoneIndex, office: new OfficeName("harbor_master")),
                new RunPilotSeed("leaker", "Sable", run.AeroFaction, zoneIndex: run.ZheZoneIndex),
            },
            resources: new[] { "Apt 4B" });

        SubjectId playerId = narrativeHost.LookupPilot("player");
        SubjectId victimId = narrativeHost.LookupPilot("victim");
        SubjectId leakerId = narrativeHost.LookupPilot("leaker");
        SubjectId zheInst = narrativeHost.LookupFaction(run.Cache, run.ZheFaction);
        EntityId apt = narrativeHost.LookupResource("Apt 4B");

        narrativeHost.SubmitPlay(NarrativeCommand.BindDependency(victimId, DependencyTarget.Resource(apt)));
        narrativeHost.DeclareClaimedReputation(
            victimId,
            ReputationAspect.Discretion,
            "dis-apt-leak",
            "Leaked Manifest",
            new Statement("Slipped berth clearance."),
            deliverTo: new[] { leakerId, victimId });
        EntityId repFact = narrativeHost.Observer.GetKnowledge(leakerId).Knowledge
            .First(k => k.Statement.Value.Contains("Slipped berth", StringComparison.Ordinal))
            .Fact;
        narrativeHost.SubmitPlay(NarrativeCommand.CommunicateFact(leakerId, repFact, Audience.Colocated));
        narrativeHost.SubmitPlay(NarrativeCommand.ReleaseDependency(victimId, DependencyTarget.Resource(apt)));
        narrativeHost.SubmitPlay(NarrativeCommand.VacateOffice(zheInst, new OfficeName("harbor_master")));
        narrativeHost.SubmitPlay(NarrativeCommand.AdvancePressure(PressureSource.Subject(leakerId), victimId, 2u));

        Assert.Contains(
            narrativeHost.WeaveFor(victimId, DeliverySurface.InterceptHail),
            b => b.StoryletId.Value == "bc_dispossess_hail_default");
        Assert.Empty(narrativeHost.WeaveFor(playerId, DeliverySurface.InterceptHail));

        Ship npcShip = null;
        using var hamrHost = new AetheriaLivingZoneHamrHost(
            _assets,
            seed: 42,
            narrativeHost: narrativeHost,
            playerNarrativeSubject: playerId,
            narrativeBinder: (nh, world) =>
            {
                npcShip = world.Zone.Entities.OfType<Ship>()
                    .First(s => !ReferenceEquals(s, world.Player));
                nh.BindEntity(npcShip, victimId);
            });

        HamrSession session = CreateHeadlessSession(hamrHost, dir.Path);
        int pilotHailedEvents = 0;
        using IDisposable hailSub = hamrHost.Zone.PilotHailed.Subscribe(_ => pilotHailedEvents++);

        using (JsonDocument deliverDoc = RunSessionCommand(hamrHost, session, 1, CustomOpCmd(new { op = "narrative_deliver_hails" })))
        {
            JsonElement lz = ExtractSingleLivingZoneState(deliverDoc);
            Assert.Equal("narrative_deliver_hails:ok:count=1", lz.GetProperty("last_action_result").GetString());
        }

        Assert.Equal(0, pilotHailedEvents);
        Assert.Empty(hamrHost.Player.Messages);
        Assert.Contains(npcShip.Messages.Keys, m => m.Contains("Apt 4B", StringComparison.Ordinal) && m.Contains("Slipped berth clearance.", StringComparison.Ordinal));

        // Reset preserves OncePerThread on narrativeHost; subsequent delivery emits count=0.
        hamrHost.ApplyDevOp(new HamrDevOp { Reset = true });
        using (JsonDocument afterResetDoc = RunSessionCommand(hamrHost, session, 2, CustomOpCmd(new { op = "narrative_deliver_hails" })))
        {
            JsonElement lz2 = ExtractSingleLivingZoneState(afterResetDoc);
            Assert.Equal("narrative_deliver_hails:ok:count=0", lz2.GetProperty("last_action_result").GetString());
        }
        Assert.Empty(npcShip.Messages);
    }

    [Fact]
    public void SourceHygiene_EnforcesAl7bNegativeChecksAndFfiFreeArenas()
    {
        string repoRoot = TestCatalog.FindRepoRoot();
        string bindingPath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "AetheriaNarrativeBinding.cs");
        string adapterPath = Path.Combine(repoRoot, "Assets", "Scripts", "ServerShared", "AetheriaEinheriAdapter.cs");
        string hamrHostPath = Path.Combine(repoRoot, "tools", "AetherDb", "Valhalla", "AetheriaLivingZoneHamrHost.cs");
        string tacticalHostPath = Path.Combine(repoRoot, "tools", "AetherDb", "Valhalla", "AetheriaTacticalHost.cs");

        string bindingSrc = File.ReadAllText(bindingPath);
        string adapterSrc = File.ReadAllText(adapterPath);
        string hamrHostSrc = File.ReadAllText(hamrHostPath);
        string tacticalHostSrc = File.ReadAllText(tacticalHostPath);

        var forbiddenHostCalls = new Regex(@"SubmitPlay|Bridge|Sifter");
        Assert.DoesNotMatch(forbiddenHostCalls, bindingSrc);
        Assert.DoesNotMatch(forbiddenHostCalls, adapterSrc);
        Assert.DoesNotMatch(forbiddenHostCalls, hamrHostSrc);

        Assert.DoesNotContain("ProvenanceLedger", bindingSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("Aetherlight", tacticalHostSrc, StringComparison.Ordinal);
    }
}
