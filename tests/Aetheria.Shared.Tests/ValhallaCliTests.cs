using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using GameCult.Valhalla.Caching;
using GameCult.Valhalla.Host;
using Xunit;

public sealed class ValhallaCliTests
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static string Root => TestCatalog.FindRepoRoot();

    private const string TacticalDslSource = @"
policy ""cli_tactical_kiter"":
    rule escape_storm(when=zone.active and (zone.signed_dist <= 5.0 or zone.urgency >= 0.65)):
        move_to((0, 0, 0), speed_scale=1.0, fire_policy=opportunistic, reason_code=10)
    rule fight(when=best_hostile.exists):
        engage_target(best_hostile, 110.0, fire_when_aligned, 0.9, 1.0, 20)
    rule wait:
        hold(fire_policy=hold_fire, reason_code=30)
";

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir(string prefix = "aeth-vcli-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string Child(params string[] parts)
        {
            var all = new string[parts.Length + 1];
            all[0] = Path;
            Array.Copy(parts, 0, all, 1, parts.Length);
            return System.IO.Path.Combine(all);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string[] args, string rootOverride = null)
    {
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        int code = ValhallaCommand.Run(args, stdout, stderr, rootOverride ?? Root);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string WriteTempFile(string path, string content)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
    }

    private static void AssertValidJson(string jsonText)
    {
        Assert.False(string.IsNullOrWhiteSpace(jsonText));
        using var doc = JsonDocument.Parse(jsonText);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.DoesNotContain("NaN", jsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", jsonText, StringComparison.Ordinal);
    }

    [Fact]
    public void Tactical_AllFourLeagues_EmitValidReportsAndReplays()
    {
        using var tmp = new TempDir();
        string dslPath = WriteTempFile(tmp.Child("kiter.dsl"), TacticalDslSource);

        var leagueCases = new (string League, string[] ExtraArgs, string[] Bots)[]
        {
            ("duelist-1v1", Array.Empty<string>(), new[] { "builtin:goap", "builtin:utility" }),
            ("derelict-scramble", new[] { "--sides", "4" }, new[] { "builtin:goap", "builtin:utility", "builtin:bt", "builtin:minion" }),
            ("escort-convoy", Array.Empty<string>(), new[] { "builtin:bt", "dsl:" + dslPath }),
            ("facility-raid", Array.Empty<string>(), new[] { "dsl:" + dslPath, "builtin:minion" })
        };

        foreach (var (league, extraArgs, bots) in leagueCases)
        {
            string replayDir = tmp.Child("replays", league);
            var args = new List<string>
            {
                "tactical",
                "--league", league,
                "--bots"
            };
            args.AddRange(bots);
            args.AddRange(new[]
            {
                "--seeds", "1",
                "--seed-start", "7",
                "--mirrors", "2",
                "--max-sim-seconds", "1.5",
                "--code-rev", "cli-test-rev",
                "--replay-dir", replayDir,
                "--format", "json"
            });
            args.AddRange(extraArgs);

            var (code, stdout, stderr) = RunCli(args.ToArray());
            Assert.Equal(0, code);
            Assert.Equal(string.Empty, stderr);
            AssertValidJson(stdout);

            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal(league, doc.RootElement.GetProperty("metadata").GetProperty("leagueId").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("metadata").GetProperty("fixtureCount").GetInt32());
            }

            string r0 = Path.Combine(replayDir, "fixture-0000-seed-7.vhlr");
            string r1 = Path.Combine(replayDir, "fixture-0001-seed-7.vhlr");
            Assert.True(File.Exists(r0), $"Missing {r0}");
            Assert.True(File.Exists(r1), $"Missing {r1}");

            using (var fs = File.OpenRead(r0))
            {
                ValhallaReplayEnvelope env = ValhallaReplayEnvelope.Read(fs);
                Assert.Equal("aetheria.tactical", env.VerseId);
                Assert.Equal(league, env.LeagueId);
                Assert.Equal(7, env.Seed);
            }
        }
    }

    [Fact]
    public void Strategic_TicksAndGateEncoding_PersistStoreAndLeaderboard()
    {
        using var tmp = new TempDir();
        string storeDir = tmp.Child("store");
        string closedReplays = tmp.Child("replays-closed");
        string openReplays = tmp.Child("replays-open");
        string jsonOut = tmp.Child("out", "report.json");
        string ndjsonOut = tmp.Child("out", "telemetry.ndjson");

        // Gate flag error cases
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:quartermaster", "builtin:passive", "--seeds", "1", "--ticks", "2", "--gate", "open", "--code-rev", "rev1" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:quartermaster", "builtin:passive", "--seeds", "1", "--ticks", "2", "--gate", "open", "--gate-max-units", "0", "--code-rev", "rev1" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:quartermaster", "builtin:passive", "--seeds", "1", "--ticks", "2", "--gate", "open", "--gate-max-units", "-5", "--code-rev", "rev1" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:quartermaster", "builtin:passive", "--seeds", "1", "--ticks", "2", "--gate", "closed", "--gate-max-units", "5", "--code-rev", "rev1" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:quartermaster", "builtin:passive", "--seeds", "1", "--ticks", "0", "--code-rev", "rev1" }).ExitCode);

        // Run 1: closed gate
        var closedRes = RunCli(new[]
        {
            "strategic",
            "--bots", "builtin:quartermaster", "builtin:opportunist", "builtin:passive",
            "--seeds", "1",
            "--seed-start", "3",
            "--mirrors", "2",
            "--ticks", "5",
            "--gate", "closed",
            "--code-rev", "rev1",
            "--run-id", "run-001",
            "--store", storeDir,
            "--replay-dir", closedReplays,
            "--json-out", jsonOut,
            "--ndjson-out", ndjsonOut,
            "--format", "markdown"
        });
        Assert.Equal(0, closedRes.ExitCode);
        Assert.DoesNotContain("error", closedRes.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("# Valhalla Benchmark Run: run-001", closedRes.Stdout, StringComparison.Ordinal);
        Assert.True(File.Exists(jsonOut));
        Assert.True(File.Exists(ndjsonOut));
        AssertValidJson(File.ReadAllText(jsonOut));
        string[] ndjsonLines = File.ReadAllLines(ndjsonOut);
        Assert.Equal(4, ndjsonLines.Length);
        foreach (string line in ndjsonLines)
        {
            using var row = JsonDocument.Parse(line);
            Assert.Equal("demo-terminus", row.RootElement.GetProperty("scenarioId").GetString());
        }

        // Run 2: open gate (max-units 10)
        System.Threading.Thread.Sleep(20);
        var openRes = RunCli(new[]
        {
            "strategic",
            "--bots", "builtin:quartermaster", "builtin:passive",
            "--seeds", "1",
            "--seed-start", "4",
            "--mirrors", "1",
            "--ticks", "5",
            "--gate", "open",
            "--gate-max-units", "10",
            "--code-rev", "rev1",
            "--run-id", "run-002",
            "--store", storeDir,
            "--replay-dir", openReplays,
            "--format", "ndjson"
        });
        Assert.Equal(0, openRes.ExitCode);
        Assert.Equal(string.Empty, openRes.Stderr);

        string openReplayFile = Path.Combine(openReplays, "fixture-0000-seed-4.vhlr");
        Assert.True(File.Exists(openReplayFile));

        // Verify open:10 passes with --gate open --gate-max-units 10
        var verifyOk = RunCli(new[]
        {
            "verify",
            "--replay", openReplayFile,
            "--gate", "open",
            "--gate-max-units", "10",
            "--code-rev", "rev1",
            "--format", "json"
        });
        Assert.Equal(0, verifyOk.ExitCode);
        AssertValidJson(verifyOk.Stdout);

        // Verify open:10 fails with MetadataMismatch (exit 6) for mismatched gate-max-units or closed gate
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", openReplayFile, "--gate", "open", "--gate-max-units", "11", "--code-rev", "rev1" }).ExitCode);
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", openReplayFile, "--gate", "closed", "--code-rev", "rev1" }).ExitCode);

        // Leaderboard defaults to latest ascending run (run-002)
        var lbDefault = RunCli(new[]
        {
            "leaderboard",
            "--store", storeDir,
            "--verse", AetheriaStrategicHost.DefaultVerseId,
            "--league", AetheriaStrategicHost.DefaultLeagueId,
            "--format", "json"
        });
        Assert.Equal(0, lbDefault.ExitCode);
        AssertValidJson(lbDefault.Stdout);
        using (var doc = JsonDocument.Parse(lbDefault.Stdout))
        {
            Assert.Equal("run-002", doc.RootElement.GetProperty("selectedRunId").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("runs").GetArrayLength());
        }

        // Leaderboard explicit --run selects run-001
        var lbExplicit = RunCli(new[]
        {
            "leaderboard",
            "--store", storeDir,
            "--verse", AetheriaStrategicHost.DefaultVerseId,
            "--league", AetheriaStrategicHost.DefaultLeagueId,
            "--run", "run-001",
            "--format", "json"
        });
        Assert.Equal(0, lbExplicit.ExitCode);
        using (var doc = JsonDocument.Parse(lbExplicit.Stdout))
        {
            Assert.Equal("run-001", doc.RootElement.GetProperty("selectedRunId").GetString());
        }

        // Missing --run id exits 7
        Assert.Equal(7, RunCli(new[]
        {
            "leaderboard",
            "--store", storeDir,
            "--verse", AetheriaStrategicHost.DefaultVerseId,
            "--league", AetheriaStrategicHost.DefaultLeagueId,
            "--run", "does-not-exist"
        }).ExitCode);
    }

    [Fact]
    public void Verify_Reconstruction_BotEdgeCases_AndFailureExitCodes()
    {
        using var tmp = new TempDir();
        string dslPath = WriteTempFile(tmp.Child("orig.dsl"), TacticalDslSource);
        string relocatedDsl = WriteTempFile(tmp.Child("relocated", "moved_name.dsl"), TacticalDslSource);
        string alteredDsl = WriteTempFile(tmp.Child("altered.dsl"), TacticalDslSource.Replace("110.0", "120.0", StringComparison.Ordinal));

        // Self-play DSL run on facility-raid with CpuBudget/CpuPolicy
        string raidReplayDir = tmp.Child("raid-replays");
        var raidRun = RunCli(new[]
        {
            "tactical",
            "--league", "facility-raid",
            "--bots", "dsl:" + dslPath,
            "--seeds", "1",
            "--mirrors", "1",
            "--max-sim-seconds", "1.0",
            "--cpu-budget-ms", "250.5",
            "--cpu-policy", "ForfeitSide",
            "--code-rev", "verify-rev",
            "--replay-dir", raidReplayDir
        });
        Assert.Equal(0, raidRun.ExitCode);

        string raidReplay = Path.Combine(raidReplayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope raidEnv;
        using (var fs = File.OpenRead(raidReplay))
        {
            raidEnv = ValhallaReplayEnvelope.Read(fs);
        }
        string dslBotId = raidEnv.SideBotIds[0];
        Assert.Equal(raidEnv.SideBotIds[1], dslBotId);

        // Relocated identical DSL verifies under expected botId with --format text and --format json
        var verifyText = RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{relocatedDsl}", "--code-rev", "verify-rev", "--format", "text" });
        Assert.Equal(0, verifyText.ExitCode);
        Assert.Contains("status: Match", verifyText.Stdout, StringComparison.Ordinal);

        var verifyJson = RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{relocatedDsl}", "--code-rev", "verify-rev", "--format", "json" });
        Assert.Equal(0, verifyJson.ExitCode);
        AssertValidJson(verifyJson.Stdout);

        // --bot edge cases
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"builtin:goap=dsl:{dslPath}", "--code-rev", "verify-rev" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{dslPath}", "--bot", $"{dslBotId}=dsl:{relocatedDsl}", "--code-rev", "verify-rev" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{dslPath}", "--bot", $"extra=dsl:{relocatedDsl}", "--code-rev", "verify-rev" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", raidReplay, "--code-rev", "verify-rev" }).ExitCode);
        Assert.Equal(3, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{alteredDsl}", "--code-rev", "verify-rev" }).ExitCode);

        // Non-builtin side with empty SubmissionHashes exits 2
        var noHashesEnv = new ValhallaReplayEnvelope(
            raidEnv.VerseId, raidEnv.VerseRev, raidEnv.LeagueId, raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, raidEnv.ScenarioId, raidEnv.Seed, raidEnv.VariantTag, raidEnv.Roster,
            raidEnv.SideBotIds, raidEnv.EndReason, raidEnv.MaxSimSeconds, raidEnv.SimTime, raidEnv.TickCount,
            raidEnv.FixedDt, raidEnv.CpuBudgetMs, raidEnv.CpuPolicy, raidEnv.HostClass,
            Array.Empty<string>(), raidEnv.CommandFrames, raidEnv.DigestFrames, raidEnv.SystemEvents, raidEnv.FinalDigest);
        string noHashesPath = tmp.Child("no-hashes.vhlr");
        File.WriteAllBytes(noHashesPath, noHashesEnv.ToBytes());
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", noHashesPath, "--bot", $"{dslBotId}=dsl:{dslPath}", "--code-rev", "verify-rev" }).ExitCode);

        // Corrupt/truncated .vhlr exits 2
        string corruptPath = tmp.Child("corrupt.vhlr");
        byte[] validBytes = File.ReadAllBytes(raidReplay);
        File.WriteAllBytes(corruptPath, validBytes.Take(Math.Min(32, validBytes.Length / 2)).ToArray());
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", corruptPath, "--code-rev", "verify-rev" }).ExitCode);

        // Wrong CodeRev exits 6
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{dslPath}", "--code-rev", "wrong-rev" }).ExitCode);

        // Missing git HEAD without --code-rev exits 2
        string noGitRoot = tmp.Child("no-git-root");
        Directory.CreateDirectory(noGitRoot);
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", raidReplay, "--bot", $"{dslBotId}=dsl:{dslPath}" }, rootOverride: noGitRoot).ExitCode);

        // Tampered FinalDigest exits 5
        var tamperedDigestEnv = new ValhallaReplayEnvelope(
            raidEnv.VerseId, raidEnv.VerseRev, raidEnv.LeagueId, raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, raidEnv.ScenarioId, raidEnv.Seed, raidEnv.VariantTag, raidEnv.Roster,
            raidEnv.SideBotIds, raidEnv.EndReason, raidEnv.MaxSimSeconds, raidEnv.SimTime, raidEnv.TickCount,
            raidEnv.FixedDt, raidEnv.CpuBudgetMs, raidEnv.CpuPolicy, raidEnv.HostClass,
            raidEnv.SubmissionHashes, raidEnv.CommandFrames, raidEnv.DigestFrames, raidEnv.SystemEvents, raidEnv.FinalDigest ^ 0x1UL);
        string tamperedPath = tmp.Child("tampered-digest.vhlr");
        File.WriteAllBytes(tamperedPath, tamperedDigestEnv.ToBytes());
        Assert.Equal(5, RunCli(new[] { "verify", "--replay", tamperedPath, "--bot", $"{dslBotId}=dsl:{dslPath}", "--code-rev", "verify-rev" }).ExitCode);

        // Unknown VerseId & unknown LeagueId exit 4
        var unknownVerseEnv = new ValhallaReplayEnvelope(
            "unknown.verse", 1, "duelist-1v1", raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, raidEnv.ScenarioId, raidEnv.Seed, raidEnv.VariantTag, raidEnv.Roster,
            new[] { "builtin:goap", "builtin:utility" }, raidEnv.EndReason, raidEnv.MaxSimSeconds, raidEnv.SimTime, raidEnv.TickCount,
            raidEnv.FixedDt, raidEnv.CpuBudgetMs, raidEnv.CpuPolicy, raidEnv.HostClass,
            Array.Empty<string>(), raidEnv.CommandFrames, raidEnv.DigestFrames, raidEnv.SystemEvents, raidEnv.FinalDigest);
        string unknownVersePath = tmp.Child("unknown-verse.vhlr");
        File.WriteAllBytes(unknownVersePath, unknownVerseEnv.ToBytes());
        Assert.Equal(4, RunCli(new[] { "verify", "--replay", unknownVersePath, "--code-rev", "verify-rev" }).ExitCode);

        var unknownLeagueEnv = new ValhallaReplayEnvelope(
            "aetheria.tactical", 1, "unknown-league", raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, raidEnv.ScenarioId, raidEnv.Seed, raidEnv.VariantTag, raidEnv.Roster,
            new[] { "builtin:goap", "builtin:utility" }, raidEnv.EndReason, raidEnv.MaxSimSeconds, raidEnv.SimTime, raidEnv.TickCount,
            raidEnv.FixedDt, raidEnv.CpuBudgetMs, raidEnv.CpuPolicy, raidEnv.HostClass,
            Array.Empty<string>(), raidEnv.CommandFrames, raidEnv.DigestFrames, raidEnv.SystemEvents, raidEnv.FinalDigest);
        string unknownLeaguePath = tmp.Child("unknown-league.vhlr");
        File.WriteAllBytes(unknownLeaguePath, unknownLeagueEnv.ToBytes());
        Assert.Equal(4, RunCli(new[] { "verify", "--replay", unknownLeaguePath, "--code-rev", "verify-rev" }).ExitCode);

        // Malformed roster pre-guards (Duelist != 2, BR > 6, Escort != 2, Strategic FixedDt != 60) exit 6 (MetadataMismatch)
        var br7Roster = VerseRosterSpec.Symmetric(7, 1, "contender");
        var br7Env = new ValhallaReplayEnvelope(
            "aetheria.tactical", 1, "derelict-scramble", raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, "derelict-scramble", 0, "", br7Roster,
            Enumerable.Repeat("builtin:goap", 7).ToArray(), MatchEndReason.Timeout, 1.0, 1.0, 1,
            SimClock.GameStep, 0.0, CpuBudgetPolicy.Advisory, raidEnv.HostClass,
            Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL);
        string br7Path = tmp.Child("br7.vhlr");
        File.WriteAllBytes(br7Path, br7Env.ToBytes());
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", br7Path, "--code-rev", "verify-rev" }).ExitCode);

        var escort3Env = new ValhallaReplayEnvelope(
            "aetheria.tactical", 1, "escort-convoy", raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, "escort-convoy", 0, "", VerseRosterSpec.Symmetric(3, 1, "defender"),
            new[] { "builtin:goap", "builtin:utility", "builtin:bt" }, MatchEndReason.Timeout, 1.0, 1.0, 1,
            SimClock.GameStep, 0.0, CpuBudgetPolicy.Advisory, raidEnv.HostClass,
            Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL);
        string escort3Path = tmp.Child("escort3.vhlr");
        File.WriteAllBytes(escort3Path, escort3Env.ToBytes());
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", escort3Path, "--code-rev", "verify-rev" }).ExitCode);

        var duelist3Env = new ValhallaReplayEnvelope(
            "aetheria.tactical", 1, "duelist-1v1", raidEnv.CodeRev, raidEnv.CatalogRev,
            raidEnv.OntologyDigest, "duelist-1v1", 0, "", VerseRosterSpec.Symmetric(3, 1, "duelist"),
            new[] { "builtin:goap", "builtin:utility", "builtin:bt" }, MatchEndReason.Timeout, 1.0, 1.0, 1,
            SimClock.GameStep, 0.0, CpuBudgetPolicy.Advisory, raidEnv.HostClass,
            Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL);
        string duelist3Path = tmp.Child("duelist3.vhlr");
        File.WriteAllBytes(duelist3Path, duelist3Env.ToBytes());
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", duelist3Path, "--code-rev", "verify-rev" }).ExitCode);

        var badDtStrategicEnv = new ValhallaReplayEnvelope(
            AetheriaStrategicHost.DefaultVerseId, 1, AetheriaStrategicHost.DefaultLeagueId, "verify-rev", "cat",
            AetheriaStrategicHost.ComputeOntologyDigest(2), "demo-terminus", 0, "", VerseRosterSpec.Symmetric(2, 1, "contender"),
            new[] { "builtin:passive", "builtin:opportunist" }, MatchEndReason.Timeout, 60.0, 60.0, 1,
            15.0, 0.0, CpuBudgetPolicy.Advisory, raidEnv.HostClass,
            Array.Empty<string>(), Array.Empty<ReplayCommandFrame>(), Array.Empty<ReplayDigestFrame>(), Array.Empty<ReplaySystemEvent>(), 0UL);
        string badDtPath = tmp.Child("bad-dt-strategic.vhlr");
        File.WriteAllBytes(badDtPath, badDtStrategicEnv.ToBytes());
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", badDtPath, "--code-rev", "verify-rev" }).ExitCode);

        // Duelist, BR (--sides 3), Escort verify round-trips
        foreach (var (league, extra, bots) in new[]
        {
            ("duelist-1v1", Array.Empty<string>(), new[] { "builtin:goap", "builtin:utility" }),
            ("derelict-scramble", new[] { "--sides", "3" }, new[] { "builtin:goap", "builtin:bt" }),
            ("escort-convoy", Array.Empty<string>(), new[] { "builtin:goap", "builtin:minion" })
        })
        {
            string rDir = tmp.Child("rt-" + league);
            var cmd = new List<string> { "tactical", "--league", league, "--bots" };
            cmd.AddRange(bots);
            cmd.AddRange(new[] { "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "1.0", "--code-rev", "rt-rev", "--replay-dir", rDir });
            cmd.AddRange(extra);
            Assert.Equal(0, RunCli(cmd.ToArray()).ExitCode);
            Assert.Equal(0, RunCli(new[] { "verify", "--replay", Path.Combine(rDir, "fixture-0000-seed-0.vhlr"), "--code-rev", "rt-rev" }).ExitCode);
        }
    }

    [Fact]
    public void StoreGuards_AndResolveCodeRevFailure()
    {
        using var tmp = new TempDir();

        // File path as --store exits 2
        string fileStore = WriteTempFile(tmp.Child("not-a-dir"), "x");
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "r", "--store", fileStore }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "leaderboard", "--store", fileStore, "--verse", "aetheria.tactical", "--league", "duelist-1v1" }).ExitCode);

        // Directory holding any of the 6 forbidden markers exits 2 without modifying markers
        string[] markers = { "Aetheria.cc", "run.cc", "player.cc", "Aetheria.cc.records", "run.cc.records", "player.cc.records" };
        foreach (string marker in markers)
        {
            string dir = tmp.Child("marker-" + marker);
            Directory.CreateDirectory(dir);
            string markerPath = Path.Combine(dir, marker);
            if (marker.EndsWith(".records", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(markerPath);
                WriteTempFile(Path.Combine(markerPath, "sentinel.txt"), "untouched");
            }
            else
            {
                WriteTempFile(markerPath, "untouched");
            }

            Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "r", "--store", dir }).ExitCode);
            Assert.Equal(2, RunCli(new[] { "leaderboard", "--store", dir, "--verse", "aetheria.tactical", "--league", "duelist-1v1" }).ExitCode);
            Assert.False(File.Exists(Path.Combine(dir, "valhalla.cc")));
        }

        // Missing --store dir on leaderboard exits 7
        Assert.Equal(7, RunCli(new[] { "leaderboard", "--store", tmp.Child("missing-store"), "--verse", "aetheria.tactical", "--league", "duelist-1v1" }).ExitCode);

        // Empty existing dir without valhalla.cc exits 0 with selectedRunId == null
        string emptyDir = tmp.Child("empty-store");
        Directory.CreateDirectory(emptyDir);
        var emptyLb = RunCli(new[] { "leaderboard", "--store", emptyDir, "--verse", "aetheria.tactical", "--league", "duelist-1v1", "--format", "json" });
        Assert.Equal(0, emptyLb.ExitCode);
        AssertValidJson(emptyLb.Stdout);
        using (var doc = JsonDocument.Parse(emptyLb.Stdout))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("selectedRunId").ValueKind);
            Assert.Equal(0, doc.RootElement.GetProperty("runs").GetArrayLength());
        }

        // Duplicate --run-id exits 7
        string storeDir = tmp.Child("dup-store");
        Assert.Equal(0, RunCli(new[]
        {
            "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility",
            "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "r1",
            "--run-id", "dup-run", "--store", storeDir
        }).ExitCode);
        Assert.Equal(7, RunCli(new[]
        {
            "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility",
            "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "r1",
            "--run-id", "dup-run", "--store", storeDir
        }).ExitCode);

        // Missing git HEAD without --code-rev exits 2
        string noGitRoot = tmp.Child("no-git");
        Directory.CreateDirectory(noGitRoot);
        var noGitRes = RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1" }, rootOverride: noGitRoot);
        Assert.Equal(2, noGitRes.ExitCode);
        Assert.DoesNotContain("unknown", noGitRes.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TacticalDllPolicy_Families_FreshInstances_AndSiblingTamper()
    {
        using var tmp = new TempDir();
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string njordrAsm = typeof(IStrategicBrain).Assembly.Location;
        string aetherDbAsm = typeof(AetheriaTacticalHost).Assembly.Location;

        string projDir = tmp.Child("tactical-probes");
        string csproj = WriteTempFile(Path.Combine(projDir, "TacticalProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Einherjar""><HintPath>{einherjarAsm}</HintPath><Private>false</Private></Reference>
    <Reference Include=""GameCult.Njordr"" Condition=""'$(WithNjordr)' == 'true'""><HintPath>{njordrAsm}</HintPath><Private>false</Private></Reference>
    <Reference Include=""AetherDb"" Condition=""'$(WithAetherDb)' == 'true'""><HintPath>{aetherDbAsm}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>");

        WriteTempFile(Path.Combine(projDir, "ProbeBot.cs"), @"
using System;
using GameCult.Einherjar;

public sealed class TacticalProbeBrain : IEinherjarBrain
{
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }

    public TacticalIntent Decide(in EinheriObservation obs)
    {
#if PROBE_BUILTIN
        var b = new GameCult.Einherjar.BuiltinBrains.GoapEinherjarBrain();
        return b.Decide(obs);
#elif PROBE_POLICY
        if (typeof(GameCult.Einherjar.Policy.EinherjarPolicyBrain).FullName == ""z"")
            return TacticalIntent.Hold();
        return TacticalIntent.Hold();
#elif PROBE_REGISTRY
        _ = EinherjarRegistry.CreateDefault();
        return TacticalIntent.Hold();
#elif PROBE_ONTOLOGY
        _ = new SmartObjectOntologyBuilder();
        return TacticalIntent.Hold();
#elif PROBE_HOST
        if (typeof(AetheriaTacticalHost).FullName == ""z"")
            return TacticalIntent.Hold();
        return TacticalIntent.Hold();
#elif PROBE_NJORDR
        if (typeof(GameCult.Njordr.IStrategicBrain).FullName == ""z"")
            return TacticalIntent.Hold();
        return TacticalIntent.Hold();
#elif PROBE_REFLECTION
        if (typeof(TacticalProbeBrain).Assembly.FullName == ""z"")
            return TacticalIntent.Hold();
        return TacticalIntent.Hold();
#elif PROBE_IO
        _ = System.IO.File.Exists(""x"");
        return TacticalIntent.Hold();
#else
        return TacticalIntent.Hold();
#endif
    }
}
");

        RunDotnetRestore(csproj);

        // Valid DLL: fresh instances, CLI run + verify round-trip, collectible WeakReference unload
        string validOut = tmp.Child("out-valid");
        string validDll = BuildProbeDll(csproj, validOut, "ValidTacticalBot", Array.Empty<string>());

        WeakReference weakAlc = LoadUseAndUnloadTacticalDll(validDll);
        ForceCollect();
        Assert.False(weakAlc.IsAlive, "IsolatedBotLoadContext should unload after Dispose.");

        string replayDir = tmp.Child("dll-replays");
        var runRes = RunCli(new[]
        {
            "tactical",
            "--league", "duelist-1v1",
            "--bots", "dll:" + validDll, "builtin:utility",
            "--seeds", "1",
            "--mirrors", "1",
            "--max-sim-seconds", "1.0",
            "--code-rev", "dll-rev",
            "--replay-dir", replayDir
        });
        Assert.Equal(0, runRes.ExitCode);

        string replayPath = Path.Combine(replayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope env;
        using (var fs = File.OpenRead(replayPath))
        {
            env = ValhallaReplayEnvelope.Read(fs);
        }
        string dllBotId = env.SideBotIds[0];
        Assert.StartsWith("dll:ValidTacticalBot-", dllBotId, StringComparison.Ordinal);
        Assert.Equal(0, RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{dllBotId}=dll:{validDll}", "--code-rev", "dll-rev" }).ExitCode);

        // Forbidden families
        var probes = new (string Name, string[] Props)[]
        {
            ("PROBE_BUILTIN", new[] { "-p:DefineConstants=PROBE_BUILTIN" }),
            ("PROBE_POLICY", new[] { "-p:DefineConstants=PROBE_POLICY" }),
            ("PROBE_REGISTRY", new[] { "-p:DefineConstants=PROBE_REGISTRY" }),
            ("PROBE_ONTOLOGY", new[] { "-p:DefineConstants=PROBE_ONTOLOGY" }),
            ("PROBE_HOST", new[] { "-p:DefineConstants=PROBE_HOST", "-p:WithAetherDb=true" }),
            ("PROBE_NJORDR", new[] { "-p:DefineConstants=PROBE_NJORDR", "-p:WithNjordr=true" }),
            ("PROBE_REFLECTION", new[] { "-p:DefineConstants=PROBE_REFLECTION" }),
            ("PROBE_IO", new[] { "-p:DefineConstants=PROBE_IO" })
        };

        foreach (var (name, props) in probes)
        {
            string badDll = BuildProbeDll(csproj, tmp.Child("bad-" + name), "Bad_" + name, props);
            var badRes = RunCli(new[]
            {
                "tactical", "--league", "duelist-1v1", "--bots", "dll:" + badDll, "builtin:utility",
                "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "dll-rev"
            });
            Assert.True(badRes.ExitCode == 3, $"Tactical probe {name} expected exit 3, got {badRes.ExitCode}: {badRes.Stderr}");
        }

        // Multi-DLL sibling tests (forbidden sibling API + sibling-byte tamper)
        TestTacticalMultiDllSiblingAndTamper(tmp, einherjarAsm);
    }

    [Fact]
    public void StrategicDllPolicy_Families_FreshInstances_AndSiblingTamper()
    {
        using var tmp = new TempDir();
        string njordrAsm = typeof(IStrategicBrain).Assembly.Location;
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string aetherDbAsm = typeof(AetheriaStrategicHost).Assembly.Location;

        string projDir = tmp.Child("strategic-probes");
        string csproj = WriteTempFile(Path.Combine(projDir, "StrategicProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Njordr""><HintPath>{njordrAsm}</HintPath><Private>false</Private></Reference>
    <Reference Include=""GameCult.Einherjar"" Condition=""'$(WithEinherjar)' == 'true'""><HintPath>{einherjarAsm}</HintPath><Private>false</Private></Reference>
    <Reference Include=""AetherDb"" Condition=""'$(WithAetherDb)' == 'true'""><HintPath>{aetherDbAsm}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>");

        WriteTempFile(Path.Combine(projDir, "ProbeBot.cs"), @"
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using GameCult.Njordr;

public sealed class StrategicProbeBrain : IStrategicBrain
{
    public string BrainKind => ""probe-strategic"";

    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
    {
        ReadOnlyCollection<PlaceKey> places = facts.DelegatedPlaces;
        _ = places.Count;
#if PROBE_LEDGER
        if (typeof(NjordrLedger).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_GATE
        if (typeof(LocalAuthorityGate).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_DRIVER
        if (typeof(NjordrTickDriver).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_WORLD
        if (typeof(INjordrWorld).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_TICKRESULT
        if (typeof(WorldTickResult).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_ADMITTER
        if (typeof(OrderAdmitter).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_AUTHTICK
        if (typeof(AuthorityTickResult).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_OFFICE
        if (typeof(OfficeRegistration).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_DENIED
        if (typeof(DeniedOrder).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_COMMIT
        if (typeof(LedgerCommit).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_QUARTERMASTER
        if (typeof(QuartermasterBrain).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_AETHERWORLD
        if (typeof(AetheriaNjordrWorld).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_EINHERJAR
        if (typeof(GameCult.Einherjar.IEinherjarBrain).FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_REFLECTION
        if (typeof(StrategicProbeBrain).Assembly.FullName == ""z"") return Array.Empty<StrategicOrderDraft>();
#elif PROBE_IO
        _ = System.IO.File.Exists(""x"");
#endif
        return Array.Empty<StrategicOrderDraft>();
    }
}
");

        RunDotnetRestore(csproj);

        string validDll = BuildProbeDll(csproj, tmp.Child("out-valid"), "ValidStrategicBot", Array.Empty<string>());

        WeakReference weakAlc = LoadUseAndUnloadStrategicDll(validDll);
        ForceCollect();
        Assert.False(weakAlc.IsAlive, "Strategic IsolatedBotLoadContext should unload after Dispose.");

        string replayDir = tmp.Child("s-replays");
        var runRes = RunCli(new[]
        {
            "strategic",
            "--bots", "dll:" + validDll, "builtin:passive",
            "--seeds", "1",
            "--mirrors", "1",
            "--ticks", "2",
            "--code-rev", "sdll-rev",
            "--replay-dir", replayDir
        });
        Assert.Equal(0, runRes.ExitCode);

        string replayPath = Path.Combine(replayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope env;
        using (var fs = File.OpenRead(replayPath))
        {
            env = ValhallaReplayEnvelope.Read(fs);
        }
        string dllBotId = env.SideBotIds[0];
        Assert.StartsWith("dll:ValidStrategicBot-", dllBotId, StringComparison.Ordinal);
        var verifyDllRes = RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{dllBotId}=dll:{validDll}", "--code-rev", "sdll-rev" });
        Assert.True(verifyDllRes.ExitCode == 0, $"Expected exit 0, got {verifyDllRes.ExitCode}: stdout={verifyDllRes.Stdout} stderr={verifyDllRes.Stderr}");

        var probes = new (string Name, string[] Props)[]
        {
            ("PROBE_LEDGER", new[] { "-p:DefineConstants=PROBE_LEDGER" }),
            ("PROBE_GATE", new[] { "-p:DefineConstants=PROBE_GATE" }),
            ("PROBE_DRIVER", new[] { "-p:DefineConstants=PROBE_DRIVER" }),
            ("PROBE_WORLD", new[] { "-p:DefineConstants=PROBE_WORLD" }),
            ("PROBE_TICKRESULT", new[] { "-p:DefineConstants=PROBE_TICKRESULT" }),
            ("PROBE_ADMITTER", new[] { "-p:DefineConstants=PROBE_ADMITTER" }),
            ("PROBE_AUTHTICK", new[] { "-p:DefineConstants=PROBE_AUTHTICK" }),
            ("PROBE_OFFICE", new[] { "-p:DefineConstants=PROBE_OFFICE" }),
            ("PROBE_DENIED", new[] { "-p:DefineConstants=PROBE_DENIED" }),
            ("PROBE_COMMIT", new[] { "-p:DefineConstants=PROBE_COMMIT" }),
            ("PROBE_QUARTERMASTER", new[] { "-p:DefineConstants=PROBE_QUARTERMASTER" }),
            ("PROBE_AETHERWORLD", new[] { "-p:DefineConstants=PROBE_AETHERWORLD", "-p:WithAetherDb=true" }),
            ("PROBE_EINHERJAR", new[] { "-p:DefineConstants=PROBE_EINHERJAR", "-p:WithEinherjar=true" }),
            ("PROBE_REFLECTION", new[] { "-p:DefineConstants=PROBE_REFLECTION" }),
            ("PROBE_IO", new[] { "-p:DefineConstants=PROBE_IO" })
        };

        foreach (var (name, props) in probes)
        {
            string badDll = BuildProbeDll(csproj, tmp.Child("sbad-" + name), "SBad_" + name, props);
            var badRes = RunCli(new[]
            {
                "strategic", "--bots", "dll:" + badDll, "builtin:passive",
                "--seeds", "1", "--mirrors", "1", "--ticks", "2", "--code-rev", "sdll-rev"
            });
            Assert.True(badRes.ExitCode == 3, $"Strategic probe {name} expected exit 3, got {badRes.ExitCode}: {badRes.Stderr}");
        }

        // Multi-DLL sibling tests
        TestStrategicMultiDllSiblingAndTamper(tmp, njordrAsm);
    }

    [Fact]
    public void CliValidation_RejectsDslOnStrategic_DuplicateBots_AndBadFlags()
    {
        using var tmp = new TempDir();
        string dslA = WriteTempFile(tmp.Child("a.dsl"), TacticalDslSource);
        string dslComma = WriteTempFile(tmp.Child("bot,with,commas.dsl"), TacticalDslSource);

        // dsl: on strategic exits 2
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "dsl:" + dslA, "builtin:passive", "--seeds", "1", "--ticks", "2", "--code-rev", "r" }).ExitCode);

        // Duplicate builtin or identical dsl files exit 2
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:goap", "--seeds", "1", "--code-rev", "r" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "dsl:" + dslA, "dsl:" + dslA, "--seeds", "1", "--code-rev", "r" }).ExitCode);

        // --sides on non-BR leagues exits 2
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--sides", "2", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "r" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "escort-convoy", "--sides", "2", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "r" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "facility-raid", "--sides", "2", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "r" }).ExitCode);

        // Unsupported strategic --scenario exits 2
        Assert.Equal(2, RunCli(new[] { "strategic", "--bots", "builtin:passive", "builtin:opportunist", "--seeds", "1", "--scenario", "other", "--code-rev", "r" }).ExitCode);

        // Unknown flags, missing values, whitespace code-rev exit 2
        Assert.Equal(2, RunCli(Array.Empty<string>()).ExitCode);
        Assert.Equal(2, RunCli(new[] { "unknown-sub" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--unknown-flag", "x" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "--seeds", "1" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "builtin:goap", "builtin:utility", "--seeds", "1", "--code-rev", "   " }).ExitCode);

        // Variadic --bots preserves paths containing commas without splitting
        var commaRes = RunCli(new[]
        {
            "tactical",
            "--league", "duelist-1v1",
            "--bots", "dsl:" + dslComma, "builtin:utility",
            "--seeds", "1",
            "--mirrors", "1",
            "--max-sim-seconds", "0.5",
            "--code-rev", "comma-rev",
            "--format", "json"
        });
        Assert.Equal(0, commaRes.ExitCode);
        AssertValidJson(commaRes.Stdout);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadUseAndUnloadTacticalDll(string dllPath)
    {
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using LoadedBotSet<IEinherjarBrain> loaded = ValhallaBotLoader.LoadTacticalForRun(new[] { "dll:" + dllPath }, err, out int code);
        Assert.Equal(0, code);
        Assert.NotNull(loaded);
        Assert.Single(loaded.Handles);
        IEinherjarBrain b1 = loaded.GetBrain(loaded.BotIds[0]);
        IEinherjarBrain b2 = loaded.GetBrain(loaded.BotIds[0]);
        Assert.NotNull(b1);
        Assert.NotNull(b2);
        Assert.False(ReferenceEquals(b1, b2));
        return loaded.Handles[0].WeakReference;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadUseAndUnloadStrategicDll(string dllPath)
    {
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using LoadedBotSet<IStrategicBrain> loaded = ValhallaBotLoader.LoadStrategicForRun(
            new[] { "dll:" + dllPath },
            () => AetheriaStrategicHost.CreateCatalogQuartermasterConfig(Root),
            err,
            out int code);
        Assert.Equal(0, code);
        Assert.NotNull(loaded);
        Assert.Single(loaded.Handles);
        IStrategicBrain b1 = loaded.GetBrain(loaded.BotIds[0]);
        IStrategicBrain b2 = loaded.GetBrain(loaded.BotIds[0]);
        Assert.NotNull(b1);
        Assert.NotNull(b2);
        Assert.False(ReferenceEquals(b1, b2));
        return loaded.Handles[0].WeakReference;
    }

    private static void ForceCollect()
    {
        for (int i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static void TestTacticalMultiDllSiblingAndTamper(TempDir tmp, string einherjarAsm)
    {
        string sibDir = tmp.Child("tac-sib");
        string sibCsproj = WriteTempFile(Path.Combine(sibDir, "TacSibling.csproj"), @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
</Project>");
        WriteTempFile(Path.Combine(sibDir, "Helper.cs"), @"
public static class TacSiblingHelper
{
    public static float ComputeRange()
    {
#if SIB_FORBIDDEN
        return System.IO.File.Exists(""x"") ? 1f : 2f;
#elif SIB_V2
        return 42f;
#else
        return 10f;
#endif
    }
}");
        RunDotnetRestore(sibCsproj);

        string mainDir = tmp.Child("tac-main");
        string mainCsproj = WriteTempFile(Path.Combine(mainDir, "TacMain.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Einherjar""><HintPath>{einherjarAsm}</HintPath><Private>false</Private></Reference>
    <ProjectReference Include=""{sibCsproj}"" />
  </ItemGroup>
</Project>");
        WriteTempFile(Path.Combine(mainDir, "MainBot.cs"), @"
using GameCult.Einherjar;

public sealed class TacMainBrain : IEinherjarBrain
{
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }
    public TacticalIntent Decide(in EinheriObservation obs)
    {
        _ = TacSiblingHelper.ComputeRange();
        return TacticalIntent.Hold();
    }
}");
        RunDotnetRestore(mainCsproj);

        // 1. Forbidden API in sibling DLL exits 3
        string badBundleOut = tmp.Child("tac-bad-sib-out");
        string badMainDll = BuildProject(mainCsproj, badBundleOut, new[] { "-p:DefineConstants=SIB_FORBIDDEN" }, "TacMain.dll");
        Assert.Equal(3, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "dll:" + badMainDll, "builtin:utility", "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "sib-rev" }).ExitCode);

        // 2. Clean bundle runs + verifies, then modified sibling bytes fail verify SHA check with exit 3
        string cleanOut = tmp.Child("tac-clean-sib-out");
        string cleanMainDll = BuildProject(mainCsproj, cleanOut, Array.Empty<string>(), "TacMain.dll");
        string replayDir = tmp.Child("tac-sib-replays");
        Assert.Equal(0, RunCli(new[]
        {
            "tactical", "--league", "duelist-1v1", "--bots", "dll:" + cleanMainDll, "builtin:utility",
            "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "sib-rev", "--replay-dir", replayDir
        }).ExitCode);

        string replayPath = Path.Combine(replayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope env;
        using (var fs = File.OpenRead(replayPath))
        {
            env = ValhallaReplayEnvelope.Read(fs);
        }
        string botId = env.SideBotIds[0];
        Assert.Equal(0, RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{botId}=dll:{cleanMainDll}", "--code-rev", "sib-rev" }).ExitCode);

        // Rebuild sibling with changed constant and overwrite sibling DLL only
        string v2SibOut = tmp.Child("tac-v2-sib");
        string v2SibDll = BuildProject(sibCsproj, v2SibOut, new[] { "-p:DefineConstants=SIB_V2" }, "TacSibling.dll");
        File.Copy(v2SibDll, Path.Combine(cleanOut, "TacSibling.dll"), overwrite: true);
        Assert.Equal(3, RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{botId}=dll:{cleanMainDll}", "--code-rev", "sib-rev" }).ExitCode);
    }

    private static void TestStrategicMultiDllSiblingAndTamper(TempDir tmp, string njordrAsm)
    {
        string sibDir = tmp.Child("str-sib");
        string sibCsproj = WriteTempFile(Path.Combine(sibDir, "StrSibling.csproj"), @"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
</Project>");
        WriteTempFile(Path.Combine(sibDir, "Helper.cs"), @"
public static class StrSiblingHelper
{
    public static int ComputeCap()
    {
#if SIB_FORBIDDEN
        return System.IO.File.Exists(""x"") ? 1 : 2;
#elif SIB_V2
        return 99;
#else
        return 7;
#endif
    }
}");
        RunDotnetRestore(sibCsproj);

        string mainDir = tmp.Child("str-main");
        string mainCsproj = WriteTempFile(Path.Combine(mainDir, "StrMain.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Njordr""><HintPath>{njordrAsm}</HintPath><Private>false</Private></Reference>
    <ProjectReference Include=""{sibCsproj}"" />
  </ItemGroup>
</Project>");
        WriteTempFile(Path.Combine(mainDir, "MainBot.cs"), @"
using System;
using System.Collections.Generic;
using GameCult.Njordr;

public sealed class StrMainBrain : IStrategicBrain
{
    public string BrainKind => ""str-main"";
    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts)
    {
        _ = StrSiblingHelper.ComputeCap();
        return Array.Empty<StrategicOrderDraft>();
    }
}");
        RunDotnetRestore(mainCsproj);

        // 1. Forbidden API in sibling DLL exits 3
        string badOut = tmp.Child("str-bad-sib-out");
        string badMainDll = BuildProject(mainCsproj, badOut, new[] { "-p:DefineConstants=SIB_FORBIDDEN" }, "StrMain.dll");
        Assert.Equal(3, RunCli(new[] { "strategic", "--bots", "dll:" + badMainDll, "builtin:passive", "--seeds", "1", "--mirrors", "1", "--ticks", "2", "--code-rev", "ssib-rev" }).ExitCode);

        // 2. Clean bundle runs + verifies, then modified sibling bytes fail verify SHA check with exit 3
        string cleanOut = tmp.Child("str-clean-sib-out");
        string cleanMainDll = BuildProject(mainCsproj, cleanOut, Array.Empty<string>(), "StrMain.dll");
        string replayDir = tmp.Child("str-sib-replays");
        Assert.Equal(0, RunCli(new[]
        {
            "strategic", "--bots", "dll:" + cleanMainDll, "builtin:passive",
            "--seeds", "1", "--mirrors", "1", "--ticks", "2", "--code-rev", "ssib-rev", "--replay-dir", replayDir
        }).ExitCode);

        string replayPath = Path.Combine(replayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope env;
        using (var fs = File.OpenRead(replayPath))
        {
            env = ValhallaReplayEnvelope.Read(fs);
        }
        string botId = env.SideBotIds[0];
        Assert.Equal(0, RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{botId}=dll:{cleanMainDll}", "--code-rev", "ssib-rev" }).ExitCode);

        string v2SibOut = tmp.Child("str-v2-sib");
        string v2SibDll = BuildProject(sibCsproj, v2SibOut, new[] { "-p:DefineConstants=SIB_V2" }, "StrSibling.dll");
        File.Copy(v2SibDll, Path.Combine(cleanOut, "StrSibling.dll"), overwrite: true);
        Assert.Equal(3, RunCli(new[] { "verify", "--replay", replayPath, "--bot", $"{botId}=dll:{cleanMainDll}", "--code-rev", "ssib-rev" }).ExitCode);
    }

    [Fact]
    public void SoulRegression_CatalogRevAuthority_SidesBound_StoreReplayDirOrder_AndCliGuards()
    {
        using var tmp = new TempDir();

        // 1. Single CatalogRev authority: AetheriaStrategicHost.ComputeBootedCatalogSha256 == AetheriaArenaAssets.CatalogRev
        //    and replays produced directly via AetheriaStrategicHost verify with exit 0 in valhalla verify.
        string hostCatalogRev = AetheriaStrategicHost.ComputeBootedCatalogSha256(Root);
        using (var assets = AetheriaArenaAssets.Load(Root))
        {
            Assert.Equal(assets.CatalogRev, hostCatalogRev);
        }

        var directCfg = new VerseConfig(
            verseId: AetheriaStrategicHost.DefaultVerseId,
            revision: AetheriaStrategicHost.DefaultVerseRev,
            leagueId: AetheriaStrategicHost.DefaultLeagueId,
            codeRev: "direct-rev",
            catalogRev: hostCatalogRev,
            hostClass: HostDeterminismClass.Current(),
            roster: VerseRosterSpec.Symmetric(2, unitsPerSide: 1, roleId: "contender"),
            maxSimSeconds: 2.0 * AetheriaStrategicHost.DefaultFixedDt,
            fixedDt: AetheriaStrategicHost.DefaultFixedDt,
            ontologyDigest: AetheriaStrategicHost.ComputeOntologyDigest(2, "demo-terminus", "closed"));
        var directFixture = new MatchFixture(
            0,
            "demo-terminus",
            seed: 5,
            variantTag: string.Empty,
            directCfg.Roster.Sides.ToArray(),
            new[] { "builtin:passive", "builtin:opportunist" });
        string directReplayPath = tmp.Child("direct-strategic.vhlr");
        using (var directHost = new AetheriaStrategicHost(Root, directCfg))
        {
            MatchFixtureResult directRes = ValhallaMatchRunner.Run(
                directHost,
                directFixture,
                new IStrategicBrain[] { PassiveBaselineBrain.Instance, new OpportunistBrain(OpportunistConfig.Default) },
                captureReplay: true,
                submissionHashes: new[]
                {
                    BotEntryMeta.ComputeBuiltInHash("passive"),
                    BotEntryMeta.ComputeBuiltInHash("opportunist")
                });
            Assert.NotNull(directRes.Replay);
            File.WriteAllBytes(directReplayPath, directRes.Replay.ToBytes());
        }
        var verifyDirect = RunCli(new[] { "verify", "--replay", directReplayPath, "--code-rev", "direct-rev" });
        Assert.True(verifyDirect.ExitCode == 0, $"Direct strategic replay verify failed ({verifyDirect.ExitCode}): {verifyDirect.Stderr}");

        // 2. Strategic --sides > available factions exits 2; verify SideCount > maxSides exits 6 (not 1).
        var highSidesRun = RunCli(new[]
        {
            "strategic",
            "--bots", "builtin:passive", "builtin:opportunist",
            "--seeds", "1",
            "--sides", "99",
            "--code-rev", "s-rev"
        });
        Assert.Equal(2, highSidesRun.ExitCode);

        var roster99 = VerseRosterSpec.Symmetric(99, 1, "contender");
        var env99 = new ValhallaReplayEnvelope(
            AetheriaStrategicHost.DefaultVerseId,
            AetheriaStrategicHost.DefaultVerseRev,
            AetheriaStrategicHost.DefaultLeagueId,
            "s-rev",
            hostCatalogRev,
            AetheriaStrategicHost.ComputeOntologyDigest(99, "demo-terminus", "closed"),
            "demo-terminus",
            0,
            string.Empty,
            roster99,
            Enumerable.Repeat("builtin:passive", 99).ToArray(),
            MatchEndReason.Timeout,
            120.0,
            120.0,
            2,
            AetheriaStrategicHost.DefaultFixedDt,
            0.0,
            CpuBudgetPolicy.Advisory,
            HostDeterminismClass.Current(),
            Array.Empty<string>(),
            Array.Empty<ReplayCommandFrame>(),
            Array.Empty<ReplayDigestFrame>(),
            Array.Empty<ReplaySystemEvent>(),
            0UL);
        string env99Path = tmp.Child("sides-99.vhlr");
        File.WriteAllBytes(env99Path, env99.ToBytes());
        Assert.Equal(6, RunCli(new[] { "verify", "--replay", env99Path, "--code-rev", "s-rev" }).ExitCode);

        // 3. Invalid --replay-dir (existing file) exits 2 without creating or committing --store.
        string storeDir = tmp.Child("uncommitted-store");
        string fileReplayDir = WriteTempFile(tmp.Child("existing-file-as-replay-dir"), "x");
        var badReplayDirRes = RunCli(new[]
        {
            "tactical",
            "--league", "duelist-1v1",
            "--bots", "builtin:goap", "builtin:utility",
            "--seeds", "1",
            "--mirrors", "1",
            "--max-sim-seconds", "0.5",
            "--code-rev", "r-rev",
            "--store", storeDir,
            "--replay-dir", fileReplayDir
        });
        Assert.Equal(2, badReplayDirRes.ExitCode);
        Assert.False(File.Exists(Path.Combine(storeDir, "valhalla.cc")));

        // 4. '=' in bot filename is sanitized in derived botId so --bot <botId>=<spec> round-trips cleanly.
        string eqDslPath = WriteTempFile(tmp.Child("bot=1.dsl"), TacticalDslSource);
        string eqReplayDir = tmp.Child("eq-replays");
        var eqRun = RunCli(new[]
        {
            "tactical",
            "--league", "duelist-1v1",
            "--bots", "dsl:" + eqDslPath, "builtin:utility",
            "--seeds", "1",
            "--mirrors", "1",
            "--max-sim-seconds", "0.5",
            "--code-rev", "eq-rev",
            "--replay-dir", eqReplayDir
        });
        Assert.Equal(0, eqRun.ExitCode);

        string eqReplayFile = Path.Combine(eqReplayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope eqEnv;
        using (var fs = File.OpenRead(eqReplayFile))
        {
            eqEnv = ValhallaReplayEnvelope.Read(fs);
        }
        string eqBotId = eqEnv.SideBotIds[0];
        Assert.DoesNotContain("=", eqBotId, StringComparison.Ordinal);
        Assert.StartsWith("dsl:bot_1-", eqBotId, StringComparison.Ordinal);
        Assert.Equal(0, RunCli(new[] { "verify", "--replay", eqReplayFile, "--bot", $"{eqBotId}=dsl:{eqDslPath}", "--code-rev", "eq-rev" }).ExitCode);

        // 5. Tactical verify rejects --gate and --gate-max-units with exit 2.
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", eqReplayFile, "--bot", $"{eqBotId}=dsl:{eqDslPath}", "--gate", "open", "--gate-max-units", "5", "--code-rev", "eq-rev" }).ExitCode);
        Assert.Equal(2, RunCli(new[] { "verify", "--replay", eqReplayFile, "--bot", $"{eqBotId}=dsl:{eqDslPath}", "--gate", "closed", "--code-rev", "eq-rev" }).ExitCode);

        // 6. DSL files with UTF-8 BOM or UTF-16LE BOM exit 3 (no BOM sniffing).
        string utf8BomDsl = tmp.Child("utf8-bom.dsl");
        byte[] bomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Utf8NoBom.GetBytes(TacticalDslSource)).ToArray();
        File.WriteAllBytes(utf8BomDsl, bomBytes);
        Assert.Equal(3, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "dsl:" + utf8BomDsl, "builtin:utility", "--seeds", "1", "--code-rev", "bom-rev" }).ExitCode);

        string utf16Dsl = tmp.Child("utf16le.dsl");
        File.WriteAllText(utf16Dsl, TacticalDslSource, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        Assert.Equal(3, RunCli(new[] { "tactical", "--league", "duelist-1v1", "--bots", "dsl:" + utf16Dsl, "builtin:utility", "--seeds", "1", "--code-rev", "bom-rev" }).ExitCode);
    }

    [Fact]
    public void SoulRegression_DllMissingOrThrowingCtor_Exits3_AndUnloadsHandlesOnVerify()
    {
        using var tmp = new TempDir();
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string njordrAsm = typeof(IStrategicBrain).Assembly.Location;

        string tacProjDir = tmp.Child("tac-ctor-probes");
        string tacCsproj = WriteTempFile(Path.Combine(tacProjDir, "TacCtorProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Einherjar""><HintPath>{einherjarAsm}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>");

        WriteTempFile(Path.Combine(tacProjDir, "Bot.cs"), @"
using System;
using GameCult.Einherjar;

public sealed class TacCtorBot : IEinherjarBrain
{
#if CTOR_ARG
    public TacCtorBot(int x) { }
#elif CTOR_PRIVATE
    private TacCtorBot() { }
#elif CTOR_THROW
    public TacCtorBot() { throw new InvalidOperationException(""boom""); }
#endif
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }
    public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
}");
        RunDotnetRestore(tacCsproj);

        string validTacDll = BuildProbeDll(tacCsproj, tmp.Child("tac-valid"), "ValidTacCtor", Array.Empty<string>());
        string argTacDll = BuildProbeDll(tacCsproj, tmp.Child("tac-arg"), "ArgTacCtor", new[] { "-p:DefineConstants=CTOR_ARG" });
        string privTacDll = BuildProbeDll(tacCsproj, tmp.Child("tac-priv"), "PrivTacCtor", new[] { "-p:DefineConstants=CTOR_PRIVATE" });
        string throwTacDll = BuildProbeDll(tacCsproj, tmp.Child("tac-throw"), "ThrowTacCtor", new[] { "-p:DefineConstants=CTOR_THROW" });

        foreach (string badDll in new[] { argTacDll, privTacDll, throwTacDll })
        {
            var res = RunCli(new[]
            {
                "tactical", "--league", "duelist-1v1", "--bots", "dll:" + badDll, "builtin:utility",
                "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5", "--code-rev", "ctor-rev"
            });
            Assert.Equal(3, res.ExitCode);
        }

        // Strategic missing ctor exits 3
        string strProjDir = tmp.Child("str-ctor-probes");
        string strCsproj = WriteTempFile(Path.Combine(strProjDir, "StrCtorProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
    <Deterministic>true</Deterministic>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""GameCult.Njordr""><HintPath>{njordrAsm}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>");
        WriteTempFile(Path.Combine(strProjDir, "Bot.cs"), @"
using System;
using System.Collections.Generic;
using GameCult.Njordr;

public sealed class StrCtorBot : IStrategicBrain
{
    public StrCtorBot(int x) { }
    public string BrainKind => ""bad-ctor"";
    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => Array.Empty<StrategicOrderDraft>();
}");
        RunDotnetRestore(strCsproj);
        string argStrDll = BuildProbeDll(strCsproj, tmp.Child("str-arg"), "ArgStrCtor", Array.Empty<string>());
        Assert.Equal(3, RunCli(new[]
        {
            "strategic", "--bots", "dll:" + argStrDll, "builtin:passive",
            "--seeds", "1", "--mirrors", "1", "--ticks", "2", "--code-rev", "ctor-rev"
        }).ExitCode);

        // LoadForVerify unloads already-loaded handle when a later side fails ctor instantiation (no ALC leak)
        HashSet<string> baselineAlcs = SnapshotValhallaLoadContextNames();
        VerifyFailedLoadUnloadsHandles(validTacDll, throwTacDll);
        ForceCollect();
        HashSet<string> afterAlcs = SnapshotValhallaLoadContextNames();
        afterAlcs.ExceptWith(baselineAlcs);
        Assert.Empty(afterAlcs);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyFailedLoadUnloadsHandles(string validDll, string badCtorDll)
    {
        var env = new ValhallaReplayEnvelope(
            "aetheria.tactical",
            1,
            "duelist-1v1",
            "ctor-rev",
            "cat",
            AetheriaSmartObjects.Ontology.ComputeCanonicalDigest(),
            "duelist-1v1",
            0,
            string.Empty,
            VerseRosterSpec.Symmetric(2, 1, "duelist"),
            new[] { "side0-valid", "side1-bad" },
            MatchEndReason.Timeout,
            1.0,
            1.0,
            1,
            SimClock.GameStep,
            0.0,
            CpuBudgetPolicy.Advisory,
            HostDeterminismClass.Current(),
            new[] { new string('0', 64), new string('1', 64) },
            Array.Empty<ReplayCommandFrame>(),
            Array.Empty<ReplayDigestFrame>(),
            Array.Empty<ReplaySystemEvent>(),
            0UL);

        // First force side 0 hash match so side 0 handle is retained in handles[] before side 1 fails
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using LoadedBotSet<IEinherjarBrain> validSet = ValhallaBotLoader.LoadTacticalForRun(new[] { "dll:" + validDll }, err, out int runCode);
        Assert.Equal(0, runCode);
        string validSha = validSet.Metadata[validSet.BotIds[0]].SourceSha256;
        validSet.Dispose();

        var envMatchSide0 = new ValhallaReplayEnvelope(
            env.VerseId, env.VerseRev, env.LeagueId, env.CodeRev, env.CatalogRev,
            env.OntologyDigest, env.ScenarioId, env.Seed, env.VariantTag, env.Roster,
            env.SideBotIds, env.EndReason, env.MaxSimSeconds, env.SimTime, env.TickCount,
            env.FixedDt, env.CpuBudgetMs, env.CpuPolicy, env.HostClass,
            new[] { validSha, new string('1', 64) },
            env.CommandFrames, env.DigestFrames, env.SystemEvents, env.FinalDigest);

        var bindings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["side0-valid"] = "dll:" + validDll,
            ["side1-bad"] = "dll:" + badCtorDll
        };
        using VerifyBotResolution<IEinherjarBrain> verifyRes = ValhallaBotLoader.LoadTacticalForVerify(envMatchSide0, bindings, err, out int verifyCode);
        Assert.Null(verifyRes);
        Assert.Equal(3, verifyCode);
    }

    private static HashSet<string> SnapshotValhallaLoadContextNames()
    {
        return new HashSet<string>(
            System.Runtime.Loader.AssemblyLoadContext.All
                .Where(a => a.Name != null && a.Name.StartsWith("ValhallaBot_", StringComparison.Ordinal))
                .Select(a => a.Name),
            StringComparer.Ordinal);
    }

    private static void RunDotnetRestore(string csprojPath)
    {
        RunDotnet(new[] { "restore", csprojPath });
    }

    private static string BuildProbeDll(string csprojPath, string outDir, string assemblyName, string[] extraProps)
    {
        var props = new List<string>(extraProps) { $"-p:AssemblyName={assemblyName}" };
        return BuildProject(csprojPath, outDir, props.ToArray(), assemblyName + ".dll");
    }

    private static string BuildProject(string csprojPath, string outDir, string[] extraProps, string outputDllName)
    {
        Directory.CreateDirectory(outDir);
        var args = new List<string> { "build", csprojPath, "-c", "Release", "--no-restore", "-o", outDir };
        args.AddRange(extraProps);
        RunDotnet(args.ToArray());
        string dll = Path.Combine(outDir, outputDllName);
        Assert.True(File.Exists(dll), $"Expected compiled DLL at '{dll}'.");
        return dll;
    }

    private static void RunDotnet(string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        for (int i = 0; i < args.Length; i++)
        {
            psi.ArgumentList.Add(args[i]);
        }

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"dotnet {string.Join(" ", args)} failed ({proc.ExitCode}):\n{stdout}\n{stderr}");
    }
}
