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
using System.Text.RegularExpressions;
using System.Threading;
using CultMath;
using GameCult.Caching;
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

public sealed class NarrativeSoakOptions
{
    public static readonly int[] DefaultSeeds = { 1 };
    public const int DefaultTicks = 48;
    public const int DefaultReloadAt = 24;
    public const string DefaultFormat = "text";

    public IReadOnlyList<int> Seeds { get; }
    public int Ticks { get; }
    public string Format { get; }
    public int ReloadAt { get; }

    public NarrativeSoakOptions(
        IReadOnlyList<int> seeds = null,
        int ticks = DefaultTicks,
        string format = DefaultFormat,
        int reloadAt = DefaultReloadAt)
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

        if (reloadAt < 0 || reloadAt >= ticks)
        {
            throw new ArgumentOutOfRangeException(nameof(reloadAt), reloadAt, $"ReloadAt must be in 0..{ticks - 1}.");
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
        ReloadAt = reloadAt;
    }
}

public sealed class NarrativeSoakSeedSummary
{
    [JsonPropertyName("seed")]
    public int Seed { get; }

    [JsonPropertyName("ticks")]
    public int Ticks { get; }

    [JsonPropertyName("reload_at")]
    public int ReloadAt { get; }

    [JsonPropertyName("journal_replay_parity_ok")]
    public bool JournalReplayParityOk { get; }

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

    [JsonPropertyName("nan_count")]
    public int NanCount { get; }

    [JsonPropertyName("max_per_source_pressure")]
    public uint MaxPerSourcePressure { get; }

    [JsonPropertyName("max_commitment_pressure")]
    public uint MaxCommitmentPressure { get; }

    [JsonPropertyName("fallback_token_leaks")]
    public int FallbackTokenLeaks { get; }

    [JsonPropertyName("bystander_leaks")]
    public int BystanderLeaks { get; }

    [JsonPropertyName("peaceful_scan_leverage_count")]
    public int PeacefulScanLeverageCount { get; }

    [JsonPropertyName("pattern_counts")]
    public IReadOnlyDictionary<string, uint> PatternCounts { get; }

    [JsonPropertyName("pattern_sources")]
    public IReadOnlyDictionary<string, string> PatternSources { get; }

    public NarrativeSoakSeedSummary(
        int seed,
        int ticks,
        int reloadAt,
        bool journalReplayParityOk,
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
        int nanCount,
        uint maxPerSourcePressure,
        uint maxCommitmentPressure,
        int fallbackTokenLeaks,
        int bystanderLeaks,
        int peacefulScanLeverageCount,
        IReadOnlyDictionary<string, uint> patternCounts,
        IReadOnlyDictionary<string, string> patternSources)
    {
        Seed = seed;
        Ticks = ticks;
        ReloadAt = reloadAt;
        JournalReplayParityOk = journalReplayParityOk;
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
        NanCount = nanCount;
        MaxPerSourcePressure = maxPerSourcePressure;
        MaxCommitmentPressure = maxCommitmentPressure;
        FallbackTokenLeaks = fallbackTokenLeaks;
        BystanderLeaks = bystanderLeaks;
        PeacefulScanLeverageCount = peacefulScanLeverageCount;
        PatternCounts = patternCounts;
        PatternSources = patternSources;
    }
}

public sealed class NarrativeSoakReport
{
    [JsonPropertyName("seeds")]
    public IReadOnlyList<int> Seeds { get; }

    [JsonPropertyName("ticks")]
    public int Ticks { get; }

    [JsonPropertyName("reload_at")]
    public int ReloadAt { get; }

    [JsonPropertyName("journal_replay_parity_ok")]
    public bool JournalReplayParityOk { get; }

    [JsonPropertyName("pattern_counts")]
    public IReadOnlyDictionary<string, uint> PatternCounts { get; }

    [JsonPropertyName("pattern_sources")]
    public IReadOnlyDictionary<string, string> PatternSources { get; }

    [JsonPropertyName("woven_beats")]
    public int WovenBeats { get; }

    [JsonPropertyName("epistemic_violations")]
    public int EpistemicViolations { get; }

    [JsonPropertyName("rebuild_drift_count")]
    public int RebuildDriftCount { get; }

    [JsonPropertyName("evicted_partials")]
    public long EvictedPartials { get; }

    [JsonPropertyName("evicted_threads")]
    public long EvictedThreads { get; }

    [JsonPropertyName("njordr_rejections")]
    public int NjordrRejections { get; }

    [JsonPropertyName("conservation_ok")]
    public bool ConservationOk { get; }

    [JsonPropertyName("nan_count")]
    public int NanCount { get; }

    [JsonPropertyName("max_per_source_pressure")]
    public uint MaxPerSourcePressure { get; }

    [JsonPropertyName("max_commitment_pressure")]
    public uint MaxCommitmentPressure { get; }

    [JsonPropertyName("fallback_token_leaks")]
    public int FallbackTokenLeaks { get; }

    [JsonPropertyName("bystander_leaks")]
    public int BystanderLeaks { get; }

    [JsonPropertyName("peaceful_scan_leverage_count")]
    public int PeacefulScanLeverageCount { get; }

    [JsonPropertyName("passed")]
    public bool Passed { get; }

    [JsonPropertyName("failure_reasons")]
    public IReadOnlyList<string> FailureReasons { get; }

    [JsonPropertyName("runs")]
    public IReadOnlyList<NarrativeSoakSeedSummary> Runs { get; }

    [JsonPropertyName("determinism_digest")]
    public string DeterminismDigest { get; }

