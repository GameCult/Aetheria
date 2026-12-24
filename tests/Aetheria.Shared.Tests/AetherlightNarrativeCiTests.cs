using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Aetheria.Aetherlight;
using Aetheria.Aetherlight.Sifter;
using Aetheria.Aetherlight.Weaver;
using Xunit;

public sealed class AetherlightNarrativeCiTests
{
    static AetherlightNarrativeCiTests()
    {
        AetherlightBindingTests.InitNativeResolver();
    }

    private static string RepoRoot => TestCatalog.FindRepoRoot();

    [Fact]
    public void LiveDemoTerminus_S0ToS3_WeavesRealBeatsWithZeroRejectionsAndRebuildParity()
    {
        var options = new NarrativeCiOptions(
            seeds: new[] { 1, 2 },
            ticks: 18,
            format: "text",
            strictStorylets: false);

        NarrativeCiReport report = NarrativeCiCommand.RunSuite(options, RepoRoot);

        ScenarioCoverageSummary[] demoRuns = report.Scenarios
            .Where(s => string.Equals(s.Kind, "demo-terminus", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, demoRuns.Length);

        for (int i = 0; i < demoRuns.Length; i++)
        {
            ScenarioCoverageSummary run = demoRuns[i];
            Assert.True(run.ProcessedCommits > 0, $"Expected commits > 0 on {run.Name}.");
            Assert.True(run.CompletedThreads > 0, $"Expected completed threads > 0 on {run.Name}.");
            Assert.True(run.WovenBeats > 0, $"Expected woven beats > 0 on {run.Name}.");
            Assert.True(
                run.PatternCounts[StarterPatternIds.FavorCalledOrEvaporating.Value] > 0u,
                $"Expected FavorCalledOrEvaporating to fire organically in {run.Name}.");
            Assert.Equal(0, run.EpistemicViolations);
            Assert.Equal(0, run.RebuildDriftCount);
            Assert.Equal(0L, run.EvictedPartials);
            Assert.Equal(0L, run.EvictedThreads);
            Assert.Equal(0, run.NjordrRejections);
            Assert.True(run.ConservationOk);
        }
    }

    [Fact]
    public void CoverageSuite_HitsAllPatternsSurfacesVoices_FlagsOnlyShadowedRepBoardDefault()
    {
        var options = new NarrativeCiOptions(
            seeds: new[] { 1, 2 },
            ticks: 18,
            format: "json",
            strictStorylets: false);

        NarrativeCiReport report = NarrativeCiCommand.RunSuite(options, RepoRoot);

        Assert.True(report.Passed, string.Join("; ", report.FailureReasons));
        Assert.Equal(51, report.TotalStorylets);
        Assert.Equal(50, report.ReachedStorylets);
        Assert.Equal(0, report.EpistemicViolations);
        Assert.Empty(report.EpistemicViolationDetails);
        Assert.Equal(0, report.RebuildDriftCount);
        Assert.Empty(report.RebuildDriftDetails);
        Assert.Equal(0L, report.EvictedPartials);
        Assert.Equal(0L, report.EvictedThreads);
        Assert.Equal(0, report.NjordrRejections);
        Assert.True(report.ConservationOk);

        Assert.Equal(5, report.PatternCounts.Count);
        Assert.All(report.PatternCounts.Values, count => Assert.True(count > 0u));

        Assert.Equal(4, report.SurfaceDistribution.Count);
        Assert.All(report.SurfaceDistribution.Values, count => Assert.True(count > 0u));

        Assert.Equal(5, report.VoiceDistribution.Count);
        Assert.All(report.VoiceDistribution.Values, count => Assert.True(count > 0u));

        DeadStoryletEntry dead = Assert.Single(report.DeadStorylets);
        Assert.Equal("rep_board_default", dead.StoryletId);
        Assert.Contains("shadowed", dead.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Capability", dead.Reason, StringComparison.Ordinal);
        Assert.Contains("Discretion", dead.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Determinism_RepeatedRuns_ProduceByteIdenticalReportAndDigest()
    {
        var stdoutA = new StringWriter();
        var stderrA = new StringWriter();
        int exitA = NarrativeCiCommand.Run(
            new[] { "ci", "--seeds", "1,2", "--ticks", "18", "--format", "json" },
            stdoutA,
            stderrA,
            RepoRoot,
            registerResolver: false);

        var stdoutB = new StringWriter();
        var stderrB = new StringWriter();
        int exitB = NarrativeCiCommand.Run(
            new[] { "ci", "--seeds", "1,2", "--ticks", "18", "--format", "json" },
            stdoutB,
            stderrB,
            RepoRoot,
            registerResolver: false);

        Assert.Equal(0, exitA);
        Assert.Equal(0, exitB);
        Assert.Equal(string.Empty, stderrA.ToString());
        Assert.Equal(string.Empty, stderrB.ToString());

        string jsonA = stdoutA.ToString();
        string jsonB = stdoutB.ToString();
        Assert.Equal(Encoding.UTF8.GetBytes(jsonA), Encoding.UTF8.GetBytes(jsonB));

        using JsonDocument doc = JsonDocument.Parse(jsonA);
        string digest = doc.RootElement.GetProperty("determinism_digest").GetString();
        Assert.NotNull(digest);
        Assert.StartsWith("sha256:", digest, StringComparison.Ordinal);
        Assert.Equal(7 + 64, digest.Length);

        var textOutA = new StringWriter();
        var textOutB = new StringWriter();
        Assert.Equal(0, NarrativeCiCommand.Run(
            new[] { "ci", "--seeds", "1", "--ticks", "18", "--format", "text" },
            textOutA,
            new StringWriter(),
            RepoRoot,
            registerResolver: false));
        Assert.Equal(0, NarrativeCiCommand.Run(
            new[] { "ci", "--seeds", "1", "--ticks", "18", "--format", "text" },
            textOutB,
            new StringWriter(),
            RepoRoot,
            registerResolver: false));
        Assert.Equal(Encoding.UTF8.GetBytes(textOutA.ToString()), Encoding.UTF8.GetBytes(textOutB.ToString()));
    }

    [Fact]
    public void Cli_InvalidFlagsReturn2_AndStrictStoryletsReturns1OnShadowedDefault()
    {
        string[][] invalidArgSets =
        {
            Array.Empty<string>(),
            new[] { "unknown" },
            new[] { "ci", "--bogus" },
            new[] { "ci", "--format", "xml" },
            new[] { "ci", "--ticks", "0" },
            new[] { "ci", "--seeds", "not-an-int" },
            new[] { "ci", "--seeds" },
        };

        foreach (string[] badArgs in invalidArgSets)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int code = NarrativeCiCommand.Run(badArgs, stdout, stderr, RepoRoot, registerResolver: false);
            Assert.Equal(2, code);
            Assert.NotEmpty(stderr.ToString());
        }

        string emptyDir = Path.Combine(Path.GetTempPath(), "aeth-ci-missing-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            bool found = NarrativeCiCommand.FindNativeLibraryPath(
                emptyDir,
                Path.Combine(emptyDir, "missing-override.dll"),
                out string resolved,
                out string[] searched);
            Assert.False(found);
            Assert.Null(resolved);
            Assert.Equal(4, searched.Length);
        }
        finally
        {
            Directory.Delete(emptyDir, recursive: true);
        }

        var strictOut = new StringWriter();
        var strictErr = new StringWriter();
        int strictCode = NarrativeCiCommand.Run(
            new[] { "ci", "--seeds", "1", "--ticks", "18", "--format", "json", "--strict-storylets" },
            strictOut,
            strictErr,
            RepoRoot,
            registerResolver: false);

        Assert.Equal(1, strictCode);
        Assert.Contains("rep_board_default", strictOut.ToString(), StringComparison.Ordinal);
        using JsonDocument doc = JsonDocument.Parse(strictOut.ToString());
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public void Negative_EpistemicVerifier_DetectsInjectedUnheldFactLeak()
    {
        var worldId = new WorldId(new Guid("90000000-0000-0000-0000-000000000001"));
        var observer = new SubjectId(new Guid("90000000-0000-0000-0000-000000000002"));
        var holder = new SubjectId(new Guid("90000000-0000-0000-0000-000000000003"));
        var secretFact = new EntityId(new Guid("90000000-0000-0000-0000-000000000004"));
        var missingCommitment = new CommitmentKey(new CommandId(new Guid("90000000-0000-0000-0000-000000000005")), 0u);

        var bindings = ThreadBindings.Create(
            new ThreadBindingEntry(SiftRole.Holder, RoleValue.Subject(holder)),
            new ThreadBindingEntry(SiftRole.Fact, RoleValue.Entity(secretFact)),
            new ThreadBindingEntry(SiftRole.Commitment, RoleValue.Commitment(missingCommitment)));

        var probePattern = new UnheldFactProbePattern(
            StarterPatternIds.DangerousKnowledgeLeverage,
            bindings,
            observer,
            secretFact);

        var sifter = new AetherlightDeltaSifter(new ISiftPattern[] { probePattern });
        sifter.Fold(new CommitDelta(0, worldId, "s0", "c0",
            new CommitEffect.WorldCreatedEffect(new PrincipalId("owner@example.test"), "Probe", new ResolvedPatch(null, null, null, null, null, null, null))));
        sifter.Fold(new CommitDelta(1, worldId, "s1", "c1",
            new CommitEffect.PatchAdmittedEffect(new ResolvedPatch(null, null, null, null, null, null, null))));

        DetectedArc arc = Assert.Single(sifter.GetRankedThreads());
        CausalReceipt receipt = CausalReceipt.FromArc(arc);
        var leakedBeat = new WovenBeat(
            observer,
            new StoryletId("lev_dock_default"),
            1u,
            DeliverySurface.DockDialogue,
            StoryletRepeatability.OncePerThread,
            FactionVoiceTag.Default,
            observer,
            receipt,
            "Leaked Title",
            "Leaked Body",
            Array.Empty<ProposedWeaverAction>(),
            null,
            3,
            true);

        // Snapshot holds NO knowledge and NO commitments -> verifier MUST flag unheld fact, commitment, and IsObservableBy.
        var uninformedSnap = new ObserverSnapshot(
            worldId,
            1UL,
            new FictionalMinutes(10),
            "s1",
            observer,
            "Bystander",
            SubjectKind.Person,
            null,
            false,
            null,
            null,
            null, null, null, null, null, null, null, null, null, null, null, null, null);

        IReadOnlyList<string> violations = NarrativeCiCommand.VerifyBeatEpistemically(
            leakedBeat,
            uninformedSnap,
            sifter,
            Confidence.Believed);

        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("TriggeringFact", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("TriggeringCommitment", StringComparison.Ordinal));
    }

    private sealed class UnheldFactProbePattern : ISiftPattern
    {
        private readonly ThreadBindings _bindings;
        private readonly SubjectId _observer;
        private readonly EntityId _fact;
        private bool _emitted;

        public PatternId Id { get; }
        public uint Version => 1u;
        public uint BaseWeight => 1000u;

        public UnheldFactProbePattern(
            PatternId id,
            ThreadBindings bindings,
            SubjectId observer,
            EntityId fact)
        {
            Id = id;
            _bindings = bindings;
            _observer = observer;
            _fact = fact;
        }

        public void ProcessCommit(CommitDelta commit, SiftPatternContext context)
        {
            if (commit.Revision < 1UL || _emitted)
            {
                return;
            }

            _emitted = true;
            context.CompleteThread(
                Id,
                Version,
                BaseWeight,
                commit.Revision,
                commit.Revision,
                new[] { commit.Revision },
                _bindings,
                new[]
                {
                    ObservableClause.DirectSubject(_observer),
                    ObservableClause.FactKnown(_fact),
                },
                specificity: 2,
                bonusScore: 0u,
                dedupKey: $"probe|{Id.Value}");
        }
    }
}
