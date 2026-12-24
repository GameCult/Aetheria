/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using GameCult.Njordr;
using GameCult.Valhalla;
using Al = Aetheria.Aetherlight;
using Als = Aetheria.Aetherlight.Sifter;
using Alw = Aetheria.Aetherlight.Weaver;
using Nj = GameCult.Njordr;

public sealed class NarrativeCiOptions
{
    public static readonly int[] DefaultSeeds = { 1, 2 };
    public const int DefaultTicks = 18;
    public const string DefaultFormat = "text";

    public IReadOnlyList<int> Seeds { get; }
    public int Ticks { get; }
    public string Format { get; }
    public bool StrictStorylets { get; }

    public NarrativeCiOptions(
        IReadOnlyList<int> seeds = null,
        int ticks = DefaultTicks,
        string format = DefaultFormat,
        bool strictStorylets = false)
    {
        IReadOnlyList<int> srcSeeds = seeds ?? DefaultSeeds;
        if (srcSeeds.Count == 0)
        {
            throw new ArgumentException("At least one seed is required.", nameof(seeds));
        }

        if (ticks < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ticks), ticks, "Ticks must be >= 1.");
        }

        if (!string.Equals(format, "text", StringComparison.Ordinal) &&
            !string.Equals(format, "json", StringComparison.Ordinal))
        {
            throw new ArgumentException("Format must be 'text' or 'json'.", nameof(format));
        }

        var copy = new int[srcSeeds.Count];
        for (int i = 0; i < srcSeeds.Count; i++)
        {
            copy[i] = srcSeeds[i];
        }

        Seeds = copy;
        Ticks = ticks;
        Format = format;
        StrictStorylets = strictStorylets;
    }
}

public sealed class DeadStoryletEntry
{
    [JsonPropertyName("storylet_id")]
    public string StoryletId { get; }

    [JsonPropertyName("pattern_id")]
    public string PatternId { get; }

    [JsonPropertyName("surface")]
    public string Surface { get; }

    [JsonPropertyName("voice")]
    public string Voice { get; }

    [JsonPropertyName("criterion_specificity")]
    public int CriterionSpecificity { get; }

    [JsonPropertyName("reason")]
    public string Reason { get; }

    public DeadStoryletEntry(
        string storyletId,
        string patternId,
        string surface,
        string voice,
        int criterionSpecificity,
        string reason)
    {
        StoryletId = storyletId;
        PatternId = patternId;
        Surface = surface;
        Voice = voice;
        CriterionSpecificity = criterionSpecificity;
        Reason = reason;
    }
}

public sealed class ScenarioCoverageSummary
{
    [JsonPropertyName("name")]
    public string Name { get; }

    [JsonPropertyName("kind")]
    public string Kind { get; }

    [JsonPropertyName("seed")]
    public int? Seed { get; }

    [JsonPropertyName("ticks")]
    public int? Ticks { get; }

    [JsonPropertyName("processed_commits")]
    public long ProcessedCommits { get; }

    [JsonPropertyName("completed_threads")]
    public int CompletedThreads { get; }

    [JsonPropertyName("woven_beats")]
    public int WovenBeats { get; }

    [JsonPropertyName("epistemic_violations")]
    public int EpistemicViolations { get; }

    [JsonPropertyName("rebuild_drift_count")]
    public int RebuildDriftCount { get; }

    [JsonPropertyName("live_partials")]
    public int LivePartials { get; }

    [JsonPropertyName("evicted_partials")]
    public long EvictedPartials { get; }

    [JsonPropertyName("expired_partials")]
    public long ExpiredPartials { get; }

    [JsonPropertyName("evicted_threads")]
    public long EvictedThreads { get; }

    [JsonPropertyName("njordr_rejections")]
    public int NjordrRejections { get; }

    [JsonPropertyName("conservation_ok")]
    public bool ConservationOk { get; }

    [JsonPropertyName("pattern_counts")]
    public IReadOnlyDictionary<string, uint> PatternCounts { get; }

    public ScenarioCoverageSummary(
        string name,
        string kind,
        int? seed,
        int? ticks,
        long processedCommits,
        int completedThreads,
        int wovenBeats,
        int epistemicViolations,
        int rebuildDriftCount,
        int livePartials,
        long evictedPartials,
        long expiredPartials,
        long evictedThreads,
        int njordrRejections,
        bool conservationOk,
        IReadOnlyDictionary<string, uint> patternCounts)
    {
        Name = name;
        Kind = kind;
        Seed = seed;
        Ticks = ticks;
        ProcessedCommits = processedCommits;
        CompletedThreads = completedThreads;
        WovenBeats = wovenBeats;
        EpistemicViolations = epistemicViolations;
        RebuildDriftCount = rebuildDriftCount;
        LivePartials = livePartials;
        EvictedPartials = evictedPartials;
        ExpiredPartials = expiredPartials;
        EvictedThreads = evictedThreads;
        NjordrRejections = njordrRejections;
        ConservationOk = conservationOk;
        PatternCounts = patternCounts;
    }
}

public sealed class NarrativeCiReport
{
    [JsonPropertyName("seeds")]
    public IReadOnlyList<int> Seeds { get; }

    [JsonPropertyName("ticks")]
    public int Ticks { get; }

    [JsonPropertyName("total_storylets")]
    public int TotalStorylets { get; }

    [JsonPropertyName("reached_storylets")]
    public int ReachedStorylets { get; }

    [JsonPropertyName("pattern_counts")]
    public IReadOnlyDictionary<string, uint> PatternCounts { get; }

    [JsonPropertyName("storylet_counts")]
    public IReadOnlyDictionary<string, uint> StoryletCounts { get; }

    [JsonPropertyName("dead_storylets")]
    public IReadOnlyList<DeadStoryletEntry> DeadStorylets { get; }

    [JsonPropertyName("surface_distribution")]
    public IReadOnlyDictionary<string, uint> SurfaceDistribution { get; }

    [JsonPropertyName("voice_distribution")]
    public IReadOnlyDictionary<string, uint> VoiceDistribution { get; }

    [JsonPropertyName("epistemic_violations")]
    public int EpistemicViolations { get; }

    [JsonPropertyName("epistemic_violation_details")]
    public IReadOnlyList<string> EpistemicViolationDetails { get; }

    [JsonPropertyName("rebuild_drift_count")]
    public int RebuildDriftCount { get; }

    [JsonPropertyName("rebuild_drift_details")]
    public IReadOnlyList<string> RebuildDriftDetails { get; }

    [JsonPropertyName("live_partials")]
    public int LivePartials { get; }

    [JsonPropertyName("evicted_partials")]
    public long EvictedPartials { get; }

    [JsonPropertyName("expired_partials")]
    public long ExpiredPartials { get; }

    [JsonPropertyName("evicted_threads")]
    public long EvictedThreads { get; }

    [JsonPropertyName("njordr_rejections")]
    public int NjordrRejections { get; }

    [JsonPropertyName("conservation_ok")]
    public bool ConservationOk { get; }

    [JsonPropertyName("strict_storylets")]
    public bool StrictStorylets { get; }

    [JsonPropertyName("passed")]
    public bool Passed { get; }

    [JsonPropertyName("failure_reasons")]
    public IReadOnlyList<string> FailureReasons { get; }

    [JsonPropertyName("scenarios")]
    public IReadOnlyList<ScenarioCoverageSummary> Scenarios { get; }

    [JsonPropertyName("determinism_digest")]
    public string DeterminismDigest { get; }

    public NarrativeCiReport(
        IReadOnlyList<int> seeds,
        int ticks,
        int totalStorylets,
        int reachedStorylets,
        IReadOnlyDictionary<string, uint> patternCounts,
        IReadOnlyDictionary<string, uint> storyletCounts,
        IReadOnlyList<DeadStoryletEntry> deadStorylets,
        IReadOnlyDictionary<string, uint> surfaceDistribution,
        IReadOnlyDictionary<string, uint> voiceDistribution,
        int epistemicViolations,
        IReadOnlyList<string> epistemicViolationDetails,
        int rebuildDriftCount,
        IReadOnlyList<string> rebuildDriftDetails,
        int livePartials,
        long evictedPartials,
        long expiredPartials,
        long evictedThreads,
        int njordrRejections,
        bool conservationOk,
        bool strictStorylets,
        bool passed,
        IReadOnlyList<string> failureReasons,
        IReadOnlyList<ScenarioCoverageSummary> scenarios,
        string determinismDigest)
    {
        Seeds = seeds;
        Ticks = ticks;
        TotalStorylets = totalStorylets;
        ReachedStorylets = reachedStorylets;
        PatternCounts = patternCounts;
        StoryletCounts = storyletCounts;
        DeadStorylets = deadStorylets;
        SurfaceDistribution = surfaceDistribution;
        VoiceDistribution = voiceDistribution;
        EpistemicViolations = epistemicViolations;
        EpistemicViolationDetails = epistemicViolationDetails;
        RebuildDriftCount = rebuildDriftCount;
        RebuildDriftDetails = rebuildDriftDetails;
        LivePartials = livePartials;
        EvictedPartials = evictedPartials;
        ExpiredPartials = expiredPartials;
        EvictedThreads = evictedThreads;
        NjordrRejections = njordrRejections;
        ConservationOk = conservationOk;
        StrictStorylets = strictStorylets;
        Passed = passed;
        FailureReasons = failureReasons;
        Scenarios = scenarios;
        DeterminismDigest = determinismDigest;
    }
}

