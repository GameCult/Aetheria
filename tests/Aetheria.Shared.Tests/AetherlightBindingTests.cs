using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Aetheria.Aetherlight;
using MessagePack;
using Xunit;

public sealed class AetherlightBindingTests
{
    private static int _resolverInitialized;
    private static string _repoRoot;

    [ModuleInitializer]
    internal static void InitNativeResolver()
    {
        if (Interlocked.Exchange(ref _resolverInitialized, 1) != 0)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(AetherlightSystemBridge).Assembly, ResolveAetherlight);
    }

    private static IntPtr ResolveAetherlight(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "aetherlight", StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        string overridePath = Environment.GetEnvironmentVariable("AETHERLIGHT_NATIVE_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return NativeLibrary.Load(overridePath);
        }

        string root = FindRepoRoot();
        string fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "aetherlight.dll"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "libaetherlight.dylib"
                : "libaetherlight.so";

        string[] candidates =
        {
            Path.Combine(root, "native", "aetherlight", "target", "release", fileName),
            Path.Combine(root, "native", "aetherlight", "target", "debug", fileName),
            Path.Combine(root, "Assets", "Plugins", "x86_64", fileName),
        };

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return NativeLibrary.Load(candidates[i]);
            }
        }

        return IntPtr.Zero;
    }

    private static string FindRepoRoot()
    {
        if (_repoRoot != null)
        {
            return _repoRoot;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "native", "aetherlight", "Cargo.toml")))
            {
                _repoRoot = dir.FullName;
                return _repoRoot;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate native/aetherlight/Cargo.toml walking up from '{AppContext.BaseDirectory}'.");
    }

    [Fact]
    public void GoldenAl4Session_MatchesPinnedLtHash16AndExportDigests()
    {
        Assert.Equal(1u, AetherlightSystemBridge.AbiVersion());

        var stationKey = new ImportKey("aetheria.installation", "station-alpha");
        var pilotKey = new ImportKey("aetheria.pilot", "pilot-1");
        var brokerKey = new ImportKey("aetheria.npc", "broker-1");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "AL4 Golden",
            grammar: null,
            declarations: new[]
            {
                GenesisDeclaration.Place(
                    new DraftHandle("station"),
                    "Station Alpha",
                    container: null,
                    key: PlaceKey.Installation("station-alpha")),
                GenesisDeclaration.Affordance(
                    new DraftHandle("dispatch_order"),
                    new AffordanceKindName("dispatch_order"),
                    outcomeBands: new[] { new OutcomeBand(1) },
                    carriesSpeech: false,
                    carriesOrder: true),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "The Pilot",
                    SubjectKind.Person,
                    affordances: new[]
                    {
                        Ref<AffordanceId>.Draft(new DraftHandle("dispatch_order")),
                        Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")),
                    },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: pilotKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("broker"),
                    "The Broker",
                    SubjectKind.Person,
                    affordances: new[]
                    {
                        Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")),
                    },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: brokerKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("guild"),
                    "The Harbour Guild",
                    SubjectKind.Institution),
            },
            operations: new[]
            {
                GenesisOp.OpenForum(
                    new GrievanceKindName("salvage_dispute"),
                    Ref<SubjectId>.Draft(new DraftHandle("guild")),
                    GenesisAuthorityTarget.PlaceSubtree(Ref<EntityId>.Draft(new DraftHandle("station")))),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out CreationReceipt creation);
        Assert.False(creation.WorldId.IsEmpty);

        var stationTarget = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found);
        var pilotTarget = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(pilotKey).Found);
        var brokerTarget = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(brokerKey).Found);
        EntityId station = stationTarget.Id;
        SubjectId pilot = pilotTarget.Id;
        SubjectId broker = brokerTarget.Id;

        var recKey = new ImportKey("aetheria.record", "econ-rec-001");
        var repKey = new ImportKey("aetheria.reputation", $"{pilot.Value:D}/cap/salvage-01");

        bridge.Submit(
            0,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    label: "Economy Manifest",
                    statement: new Statement("Manifest 001 cleared harbour tariff."),
                    standing: FactBatchStanding.Canonical("njordr:receipt:001"),
                    confidence: Confidence.Certain,
                    handle: new DraftHandle("econ"),
                    key: FactKey.EconomyRecord("econ-rec-001"),
                    evidence: new[] { "njordr:receipt:001" },
                    witnessAt: station),
                new FactBatchItem(
                    label: "Capability Rep",
                    statement: new Statement("Pilot docked clean in zero-G crosswind."),
                    standing: FactBatchStanding.Claimed(broker),
                    confidence: Confidence.Believed,
                    handle: new DraftHandle("rep"),
                    key: FactKey.Reputation(pilot, ReputationAspect.Capability, "salvage-01"),
                    deliverTo: new[] { broker }),
            }));

        Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(recKey).Found);
        Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(repKey).Found);

        ObserverSnapshot pilotSnap = bridge.Observer.GetKnowledge(pilot);
        AffordanceId dispatchOrder = pilotSnap.Affordances.Single(a => a.Kind.Value == "dispatch_order").Id;

        bridge.Submit(
            1,
            NarrativeCommand.Act(
                actor: pilot,
                affordance: dispatchOrder,
                orderPayload: new byte[] { 0x01, 0x02, 0x03, 0x04 }));

        bridge.Submit(
            2,
            NarrativeCommand.CreateCommitment(
                subject: pilot,
                counterparty: broker,
                kind: CommitmentKind.Obligation,
                due: new FictionalMinutes(10),
                period: null,
                checks: Array.Empty<BoundPrecondition>(),
                statement: new Statement("Deliver salvage cut to Broker.")));

        bridge.Submit(3, NarrativeCommand.AdvanceTime(15));

        DeltaBatch deltas = bridge.PullDeltas(0, 512);
        Assert.Equal(5, deltas.Commits.Count);
        Assert.Equal(5UL, deltas.NextRevision);
        Assert.False(deltas.HasMore);

        byte[] exported = bridge.Export();
        var computedLines = new List<string>(6);
        foreach (CommitDelta commit in deltas.Commits)
        {
            computedLines.Add($"{commit.Revision} {commit.StateDigest} {commit.CommitDigest}");
        }
        computedLines.Add($"export {Sha256Prefixed(exported)}");

        string fixturePath = Path.Combine(FindRepoRoot(), "native", "aetherlight", "fixtures", "golden_al4.digests");
        string[] expectedLines = File.ReadAllLines(fixturePath);
        Assert.Equal(expectedLines, computedLines);
    }

    [Fact]
    public void CreateOpenExport_RoundtripsAndRefusesHeadMismatch()
    {
        var pilotKey = new ImportKey("aetheria.pilot", "roundtrip-pilot");
        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Roundtrip World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("dock"), "Dock", key: PlaceKey.Installation("dock-1")),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")) },
                    position: Ref<EntityId>.Draft(new DraftHandle("dock")),
                    importKey: pilotKey),
            });

        byte[] exported;
        HeadSnapshot headAfterTick;
        SubjectId pilot;
        using (AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out CreationReceipt receipt))
        {
            Assert.False(receipt.WorldId.IsEmpty);
            pilot = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(pilotKey).Found).Id;
            bridge.Submit(0, NarrativeCommand.AdvanceTime(30));

            var repKey = FactKey.Reputation(pilot, ReputationAspect.Discretion, "dock-silent");
            bridge.Submit(
                1,
                NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new FactBatchItem(
                        "Rep Fact",
                        new Statement("Pilot kept silence."),
                        FactBatchStanding.Ruled,
                        Confidence.Certain,
                        key: repKey),
                }));

            var expectedRepLookup = new ImportKey("aetheria.reputation", $"{pilot.Value:D}/dis/dock-silent");
            Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(expectedRepLookup).Found);

            headAfterTick = bridge.Observer.GetHead();
            Assert.Equal(2UL, headAfterTick.Revision);
            Assert.Equal(30UL, headAfterTick.Now.Value);
            exported = bridge.Export();
        }

        using (AetherlightSystemBridge reopened = AetherlightSystemBridge.Open(
            exported,
            new OpenMeta(new ExpectedHead(headAfterTick.Revision, headAfterTick.StateDigest)),
            out HeadSnapshot reopenedHead))
        {
            Assert.Equal(headAfterTick.WorldId, reopenedHead.WorldId);
            Assert.Equal(headAfterTick.Revision, reopenedHead.Revision);
            Assert.Equal(headAfterTick.StateDigest, reopenedHead.StateDigest);
            Assert.Equal(headAfterTick.LastCommitDigest, reopenedHead.LastCommitDigest);
        }

        var wrongRevEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Open(
                exported,
                new OpenMeta(new ExpectedHead(headAfterTick.Revision + 1, headAfterTick.StateDigest)),
                out _));
        Assert.Equal(AlStatus.HeadMismatch, wrongRevEx.Status);

        var wrongDigestEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Open(
                exported,
                new OpenMeta(new ExpectedHead(headAfterTick.Revision, "sha256:0000")),
                out _));
        Assert.Equal(AlStatus.HeadMismatch, wrongDigestEx.Status);

        byte[] corrupt = (byte[])exported.Clone();
        corrupt[corrupt.Length / 2] ^= 0xff;
        var corruptEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Open(corrupt, new OpenMeta(), out _));
        Assert.Equal(AlStatus.CorruptJournal, corruptEx.Status);
    }

    [Fact]
    public void DeclareFactsBatchAndOrderAct_ReturnsReceiptAndBinRoundtrip()
    {
        var stationKey = new ImportKey("aetheria.installation", "batch-station");
        var pilotKey = new ImportKey("aetheria.pilot", "batch-pilot");
        var brokerKey = new ImportKey("aetheria.npc", "batch-broker");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Batch and Order World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("batch-station")),
                GenesisDeclaration.Affordance(
                    new DraftHandle("dispatch_order"),
                    new AffordanceKindName("dispatch_order"),
                    outcomeBands: new[] { new OutcomeBand(1) },
                    carriesSpeech: false,
                    carriesOrder: true),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    affordances: new[]
                    {
                        Ref<AffordanceId>.Draft(new DraftHandle("dispatch_order")),
                        Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")),
                    },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: pilotKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("broker"),
                    "Broker",
                    SubjectKind.Person,
                    affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")) },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: brokerKey),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId pilot = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(pilotKey).Found).Id;
        SubjectId broker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(brokerKey).Found).Id;

        var canonKey = new ImportKey("aetheria.record", "batch-canon");
        var claimKey = new ImportKey("aetheria.record", "batch-claim");
        var ruledKey = new ImportKey("aetheria.record", "batch-ruled");

        SubmitReceipt batchReceipt = bridge.Submit(
            0,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Canonical Fact",
                    new Statement("Dock fee paid."),
                    FactBatchStanding.Canonical("ev:dock:1"),
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("batch-canon"),
                    evidence: new[] { "ev:dock:1" },
                    deliverTo: new[] { pilot }),
                new FactBatchItem(
                    "Claimed Fact",
                    new Statement("Convoy spotted."),
                    FactBatchStanding.Claimed(broker),
                    Confidence.Doubted,
                    key: FactKey.EconomyRecord("batch-claim"),
                    deliverTo: new[] { broker }),
                new FactBatchItem(
                    "Ruled Fact",
                    new Statement("Lane declared restricted."),
                    FactBatchStanding.Ruled,
                    Confidence.Believed,
                    key: FactKey.EconomyRecord("batch-ruled"),
                    witnessAt: station),
            }));
        Assert.False(batchReceipt.EventId.HasValue);
        Assert.Null(batchReceipt.OrderPayloadDigest);

        EntityId claimFactId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(claimKey).Found).Id;
        ObserverSnapshot brokerBeforeComm = bridge.Observer.GetKnowledge(broker);
        KnowledgeView brokerClaimedEntry = brokerBeforeComm.Knowledge.Single(k => k.Fact == claimFactId);
        Assert.Equal(Confidence.Doubted, brokerClaimedEntry.Confidence);

        bridge.Submit(1, NarrativeCommand.CommunicateFact(broker, claimFactId, Audience.Colocated));

        ObserverSnapshot pilotAfterComm = bridge.Observer.GetKnowledge(pilot);
        KnowledgeView toldEntry = pilotAfterComm.Knowledge.Single(k => k.Fact == claimFactId);
        var toldSource = Assert.IsType<KnowledgeSourceView.ToldSource>(toldEntry.Source);
        Assert.Equal(broker, toldSource.By);
        Assert.Null(toldSource.Via);
        Assert.Equal(Confidence.Believed, toldEntry.Confidence);

        EntityId canonFactId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(canonKey).Found).Id;
        KnowledgeView evidencedEntry = pilotAfterComm.Knowledge.Single(k => k.Fact == canonFactId);
        Assert.IsType<KnowledgeSourceView.EvidencedSource>(evidencedEntry.Source);
        Assert.Equal(Confidence.Certain, evidencedEntry.Confidence);

        EntityId ruledFactId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(ruledKey).Found).Id;
        KnowledgeView witnessedEntry = pilotAfterComm.Knowledge.Single(k => k.Fact == ruledFactId);
        Assert.IsType<KnowledgeSourceView.WitnessedSource>(witnessedEntry.Source);
        Assert.Equal(Confidence.Believed, witnessedEntry.Confidence);

        AffordanceId dispatchAff = pilotAfterComm.Affordances.Single(a => a.Kind.Value == "dispatch_order").Id;
        byte[] orderBytes = { 0xca, 0xfe, 0xba, 0xbe, 0x00, 0x01 };
        SubmitReceipt actReceipt = bridge.Submit(
            2,
            NarrativeCommand.Act(pilot, dispatchAff, orderPayload: orderBytes));

        Assert.True(actReceipt.EventId.HasValue);
        Assert.Equal(Sha256Prefixed(orderBytes), actReceipt.OrderPayloadDigest);

        DeltaBatch deltas = bridge.PullDeltas(3, 16);
        CommitDelta actedCommit = Assert.Single(deltas.Commits);
        var acted = Assert.IsType<CommitEffect.ActedEffect>(actedCommit.Effect);
        Assert.Equal(actReceipt.EventId.Value, acted.EventId);
        Assert.Equal(actReceipt.OrderPayloadDigest, acted.OrderPayloadDigest);
        Assert.Equal(orderBytes, acted.Invocation.OrderPayload);
    }

    [Fact]
    public void ObserverKnowledge_IsSubjectSymmetricAndTypeIsolated()
    {
        var stationKey = new ImportKey("aetheria.installation", "sym-station");
        var pilotKey = new ImportKey("aetheria.pilot", "sym-pilot");
        var brokerKey = new ImportKey("aetheria.npc", "sym-broker");

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Symmetry World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("station"), "Station", key: PlaceKey.Installation("sym-station")),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")) },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: pilotKey),
                GenesisDeclaration.Subject(
                    new DraftHandle("broker"),
                    "Broker",
                    SubjectKind.Person,
                    affordances: new[] { Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")) },
                    position: Ref<EntityId>.Draft(new DraftHandle("station")),
                    importKey: brokerKey),
            },
            operations: new[]
            {
                GenesisOp.CreateCommitment(
                    Ref<SubjectId>.Draft(new DraftHandle("pilot")),
                    Ref<SubjectId>.Draft(new DraftHandle("broker")),
                    CommitmentKind.Obligation,
                    new FictionalMinutes(100),
                    null,
                    Array.Empty<GenesisPreconditionRef>(),
                    new Statement("Deliver manifest to Broker.")),
            });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        EntityId station = Assert.IsType<ImportKeyTarget.PlaceTarget>(bridge.LookupImportKey(stationKey).Found).Id;
        SubjectId pilot = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(pilotKey).Found).Id;
        SubjectId broker = Assert.IsType<ImportKeyTarget.SubjectTarget>(bridge.LookupImportKey(brokerKey).Found).Id;

        bridge.Submit(
            0,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Ruled Law",
                    new Statement("Harbour speed limit is 5 m/s."),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    witnessAt: station),
            }));

        AetherlightObserverView observer = bridge.Observer;
        ObserverSnapshot pilotSnap = observer.GetKnowledge(pilot);
        ObserverSnapshot brokerSnap = observer.GetKnowledge(broker);

        Assert.Equal(pilot, pilotSnap.SubjectId);
        Assert.Equal(broker, brokerSnap.SubjectId);
        Assert.Equal(station, pilotSnap.Position);
        Assert.Equal(station, brokerSnap.Position);

        Assert.Single(pilotSnap.CommitmentsOwedBySelf);
        Assert.Empty(pilotSnap.FavorsOwedToSelf);
        Assert.Empty(brokerSnap.CommitmentsOwedBySelf);
        FavorView favor = Assert.Single(brokerSnap.FavorsOwedToSelf);
        Assert.Equal(pilot, favor.Promisor);

        // ObserverSnapshot maps Ruled -> Canonical.
        KnowledgeView pilotKnown = Assert.Single(pilotSnap.Knowledge);
        KnowledgeView brokerKnown = Assert.Single(brokerSnap.Knowledge);
        Assert.IsType<FactStandingView.CanonicalStanding>(pilotKnown.Standing);
        Assert.IsType<FactStandingView.CanonicalStanding>(brokerKnown.Standing);

        // Compile-time / public-API type isolation boundary checks on AetherlightObserverView.
        Type obsType = typeof(AetherlightObserverView);
        Assert.True(obsType.IsSealed);
        Assert.Equal(typeof(object), obsType.BaseType);
        Assert.Empty(obsType.GetInterfaces());
        Assert.Empty(obsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        string[] forbiddenNames = { "System", "Submit", "Export", "PullDeltas", "SafeHandle", "IDisposable", "AetherlightSystemBridge", "Dispose" };
        foreach (MemberInfo member in obsType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            foreach (string forbidden in forbiddenNames)
            {
                Assert.DoesNotContain(forbidden, member.Name, StringComparison.OrdinalIgnoreCase);
            }

            if (member is FieldInfo fi)
            {
                Assert.DoesNotContain("SystemBridge", fi.FieldType.Name, StringComparison.Ordinal);
                Assert.False(typeof(SafeHandle).IsAssignableFrom(fi.FieldType));
                Assert.False(typeof(IDisposable).IsAssignableFrom(fi.FieldType) && fi.FieldType == typeof(AetherlightSystemBridge));
            }
            else if (member is PropertyInfo pi)
            {
                Assert.NotEqual(typeof(AetherlightSystemBridge), pi.PropertyType);
                Assert.False(typeof(SafeHandle).IsAssignableFrom(pi.PropertyType));
            }
            else if (member is MethodInfo mi)
            {
                Assert.NotEqual(typeof(AetherlightSystemBridge), mi.ReturnType);
                Assert.False(typeof(SafeHandle).IsAssignableFrom(mi.ReturnType));
                foreach (ParameterInfo p in mi.GetParameters())
                {
                    Assert.NotEqual(typeof(AetherlightSystemBridge), p.ParameterType);
                    Assert.False(typeof(SafeHandle).IsAssignableFrom(p.ParameterType));
                }
            }
        }
    }

    [Fact]
    public void PullDeltas_PaginatesFromRev0HandlesTailAndStripsEvidenceRef()
    {
        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Delta World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("p1"), "Place One"),
                GenesisDeclaration.Resource(new DraftHandle("ore"), "Iron Ore"),
                GenesisDeclaration.Subject(
                    new DraftHandle("s1"),
                    "Subject One",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("p1"))),
            },
            operations: new[]
            {
                GenesisOp.Admit(
                    Ref<SubjectId>.Draft(new DraftHandle("s1")),
                    Ref<EntityId>.Draft(new DraftHandle("ore")),
                    10,
                    "ev:ore:1"),
            },
            evidence: new[] { "ev:ore:1" });

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        bridge.Submit(
            0,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Ruled Fact",
                    new Statement("Gravity is real."),
                    FactBatchStanding.Ruled,
                    Confidence.Certain),
            }));
        bridge.Submit(1, NarrativeCommand.AdvanceTime(5));
        bridge.Submit(2, NarrativeCommand.AdvanceTime(10));

        DeltaBatch page1 = bridge.PullDeltas(0, 2);
        Assert.Equal(2, page1.Commits.Count);
        Assert.Equal(0UL, page1.Commits[0].Revision);
        Assert.Equal(1UL, page1.Commits[1].Revision);
        Assert.Equal(2UL, page1.NextRevision);
        Assert.True(page1.HasMore);

        var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(page1.Commits[0].Effect);
        Assert.IsType<ResolvedOp.AdmitOp>(Assert.Single(created.Resolved.Operations));

        var patchAdmitted = Assert.IsType<CommitEffect.PatchAdmittedEffect>(page1.Commits[1].Effect);
        ResolvedFact ruledFact = Assert.Single(patchAdmitted.Resolved.Facts);
        Assert.IsType<FactStandingView.RuledStanding>(ruledFact.Standing);

        // EvidenceRef is absent across DeltaBatch wire payload.
        string page1Json = MessagePackSerializer.ConvertToJson(AetherlightCodec.Encode(page1), AetherlightCodec.Options);
        Assert.DoesNotContain("ev:ore:1", page1Json, StringComparison.Ordinal);

        DeltaBatch page2 = bridge.PullDeltas(page1.NextRevision, 2);
        Assert.Equal(2, page2.Commits.Count);
        Assert.Equal(2UL, page2.Commits[0].Revision);
        Assert.Equal(3UL, page2.Commits[1].Revision);
        Assert.Equal(4UL, page2.NextRevision);
        Assert.False(page2.HasMore);

        // from_revision == total returns valid empty Ok with has_more=false.
        DeltaBatch tail = bridge.PullDeltas(4, 10);
        Assert.Empty(tail.Commits);
        Assert.Equal(4UL, tail.NextRevision);
        Assert.False(tail.HasMore);

        // from_revision > total throws BadInput.
        var pastEndEx = Assert.Throws<AetherlightException>(() => bridge.PullDeltas(5, 10));
        Assert.Equal(AlStatus.BadInput, pastEndEx.Status);

        // max_commits 0 or 513 throws BadInput.
        var zeroMaxEx = Assert.Throws<AetherlightException>(() => bridge.PullDeltas(0, 0));
        Assert.Equal(AlStatus.BadInput, zeroMaxEx.Status);

        var overMaxEx = Assert.Throws<AetherlightException>(() => bridge.PullDeltas(0, 513));
        Assert.Equal(AlStatus.BadInput, overMaxEx.Status);
    }

    [Fact]
    public void ErrorPropagation_BadInputNotCanonicalActionRejectedPatchRejected()
    {
        // 1. Malformed / array-encoded / duplicate-key frames via raw CallGate -> BadInput / NotCanonical.
        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Error Propagation World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("p1"), "Origin", key: PlaceKey.Installation("err-p1")),
                GenesisDeclaration.Place(new DraftHandle("p2"), "Dest", key: PlaceKey.Installation("err-p2")),
                GenesisDeclaration.Route(
                    new DraftHandle("r1"),
                    "Airlock",
                    Ref<EntityId>.Draft(new DraftHandle("p1")),
                    Ref<EntityId>.Draft(new DraftHandle("p2")),
                    AccessKind.Public,
                    cost: 1),
                GenesisDeclaration.Affordance(
                    new DraftHandle("order_aff"),
                    new AffordanceKindName("dispatch_order"),
                    outcomeBands: new[] { new OutcomeBand(1) },
                    carriesOrder: true),
                GenesisDeclaration.Subject(
                    new DraftHandle("pilot"),
                    "Pilot",
                    SubjectKind.Person,
                    affordances: new[]
                    {
                        Ref<AffordanceId>.Draft(new DraftHandle("order_aff")),
                        Ref<AffordanceId>.Draft(new DraftHandle("ghostlight.affordance.speak")),
                    },
                    position: Ref<EntityId>.Draft(new DraftHandle("p1")),
                    importKey: new ImportKey("aetheria.pilot", "err-pilot")),
            },
            operations: new[]
            {
                GenesisOp.CloseRoute(Ref<EdgeId>.Draft(new DraftHandle("r1"))),
            });

        // Empty genesis -> PatchRejected with NoCanonicalChange (and NoDecisionSubject).
        var emptyGenesisEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Create(new GenesisRequest(new PrincipalId("owner@example.test"), "Empty"), out _));
        Assert.Equal(AlStatus.PatchRejected, emptyGenesisEx.Status);
        Assert.Contains(emptyGenesisEx.PatchMismatches, m => m.Kind == "no_canonical_change");
        Assert.Contains(emptyGenesisEx.PatchMismatches, m => m.Kind == "no_decision_subject");
        Assert.Empty(emptyGenesisEx.ActionMismatches);

        // UnresolvedDraft & RouteSelfLoop -> polymorphic PatchSite / PatchReferent / PatchRefKind.
        var unresolvedEx = Assert.Throws<AetherlightException>(() =>
            AetherlightSystemBridge.Create(
                new GenesisRequest(
                    new PrincipalId("owner@example.test"),
                    "Broken Refs",
                    declarations: new[]
                    {
                        GenesisDeclaration.Subject(
                            new DraftHandle("s1"),
                            "S1",
                            SubjectKind.Person,
                            position: Ref<EntityId>.Draft(new DraftHandle("missing_place"))),
                        GenesisDeclaration.Place(new DraftHandle("loop_place"), "Loop"),
                        GenesisDeclaration.Route(
                            new DraftHandle("self_route"),
                            "Self",
                            Ref<EntityId>.Draft(new DraftHandle("loop_place")),
                            Ref<EntityId>.Draft(new DraftHandle("loop_place")),
                            AccessKind.Public,
                            1),
                    }),
                out _));
        Assert.Equal(AlStatus.PatchRejected, unresolvedEx.Status);
        PatchMismatch unresolved = Assert.Single(unresolvedEx.PatchMismatches, m => m.Kind == "unresolved_draft");
        var declSite = Assert.IsType<PatchSite.DeclarationSite>(unresolved.Site);
        Assert.Equal("s1", declSite.At.Value);
        var draftRef = Assert.IsType<PatchReferent.DraftReferent>(unresolved.Referent);
        Assert.Equal("missing_place", draftRef.Handle.Value);
        var expectedPlace = Assert.IsType<PatchRefKind.EntityRefKind>(unresolved.Expected);
        Assert.Equal(EntityKind.Place, expectedPlace.Kind);
        Assert.Contains("unresolved_draft", unresolved.DetailJson, StringComparison.Ordinal);

        PatchMismatch selfLoop = Assert.Single(unresolvedEx.PatchMismatches, m => m.Kind == "route_self_loop");
        Assert.Equal("self_route", Assert.IsType<PatchReferent.DraftReferent>(selfLoop.Referent).Handle.Value);

        using AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        SubjectId pilot = Assert.IsType<ImportKeyTarget.SubjectTarget>(
            bridge.LookupImportKey(new ImportKey("aetheria.pilot", "err-pilot")).Found).Id;
        EntityId p1 = Assert.IsType<ImportKeyTarget.PlaceTarget>(
            bridge.LookupImportKey(new ImportKey("aetheria.installation", "err-p1")).Found).Id;

        ObserverSnapshot pilotSnap = bridge.Observer.GetKnowledge(pilot);
        AffordanceId orderAff = pilotSnap.Affordances.Single(a => a.Kind.Value == "dispatch_order").Id;
        AffordanceId speakAff = pilotSnap.Affordances.Single(a => a.Kind.Value == "speak").Id;

        // Raw malformed/array/dup-key frames against al_create / al_submit.
        AetherlightCallGate.Create(new byte[] { 0xc1 }, out AlCallResult badRes);
        Assert.Equal(AlStatus.BadInput, AetherlightException.FromCallResult(badRes).Status);

        byte[] arraySubmit = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteArrayHeader(2);
            w.Write(0UL);
            w.Write("invalid");
        });
        AetherlightCallGate.Create(arraySubmit, out AlCallResult arrayCreateRes);
        Assert.Equal(AlStatus.NotCanonical, AetherlightException.FromCallResult(arrayCreateRes).Status);

        byte[] dupKeyFrame = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(2);
            w.Write("owner");
            w.Write("a");
            w.Write("owner");
            w.Write("b");
        });
        AetherlightCallGate.Create(dupKeyFrame, out AlCallResult dupRes);
        AlStatus dupStatus = AetherlightException.FromCallResult(dupRes).Status;
        Assert.True(dupStatus == AlStatus.BadInput || dupStatus == AlStatus.NotCanonical);

        // ActionRejected: OrderRequired, OrderNotCarried, EmptyOrderPayload, OrderPayloadTooLarge.
        var orderReqEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(0, NarrativeCommand.Act(pilot, orderAff)));
        Assert.Equal(AlStatus.ActionRejected, orderReqEx.Status);
        Assert.Empty(orderReqEx.PatchMismatches);
        Assert.Equal(ActionMismatchKind.OrderRequired, Assert.Single(orderReqEx.ActionMismatches).Kind);

        var orderNotCarriedEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(0, NarrativeCommand.Act(pilot, speakAff, speech: new Statement("hi"), orderPayload: new byte[] { 1 })));
        Assert.Equal(AlStatus.ActionRejected, orderNotCarriedEx.Status);
        Assert.Equal(ActionMismatchKind.OrderNotCarried, Assert.Single(orderNotCarriedEx.ActionMismatches).Kind);

        var emptyOrderEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(0, NarrativeCommand.Act(pilot, orderAff, orderPayload: Array.Empty<byte>())));
        Assert.Equal(AlStatus.ActionRejected, emptyOrderEx.Status);
        Assert.Equal(ActionMismatchKind.EmptyOrderPayload, Assert.Single(emptyOrderEx.ActionMismatches).Kind);

        var tooLargeOrderEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(0, NarrativeCommand.Act(pilot, orderAff, orderPayload: new byte[4097])));
        Assert.Equal(AlStatus.ActionRejected, tooLargeOrderEx.Status);
        Assert.Equal(ActionMismatchKind.OrderPayloadTooLarge, Assert.Single(tooLargeOrderEx.ActionMismatches).Kind);

        // NoOperationEffect: closing an already-closed route post-genesis.
        DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        var created = Assert.IsType<CommitEffect.WorldCreatedEffect>(rev0.Commits[0].Effect);
        EdgeId routeId = Assert.Single(created.Resolved.Routes).EdgeId;

        var noOpEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(0, NarrativeCommand.SetRouteOpen(routeId, open: false)));
        Assert.Equal(AlStatus.PatchRejected, noOpEx.Status);
        PatchMismatch noOp = Assert.Single(noOpEx.PatchMismatches);
        Assert.Equal("no_operation_effect", noOp.Kind);
        Assert.Equal(0u, noOp.Operation);

        // ImportKeyHeld: duplicate ImportKey on post-genesis RegisterPlace.
        var dupImportEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(
                0,
                NarrativeCommand.RegisterPlace(
                    new DraftHandle("dup_place"),
                    "Dup Place",
                    key: PlaceKey.Installation("err-p1"))));
        Assert.Equal(AlStatus.PatchRejected, dupImportEx.Status);
        PatchMismatch held = Assert.Single(dupImportEx.PatchMismatches);
        Assert.Equal("import_key_held", held.Kind);
        Assert.Equal("dup_place", held.Handle.Value.Value);

        // WrongKind via existing Fact EntityId passed where Place EntityId is expected -> PatchSite + PatchRefName + PatchRefKind.
        var factKey = new ImportKey("aetheria.record", "wrong-kind-fact");
        bridge.Submit(
            0,
            NarrativeCommand.DeclareFactsBatch(new[]
            {
                new FactBatchItem(
                    "Wrong Kind Fact",
                    new Statement("Not a place."),
                    FactBatchStanding.Ruled,
                    Confidence.Certain,
                    key: FactKey.EconomyRecord("wrong-kind-fact")),
            }));
        EntityId factId = Assert.IsType<ImportKeyTarget.FactTarget>(bridge.LookupImportKey(factKey).Found).Id;

        var wrongKindEx = Assert.Throws<AetherlightException>(() =>
            bridge.Submit(
                1,
                NarrativeCommand.DeclareRoute(
                    new DraftHandle("bad_route"),
                    "Bad Route",
                    from: factId,
                    to: p1,
                    access: AccessKind.Public,
                    cost: 1)));
        Assert.Equal(AlStatus.PatchRejected, wrongKindEx.Status);
        PatchMismatch wrongKind = Assert.Single(wrongKindEx.PatchMismatches, m => m.Kind == "wrong_kind");
        Assert.Equal("bad_route", Assert.IsType<PatchSite.DeclarationSite>(wrongKind.Site).At.Value);
        var canonRef = Assert.IsType<PatchReferent.CanonicalReferent>(wrongKind.Referent);
        var entWrongRef = Assert.IsType<PatchRefName.EntityRef>(canonRef.Name);
        Assert.False(entWrongRef.Ref.IsDraft);
        Assert.Equal(factId, entWrongRef.Ref.ExistingId);
        Assert.Equal(EntityKind.Place, Assert.IsType<PatchRefKind.EntityRefKind>(wrongKind.Expected).Kind);
        Assert.Equal(EntityKind.Fact, Assert.IsType<PatchRefKind.EntityRefKind>(wrongKind.Actual).Kind);

        // ErrorDto with omitted patch_mismatches/action_mismatches normalizes to empty lists;
        // CustodyNotConserved and PatchSite.Operation decode losslessly.
        byte[] minimalErrBytes = WriteBytes(static (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write("status"); w.Write(1);
            w.Write("code"); w.Write("bad_input");
            w.Write("message"); w.Write("bad");
        });
        ErrorDto minimalErr = AetherlightCodec.Decode<ErrorDto>(minimalErrBytes);
        Assert.NotNull(minimalErr.PatchMismatches);
        Assert.Empty(minimalErr.PatchMismatches);
        Assert.NotNull(minimalErr.ActionMismatches);
        Assert.Empty(minimalErr.ActionMismatches);

        byte[] custodyAndOpBytes = WriteBytes((ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(4);
            w.Write("status"); w.Write(3);
            w.Write("code"); w.Write("patch_rejected");
            w.Write("message"); w.Write("rejected");
            w.Write("patch_mismatches");
            w.WriteArrayHeader(2);

            w.WriteMapHeader(2);
            w.Write("mismatch"); w.Write("custody_not_conserved");
            w.Write("resource");
            w.WriteMapHeader(2);
            w.Write("namespace"); w.Write("entity");
            w.Write("ref");
            w.WriteMapHeader(2);
            w.Write("ref"); w.Write("draft");
            w.Write("value"); w.Write("ore_draft");

            w.WriteMapHeader(3);
            w.Write("mismatch"); w.Write("unknown_canonical");
            w.Write("site");
            w.WriteMapHeader(2);
            w.Write("site"); w.Write("operation");
            w.Write("at"); w.Write(2U);
            w.Write("expected");
            w.WriteMapHeader(1);
            w.Write("namespace"); w.Write("affordance");
        });
        ErrorDto decodedCustody = AetherlightCodec.Decode<ErrorDto>(custodyAndOpBytes);
        Assert.Equal(2, decodedCustody.PatchMismatches.Count);
        var resRef = Assert.IsType<PatchReferent.CanonicalReferent>(decodedCustody.PatchMismatches[0].Resource);
        var entRef = Assert.IsType<PatchRefName.EntityRef>(resRef.Name);
        Assert.True(entRef.Ref.IsDraft);
        Assert.Equal("ore_draft", entRef.Ref.DraftHandle.Value);
        Assert.Equal(2u, Assert.IsType<PatchSite.OperationSite>(decodedCustody.PatchMismatches[1].Site).At);
        Assert.IsType<PatchRefKind.AffordanceRefKind>(decodedCustody.PatchMismatches[1].Expected);
    }

    [Fact]
    public void DisposedAndConcurrentAccess_FailLoudly()
    {
        MessagePackSerializerOptions defaultBefore = MessagePackSerializer.DefaultOptions;
        Assert.NotSame(AetherlightResolver.Instance, defaultBefore.Resolver);

        var genesis = new GenesisRequest(
            new PrincipalId("owner@example.test"),
            "Lifecycle World",
            declarations: new[]
            {
                GenesisDeclaration.Place(new DraftHandle("p1"), "Room", key: PlaceKey.Installation("life-p1")),
                GenesisDeclaration.Subject(
                    new DraftHandle("s1"),
                    "Actor",
                    SubjectKind.Person,
                    position: Ref<EntityId>.Draft(new DraftHandle("p1")),
                    importKey: new ImportKey("aetheria.pilot", "life-s1")),
            });

        AetherlightSystemBridge bridge = AetherlightSystemBridge.Create(genesis, out _);
        AetherlightObserverView observer = bridge.Observer;
        SubjectId actor = Assert.IsType<ImportKeyTarget.SubjectTarget>(
            bridge.LookupImportKey(new ImportKey("aetheria.pilot", "life-s1")).Found).Id;
        EntityId place = Assert.IsType<ImportKeyTarget.PlaceTarget>(
            bridge.LookupImportKey(new ImportKey("aetheria.installation", "life-p1")).Found).Id;

        using (bridge.EnterCallForTest())
        {
            Assert.Throws<InvalidOperationException>(() => observer.GetHead());
            Assert.Throws<InvalidOperationException>(() => observer.GetKnowledge(actor));
            Assert.Throws<InvalidOperationException>(() => bridge.Submit(0, NarrativeCommand.AdvanceTime(1)));
            Assert.Throws<InvalidOperationException>(() => bridge.Export());
            Assert.Throws<InvalidOperationException>(() => bridge.PullDeltas(0, 10));
            Assert.Throws<InvalidOperationException>(() => bridge.SubjectsAtPlace(place));
            Assert.Throws<InvalidOperationException>(() => bridge.LookupImportKey(new ImportKey("aetheria.pilot", "life-s1")));
            Assert.Throws<InvalidOperationException>(() => bridge.CheckGate(actor, Array.Empty<BoundPrecondition>()));
            Assert.Throws<InvalidOperationException>(() => bridge.CheckAffordance(actor, new AffordanceId(Guid.Empty)));
        }

        // Gate recovers cleanly after re-entrancy scope exits.
        Assert.Equal(0UL, observer.GetHead().Revision);

        bridge.Dispose();
        bridge.Dispose(); // Idempotent dispose.

        Assert.Throws<ObjectDisposedException>(() => observer.GetHead());
        Assert.Throws<ObjectDisposedException>(() => observer.GetKnowledge(actor));
        Assert.Throws<ObjectDisposedException>(() => bridge.Submit(0, NarrativeCommand.AdvanceTime(1)));
        Assert.Throws<ObjectDisposedException>(() => bridge.Export());
        Assert.Throws<ObjectDisposedException>(() => bridge.PullDeltas(0, 10));

        Assert.Same(defaultBefore, MessagePackSerializer.DefaultOptions);
    }

    private delegate void WriterAction(ref MessagePackWriter writer);

    private static byte[] WriteBytes(WriterAction write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        write(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private static string Sha256Prefixed(byte[] bytes)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(bytes);
            var sb = new StringBuilder("sha256:", 7 + hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }

            return sb.ToString();
        }
    }
}