    public NarrativeSoakReport(
        IReadOnlyList<int> seeds,
        int ticks,
        int reloadAt,
        bool journalReplayParityOk,
        IReadOnlyDictionary<string, uint> patternCounts,
        IReadOnlyDictionary<string, string> patternSources,
        int wovenBeats,
        int epistemicViolations,
        int rebuildDriftCount,
        long evictedPartials,
        long evictedThreads,
        int njordrRejections,
        bool conservationOk,
        int nanCount,
        uint maxPerSourcePressure,
        uint maxCommitmentPressure,
        int fallbackTokenLeaks,
        int bystanderLeaks,
        int peacefulScanLeverageCount,
        bool passed,
        IReadOnlyList<string> failureReasons,
        IReadOnlyList<NarrativeSoakSeedSummary> runs,
        string determinismDigest)
    {
        Seeds = seeds;
        Ticks = ticks;
        ReloadAt = reloadAt;
        JournalReplayParityOk = journalReplayParityOk;
        PatternCounts = patternCounts;
        PatternSources = patternSources;
        WovenBeats = wovenBeats;
        EpistemicViolations = epistemicViolations;
        RebuildDriftCount = rebuildDriftCount;
        EvictedPartials = evictedPartials;
        EvictedThreads = evictedThreads;
        NjordrRejections = njordrRejections;
        ConservationOk = conservationOk;
        NanCount = nanCount;
        MaxPerSourcePressure = maxPerSourcePressure;
        MaxCommitmentPressure = maxCommitmentPressure;
        FallbackTokenLeaks = fallbackTokenLeaks;
        BystanderLeaks = bystanderLeaks;
        PeacefulScanLeverageCount = peacefulScanLeverageCount;
        Passed = passed;
        FailureReasons = failureReasons;
        Runs = runs;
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

    private static readonly Regex FallbackTokenLeakRegex = new Regex(
        @"subj:|ent:|fact:|edge:|office:|commit:|aetheria\.faction:|aetheria\.npc:|aetheria\.installation:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> SoakPatternSources = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { Als.StarterPatternIds.PredatorySqueezeEscalation.Value, "sim-driven" },
        { Als.StarterPatternIds.FavorCalledOrEvaporating.Value, "sim-driven" },
        { Als.StarterPatternIds.DiscretionOrCapabilityStreak.Value, "sim-driven" },
        { Als.StarterPatternIds.DangerousKnowledgeLeverage.Value, "explicit-pilot-action" },
        { Als.StarterPatternIds.BlownCoverCareerRuin.Value, "explicit-pilot-action" },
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

        if (!TryParseCommand(args, out NarrativeCiOptions ciOptions, out NarrativeSoakOptions soakOptions, out string parseError))
        {
            stderr.WriteLine(parseError);
            stderr.WriteLine("usage: aetherdb narrative ci [--seeds <csv>] [--ticks <n>] [--format text|json] [--strict-storylets]");
            stderr.WriteLine("       aetherdb narrative soak [--seeds <csv>] [--ticks <n>] [--format text|json] [--reload-at <t>]");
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

        if (ciOptions != null)
        {
            NarrativeCiReport report;
            try
            {
                report = RunSuite(ciOptions, root);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Narrative CI execution failed: {ex.Message}");
                return 1;
            }

            string rendered = string.Equals(ciOptions.Format, "json", StringComparison.Ordinal)
                ? RenderJson(report)
                : RenderText(report);

            stdout.Write(rendered);
            if (!rendered.EndsWith('\n'))
            {
                stdout.Write('\n');
            }

            return report.Passed ? 0 : 1;
        }

        NarrativeSoakReport soakReport;
        try
        {
            soakReport = RunSoakSuite(soakOptions, root);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Narrative soak execution failed: {ex.Message}");
            if (ex is Al.AetherlightException alEx)
            {
                foreach (Al.PatchMismatch m in alEx.PatchMismatches)
                {
                    stderr.WriteLine($"  Mismatch: kind={m.Kind}, handle={m.Handle}, detail={m.DetailJson}");
                }
            }
            return 1;
        }

        string soakRendered = string.Equals(soakOptions.Format, "json", StringComparison.Ordinal)
            ? RenderSoakJson(soakReport)
            : RenderSoakText(soakReport);

        stdout.Write(soakRendered);
        if (!soakRendered.EndsWith('\n'))
        {
            stdout.Write('\n');
        }

        return soakReport.Passed ? 0 : 1;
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
            AetheriaSettingsData settings;
            using (var probeCache = AetheriaStores.Open(composedCatalogPath, catalogWritable: false, kindlessStation: _ => { }))
                settings = AetherDb.LoadSettings(probeCache, repoRoot);
            string startingHull = settings.StartingHullName;
            IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
                AetheriaStrategicHost.CreateCatalogQuartermasterConfig(repoRoot).BaseBands;

            for (int i = 0; i < options.Seeds.Count; i++)
            {
                int seed = options.Seeds[i];
                ScenarioCoverageSummary demoSummary = RunDemoTerminusSoak(
                    repoRoot,
                    composedCatalogPath,
                    scratchDir,
                    settings,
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
        if (sifter == null) throw new ArgumentNullException(nameof(sifter));
        return VerifyBeatEpistemically(beat, snap, sifter.GetRankedThreads(), minConfidence);
    }

    internal static IReadOnlyList<string> VerifyBeatEpistemically(
        Alw.WovenBeat beat,
        Al.ObserverSnapshot snap,
        IReadOnlyList<Als.DetectedArc> ranked,
        Al.Confidence minConfidence)
    {
        if (beat == null) throw new ArgumentNullException(nameof(beat));
        if (snap == null) throw new ArgumentNullException(nameof(snap));
        if (ranked == null) throw new ArgumentNullException(nameof(ranked));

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
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(Al.AetherlightSystemBridge).Assembly, ResolveAetherlightCli);
            }
            catch (InvalidOperationException)
            {
                // Another host/test harness already registered a resolver on this assembly.
            }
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
        AetheriaSettingsData settings,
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
            authored: null,
            startingHull: startingHull,
            matchRules: rules,
            gateConfig: AetheriaGateConfig.Closed,
            settings: settings);

        var voicesByImportKey = BuildFactionVoicesByImportKey(world);
        using var runHost = Al.AetherlightRunHost.CreateForRun(
            world.Cache,
            world.Galaxy,
            owner: new Al.PrincipalId("owner@aetheria.test"),
            title: $"DemoTerminus NarrativeCI Seed {seed}",
            defaultImportKeyVoices: voicesByImportKey,
            storylets: catalog,
            extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

        using AetherlightTickBridge bridge = AetherlightTickBridge.AttachToRunHost(
            runHost,
            world,
            VoiceForFaction);

        var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);
        var brainsByOffice = new Dictionary<OfficeKey, IStrategicBrain>();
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
                }
            }