public static class NarrativeCiCommand
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        NewLine = "\n",
    };

    private static readonly Alw.DeliverySurface[] AllSurfaces =
    {
        Alw.DeliverySurface.ContractBoard,
        Alw.DeliverySurface.ZoneRadio,
        Alw.DeliverySurface.DockDialogue,
        Alw.DeliverySurface.InterceptHail,
    };

    private static readonly Alw.FactionVoiceTag[] AllVoices =
    {
        Alw.FactionVoiceTag.Default,
        Alw.FactionVoiceTag.CommercialSyndicate,
        Alw.FactionVoiceTag.IndustrialMilitant,
        Alw.FactionVoiceTag.ArtisanalHouse,
        Alw.FactionVoiceTag.FreelanceUnaffiliated,
    };

    private static readonly Als.PatternId[] AllStarterPatterns =
    {
        Als.StarterPatternIds.BlownCoverCareerRuin,
        Als.StarterPatternIds.FavorCalledOrEvaporating,
        Als.StarterPatternIds.DangerousKnowledgeLeverage,
        Als.StarterPatternIds.PredatorySqueezeEscalation,
        Als.StarterPatternIds.DiscretionOrCapabilityStreak,
    };

    private static int _resolverRegistered;
    private static int _scratchSeq;
    private static string _resolvedNativePath;

    public static int Run(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        string repoRoot = null,
        bool registerResolver = true)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        if (!TryParseArgs(args, out NarrativeCiOptions options, out string parseError))
        {
            stderr.WriteLine(parseError);
            stderr.WriteLine("usage: aetherdb narrative ci [--seeds <csv>] [--ticks <n>] [--format text|json] [--strict-storylets]");
            return 2;
        }

        string root;
        try
        {
            root = repoRoot ?? FindRepoRoot();
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Failed to locate repository root: {ex.Message}");
            return 2;
        }

        if (registerResolver && !EnsureNativeResolverRegistered(root, out string resolverError))
        {
            stderr.WriteLine(resolverError);
            return 2;
        }

        NarrativeCiReport report;
        try
        {
            report = RunSuite(options, root);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Narrative CI execution failed: {ex.Message}");
            return 1;
        }

        string rendered = string.Equals(options.Format, "json", StringComparison.Ordinal)
            ? RenderJson(report)
            : RenderText(report);

        stdout.Write(rendered);
        if (!rendered.EndsWith('\n'))
        {
            stdout.Write('\n');
        }

        return report.Passed ? 0 : 1;
    }

    internal static NarrativeCiReport RunSuite(NarrativeCiOptions options, string repoRoot)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(repoRoot)) throw new ArgumentException("Repo root cannot be empty.", nameof(repoRoot));

        Alw.StoryletCatalog catalog = Alw.StarterStorylets.CreateDefault();
        var patternCounts = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllStarterPatterns.Length; i++)
        {
            patternCounts[AllStarterPatterns[i].Value] = 0u;
        }

        var storyletCounts = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < catalog.Definitions.Count; i++)
        {
            storyletCounts[catalog.Definitions[i].Id.Value] = 0u;
        }

        var surfaceCounts = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllSurfaces.Length; i++)
        {
            surfaceCounts[AllSurfaces[i].ToString()] = 0u;
        }

        var voiceCounts = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllVoices.Length; i++)
        {
            voiceCounts[AllVoices[i].ToString()] = 0u;
        }

        var scenarios = new List<ScenarioCoverageSummary>();
        var epistemicDetails = new List<string>();
        var rebuildDriftDetails = new List<string>();

        int livePartials = 0;
        long evictedPartials = 0L;
        long expiredPartials = 0L;
        long evictedThreads = 0L;
        int njordrRejections = 0;
        bool conservationOk = true;

        int seq = Interlocked.Increment(ref _scratchSeq);
        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"aetheria-narrative-ci-{Environment.ProcessId}-{seq}")).FullName;

        try
        {
            string composedCatalogPath = AetherDb.ComposeBooted(repoRoot, scratchDir);
            AuthoredSettings authored = AuthoredSettings.Load(repoRoot);
            string startingHull = AetheriaNjordrWorld.ReadStartingHullName(repoRoot);
            IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
                AetheriaStrategicHost.CreateCatalogQuartermasterConfig(repoRoot).BaseBands;

            for (int i = 0; i < options.Seeds.Count; i++)
            {
                int seed = options.Seeds[i];
                ScenarioCoverageSummary demoSummary = RunDemoTerminusSoak(
                    repoRoot,
                    composedCatalogPath,
                    scratchDir,
                    authored,
                    startingHull,
                    baseBands,
                    seed,
                    options.Ticks,
                    catalog,
                    patternCounts,
                    storyletCounts,
                    surfaceCounts,
                    voiceCounts,
                    epistemicDetails,
                    rebuildDriftDetails);

                scenarios.Add(demoSummary);
                livePartials += demoSummary.LivePartials;
                evictedPartials += demoSummary.EvictedPartials;
                expiredPartials += demoSummary.ExpiredPartials;
                evictedThreads += demoSummary.EvictedThreads;
                njordrRejections += demoSummary.NjordrRejections;
                conservationOk &= demoSummary.ConservationOk;
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(scratchDir))
                {
                    Directory.Delete(scratchDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }

        var fixtureRunners = new Func<
            Alw.StoryletCatalog,
            SortedDictionary<string, uint>,
            SortedDictionary<string, uint>,
            SortedDictionary<string, uint>,
            SortedDictionary<string, uint>,
            List<string>,
            List<string>,
            ScenarioCoverageSummary>[]
        {
            RunFixtureA_BlownCoverResourceEntity,
            RunFixtureB_BlownCoverRouteEdge,
            RunFixtureC_DangerousKnowledgeLeverage,
            RunFixtureD_PredatorySqueezeEscalation,
            RunFixtureE_FavorCalledOrEvaporating,
            RunFixtureF_ReputationStreaks,
        };

        for (int i = 0; i < fixtureRunners.Length; i++)
        {
            ScenarioCoverageSummary summary = fixtureRunners[i](
                catalog,
                patternCounts,
                storyletCounts,
                surfaceCounts,
                voiceCounts,
                epistemicDetails,
                rebuildDriftDetails);
            scenarios.Add(summary);
            livePartials += summary.LivePartials;
            evictedPartials += summary.EvictedPartials;
            expiredPartials += summary.ExpiredPartials;
            evictedThreads += summary.EvictedThreads;
        }

        var deadStorylets = new List<DeadStoryletEntry>();
        int reachedStorylets = 0;
        foreach (Alw.StoryletDefinition def in catalog.Definitions.OrderBy(d => d.Id.Value, StringComparer.Ordinal))
        {
            uint count = storyletCounts[def.Id.Value];
            if (count > 0u)
            {
                reachedStorylets++;
            }
            else
            {
                string reason = ExplainDeadStorylet(def, catalog);
                deadStorylets.Add(new DeadStoryletEntry(
                    def.Id.Value,
                    def.PatternId.Value,
                    def.Surface.ToString(),
                    def.Voice.ToString(),
                    def.CriterionSpecificity,
                    reason));
            }
        }

        var failureReasons = new List<string>();
        foreach (KeyValuePair<string, uint> kvp in patternCounts)
        {
            if (kvp.Value == 0u)
            {
                failureReasons.Add($"Pattern '{kvp.Key}' fired 0 times.");
            }
        }

        foreach (KeyValuePair<string, uint> kvp in surfaceCounts)
        {
            if (kvp.Value == 0u)
            {
                failureReasons.Add($"Surface '{kvp.Key}' fired 0 times.");
            }
        }

        foreach (KeyValuePair<string, uint> kvp in voiceCounts)
        {
            if (kvp.Value == 0u)
            {
                failureReasons.Add($"Voice '{kvp.Key}' fired 0 times.");
            }
        }

        if (epistemicDetails.Count > 0)
        {
            failureReasons.Add($"Epistemic violations detected: {epistemicDetails.Count}.");
        }

        if (rebuildDriftDetails.Count > 0)
        {
            failureReasons.Add($"Sifter rebuild drift detected: {rebuildDriftDetails.Count}.");
        }

        if (evictedPartials > 0L)
        {
            failureReasons.Add($"Evicted partials > 0 ({evictedPartials}).");
        }

        if (evictedThreads > 0L)
        {
            failureReasons.Add($"Evicted threads > 0 ({evictedThreads}).");
        }

        if (njordrRejections > 0)
        {
            failureReasons.Add($"Njordr execution rejections > 0 ({njordrRejections}).");
        }

        if (!conservationOk)
        {
            failureReasons.Add("Njordr ledger conservation failed.");
        }

        if (options.StrictStorylets && deadStorylets.Count > 0)
        {
            string deadIds = string.Join(", ", deadStorylets.Select(d => d.StoryletId));
            failureReasons.Add($"Strict storylet gate failed; unreached storylets: {deadIds}.");
        }

        bool passed = failureReasons.Count == 0;

        var preDigestReport = new NarrativeCiReport(
            options.Seeds.ToArray(),
            options.Ticks,
            catalog.Definitions.Count,
            reachedStorylets,
            patternCounts,
            storyletCounts,
            deadStorylets,
            surfaceCounts,
            voiceCounts,
            epistemicDetails.Count,
            epistemicDetails,
            rebuildDriftDetails.Count,
            rebuildDriftDetails,
            livePartials,
            evictedPartials,
            expiredPartials,
            evictedThreads,
            njordrRejections,
            conservationOk,
            options.StrictStorylets,
            passed,
            failureReasons,
            scenarios,
            string.Empty);

        string canonicalJson = RenderJson(preDigestReport);
        string digest = ComputeSha256Prefixed(Utf8NoBom.GetBytes(canonicalJson));

        return new NarrativeCiReport(
            preDigestReport.Seeds,
            preDigestReport.Ticks,
            preDigestReport.TotalStorylets,
            preDigestReport.ReachedStorylets,
            preDigestReport.PatternCounts,
            preDigestReport.StoryletCounts,
            preDigestReport.DeadStorylets,
            preDigestReport.SurfaceDistribution,
            preDigestReport.VoiceDistribution,
            preDigestReport.EpistemicViolations,
            preDigestReport.EpistemicViolationDetails,
            preDigestReport.RebuildDriftCount,
            preDigestReport.RebuildDriftDetails,
            preDigestReport.LivePartials,
            preDigestReport.EvictedPartials,
            preDigestReport.ExpiredPartials,
            preDigestReport.EvictedThreads,
            preDigestReport.NjordrRejections,
            preDigestReport.ConservationOk,
            preDigestReport.StrictStorylets,
            preDigestReport.Passed,
            preDigestReport.FailureReasons,
            preDigestReport.Scenarios,
            digest);
    }

    internal static Alw.FactionVoiceTag MapDoctrineAxisToVoice(StrategicDoctrineAxis axis)
    {
        switch (axis)
        {
            case StrategicDoctrineAxis.Commercial:
                return Alw.FactionVoiceTag.CommercialSyndicate;
            case StrategicDoctrineAxis.IndustrialMilitant:
                return Alw.FactionVoiceTag.IndustrialMilitant;
            case StrategicDoctrineAxis.Artisanal:
                return Alw.FactionVoiceTag.ArtisanalHouse;
            case StrategicDoctrineAxis.Covert:
                return Alw.FactionVoiceTag.FreelanceUnaffiliated;
            default:
                return Alw.FactionVoiceTag.Default;
        }
    }

    internal static void DrainFromTickBridge(
        AetherlightTickBridge bridge,
        Als.AetherlightDeltaSifter sifter,
        ref ulong nextFromRevision,
        uint maxCommits = 512)
    {
        if (bridge == null) throw new ArgumentNullException(nameof(bridge));
        if (sifter == null) throw new ArgumentNullException(nameof(sifter));

        while (true)
        {
            Al.DeltaBatch batch = bridge.PullDeltas(nextFromRevision, maxCommits);
            if (batch.Commits.Count == 0)
            {
                break;
            }

            for (int i = 0; i < batch.Commits.Count; i++)
            {
                sifter.Fold(batch.Commits[i]);
            }

            nextFromRevision = batch.NextRevision;
            if (!batch.HasMore)
            {
                break;
            }
        }
    }

    internal static IReadOnlyList<string> VerifyBeatEpistemically(
        Alw.WovenBeat beat,
        Al.ObserverSnapshot snap,
        Als.AetherlightDeltaSifter sifter,
        Al.Confidence minConfidence)
    {
        if (beat == null) throw new ArgumentNullException(nameof(beat));
        if (snap == null) throw new ArgumentNullException(nameof(snap));
        if (sifter == null) throw new ArgumentNullException(nameof(sifter));

        var violations = new List<string>();
        Alw.CausalReceipt receipt = beat.CausalReceipt;

        if (beat.Observer != snap.SubjectId)
        {
            violations.Add($"Beat '{beat.StoryletId}' observer '{beat.Observer}' != snapshot subject '{snap.SubjectId}'.");
        }

        if (receipt.WorldId != snap.WorldId)
        {
            violations.Add($"Beat '{beat.StoryletId}' WorldId '{receipt.WorldId}' != snapshot WorldId '{snap.WorldId}'.");
        }

        if (snap.Retired)
        {
            violations.Add($"Retired subject '{snap.SubjectId}' received beat '{beat.StoryletId}'.");
        }

        if (snap.Revision < receipt.CompletedAtRevision)
        {
            violations.Add(
                $"Snapshot revision {snap.Revision} precedes beat '{beat.StoryletId}' CompletedAtRevision {receipt.CompletedAtRevision}.");
        }

        for (int i = 0; i < receipt.TriggeringFacts.Count; i++)
        {
            Al.EntityId factId = receipt.TriggeringFacts[i];
            bool knownAtConfidence = false;
            for (int k = 0; k < snap.Knowledge.Count; k++)
            {
                Al.KnowledgeView kv = snap.Knowledge[k];
                if (kv.Fact == factId && kv.Confidence >= minConfidence)
                {
                    knownAtConfidence = true;
                    break;
                }
            }

            if (!knownAtConfidence)
            {
                violations.Add(
                    $"Subject '{snap.SubjectId}' received beat '{beat.StoryletId}' without holding TriggeringFact '{factId}' at >= {minConfidence}.");
            }
        }

        if (receipt.TriggeringCommitment.HasValue)
        {
            Al.CommitmentKey ck = receipt.TriggeringCommitment.Value;
            bool holdsCommitment = false;
            for (int i = 0; i < snap.CommitmentsOwedBySelf.Count; i++)
            {
                if (snap.CommitmentsOwedBySelf[i].Key == ck)
                {
                    holdsCommitment = true;
                    break;
                }
            }

            if (!holdsCommitment)
            {
                for (int i = 0; i < snap.FavorsOwedToSelf.Count; i++)
                {
                    if (snap.FavorsOwedToSelf[i].Key == ck)
                    {
                        holdsCommitment = true;
                        break;
                    }
                }
            }

            if (!holdsCommitment)
            {
                violations.Add(
                    $"Subject '{snap.SubjectId}' received beat '{beat.StoryletId}' without holding TriggeringCommitment '{ck}'.");
            }
        }

        Als.DetectedArc matchingArc = null;
        IReadOnlyList<Als.DetectedArc> ranked = sifter.GetRankedThreads();
        for (int i = 0; i < ranked.Count; i++)
        {
            if (ranked[i].ThreadId == receipt.ThreadId)
            {
                matchingArc = ranked[i];
                break;
            }
        }

        if (matchingArc == null)
        {
            violations.Add($"Beat '{beat.StoryletId}' ThreadId '{receipt.ThreadId}' not found in sifter.");
        }
        else if (!matchingArc.IsObservableBy(snap, minConfidence))
        {
            violations.Add($"Beat '{beat.StoryletId}' failed DetectedArc.IsObservableBy for subject '{snap.SubjectId}'.");
        }

        return violations;
    }

    internal static IReadOnlyList<string> CompareSifterSnapshots(
        string scenarioName,
        Als.SifterSnapshot incremental,
        Als.SifterSnapshot rebuilt)
    {
        if (incremental == null) throw new ArgumentNullException(nameof(incremental));
        if (rebuilt == null) throw new ArgumentNullException(nameof(rebuilt));

        var drifts = new List<string>();
        if (incremental.WorldId != rebuilt.WorldId)
        {
            drifts.Add($"{scenarioName}: WorldId drift ({incremental.WorldId} vs {rebuilt.WorldId}).");
        }

        if (incremental.NextRevision != rebuilt.NextRevision)
        {
            drifts.Add($"{scenarioName}: NextRevision drift ({incremental.NextRevision} vs {rebuilt.NextRevision}).");
        }

        Als.SifterDiagnostics incDiag = incremental.Diagnostics;
        Als.SifterDiagnostics rebDiag = rebuilt.Diagnostics;
        if (incDiag.LivePartials != rebDiag.LivePartials ||
            incDiag.EvictedPartials != rebDiag.EvictedPartials ||
            incDiag.ExpiredPartials != rebDiag.ExpiredPartials ||
            incDiag.CompletedTotal != rebDiag.CompletedTotal ||
            incDiag.EvictedThreads != rebDiag.EvictedThreads ||
            incDiag.CompletedThreads != rebDiag.CompletedThreads ||
            incDiag.ProcessedCommits != rebDiag.ProcessedCommits)
        {
            drifts.Add(
                $"{scenarioName}: Diagnostics drift " +
                $"({incDiag.LivePartials}/{incDiag.EvictedPartials}/{incDiag.ExpiredPartials}/{incDiag.CompletedTotal}/{incDiag.EvictedThreads}/{incDiag.CompletedThreads}/{incDiag.ProcessedCommits} " +
                $"vs {rebDiag.LivePartials}/{rebDiag.EvictedPartials}/{rebDiag.ExpiredPartials}/{rebDiag.CompletedTotal}/{rebDiag.EvictedThreads}/{rebDiag.CompletedThreads}/{rebDiag.ProcessedCommits}).");
        }

        if (incremental.RankedThreads.Count != rebuilt.RankedThreads.Count)
        {
            drifts.Add(
                $"{scenarioName}: RankedThreads count drift ({incremental.RankedThreads.Count} vs {rebuilt.RankedThreads.Count}).");
            return drifts;
        }

        for (int i = 0; i < incremental.RankedThreads.Count; i++)
        {
            Als.DetectedArc a = incremental.RankedThreads[i];
            Als.DetectedArc b = rebuilt.RankedThreads[i];
            if (a.WorldId != b.WorldId ||
                a.ThreadId != b.ThreadId ||
                a.PatternId != b.PatternId ||
                a.PatternVersion != b.PatternVersion ||
                a.SalienceStu != b.SalienceStu ||
                a.Specificity != b.Specificity ||
                a.AnchorRevision != b.AnchorRevision ||
                a.CompletedAtRevision != b.CompletedAtRevision ||
                !a.SupportingRevisions.SequenceEqual(b.SupportingRevisions) ||
                !a.Bindings.Equals(b.Bindings) ||
                a.ObservableRequirements.Count != b.ObservableRequirements.Count)
            {
                drifts.Add($"{scenarioName}: RankedThread[{i}] mismatch ({a.ThreadId} vs {b.ThreadId}).");
                continue;
            }

            for (int c = 0; c < a.ObservableRequirements.Count; c++)
            {
                if (!a.ObservableRequirements[c].Equals(b.ObservableRequirements[c]))
                {
                    drifts.Add($"{scenarioName}: RankedThread[{i}] ObservableRequirements[{c}] mismatch.");
                }
            }
        }

        return drifts;
    }

    internal static bool FindNativeLibraryPath(
        string repoRoot,
        string overridePath,
        out string resolvedPath,
        out string[] searchedPaths)
    {
        string fileName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "aetherlight.dll"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "libaetherlight.dylib"
                : "libaetherlight.so";

        var candidates = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            candidates.Add(overridePath);
        }

        candidates.Add(Path.Combine(repoRoot, "native", "aetherlight", "target", "release", fileName));
        candidates.Add(Path.Combine(repoRoot, "native", "aetherlight", "target", "debug", fileName));
        candidates.Add(Path.Combine(repoRoot, "Assets", "Plugins", "x86_64", fileName));

        searchedPaths = candidates.ToArray();
        for (int i = 0; i < searchedPaths.Length; i++)
        {
            if (File.Exists(searchedPaths[i]))
            {
                resolvedPath = searchedPaths[i];
                return true;
            }
        }

        resolvedPath = null;
        return false;
    }

    internal static bool EnsureNativeResolverRegistered(string repoRoot, out string error)
    {
        string overridePath = Environment.GetEnvironmentVariable("AETHERLIGHT_NATIVE_PATH");
        if (!FindNativeLibraryPath(repoRoot, overridePath, out string resolvedPath, out string[] searchedPaths))
        {
            error = "Could not locate native aetherlight library. Searched: " + string.Join("; ", searchedPaths);
            return false;
        }

        _resolvedNativePath = resolvedPath;
        if (Interlocked.Exchange(ref _resolverRegistered, 1) == 0)
        {
            NativeLibrary.SetDllImportResolver(typeof(Al.AetherlightSystemBridge).Assembly, ResolveAetherlightCli);
        }

        error = null;
        return true;
    }

    private static IntPtr ResolveAetherlightCli(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, "aetherlight", StringComparison.Ordinal))
        {
            return IntPtr.Zero;
        }

        if (!string.IsNullOrEmpty(_resolvedNativePath) && File.Exists(_resolvedNativePath))
        {
            return NativeLibrary.Load(_resolvedNativePath);
        }

        return IntPtr.Zero;
    }

    private static ScenarioCoverageSummary RunDemoTerminusSoak(
        string repoRoot,
        string composedCatalogPath,
        string scratchDir,
        AuthoredSettings authored,
        string startingHull,
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands,
        int seed,
        int ticks,
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        string runCcPath = Path.Combine(scratchDir, $"run-seed-{seed}.cc");
        if (File.Exists(runCcPath))
        {
            File.Delete(runCcPath);
        }

        var sides = new[]
        {
            new SideSpec("contender", 1),
            new SideSpec("contender", 1),
        };
        var bots = new[] { "scheme-0", "scheme-1" };
        var fixture = new MatchFixture(0, "demo-terminus", seed, string.Empty, sides, bots);
        ulong rootSeed = AetheriaStrategicHost.DeriveRootSeed(fixture);
        var rules = new NjordrMatchRules(120L, 0.75);

        using var world = new AetheriaNjordrWorld(
            repoRoot,
            composedCatalogPath,
            runCcPath,
            fixture,
            rootSeed,
            authored,
            startingHull,
            rules,
            AetheriaGateConfig.Closed);

        using AetherlightTickBridge bridge = AetherlightTickBridge.Create(
            world,
            new Al.PrincipalId("owner@aetheria.test"),
            $"DemoTerminus NarrativeCI Seed {seed}");

        var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
        var brainsByOffice = new Dictionary<OfficeKey, IStrategicBrain>();
        var importKeyVoices = new Dictionary<Al.ImportKey, Alw.FactionVoiceTag>();
        var subjectNames = new Dictionary<Al.SubjectId, string>();
        var entityNames = new Dictionary<Al.EntityId, string>();
        var observerIds = new List<Al.SubjectId>();
        var seenObservers = new HashSet<Al.SubjectId>();

        var sideActors = new ActorKey[world.SideCount];
        for (int s = 0; s < world.SideCount; s++)
        {
            sideActors[s] = world.GetSideActor(s);
        }

        for (int s = 0; s < world.SideCount; s++)
        {
            ActorKey actor = sideActors[s];
            Faction faction = world.GetSideFaction(s);
            FactionStrategicProfile profile = FactionStrategicProfile.FromFaction(faction);
            Alw.FactionVoiceTag voice = MapDoctrineAxisToVoice(profile.DominantAxis);

            var peers = new List<ActorKey>();
            for (int other = 0; other < world.SideCount; other++)
            {
                if (other != s)
                {
                    peers.Add(sideActors[other]);
                }
            }
            peers.Sort();

            var protectedPlaces = new HashSet<PlaceKey>();
            PlaceKey? capital = world.GetSideCapital(s);
            if (capital.HasValue)
            {
                protectedPlaces.Add(capital.Value);
            }

            var cfg = new SchemeBrainConfig(
                baseBands: baseBands,
                minEscrowReward: 50L,
                maxEscrowReward: 150L,
                phaseTimeoutTicks: 8,
                eligibleConcessionRecipients: peers,
                protectedPlaces: protectedPlaces,
                obligationHorizonMinutes: 1);

            var brain = new StrategicSchemeBrain(profile, cfg);

            for (int c = 0; c < world.ContestedCells.Count; c++)
            {
                OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, world.ContestedCells[c]);
                brainsByOffice[office] = brain;

                if (bridge.TryGetOfficeIncumbent(office, out Al.SubjectId incId) && seenObservers.Add(incId))
                {
                    observerIds.Add(incId);
                    Al.ObserverSnapshot incSnap = bridge.Observer.GetKnowledge(incId);
                    if (incSnap.ImportKey.HasValue)
                    {
                        importKeyVoices[incSnap.ImportKey.Value] = voice;
                    }
                    subjectNames[incId] = $"{faction.ShortName} Officer ({office.OfficeName})";
                }
            }

            if (bridge.TryGetActorSubject(actor, out Al.SubjectId actorSubjId) && seenObservers.Add(actorSubjId))
            {
                observerIds.Add(actorSubjId);
                Al.ObserverSnapshot actorSnap = bridge.Observer.GetKnowledge(actorSubjId);
                if (actorSnap.ImportKey.HasValue)
                {
                    importKeyVoices[actorSnap.ImportKey.Value] = voice;
                }
                subjectNames[actorSubjId] = faction.ShortName ?? faction.Name ?? actor.ToString();
            }
        }

        for (int c = 0; c < world.AllCells.Count; c++)
        {
            CellKey cell = world.AllCells[c];
            if (bridge.TryGetCellPlace(cell, out Al.EntityId cellEnt))
            {
                entityNames[cellEnt] = $"Zone {cell.Value}";
            }
        }

        IReadOnlyList<PlaceKey> allPlaces = world.GetAllPlaces();
        for (int p = 0; p < allPlaces.Count; p++)
        {
            PlaceKey place = allPlaces[p];
            if (bridge.TryGetPlaceEntity(place, out Al.EntityId placeEnt))
            {
                entityNames[placeEnt] = $"Station {place}";
            }
        }

        var weaverContext = new Alw.WeaverContext(
            importKeyVoices: importKeyVoices,
            subjectDisplayNames: subjectNames,
            entityDisplayNames: entityNames);

        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        var seenLedger = new Alw.SeenBeatLedger();
        var weaver = new Alw.StoryletWeaver(sifter, catalog, seenLedger);

        ulong nextRev = 0UL;
        DrainFromTickBridge(bridge, sifter, ref nextRev);

        int wovenCount = 0;
        int epistemicViolations = 0;
        int njordrRejections = 0;
        bool conservationOk = true;

        for (int t = 1; t <= ticks; t++)
        {
            driver.Step(brainsByOffice);
            njordrRejections += world.LastTickRejections.Count;
            conservationOk &= world.Ledger.VerifyConservation();

            DrainFromTickBridge(bridge, sifter, ref nextRev);

            for (int o = 0; o < observerIds.Count; o++)
            {
                Al.SubjectId observerId = observerIds[o];
                Al.ObserverSnapshot snap = bridge.Observer.GetKnowledge(observerId);

                for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
                {
                    Alw.DeliverySurface surface = AllSurfaces[sIdx];
                    IReadOnlyList<Alw.WovenBeat> beats = weaver.WeaveFor(snap, surface, weaverContext);
                    for (int bIdx = 0; bIdx < beats.Count; bIdx++)
                    {
                        Alw.WovenBeat beat = beats[bIdx];
                        IReadOnlyList<string> v = VerifyBeatEpistemically(beat, snap, sifter, weaverContext.MinConfidence);
                        if (v.Count > 0)
                        {
                            epistemicViolations += v.Count;
                            for (int vi = 0; vi < v.Count; vi++)
                            {
                                globalEpistemicDetails.Add($"demo-terminus:seed-{seed}:tick-{t}: {v[vi]}");
                            }
                        }

                        seenLedger.MarkDelivered(beat, snap.Now, snap.Revision);
                        wovenCount++;
                        IncrementCount(globalStoryletCounts, beat.StoryletId.Value);
                        IncrementCount(globalSurfaceCounts, beat.Surface.ToString());
                        IncrementCount(globalVoiceCounts, beat.VoiceUsed.ToString());
                    }
                }
            }
        }

        // Incremental vs fresh Fold(0) rebuild parity check.
        var rebuiltSifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        ulong rebuildCursor = 0UL;
        DrainFromTickBridge(bridge, rebuiltSifter, ref rebuildCursor);

        string scenarioName = $"demo-terminus:seed-{seed}";
        IReadOnlyList<string> drifts = CompareSifterSnapshots(scenarioName, sifter.CaptureSnapshot(), rebuiltSifter.CaptureSnapshot());
        globalDriftDetails.AddRange(drifts);

        var localPatterns = AccumulateScenarioPatterns(sifter, globalPatternCounts);
        Als.SifterDiagnostics diag = sifter.Diagnostics;

        return new ScenarioCoverageSummary(
            scenarioName,
            "demo-terminus",
            seed,
            ticks,
            diag.ProcessedCommits,
            diag.CompletedThreads,
            wovenCount,
            epistemicViolations,
            drifts.Count,
            diag.LivePartials,
            diag.EvictedPartials,
            diag.ExpiredPartials,
            diag.EvictedThreads,
            njordrRejections,
            conservationOk,
            localPatterns);
    }

    private static ScenarioCoverageSummary RunFixtureA_BlownCoverResourceEntity(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-a:blown-cover-entity";
        var stationKey = new Al.ImportKey("aetheria.installation", "ci-fa-station");
        var employerKey = new Al.ImportKey("aetheria.inst", "ci-fa-employer");
        var victimKey = new Al.ImportKey("aetheria.npc", "ci-fa-victim");
        var leakerKey = new Al.ImportKey("aetheria.npc", "ci-fa-leaker");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-fa-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture A BlownCover Entity",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station A", key: Al.PlaceKey.Installation("ci-fa-station")),
                Al.GenesisDeclaration.Resource(new Al.DraftHandle("apartment"), "Dockside 4B"),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("employer"),
                    "Harbor Authority",
                    Al.SubjectKind.Institution,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: employerKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("victim"),
                    "Pilot Vex",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: victimKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("leaker"),
                    "Leaker Kael",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: leakerKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            },
            operations: new[]
            {
                Al.GenesisOp.OpenOffice(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("employer")),
                    new Al.OfficeName("harbor_master"),
                    new[] { new Al.AuthorityKindName("harbor_control") }),
                Al.GenesisOp.InstallIncumbent(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("employer")),
                    new Al.OfficeName("harbor_master"),
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("victim"))),
                Al.GenesisOp.Bind(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("victim")),
                    Al.GenesisDependencyTarget.Resource(Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("apartment")))),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        var created = (Al.CommitEffect.WorldCreatedEffect)rev0.Commits[0].Effect;
        Al.EntityId apartment = created.Resolved.Entities.Single(e => e.Kind == Al.EntityKind.Resource).EntityId;

        Al.SubjectId employer = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(employerKey).Found).Id;
        Al.SubjectId victim = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(victimKey).Found).Id;
        Al.SubjectId leaker = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(leakerKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

        ulong rev = 0UL;
        var repKey = new Al.ImportKey("aetheria.reputation", $"{victim.Value:D}/dis/ci-bc-ent");
        bridge.Submit(
            rev++,
            Al.NarrativeCommand.DeclareFactsBatch(new[]
            {
                new Al.FactBatchItem(
                    "Security Breach",
                    new Al.Statement("clearance code leaked"),
                    Al.FactBatchStanding.Claimed(victim),
                    Al.Confidence.Certain,
                    key: Al.FactKey.Reputation(victim, Al.ReputationAspect.Discretion, "ci-bc-ent"),
                    deliverTo: new[] { leaker, bystander, victim }),
            }));
        sifter.Drain(bridge);

        Al.EntityId factId = ((Al.ImportKeyTarget.FactTarget)bridge.LookupImportKey(repKey).Found).Id;
        bridge.Submit(rev++, Al.NarrativeCommand.CommunicateFact(leaker, factId, Al.Audience.Colocated));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.ReleaseDependency(victim, Al.DependencyTarget.Resource(apartment)));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.VacateOffice(employer, new Al.OfficeName("harbor_master")));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.AdvancePressure(Al.PressureSource.Subject(leaker), victim, 2));
        sifter.Drain(bridge);

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            victim,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            Als.StarterPatternIds.BlownCoverCareerRuin,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static ScenarioCoverageSummary RunFixtureB_BlownCoverRouteEdge(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-b:blown-cover-edge";
        var employerKey = new Al.ImportKey("aetheria.inst", "ci-fb-employer");
        var victimKey = new Al.ImportKey("aetheria.npc", "ci-fb-victim");
        var leakerKey = new Al.ImportKey("aetheria.npc", "ci-fb-leaker");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-fb-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture B BlownCover Edge",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station B", key: Al.PlaceKey.Installation("ci-fb-station")),
                Al.GenesisDeclaration.Place(
                    new Al.DraftHandle("bay"),
                    "Bay B",
                    container: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station"))),
                Al.GenesisDeclaration.Route(
                    new Al.DraftHandle("dock_route"),
                    "Dock Route",
                    Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("bay")),
                    Al.AccessKind.Public,
                    1),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("employer"),
                    "Harbor Authority",
                    Al.SubjectKind.Institution,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: employerKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("victim"),
                    "Pilot Vex",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: victimKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("leaker"),
                    "Leaker Kael",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: leakerKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            },
            operations: new[]
            {
                Al.GenesisOp.OpenOffice(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("employer")),
                    new Al.OfficeName("harbor_master"),
                    new[] { new Al.AuthorityKindName("harbor_control") }),
                Al.GenesisOp.InstallIncumbent(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("employer")),
                    new Al.OfficeName("harbor_master"),
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("victim"))),
                Al.GenesisOp.Bind(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("victim")),
                    Al.GenesisDependencyTarget.Route(Al.Ref<Al.EdgeId>.Draft(new Al.DraftHandle("dock_route")))),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.DeltaBatch rev0 = bridge.PullDeltas(0, 1);
        Al.EdgeId route = ((Al.CommitEffect.WorldCreatedEffect)rev0.Commits[0].Effect).Resolved.Routes[0].EdgeId;

        Al.SubjectId employer = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(employerKey).Found).Id;
        Al.SubjectId victim = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(victimKey).Found).Id;
        Al.SubjectId leaker = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(leakerKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

        ulong rev = 0UL;
        var repKey = new Al.ImportKey("aetheria.reputation", $"{victim.Value:D}/dis/ci-bc-edge");
        bridge.Submit(
            rev++,
            Al.NarrativeCommand.DeclareFactsBatch(new[]
            {
                new Al.FactBatchItem(
                    "Route Breach",
                    new Al.Statement("route key leaked"),
                    Al.FactBatchStanding.Claimed(victim),
                    Al.Confidence.Believed,
                    key: Al.FactKey.Reputation(victim, Al.ReputationAspect.Discretion, "ci-bc-edge"),
                    deliverTo: new[] { leaker, bystander, victim }),
            }));
        sifter.Drain(bridge);

        Al.EntityId factId = ((Al.ImportKeyTarget.FactTarget)bridge.LookupImportKey(repKey).Found).Id;
        bridge.Submit(rev++, Al.NarrativeCommand.CommunicateFact(leaker, factId, Al.Audience.Colocated));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.ReleaseDependency(victim, Al.DependencyTarget.Route(route)));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.VacateOffice(employer, new Al.OfficeName("harbor_master")));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.AdvancePressure(Al.PressureSource.Subject(leaker), victim, 2));
        sifter.Drain(bridge);

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllSurfacesForVoice(
            scenarioName,
            bridge.Observer,
            victim,
            sifter,
            catalog,
            Alw.FactionVoiceTag.Default,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            Als.StarterPatternIds.BlownCoverCareerRuin,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static ScenarioCoverageSummary RunFixtureC_DangerousKnowledgeLeverage(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-c:dangerous-knowledge-leverage";
        var instKey = new Al.ImportKey("aetheria.inst", "ci-fc-inst");
        var implicatedKey = new Al.ImportKey("aetheria.npc", "ci-fc-implicated");
        var holderKey = new Al.ImportKey("aetheria.npc", "ci-fc-holder");
        var doubtedHolderKey = new Al.ImportKey("aetheria.npc", "ci-fc-doubted-holder");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-fc-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture C Leverage",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station C", key: Al.PlaceKey.Installation("ci-fc-station")),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("inst"),
                    "Guild",
                    Al.SubjectKind.Institution,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: instKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("implicated"),
                    "Warden Orlov",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: implicatedKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("holder"),
                    "Broker Nyx",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: holderKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("doubted_holder"),
                    "Rumormonger",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: doubtedHolderKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Uninformed Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            },
            operations: new[]
            {
                Al.GenesisOp.OpenOffice(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("inst")),
                    new Al.OfficeName("warden"),
                    new[] { new Al.AuthorityKindName("warden_auth") }),
                Al.GenesisOp.InstallIncumbent(
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("inst")),
                    new Al.OfficeName("warden"),
                    Al.Ref<Al.SubjectId>.Draft(new Al.DraftHandle("implicated"))),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.SubjectId implicated = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(implicatedKey).Found).Id;
        Al.SubjectId holder = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(holderKey).Found).Id;
        Al.SubjectId doubtedHolder = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(doubtedHolderKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

        ulong rev = 0UL;
        bridge.Submit(
            rev++,
            Al.NarrativeCommand.DeclareFactsBatch(new[]
            {
                new Al.FactBatchItem(
                    "Slush Fund",
                    new Al.Statement("hidden slush fund"),
                    Al.FactBatchStanding.Claimed(implicated),
                    Al.Confidence.Certain,
                    key: Al.FactKey.EconomyRecord("ci-lev-certain"),
                    deliverTo: new[] { implicated, holder }),
                new Al.FactBatchItem(
                    "Unverified Tip",
                    new Al.Statement("unverified dock whisper"),
                    Al.FactBatchStanding.Claimed(implicated),
                    Al.Confidence.Doubted,
                    key: Al.FactKey.EconomyRecord("ci-lev-doubted"),
                    deliverTo: new[] { implicated, doubtedHolder }),
            }));
        sifter.Drain(bridge);

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            holder,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        // Doubted fact MUST NOT weave at MinConfidence.Believed.
        AssertZeroLeaksForSubject(
            scenarioName,
            "doubted-holder-at-believed",
            bridge.Observer,
            doubtedHolder,
            sifter,
            catalog,
            Al.Confidence.Believed,
            Als.StarterPatternIds.DangerousKnowledgeLeverage,
            ref epistemicViolations,
            globalEpistemicDetails);

        // Implicated and uninformed bystander MUST receive 0 beats even at MinConfidence.Doubted.
        AssertZeroLeaksForSubject(
            scenarioName,
            "implicated",
            bridge.Observer,
            implicated,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            null,
            ref epistemicViolations,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            null,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static ScenarioCoverageSummary RunFixtureD_PredatorySqueezeEscalation(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-d:predatory-squeeze";
        var stationKey = new Al.ImportKey("aetheria.installation", "ci-fd-station");
        var targetKey = new Al.ImportKey("aetheria.npc", "ci-fd-target");
        var aggressorKey = new Al.ImportKey("aetheria.npc", "ci-fd-aggressor");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-fd-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture D Squeeze",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station D", key: Al.PlaceKey.Installation("ci-fd-station")),
                Al.GenesisDeclaration.Place(new Al.DraftHandle("depot"), "Depot D"),
                Al.GenesisDeclaration.Route(
                    new Al.DraftHandle("sq_route"),
                    "Supply Route",
                    Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("depot")),
                    Al.AccessKind.Public,
                    1),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("target"),
                    "Captain Hale",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: targetKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("aggressor"),
                    "Syndicate Factor",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: aggressorKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.EntityId station = ((Al.ImportKeyTarget.PlaceTarget)bridge.LookupImportKey(stationKey).Found).Id;
        Al.SubjectId target = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(targetKey).Found).Id;
        Al.SubjectId aggressor = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(aggressorKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;
        Al.EdgeId route = ((Al.CommitEffect.WorldCreatedEffect)bridge.PullDeltas(0, 1).Commits[0].Effect).Resolved.Routes[0].EdgeId;

        ulong rev = 0UL;
        bridge.Submit(
            rev++,
            Al.NarrativeCommand.DeclareFactsBatch(new[]
            {
                new Al.FactBatchItem(
                    "Tariff Arrears",
                    new Al.Statement("berth tariffs spiked"),
                    Al.FactBatchStanding.Claimed(target),
                    Al.Confidence.Certain,
                    key: Al.FactKey.EconomyRecord("ci-fd-sq"),
                    witnessAt: station),
            }));
        sifter.Drain(bridge);

        bridge.Submit(rev++, Al.NarrativeCommand.AdvancePressure(Al.PressureSource.Subject(aggressor), target, 2));
        sifter.Drain(bridge);
        bridge.Submit(rev++, Al.NarrativeCommand.SetRouteOpen(route, open: false));
        sifter.Drain(bridge);

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            target,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            Als.StarterPatternIds.PredatorySqueezeEscalation,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static ScenarioCoverageSummary RunFixtureE_FavorCalledOrEvaporating(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-e:favor-called";
        var debtorKey = new Al.ImportKey("aetheria.npc", "ci-fe-debtor");
        var creditorKey = new Al.ImportKey("aetheria.npc", "ci-fe-creditor");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-fe-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture E Favor",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station E", key: Al.PlaceKey.Installation("ci-fe-station")),
                Al.GenesisDeclaration.Affordance(
                    new Al.DraftHandle("respond_to_favor"),
                    new Al.AffordanceKindName("respond_to_favor"),
                    preconditions: new[] { Al.Precondition.CanBroadcast(Al.AudienceSpec.Colocated) },
                    outcomeBands: new[] { new Al.OutcomeBand(1) },
                    carriesSpeech: true,
                    carriesOrder: false),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("debtor"),
                    "Debtor Mara",
                    Al.SubjectKind.Person,
                    affordances: new[] { Al.Ref<Al.AffordanceId>.Draft(new Al.DraftHandle("respond_to_favor")) },
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: debtorKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("creditor"),
                    "Creditor Soren",
                    Al.SubjectKind.Person,
                    affordances: new[] { Al.Ref<Al.AffordanceId>.Draft(new Al.DraftHandle("respond_to_favor")) },
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: creditorKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.SubjectId debtor = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(debtorKey).Found).Id;
        Al.SubjectId creditor = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(creditorKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

        ulong rev = 0UL;
        bridge.Submit(
            rev++,
            Al.NarrativeCommand.CreateCommitment(
                debtor,
                creditor,
                Al.CommitmentKind.Obligation,
                new Al.FictionalMinutes(10),
                null,
                Array.Empty<Al.BoundPrecondition>(),
                new Al.Statement("Deliver spare coils.")));
        sifter.Drain(bridge);

        bridge.Submit(rev++, Al.NarrativeCommand.AdvanceTime(15));
        sifter.Drain(bridge);

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            debtor,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            Als.StarterPatternIds.FavorCalledOrEvaporating,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static ScenarioCoverageSummary RunFixtureF_ReputationStreaks(
        Alw.StoryletCatalog catalog,
        SortedDictionary<string, uint> globalPatternCounts,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails,
        List<string> globalDriftDetails)
    {
        const string scenarioName = "fixture-f:reputation-streaks";
        var disSubjectKey = new Al.ImportKey("aetheria.npc", "ci-ff-discretion");
        var capSubjectKey = new Al.ImportKey("aetheria.npc", "ci-ff-capability");
        var bystanderKey = new Al.ImportKey("aetheria.npc", "ci-ff-bystander");

        var genesis = new Al.GenesisRequest(
            new Al.PrincipalId("owner@example.test"),
            "CI Fixture F Reputation Streaks",
            declarations: new[]
            {
                Al.GenesisDeclaration.Place(new Al.DraftHandle("station"), "Station F", key: Al.PlaceKey.Installation("ci-ff-station")),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("dis_subject"),
                    "Courier Wren",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: disSubjectKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("cap_subject"),
                    "Pilot Rook",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: capSubjectKey),
                Al.GenesisDeclaration.Subject(
                    new Al.DraftHandle("bystander"),
                    "Uninformed Bystander",
                    Al.SubjectKind.Person,
                    position: Al.Ref<Al.EntityId>.Draft(new Al.DraftHandle("station")),
                    importKey: bystanderKey),
            });

        using Al.AetherlightSystemBridge bridge = Al.AetherlightSystemBridge.Create(genesis, out _);
        var sifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        sifter.Drain(bridge);

        Al.SubjectId disSubject = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(disSubjectKey).Found).Id;
        Al.SubjectId capSubject = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(capSubjectKey).Found).Id;
        Al.SubjectId bystander = ((Al.ImportKeyTarget.SubjectTarget)bridge.LookupImportKey(bystanderKey).Found).Id;

        ulong rev = 0UL;
        for (int k = 1; k <= 3; k++)
        {
            bridge.Submit(
                rev++,
                Al.NarrativeCommand.DeclareFactsBatch(new[]
                {
                    new Al.FactBatchItem(
                        $"Discretion {k}",
                        new Al.Statement($"sealed manifest delivered {k}"),
                        Al.FactBatchStanding.Ruled,
                        Al.Confidence.Certain,
                        key: Al.FactKey.Reputation(disSubject, Al.ReputationAspect.Discretion, $"ci-dis-{k}"),
                        deliverTo: new[] { disSubject }),
                    new Al.FactBatchItem(
                        $"Capability {k}",
                        new Al.Statement($"heavy salvage completed {k}"),
                        Al.FactBatchStanding.Ruled,
                        Al.Confidence.Certain,
                        key: Al.FactKey.Reputation(capSubject, Al.ReputationAspect.Capability, $"ci-cap-{k}"),
                        deliverTo: new[] { capSubject }),
                }));
            sifter.Drain(bridge);
        }

        int wovenCount = 0;
        int epistemicViolations = 0;

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            disSubject,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        WeaveAllVoicesAndSurfaces(
            scenarioName,
            bridge.Observer,
            capSubject,
            sifter,
            catalog,
            Al.Confidence.Believed,
            ref wovenCount,
            ref epistemicViolations,
            globalStoryletCounts,
            globalSurfaceCounts,
            globalVoiceCounts,
            globalEpistemicDetails);

        AssertZeroLeaksForSubject(
            scenarioName,
            "bystander",
            bridge.Observer,
            bystander,
            sifter,
            catalog,
            Al.Confidence.Doubted,
            Als.StarterPatternIds.DiscretionOrCapabilityStreak,
            ref epistemicViolations,
            globalEpistemicDetails);

        return FinalizeFixtureSummary(
            scenarioName,
            bridge,
            sifter,
            wovenCount,
            epistemicViolations,
            globalPatternCounts,
            globalDriftDetails);
    }

    private static void WeaveAllVoicesAndSurfaces(
        string scenarioName,
        Al.AetherlightObserverView observerView,
        Al.SubjectId observer,
        Als.AetherlightDeltaSifter sifter,
        Alw.StoryletCatalog catalog,
        Al.Confidence minConfidence,
        ref int wovenCount,
        ref int epistemicViolations,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails)
    {
        for (int vIdx = 0; vIdx < AllVoices.Length; vIdx++)
        {
            WeaveAllSurfacesForVoice(
                scenarioName,
                observerView,
                observer,
                sifter,
                catalog,
                AllVoices[vIdx],
                minConfidence,
                ref wovenCount,
                ref epistemicViolations,
                globalStoryletCounts,
                globalSurfaceCounts,
                globalVoiceCounts,
                globalEpistemicDetails);
        }
    }

    private static void WeaveAllSurfacesForVoice(
        string scenarioName,
        Al.AetherlightObserverView observerView,
        Al.SubjectId observer,
        Als.AetherlightDeltaSifter sifter,
        Alw.StoryletCatalog catalog,
        Alw.FactionVoiceTag voice,
        Al.Confidence minConfidence,
        ref int wovenCount,
        ref int epistemicViolations,
        SortedDictionary<string, uint> globalStoryletCounts,
        SortedDictionary<string, uint> globalSurfaceCounts,
        SortedDictionary<string, uint> globalVoiceCounts,
        List<string> globalEpistemicDetails)
    {
        var ledger = new Alw.SeenBeatLedger();
        var weaver = new Alw.StoryletWeaver(sifter, catalog, ledger);
        var ctx = new Alw.WeaverContext(voiceOverride: voice, minConfidence: minConfidence);
        Al.ObserverSnapshot snap = observerView.GetKnowledge(observer);

        for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
        {
            Alw.DeliverySurface surface = AllSurfaces[sIdx];
            IReadOnlyList<Alw.WovenBeat> beats = weaver.WeaveFor(snap, surface, ctx);
            for (int bIdx = 0; bIdx < beats.Count; bIdx++)
            {
                Alw.WovenBeat beat = beats[bIdx];
                IReadOnlyList<string> v = VerifyBeatEpistemically(beat, snap, sifter, minConfidence);
                if (v.Count > 0)
                {
                    epistemicViolations += v.Count;
                    for (int vi = 0; vi < v.Count; vi++)
                    {
                        globalEpistemicDetails.Add($"{scenarioName}({voice}): {v[vi]}");
                    }
                }

                ledger.MarkDelivered(beat, snap.Now, snap.Revision);
                wovenCount++;
                IncrementCount(globalStoryletCounts, beat.StoryletId.Value);
                IncrementCount(globalSurfaceCounts, beat.Surface.ToString());
                IncrementCount(globalVoiceCounts, beat.VoiceUsed.ToString());
            }
        }
    }

    private static void AssertZeroLeaksForSubject(
        string scenarioName,
        string roleLabel,
        Al.AetherlightObserverView observerView,
        Al.SubjectId observer,
        Als.AetherlightDeltaSifter sifter,
        Alw.StoryletCatalog catalog,
        Al.Confidence minConfidence,
        Als.PatternId? disallowedPattern,
        ref int epistemicViolations,
        List<string> globalEpistemicDetails)
    {
        var weaver = new Alw.StoryletWeaver(sifter, catalog, new Alw.SeenBeatLedger());
        var ctx = new Alw.WeaverContext(minConfidence: minConfidence);
        Al.ObserverSnapshot snap = observerView.GetKnowledge(observer);

        for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
        {
            IReadOnlyList<Alw.WovenBeat> beats = weaver.WeaveFor(snap, AllSurfaces[sIdx], ctx);
            for (int bIdx = 0; bIdx < beats.Count; bIdx++)
            {
                Alw.WovenBeat beat = beats[bIdx];
                if (!disallowedPattern.HasValue || beat.CausalReceipt.PatternId == disallowedPattern.Value)
                {
                    epistemicViolations++;
                    globalEpistemicDetails.Add(
                        $"{scenarioName}:{roleLabel}: leaked beat '{beat.StoryletId}' ({beat.CausalReceipt.PatternId}) on {AllSurfaces[sIdx]} at {minConfidence}.");
                }
            }
        }
    }

    private static ScenarioCoverageSummary FinalizeFixtureSummary(
        string scenarioName,
        Al.AetherlightSystemBridge bridge,
        Als.AetherlightDeltaSifter incrementalSifter,
        int wovenCount,
        int epistemicViolations,
        SortedDictionary<string, uint> globalPatternCounts,
        List<string> globalDriftDetails)
    {
        var rebuiltSifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
        rebuiltSifter.Rebuild(bridge);

        IReadOnlyList<string> drifts = CompareSifterSnapshots(
            scenarioName,
            incrementalSifter.CaptureSnapshot(),
            rebuiltSifter.CaptureSnapshot());
        globalDriftDetails.AddRange(drifts);

        var localPatterns = AccumulateScenarioPatterns(incrementalSifter, globalPatternCounts);
        Als.SifterDiagnostics diag = incrementalSifter.Diagnostics;

        return new ScenarioCoverageSummary(
            scenarioName,
            "fixture",
            null,
            null,
            diag.ProcessedCommits,
            diag.CompletedThreads,
            wovenCount,
            epistemicViolations,
            drifts.Count,
            diag.LivePartials,
            diag.EvictedPartials,
            diag.ExpiredPartials,
            diag.EvictedThreads,
            0,
            true,
            localPatterns);
    }

    private static SortedDictionary<string, uint> AccumulateScenarioPatterns(
        Als.AetherlightDeltaSifter sifter,
        SortedDictionary<string, uint> globalPatternCounts)
    {
        var local = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllStarterPatterns.Length; i++)
        {
            string key = AllStarterPatterns[i].Value;
            uint count = sifter.PatternCounts.TryGetValue(AllStarterPatterns[i], out uint c) ? c : 0u;
            local[key] = count;
            globalPatternCounts[key] = globalPatternCounts.TryGetValue(key, out uint prev) ? prev + count : count;
        }

        return local;
    }

    private static string ExplainDeadStorylet(Alw.StoryletDefinition def, Alw.StoryletCatalog catalog)
    {
        if (!def.RequiredAspect.HasValue)
        {
            bool requiresAspectRole = def.RequiredRoles.Any(r => r.Role == Als.SiftRole.Aspect && r.ExpectedKind == Als.RoleValueKind.Aspect);
            if (requiresAspectRole)
            {
                Al.ReputationAspect[] allAspects = (Al.ReputationAspect[])Enum.GetValues(typeof(Al.ReputationAspect));
                IReadOnlyList<Alw.StoryletDefinition> sameBucket = catalog.GetByPatternAndSurface(def.PatternId, def.Surface);

                var coveringIds = new List<string>();
                int higherSpec = int.MaxValue;
                bool coversAllAspects = true;

                for (int a = 0; a < allAspects.Length; a++)
                {
                    Al.ReputationAspect aspect = allAspects[a];
                    Alw.StoryletDefinition winner = null;
                    for (int i = 0; i < sameBucket.Count; i++)
                    {
                        Alw.StoryletDefinition cand = sameBucket[i];
                        if (cand.Voice == def.Voice &&
                            cand.RequiredAspect == aspect &&
                            cand.CriterionSpecificity > def.CriterionSpecificity)
                        {
                            winner = cand;
                            if (cand.CriterionSpecificity < higherSpec)
                            {
                                higherSpec = cand.CriterionSpecificity;
                            }
                            break;
                        }
                    }

                    if (winner == null)
                    {
                        coversAllAspects = false;
                        break;
                    }

                    coveringIds.Add(winner.Id.Value);
                }

                if (coversAllAspects && coveringIds.Count > 0)
                {
                    coveringIds.Sort(StringComparer.Ordinal);
                    return string.Format(
                        CultureInfo.InvariantCulture,
                        "shadowed at spec {0} by [{1}] at spec {2} covering all ReputationAspect values ({3})",
                        def.CriterionSpecificity,
                        string.Join(", ", coveringIds),
                        higherSpec,
                        string.Join(", ", allAspects));
                }
            }
        }

        return "unreached";
    }

    private static void IncrementCount(SortedDictionary<string, uint> map, string key)
    {
        map[key] = map.TryGetValue(key, out uint prev) ? prev + 1u : 1u;
    }

    internal static string RenderJson(NarrativeCiReport report)
    {
        return JsonSerializer.Serialize(report, JsonOptions);
    }

    internal static string RenderText(NarrativeCiReport report)
    {
        var sb = new StringBuilder(2048);
        sb.Append("Aetherlight Narrative CI Report\n");
        sb.AppendFormat(CultureInfo.InvariantCulture, "Status: {0}\n", report.Passed ? "PASS" : "FAIL");
        sb.AppendFormat(CultureInfo.InvariantCulture, "Seeds: {0}\n", string.Join(",", report.Seeds));
        sb.AppendFormat(CultureInfo.InvariantCulture, "Ticks per DemoTerminus seed: {0}\n", report.Ticks);
        sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "Storylets reached: {0}/{1}\n",
            report.ReachedStorylets,
            report.TotalStorylets);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Epistemic violations: {0}\n", report.EpistemicViolations);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Rebuild drift count: {0}\n", report.RebuildDriftCount);
        sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "Sifter diagnostics: live_partials={0}, evicted_partials={1}, expired_partials={2}, evicted_threads={3}\n",
            report.LivePartials,
            report.EvictedPartials,
            report.ExpiredPartials,
            report.EvictedThreads);
        sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "Njordr integrity: rejections={0}, conservation_ok={1}\n",
            report.NjordrRejections,
            report.ConservationOk);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Determinism digest: {0}\n", report.DeterminismDigest);

        sb.Append("Patterns:\n");
        foreach (KeyValuePair<string, uint> kvp in report.PatternCounts)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "  {0}: {1}\n", kvp.Key, kvp.Value);
        }

        sb.Append("Surfaces:\n");
        foreach (KeyValuePair<string, uint> kvp in report.SurfaceDistribution)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "  {0}: {1}\n", kvp.Key, kvp.Value);
        }

        sb.Append("Voices:\n");
        foreach (KeyValuePair<string, uint> kvp in report.VoiceDistribution)
        {
            sb.AppendFormat(CultureInfo.InvariantCulture, "  {0}: {1}\n", kvp.Key, kvp.Value);
        }

        sb.AppendFormat(CultureInfo.InvariantCulture, "Dead storylets ({0}):\n", report.DeadStorylets.Count);
        for (int i = 0; i < report.DeadStorylets.Count; i++)
        {
            DeadStoryletEntry dead = report.DeadStorylets[i];
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "  {0} ({1}, {2}, {3}, spec={4}): {5}\n",
                dead.StoryletId,
                dead.PatternId,
                dead.Surface,
                dead.Voice,
                dead.CriterionSpecificity,
                dead.Reason);
        }

        sb.Append("Scenarios:\n");
        for (int i = 0; i < report.Scenarios.Count; i++)
        {
            ScenarioCoverageSummary sc = report.Scenarios[i];
            sb.AppendFormat(
                CultureInfo.InvariantCulture,
                "  {0}: commits={1}, threads={2}, beats={3}, violations={4}, drift={5}, evicted_p={6}, evicted_t={7}, rejections={8}, conservation={9}\n",
                sc.Name,
                sc.ProcessedCommits,
                sc.CompletedThreads,
                sc.WovenBeats,
                sc.EpistemicViolations,
                sc.RebuildDriftCount,
                sc.EvictedPartials,
                sc.EvictedThreads,
                sc.NjordrRejections,
                sc.ConservationOk);
        }

        if (report.FailureReasons.Count > 0)
        {
            sb.Append("Failures:\n");
            for (int i = 0; i < report.FailureReasons.Count; i++)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, "  {0}\n", report.FailureReasons[i]);
            }
        }

        return sb.ToString();
    }

    private static string ComputeSha256Prefixed(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        using (SHA256 sha = SHA256.Create())
        {
            if (!sha.TryComputeHash(bytes, hash, out int written) || written != 32)
            {
                throw new InvalidOperationException("SHA256 computation failed.");
            }
        }

        var sb = new StringBuilder("sha256:", 7 + 64);
        for (int i = 0; i < hash.Length; i++)
        {
            sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static bool TryParseArgs(string[] args, out NarrativeCiOptions options, out string error)
    {
        options = null;
        if (args == null || args.Length == 0 || !string.Equals(args[0], "ci", StringComparison.Ordinal))
        {
            error = "Missing or unknown subcommand; expected 'ci'.";
            return false;
        }

        IReadOnlyList<int> seeds = NarrativeCiOptions.DefaultSeeds;
        int ticks = NarrativeCiOptions.DefaultTicks;
        string format = NarrativeCiOptions.DefaultFormat;
        bool strictStorylets = false;

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--seeds", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for --seeds.";
                    return false;
                }

                string rawSeeds = args[++i];
                if (string.IsNullOrWhiteSpace(rawSeeds))
                {
                    error = "Empty value for --seeds.";
                    return false;
                }

                string[] parts = rawSeeds.Split(',');
                var parsedSeeds = new List<int>(parts.Length);
                for (int p = 0; p < parts.Length; p++)
                {
                    if (!int.TryParse(parts[p].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s))
                    {
                        error = $"Invalid integer seed '{parts[p]}' in --seeds.";
                        return false;
                    }
                    parsedSeeds.Add(s);
                }

                if (parsedSeeds.Count == 0)
                {
                    error = "At least one seed is required in --seeds.";
                    return false;
                }

                seeds = parsedSeeds;
            }
            else if (string.Equals(arg, "--ticks", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for --ticks.";
                    return false;
                }

                string rawTicks = args[++i];
                if (!int.TryParse(rawTicks, NumberStyles.Integer, CultureInfo.InvariantCulture, out int t) || t < 1)
                {
                    error = $"Invalid --ticks value '{rawTicks}'; expected integer >= 1.";
                    return false;
                }

                ticks = t;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for --format.";
                    return false;
                }

                string rawFormat = args[++i];
                if (!string.Equals(rawFormat, "text", StringComparison.Ordinal) &&
                    !string.Equals(rawFormat, "json", StringComparison.Ordinal))
                {
                    error = $"Invalid --format value '{rawFormat}'; expected 'text' or 'json'.";
                    return false;
                }

                format = rawFormat;
            }
            else if (string.Equals(arg, "--strict-storylets", StringComparison.Ordinal))
            {
                strictStorylets = true;
            }
            else
            {
                error = $"Unknown flag '{arg}'.";
                return false;
            }
        }

        options = new NarrativeCiOptions(seeds, ticks, format, strictStorylets);
        error = null;
        return true;
    }

    private static string FindRepoRoot()
    {
        string[] startDirs = { Environment.CurrentDirectory, AppContext.BaseDirectory };
        for (int i = 0; i < startDirs.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(startDirs[i]))
            {
                continue;
            }

            for (var dir = new DirectoryInfo(startDirs[i]); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "native", "aetherlight", "Cargo.toml")) &&
                    File.Exists(Path.Combine(dir.FullName, "GameData", "Aetheria.cc")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing native/aetherlight/Cargo.toml and GameData/Aetheria.cc.");
    }
}