            if (bridge.TryGetActorSubject(actor, out Al.SubjectId actorSubjId) && seenObservers.Add(actorSubjId))
            {
                observerIds.Add(actorSubjId);
            }
        }

        int wovenCount = 0;
        int epistemicViolations = 0;
        int njordrRejections = 0;
        bool conservationOk = true;

        for (int t = 1; t <= ticks; t++)
        {
            driver.Step(brainsByOffice);
            njordrRejections += world.LastTickRejections.Count;
            conservationOk &= world.Ledger.VerifyConservation();

            IReadOnlyList<Als.DetectedArc> ranked = runHost.CaptureSifterSnapshot().RankedThreads;
            for (int o = 0; o < observerIds.Count; o++)
            {
                Al.SubjectId observerId = observerIds[o];
                Al.ObserverSnapshot snap = runHost.Observer.GetKnowledge(observerId);

                for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
                {
                    Alw.DeliverySurface surface = AllSurfaces[sIdx];
                    IReadOnlyList<Alw.WovenBeat> beats = runHost.WeaveFor(observerId, surface);
                    for (int bIdx = 0; bIdx < beats.Count; bIdx++)
                    {
                        Alw.WovenBeat beat = beats[bIdx];
                        IReadOnlyList<string> v = VerifyBeatEpistemically(beat, snap, ranked, Al.Confidence.Believed);
                        if (v.Count > 0)
                        {
                            epistemicViolations += v.Count;
                            for (int vi = 0; vi < v.Count; vi++)
                            {
                                globalEpistemicDetails.Add($"demo-terminus:seed-{seed}:tick-{t}: {v[vi]}");
                            }
                        }

                        runHost.MarkBeatDelivered(beat);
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
        IReadOnlyList<string> drifts = CompareSifterSnapshots(scenarioName, runHost.CaptureSifterSnapshot(), rebuiltSifter.CaptureSnapshot());
        globalDriftDetails.AddRange(drifts);

        var localPatterns = AccumulateScenarioPatterns(runHost.PatternCounts, globalPatternCounts);
        Als.SifterDiagnostics diag = runHost.SifterDiagnostics;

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

    internal static Alw.FactionVoiceTag VoiceForFaction(Faction faction)
    {
        return MapDoctrineAxisToVoice(FactionStrategicProfile.FromFaction(faction).DominantAxis);
    }

    internal static Dictionary<Al.ImportKey, Alw.FactionVoiceTag> BuildFactionVoicesByImportKey(AetheriaNjordrWorld world)
    {
        var voices = new Dictionary<Al.ImportKey, Alw.FactionVoiceTag>();
        for (int i = 0; i < world.Galaxy.Factions.Length; i++)
        {
            Faction f = world.Galaxy.Factions[i];
            if (f == null) continue;
            string key = world.Cache.RefOf(f).Key.Value;
            voices[new Al.ImportKey("aetheria.faction", key)] = VoiceForFaction(f);
        }

        return voices;
    }

    internal static NarrativeSoakReport RunSoakSuite(NarrativeSoakOptions options, string repoRoot)
    {
        if (options == null) throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(repoRoot)) throw new ArgumentException("Repo root cannot be empty.", nameof(repoRoot));

        var globalPatternCounts = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllStarterPatterns.Length; i++)
        {
            globalPatternCounts[AllStarterPatterns[i].Value] = 0u;
        }

        var runs = new List<NarrativeSoakSeedSummary>(options.Seeds.Count);
        bool allParityOk = true;
        int totalWovenBeats = 0;
        int totalEpistemicViolations = 0;
        int totalRebuildDrift = 0;
        long totalEvictedPartials = 0L;
        long totalEvictedThreads = 0L;
        int totalNjordrRejections = 0;
        bool allConservationOk = true;
        int totalNanCount = 0;
        uint maxPressure = 0u;
        uint maxCommitPressure = 0u;
        int totalFallbackLeaks = 0;
        int totalBystanderLeaks = 0;
        int totalPeacefulScanLeverage = 0;
        var failureReasons = new List<string>();

        int seq = Interlocked.Increment(ref _scratchSeq);
        string scratchDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"aetheria-narrative-soak-{Environment.ProcessId}-{seq}")).FullName;

        try
        {
            string composedCatalogPath = AetherDb.ComposeBooted(repoRoot, scratchDir);
            AetheriaSettingsData settings;
            using (var probeCache = AetheriaStores.Open(composedCatalogPath, catalogWritable: false, kindlessStation: _ => { }))
                settings = AetherDb.LoadSettings(probeCache, repoRoot);
            string startingHull = settings.StartingHullName;
            IReadOnlyDictionary<CommodityKey, PriceBand> baseBands =
                AetheriaStrategicHost.CreateCatalogQuartermasterConfig(repoRoot).BaseBands;

            for (int i = 0; i < options.Seeds.Count; i++)
            {
                NarrativeSoakSeedSummary seedSummary = RunUnifiedFullStackSoakSeed(
                    repoRoot,
                    composedCatalogPath,
                    scratchDir,
                    settings,
                    startingHull,
                    baseBands,
                    options.Seeds[i],
                    options.Ticks,
                    options.ReloadAt,
                    globalPatternCounts,
                    failureReasons);

                runs.Add(seedSummary);
                allParityOk &= seedSummary.JournalReplayParityOk;
                totalWovenBeats += seedSummary.WovenBeats;
                totalEpistemicViolations += seedSummary.EpistemicViolations;
                totalRebuildDrift += seedSummary.RebuildDriftCount;
                totalEvictedPartials += seedSummary.EvictedPartials;
                totalEvictedThreads += seedSummary.EvictedThreads;
                totalNjordrRejections += seedSummary.NjordrRejections;
                allConservationOk &= seedSummary.ConservationOk;
                totalNanCount += seedSummary.NanCount;
                if (seedSummary.MaxPerSourcePressure > maxPressure)
                {
                    maxPressure = seedSummary.MaxPerSourcePressure;
                }
                if (seedSummary.MaxCommitmentPressure > maxCommitPressure)
                {
                    maxCommitPressure = seedSummary.MaxCommitmentPressure;
                }
                totalFallbackLeaks += seedSummary.FallbackTokenLeaks;
                totalBystanderLeaks += seedSummary.BystanderLeaks;
                totalPeacefulScanLeverage += seedSummary.PeacefulScanLeverageCount;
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

        if (!allParityOk) failureReasons.Add("Journal replay parity failed.");
        foreach (KeyValuePair<string, uint> kvp in globalPatternCounts)
        {
            if (kvp.Value == 0u) failureReasons.Add($"Pattern '{kvp.Key}' fired 0 times.");
        }
        if (totalWovenBeats <= 0) failureReasons.Add("Zero woven beats emitted.");
        if (totalEpistemicViolations > 0) failureReasons.Add($"Epistemic violations: {totalEpistemicViolations}.");
        if (totalRebuildDrift > 0) failureReasons.Add($"Rebuild drift: {totalRebuildDrift}.");
        if (totalEvictedPartials > 0L) failureReasons.Add($"Evicted partials: {totalEvictedPartials}.");
        if (totalEvictedThreads > 0L) failureReasons.Add($"Evicted threads: {totalEvictedThreads}.");
        if (totalNjordrRejections > 0) failureReasons.Add($"Njordr rejections: {totalNjordrRejections}.");
        if (!allConservationOk) failureReasons.Add("Ledger conservation failed.");
        if (totalNanCount > 0) failureReasons.Add($"NaN values detected: {totalNanCount}.");
        if (maxPressure > AetherlightTickBridge.MaxStrategicSqueezePressure)
        {
            failureReasons.Add($"Max per-source pressure {maxPressure} exceeded {AetherlightTickBridge.MaxStrategicSqueezePressure}.");
        }
        if (maxCommitPressure > AetherlightTickBridge.MaxStrategicSqueezePressure)
        {
            failureReasons.Add($"Max commitment pressure {maxCommitPressure} exceeded {AetherlightTickBridge.MaxStrategicSqueezePressure}.");
        }
        if (totalFallbackLeaks > 0) failureReasons.Add($"Fallback token leaks: {totalFallbackLeaks}.");
        if (totalBystanderLeaks > 0) failureReasons.Add($"Bystander leaks: {totalBystanderLeaks}.");
        if (totalPeacefulScanLeverage > 0) failureReasons.Add($"False leverage on peaceful scans: {totalPeacefulScanLeverage}.");

        bool passed = failureReasons.Count == 0;
        var preDigest = new NarrativeSoakReport(
            options.Seeds.ToArray(),
            options.Ticks,
            options.ReloadAt,
            allParityOk,
            globalPatternCounts,
            SoakPatternSources,
            totalWovenBeats,
            totalEpistemicViolations,
            totalRebuildDrift,
            totalEvictedPartials,
            totalEvictedThreads,
            totalNjordrRejections,
            allConservationOk,
            totalNanCount,
            maxPressure,
            maxCommitPressure,
            totalFallbackLeaks,
            totalBystanderLeaks,
            totalPeacefulScanLeverage,
            passed,
            failureReasons,
            runs,
            string.Empty);

        string digest = ComputeSha256Prefixed(Utf8NoBom.GetBytes(RenderSoakJson(preDigest)));
        return new NarrativeSoakReport(
            preDigest.Seeds,
            preDigest.Ticks,
            preDigest.ReloadAt,
            preDigest.JournalReplayParityOk,
            preDigest.PatternCounts,
            preDigest.PatternSources,
            preDigest.WovenBeats,
            preDigest.EpistemicViolations,
            preDigest.RebuildDriftCount,
            preDigest.EvictedPartials,
            preDigest.EvictedThreads,
            preDigest.NjordrRejections,
            preDigest.ConservationOk,
            preDigest.NanCount,
            preDigest.MaxPerSourcePressure,
            preDigest.MaxCommitmentPressure,
            preDigest.FallbackTokenLeaks,
            preDigest.BystanderLeaks,
            preDigest.PeacefulScanLeverageCount,
            preDigest.Passed,
            preDigest.FailureReasons,
            preDigest.Runs,
            digest);
    }

    internal static NarrativeSoakSeedSummary RunUnifiedFullStackSoakSeed(
        string repoRoot,
        string composedCatalogPath,
        string scratchDir,
        AetheriaSettingsData settings,
        string startingHull,
        IReadOnlyDictionary<CommodityKey, PriceBand> baseBands,
        int seed,
        int ticks,
        int reloadAt,
        SortedDictionary<string, uint> globalPatternCounts,
        List<string> failureDetails)
    {
        string runCcPath = Path.Combine(scratchDir, $"soak-run-seed-{seed}.cc");
        string reloadCcPath = Path.Combine(scratchDir, $"soak-reload-seed-{seed}.cc");
        if (File.Exists(runCcPath)) File.Delete(runCcPath);
        if (File.Exists(reloadCcPath)) File.Delete(reloadCcPath);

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
            authored: null,
            startingHull: startingHull,
            matchRules: rules,
            gateConfig: AetheriaGateConfig.Closed,
            activeZoneIndex: 0,
            settings: settings);

        Zone activeZone = world.Galaxy.Zones[0].Contents
            ?? throw new InvalidOperationException("Zone 0 has no live contents.");

        Faction side0Faction = world.GetSideFaction(0);
        Faction side1Faction = world.GetSideFaction(1);
        Faction employerFaction = world.Galaxy.Factions.FirstOrDefault(f =>
            world.Galaxy.HomeZones != null &&
            world.Galaxy.HomeZones.TryGetValue(f, out GalaxyZone hz) &&
            ReferenceEquals(hz, world.Galaxy.Zones[0])) ?? side1Faction;
        int employerZoneIndex = world.Galaxy.HomeZones != null &&
            world.Galaxy.HomeZones.TryGetValue(employerFaction, out GalaxyZone empHz)
            ? Math.Max(0, Array.IndexOf(world.Galaxy.Zones, empHz))
            : 0;
        int bystanderZone = world.Galaxy.Zones.Length > 1 ? 1 : 0;

        var pilotSeeds = new[]
        {
            new Al.RunPilotSeed("player", "Kael Vance", side0Faction, zoneIndex: employerZoneIndex),
            new Al.RunPilotSeed("rival", "Vex Daris", employerFaction, zoneIndex: employerZoneIndex, office: new Al.OfficeName("berth_factor")),
            new Al.RunPilotSeed("target", "Corin Vale", side1Faction, zoneIndex: 0),
            new Al.RunPilotSeed("bystander", "Mira Sol", side0Faction, zoneIndex: bystanderZone),
        };

        var voicesByImportKey = BuildFactionVoicesByImportKey(world);
        voicesByImportKey[new Al.ImportKey("aetheria.pilot", "player")] = VoiceForFaction(side0Faction);
        voicesByImportKey[new Al.ImportKey("aetheria.pilot", "rival")] = VoiceForFaction(employerFaction);
        voicesByImportKey[new Al.ImportKey("aetheria.pilot", "target")] = VoiceForFaction(side1Faction);
        voicesByImportKey[new Al.ImportKey("aetheria.pilot", "bystander")] = VoiceForFaction(side0Faction);

        Al.AetherlightRunHost initialHost = Al.AetherlightRunHost.CreateForRun(
            world.Cache,
            world.Galaxy,
            pilots: pilotSeeds,
            resources: new[] { "Harbor Berth 4B" },
            owner: new Al.PrincipalId("owner@aetheria.test"),
            title: $"DemoTerminus Unified Soak Seed {seed}",
            defaultImportKeyVoices: voicesByImportKey,
            extraAffordances: AetherlightTickBridge.CreateOrderAffordanceDeclarations());

        CultCache reopenedCache = null;
        Al.AetherlightRunHost activeHost = initialHost;
        AetherlightTickBridge bridge = null;

        try
        {
            bridge = AetherlightTickBridge.AttachToRunHost(activeHost, world, VoiceForFaction);
            var driver = new NjordrTickDriver(world, bridge, rootSeed, Nj.TickMinutes.OneMinute, rules);

            Al.SubjectId playerId = activeHost.LookupPilot("player");
            Al.SubjectId rivalId = activeHost.LookupPilot("rival");
            Al.SubjectId targetId = activeHost.LookupPilot("target");
            Al.SubjectId bystanderId = activeHost.LookupPilot("bystander");
            Al.SubjectId rivalFactionId = activeHost.LookupFaction(world.Cache, employerFaction);
            Al.EntityId berthResourceId = activeHost.LookupResource("Harbor Berth 4B");

            HullData hullData = world.Cache.GetByName<HullData>(startingHull) ?? world.Cache.GetAll<HullData>().First();
            CargoBayData bayData = world.Cache.GetAll<CargoBayData>().OrderBy(b => b.Name, StringComparer.Ordinal).First();
            SimpleCommodityData oreData = world.Cache.GetAll<SimpleCommodityData>().OrderBy(c => c.Name, StringComparer.Ordinal).First();

            Ship SpawnSoakShip(Faction ownerFaction, string shipName, CultMath.float3 pos)
            {
                int hullLot = world.Items.CreateLot(hullData, world.Cache.RefOf(ownerFaction), 0.5f);
                var hullItem = (EquippableItem)world.Items.CreateInstance(hullLot);
                var ship = new Ship(world.Items, activeZone, hullItem, new EntitySettings())
                {
                    Name = shipName,
                    Faction = ownerFaction,
                    Position = pos,
                };
                int bayLot = world.Items.CreateLot(bayData, world.Cache.RefOf(ownerFaction), 0.5f);
                var bayItem = (EquippableItem)world.Items.CreateInstance(bayLot);
                ship.CargoBays.Add(new EquippedCargoBay(world.Items, bayItem, new int2(1, 1), ship, "hold"));
                activeZone.Admit(ship, piloted: false);
                return ship;
            }

            Ship playerShip = SpawnSoakShip(side0Faction, "Vance Skiff", new CultMath.float3(100f, 0f, 0f));
            Ship rivalShip = SpawnSoakShip(side1Faction, "Daris Freighter", new CultMath.float3(105f, 0f, 0f));

            activeHost.Attach(activeZone);
            activeHost.BindEntity(playerShip, playerId);
            activeHost.BindEntity(rivalShip, rivalId);

            var brainsByOffice = new Dictionary<OfficeKey, IStrategicBrain>();
            var observerIds = new List<Al.SubjectId>();
            var seenObservers = new HashSet<Al.SubjectId>();
            var sideActors = new ActorKey[world.SideCount];
            for (int s = 0; s < world.SideCount; s++)
            {
                sideActors[s] = world.GetSideActor(s);
            }

            // Identify a contested cell where a side holds >= 3 places (>= 2 non-capital), preferring IndustrialMilitant
            // so tick-1 peer entry allows organic distressed concession (ReclamationRetaliation) -> PredatorySqueezeEscalation.
            OfficeKey? seedPeerOffice = null;
            CellKey seedPeerCell = default;
            PlaceKey seedPeerPlace = default;
            ActorKey seedPeerRecipient = default;
            for (int pass = 0; pass < 2 && !seedPeerOffice.HasValue; pass++)
            {
                for (int c = 0; c < world.ContestedCells.Count && !seedPeerOffice.HasValue; c++)
                {
                    CellKey cell = world.ContestedCells[c];
                    IReadOnlyList<PlaceKey> places = world.GetPlacesInCell(cell);
                    for (int s = 0; s < world.SideCount; s++)
                    {
                        if (pass == 0 &&
                            FactionStrategicProfile.FromFaction(world.GetSideFaction(s)).DominantAxis != StrategicDoctrineAxis.IndustrialMilitant)
                        {
                            continue;
                        }

                        ActorKey act = sideActors[s];
                        PlaceKey? cap = world.GetSideCapital(s);
                        var actPlaces = places.Where(p => world.GetStationOwner(p) == act).ToList();
                        var nonCap = actPlaces.Where(p => !cap.HasValue || p != cap.Value).ToList();
                        if (actPlaces.Count >= 3 && nonCap.Count >= 2 && world.SideCount > 1)
                        {
                            bool peerPresent = places.Any(p =>
                            {
                                ActorKey ow = world.GetStationOwner(p);
                                return ow != act && world.IsSideActor(ow);
                            });
                            if (!peerPresent)
                            {
                                seedPeerOffice = AetheriaNjordrWorld.OfficeKeyFor(act, cell);
                                seedPeerCell = cell;
                                seedPeerPlace = nonCap[0];
                                seedPeerRecipient = sideActors[(s + 1) % world.SideCount];
                            }
                            break;
                        }
                    }
                }
            }

            for (int s = 0; s < world.SideCount; s++)
            {
                ActorKey actor = sideActors[s];
                Faction faction = world.GetSideFaction(s);
                FactionStrategicProfile profile = FactionStrategicProfile.FromFaction(faction);

                var peers = new List<ActorKey>();
                for (int other = 0; other < world.SideCount; other++)
                {
                    if (other != s) peers.Add(sideActors[other]);
                }
                peers.Sort();

                var protectedPlaces = new HashSet<PlaceKey>();
                PlaceKey? capital = world.GetSideCapital(s);
                if (capital.HasValue) protectedPlaces.Add(capital.Value);

                var cfg = new SchemeBrainConfig(
                    baseBands: baseBands,
                    minEscrowReward: 50L,
                    maxEscrowReward: 150L,
                    phaseTimeoutTicks: 8,
                    allowAssetConcession: true,
                    eligibleConcessionRecipients: peers,
                    protectedPlaces: protectedPlaces,
                    obligationHorizonMinutes: 1);

                var brain = new StrategicSchemeBrain(profile, cfg);
                var zeroEscrowCfg = new SchemeBrainConfig(
                    baseBands: baseBands,
                    minEscrowReward: 0L,
                    maxEscrowReward: 0L,
                    phaseTimeoutTicks: 8,
                    allowAssetConcession: true,
                    eligibleConcessionRecipients: peers,
                    protectedPlaces: protectedPlaces,
                    obligationHorizonMinutes: 1);
                var zeroEscrowBrain = new StrategicSchemeBrain(profile, zeroEscrowCfg);
                for (int c = 0; c < world.ContestedCells.Count; c++)
                {
                    CellKey cell = world.ContestedCells[c];
                    OfficeKey office = AetheriaNjordrWorld.OfficeKeyFor(actor, cell);
                    IStrategicBrain officeBrain = (seedPeerOffice.HasValue && cell == seedPeerCell && actor == seedPeerRecipient)
                        ? zeroEscrowBrain
                        : brain;
                    if (seedPeerOffice.HasValue && office == seedPeerOffice.Value)
                    {
                        officeBrain = new TickOnePeerSeedBrain(brain, seedPeerPlace, seedPeerRecipient);
                    }
                    brainsByOffice[office] = officeBrain;
                    if (bridge.TryGetOfficeIncumbent(office, out Al.SubjectId incId) && seenObservers.Add(incId))
                    {
                        observerIds.Add(incId);
                    }
                }

                if (bridge.TryGetActorSubject(actor, out Al.SubjectId actorSubjId) && seenObservers.Add(actorSubjId))
                {
                    observerIds.Add(actorSubjId);
                }
            }

            if (seenObservers.Add(playerId)) observerIds.Add(playerId);
            if (seenObservers.Add(rivalId)) observerIds.Add(rivalId);
            if (seenObservers.Add(targetId)) observerIds.Add(targetId);

            int wovenCount = 0;
            int epistemicViolations = 0;
            int njordrRejections = 0;
            bool conservationOk = true;
            int nanCount = 0;
            uint maxPerSourcePressure = 0u;
            uint maxCommitmentPressure = 0u;
            int fallbackTokenLeaks = 0;
            int bystanderLeaks = 0;
            int peacefulScanLeverageCount = 0;
            bool journalReplayParityOk = true;

            // Load a small cargo unit onto playerShip for sim-driven CargoTransfer.
            var cargoStack = new SimpleCommodity { Data = world.Cache.RefOf<ItemData>(oreData), Quantity = 3 };
            playerShip.CargoBays[0].TryStore(cargoStack);
            var loggedOver4 = new HashSet<string>(StringComparer.Ordinal);

            for (int t = 1; t <= ticks; t++)
            {
                driver.Step(brainsByOffice);
                if (world.LastTickRejections.Count > 0)
                {
                    njordrRejections += world.LastTickRejections.Count;
                    for (int rIdx = 0; rIdx < world.LastTickRejections.Count; rIdx++)
                    {
                        OrderExecutionRejection rej = world.LastTickRejections[rIdx];
                        failureDetails.Add($"seed-{seed} tick-{t} (seedPeer={seedPeerOffice}): njordr rejection {rej.OrderKind} {rej.PlaceKey} {rej.Refusal}: {rej.Detail}");
                    }
                }
                conservationOk &= world.Ledger.VerifyConservation();

                if (t == 5)
                {
                    // Peaceful recon scan: must emit 0 DangerousKnowledgeLeverage.
                    playerShip.RecordInspection(rivalShip);
                    uint levAfterScan = activeHost.PatternCounts.TryGetValue(Als.StarterPatternIds.DangerousKnowledgeLeverage, out uint lc) ? lc : 0u;
                    if (levAfterScan > 0u)
                    {
                        peacefulScanLeverageCount += (int)levAfterScan;
                        failureDetails.Add($"seed-{seed}: peaceful scan at tick {t} triggered DangerousKnowledgeLeverage ({levAfterScan}).");
                    }
                }

                if (t == 6)
                {
                    // Sim-driven CargoTransfer (GiveEnd.Done -> Capability #1 for player).
                    rivalShip.Position = playerShip.Position + new CultMath.float3(5f, 0f, 0f);
                    var txItem = playerShip.CargoBays[0].Cargo.Keys.OfType<SimpleCommodity>().First();
                    CargoTransfer.Begin(playerShip, new GiveOrder(rivalShip, txItem, 1));
                    for (int f = 0; f < 5; f++) activeZone.Update(1.0f);
                    world.SyncActiveZoneStock();
                }

                for (int f = 0; f < 60; f++)
                {
                    activeZone.Update(1.0f);
                }
                world.SyncActiveZoneStock();

                if (t == 8)
                {
                    // Sim-driven unshielded hit + kill -> LastAttacker Capability #2 for player.
                    Ship targetShip = SpawnSoakShip(side1Faction, "Vale Courier", playerShip.Position + new CultMath.float3(10f, 0f, 0f));
                    activeHost.BindEntity(targetShip, targetId);
                    targetShip.IncomingHit.OnNext(playerShip);
                    targetShip.Hull.Durability = 1f;
                    targetShip.DamageHull(5f);
                }

                if (t == 10)
                {
                    // Second sim-driven CargoTransfer (GiveEnd.Done -> Capability #3 for player) plus contract/favor action if present.
                    rivalShip.Position = playerShip.Position + new CultMath.float3(5f, 0f, 0f);
                    var txItem2 = playerShip.CargoBays[0].Cargo.Keys.OfType<SimpleCommodity>().FirstOrDefault();
                    if (txItem2 != null)
                    {
                        CargoTransfer.Begin(playerShip, new GiveOrder(rivalShip, txItem2, 1));
                        for (int f = 0; f < 5; f++) activeZone.Update(1.0f);
                        world.SyncActiveZoneStock();
                    }

                    IReadOnlyList<Alw.WovenContractOffer> offers = activeHost.QueryContracts(playerId);
                    if (offers.Count > 0 && offers[0].Action != null)
                    {
                        activeHost.ExecuteAction(playerId, offers[0].Action, activeHost.HeadRevision);
                    }
                }

                if (t == 18)
                {
                    activeHost.SubmitPlay(Al.NarrativeCommand.BindDependency(rivalId, Al.DependencyTarget.Resource(berthResourceId)));
                }

                if (t == 20)
                {
                    // Explicit pilot/Einheri action: honest Claimed(playerId) scandal + co-located exposure.
                    Al.EntityId scandal = activeHost.DeclareScandalFact(
                        author: playerId,
                        implicated: rivalId,
                        eventRef: "manifest-tamper",
                        label: "Manifest Tampering",
                        statement: new Al.Statement("Altered customs seal on convoy berth."));
                    activeHost.ReportExposedIntel(playerId, scandal, rivalFactionId, channelId: null);
                }

                activeHost.FlushPendingNarrativeOutcomes();

                if (reloadAt > 0 && t == reloadAt)
                {
                    var (savedGame, savedZones) = RunSave.Capture(
                        world.Cache,
                        world.Galaxy,
                        activeZone,
                        playerShip,
                        Array.Empty<SavedActionBarBinding>(),
                        100);

                    using (var saveCache = AetheriaStores.Open(composedCatalogPath, runPath: reloadCcPath))
                    {
                        RunSave.Commit(saveCache, savedGame, savedZones, world.Items.Lots, activeHost.CaptureRunState());
                        saveCache.FlushAsync().GetAwaiter().GetResult();
                    }

                    Als.SifterSnapshot preReloadSnap = activeHost.CaptureSifterSnapshot();
                    ulong preRev = activeHost.HeadRevision;
                    string preDigest = activeHost.Observer.GetHead().StateDigest;

                    activeHost.Detach(activeZone);

                    reopenedCache = AetheriaStores.Open(composedCatalogPath, runPath: reloadCcPath, runReadOnly: true);
                    Al.AetherlightRunHost reloaded = Al.AetherlightRunHost.Load(
                        reopenedCache,
                        world.Galaxy,
                        defaultImportKeyVoices: voicesByImportKey);

                    IReadOnlyList<string> reloadDrifts = CompareSifterSnapshots(
                        $"soak-seed-{seed}-reload-t{t}",
                        preReloadSnap,
                        reloaded.CaptureSifterSnapshot());
                    if (reloadDrifts.Count > 0 ||
                        reloaded.HeadRevision != preRev ||
                        !string.Equals(reloaded.Observer.GetHead().StateDigest, preDigest, StringComparison.Ordinal))
                    {
                        journalReplayParityOk = false;
                        failureDetails.AddRange(reloadDrifts);
                    }

                    IReadOnlyDictionary<RecordId, StrategicRecord> carried = bridge.SnapshotRecords();
                    bridge.ReattachRunHost(reloaded, world, carried, VoiceForFaction);
                    if (activeHost.HasExternalClock || !reloaded.HasExternalClock)
                    {
                        journalReplayParityOk = false;
                        failureDetails.Add($"seed-{seed}: atomic external-clock swap failed at tick {t}.");
                    }

                    reloaded.Attach(activeZone);
                    reloaded.BindEntity(playerShip, playerId);
                    reloaded.BindEntity(rivalShip, rivalId);

                    activeHost.Dispose();
                    activeHost = reloaded;
                }

                // Check NaNs in side metrics.
                for (int s = 0; s < world.SideCount; s++)
                {
                    foreach (double val in world.GetSideMetrics(s).Values)
                    {
                        if (double.IsNaN(val) || double.IsInfinity(val))
                        {
                            nanCount++;
                        }
                    }
                }

                // Check max per-source squeeze pressure and CommitmentSource pressure explicitly in Sifter observer.
                for (int o = 0; o < observerIds.Count; o++)
                {
                    Al.ObserverSnapshot pSnap = activeHost.Observer.GetKnowledge(observerIds[o]);
                    for (int p = 0; p < pSnap.Pressures.Count; p++)
                    {
                        uint mag = pSnap.Pressures[p].Magnitude.Value;
                        if (pSnap.Pressures[p].Source is Al.PressureSource.CommitmentSource)
                        {
                            if (mag > maxCommitmentPressure)
                            {
                                maxCommitmentPressure = mag;
                            }
                            if (mag > AetherlightTickBridge.MaxStrategicSqueezePressure)
                            {
                                string cKey = $"commit:{observerIds[o].Value:N}:{mag}";
                                if (loggedOver4.Add(cKey))
                                {
                                    failureDetails.Add($"seed-{seed} tick-{t}: commitment pressure>{AetherlightTickBridge.MaxStrategicSqueezePressure} obs={observerIds[o].Value:N} mag={mag}");
                                }
                            }
                            continue;
                        }

                        if (mag > AetherlightTickBridge.MaxStrategicSqueezePressure)
                        {
                            string pKey = $"{observerIds[o].Value:N}:{pSnap.Pressures[p].Source.GetType().Name}:{mag}";
                            if (loggedOver4.Add(pKey))
                            {
                                failureDetails.Add($"seed-{seed} tick-{t}: pressure>{AetherlightTickBridge.MaxStrategicSqueezePressure} obs={observerIds[o].Value:N} src={pSnap.Pressures[p].Source.GetType().Name} mag={mag}");
                            }
                        }
                        if (mag > maxPerSourcePressure)
                        {
                            maxPerSourcePressure = mag;
                        }
                    }
                }

                IReadOnlyList<Als.DetectedArc> ranked = activeHost.CaptureSifterSnapshot().RankedThreads;
                for (int o = 0; o < observerIds.Count; o++)
                {
                    Al.SubjectId obs = observerIds[o];
                    Al.ObserverSnapshot snap = activeHost.Observer.GetKnowledge(obs);
                    for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
                    {
                        IReadOnlyList<Alw.WovenBeat> beats = activeHost.WeaveFor(obs, AllSurfaces[sIdx]);
                        for (int bIdx = 0; bIdx < beats.Count; bIdx++)
                        {
                            Alw.WovenBeat beat = beats[bIdx];
                            IReadOnlyList<string> v = VerifyBeatEpistemically(beat, snap, ranked, Al.Confidence.Believed);
                            if (v.Count > 0)
                            {
                                epistemicViolations += v.Count;
                                failureDetails.AddRange(v);
                            }

                            if (ContainsFallbackToken(beat))
                            {
                                fallbackTokenLeaks++;
                                failureDetails.Add($"seed-{seed} tick-{t}: fallback token leaked in '{beat.StoryletId}': {beat.FormattedText}");
                            }

                            activeHost.MarkBeatDelivered(beat);
                            wovenCount++;
                        }
                    }
                }

                // Verify out-of-zone bystander receives 0 tactical/scandal leaks.
                Al.ObserverSnapshot bystanderSnap = activeHost.Observer.GetKnowledge(bystanderId);
                for (int k = 0; k < bystanderSnap.Knowledge.Count; k++)
                {
                    Al.KnowledgeView kv = bystanderSnap.Knowledge[k];
                    if (kv.ImportKey.HasValue &&
                        string.Equals(kv.ImportKey.Value.Schema, "aetheria.record", StringComparison.Ordinal) &&
                        Al.AetherlightRunHost.IsTacticalEconomyRecordKey(kv.ImportKey.Value.RecordKey))
                    {
                        bystanderLeaks++;
                        failureDetails.Add($"seed-{seed} tick-{t}: bystander leaked tactical key '{kv.ImportKey.Value}'.");
                    }
                }

                for (int sIdx = 0; sIdx < AllSurfaces.Length; sIdx++)
                {
                    IReadOnlyList<Alw.WovenBeat> bystanderBeats = activeHost.WeaveFor(bystanderId, AllSurfaces[sIdx]);
                    for (int bIdx = 0; bIdx < bystanderBeats.Count; bIdx++)
                    {
                        Alw.WovenBeat bb = bystanderBeats[bIdx];
                        if (bb.CausalReceipt.PatternId == Als.StarterPatternIds.DangerousKnowledgeLeverage ||
                            bb.CausalReceipt.PatternId == Als.StarterPatternIds.BlownCoverCareerRuin)
                        {
                            bystanderLeaks++;
                            failureDetails.Add($"seed-{seed} tick-{t}: bystander received '{bb.CausalReceipt.PatternId}'.");
                        }
                    }
                }
            }

            // Final rebuild parity check across all ticks.
            var rebuiltSifter = new Als.AetherlightDeltaSifter(Als.StarterPatterns.CreateAll());
            ulong rebuildCursor = 0UL;
            DrainFromTickBridge(bridge, rebuiltSifter, ref rebuildCursor);
            IReadOnlyList<string> finalDrifts = CompareSifterSnapshots(
                $"soak-seed-{seed}-final",
                activeHost.CaptureSifterSnapshot(),
                rebuiltSifter.CaptureSnapshot());
            failureDetails.AddRange(finalDrifts);

            var localPatterns = AccumulateScenarioPatterns(activeHost.PatternCounts, globalPatternCounts);
            Als.SifterDiagnostics diag = activeHost.SifterDiagnostics;

            return new NarrativeSoakSeedSummary(
                seed,
                ticks,
                reloadAt,
                journalReplayParityOk,
                diag.ProcessedCommits,
                diag.CompletedThreads,
                wovenCount,
                epistemicViolations,
                finalDrifts.Count,
                diag.LivePartials,
                diag.EvictedPartials,
                diag.ExpiredPartials,
                diag.EvictedThreads,
                njordrRejections,
                conservationOk,
                nanCount,
                maxPerSourcePressure,
                maxCommitmentPressure,
                fallbackTokenLeaks,
                bystanderLeaks,
                peacefulScanLeverageCount,
                localPatterns,
                SoakPatternSources);
        }
        finally
        {
            bridge?.Dispose();
            activeHost?.Dispose();
            reopenedCache?.Dispose();
        }
    }

    private sealed class TickOnePeerSeedBrain : IStrategicBrain
    {
        private readonly IStrategicBrain _inner;
        private readonly PlaceKey _transferPlace;
        private readonly ActorKey _recipient;

        public TickOnePeerSeedBrain(IStrategicBrain inner, PlaceKey transferPlace, ActorKey recipient)
        {
            _inner = inner;
            _transferPlace = transferPlace;
            _recipient = recipient;
        }

        public string BrainKind => _inner.BrainKind;

        public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
        {
            if (facts.Tick == 1)
            {
                return new[]
                {
                    new StrategicOrderDraft(
                        new OrderId(facts.Office, "soak-peer-t1", 0),
                        new Nj.CommitmentKey(facts.Actor, "soak-peer-c-t1", 0),
                        new TransferOwnershipOrder(_transferPlace, _recipient))
                };
            }

            return _inner.Decide(facts);
        }
    }

    private static bool ContainsLeakOrPunctuationDefect(string text) =>
        !string.IsNullOrEmpty(text) &&
        (FallbackTokenLeakRegex.IsMatch(text) ||
         text.Contains("..", StringComparison.Ordinal) ||
         text.Contains(".).", StringComparison.Ordinal));

    internal static bool ContainsFallbackToken(Alw.WovenBeat beat)
    {
        if (beat == null) return false;
        if (ContainsLeakOrPunctuationDefect(beat.Title)) return true;
        if (ContainsLeakOrPunctuationDefect(beat.FormattedText)) return true;
        for (int i = 0; i < beat.ProposedActions.Count; i++)
        {
            Alw.ProposedWeaverAction action = beat.ProposedActions[i];
            if (ContainsLeakOrPunctuationDefect(action.Label)) return true;
            if (action.Speech.HasValue && ContainsLeakOrPunctuationDefect(action.Speech.Value.Value)) return true;
        }

        return false;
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
        return AccumulateScenarioPatterns(sifter.PatternCounts, globalPatternCounts);
    }

    private static SortedDictionary<string, uint> AccumulateScenarioPatterns(
        IReadOnlyDictionary<Als.PatternId, uint> counts,
        SortedDictionary<string, uint> globalPatternCounts)
    {
        var local = new SortedDictionary<string, uint>(StringComparer.Ordinal);
        for (int i = 0; i < AllStarterPatterns.Length; i++)
        {
            string key = AllStarterPatterns[i].Value;
            uint count = counts.TryGetValue(AllStarterPatterns[i], out uint c) ? c : 0u;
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

    internal static string RenderSoakJson(NarrativeSoakReport report)
    {
        return JsonSerializer.Serialize(report, JsonOptions);
    }

    internal static string RenderSoakText(NarrativeSoakReport report)
    {
        var sb = new StringBuilder(1024);
        sb.Append("Aetherlight Narrative Soak Report\n");
        sb.AppendFormat(CultureInfo.InvariantCulture, "Status: {0}\n", report.Passed ? "PASS" : "FAIL");
        sb.AppendFormat(CultureInfo.InvariantCulture, "Seeds: {0}\n", string.Join(",", report.Seeds));
        sb.AppendFormat(CultureInfo.InvariantCulture, "Ticks: {0}, ReloadAt: {1}\n", report.Ticks, report.ReloadAt);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Journal replay parity: {0}\n", report.JournalReplayParityOk);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Woven beats: {0}\n", report.WovenBeats);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Epistemic violations: {0}\n", report.EpistemicViolations);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Rebuild drift count: {0}\n", report.RebuildDriftCount);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Evicted partials/threads: {0}/{1}\n", report.EvictedPartials, report.EvictedThreads);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Njordr rejections: {0}, ConservationOk: {1}, NaNs: {2}\n", report.NjordrRejections, report.ConservationOk, report.NanCount);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Max per-source pressure: {0}, Max commitment pressure: {1}\n", report.MaxPerSourcePressure, report.MaxCommitmentPressure);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Fallback leaks: {0}, Bystander leaks: {1}, Peaceful scan leverage: {2}\n", report.FallbackTokenLeaks, report.BystanderLeaks, report.PeacefulScanLeverageCount);
        sb.AppendFormat(CultureInfo.InvariantCulture, "Determinism digest: {0}\n", report.DeterminismDigest);
        sb.Append("Patterns:\n");
        foreach (KeyValuePair<string, uint> kvp in report.PatternCounts)
        {
            string src = report.PatternSources.TryGetValue(kvp.Key, out string s) ? s : "unknown";
            sb.AppendFormat(CultureInfo.InvariantCulture, "  {0} ({1}): {2}\n", kvp.Key, src, kvp.Value);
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

    private static bool TryParseCommand(
        string[] args,
        out NarrativeCiOptions ciOptions,
        out NarrativeSoakOptions soakOptions,
        out string error)
    {
        ciOptions = null;
        soakOptions = null;
        if (args == null || args.Length == 0)
        {
            error = "Missing subcommand; expected 'ci' or 'soak'.";
            return false;
        }

        bool isCi = string.Equals(args[0], "ci", StringComparison.Ordinal);
        bool isSoak = string.Equals(args[0], "soak", StringComparison.Ordinal);
        if (!isCi && !isSoak)
        {
            error = $"Unknown subcommand '{args[0]}'; expected 'ci' or 'soak'.";
            return false;
        }

        IReadOnlyList<int> seeds = isCi ? NarrativeCiOptions.DefaultSeeds : NarrativeSoakOptions.DefaultSeeds;
        int ticks = isCi ? NarrativeCiOptions.DefaultTicks : NarrativeSoakOptions.DefaultTicks;
        string format = NarrativeCiOptions.DefaultFormat;
        bool strictStorylets = false;
        int reloadAt = NarrativeSoakOptions.DefaultReloadAt;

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
            else if (isCi && string.Equals(arg, "--strict-storylets", StringComparison.Ordinal))
            {
                strictStorylets = true;
            }
            else if (isSoak && string.Equals(arg, "--reload-at", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length)
                {
                    error = "Missing value for --reload-at.";
                    return false;
                }

                string rawReload = args[++i];
                if (!int.TryParse(rawReload, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) || r < 0)
                {
                    error = $"Invalid --reload-at value '{rawReload}'; expected integer >= 0.";
                    return false;
                }

                reloadAt = r;
            }
            else
            {
                error = $"Unknown flag '{arg}'.";
                return false;
            }
        }

        if (isSoak && reloadAt >= ticks)
        {
            error = $"--reload-at ({reloadAt}) must be less than --ticks ({ticks}).";
            return false;
        }

        if (isCi)
        {
            ciOptions = new NarrativeCiOptions(seeds, ticks, format, strictStorylets);
        }
        else
        {
            soakOptions = new NarrativeSoakOptions(seeds, ticks, format, reloadAt);
        }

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
