/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using CultMath;
using GameCult.Caching;
using GameCult.Einherjar;
using GameCult.Njordr;
using GameCult.Valhalla;
using GameCult.Valhalla.Host;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Salty Wave 2 — Sable Combat, PowerBus & Valhalla Sandbox Hardening regression suite.
// Pins Sable Findings #1, #5, #6, #7, and #10 with non-vacuous end-to-end tests.
public sealed class SaltyWave2SableTests : CombatFixture
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static string RepoRoot => TestCatalog.FindRepoRoot();

    private static EquippableItem Mint(CultCache cache, ItemManager items, ItemData design) => new EquippableItem
    {
        Data = cache.RefOf<ItemData>(design),
        Durability = design is EquippableItemData eq ? eq.Durability : 0,
        Lot = items.Lots.Add(new Lot { Design = cache.RefOf<ItemData>(design), Origin = new Attributed(), Quality = .5f, Roles = new List<RoleFill>() })
    };

    private static GearData ToolGear(string name, params BehaviorData[] behaviors)
    {
        var g = new GearData
        {
            Name = name,
            Hardpoint = HardpointType.Tool,
            Shape = new Shape(),
            Durability = 100,
            MinimumTemperature = 0,
            MaximumTemperature = 10000,
            OptimalTemperature = 280,
            PlateauWidth = 400
        };
        foreach (var b in behaviors) g.Behaviors.Add(b);
        return g;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunValhallaCli(string[] args)
    {
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        int code = ValhallaCommand.Run(args, stdout, stderr, RepoRoot);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string WriteTempFile(string path, string content)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content, Utf8NoBom);
        return path;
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
        for (int i = 0; i < args.Length; i++) psi.ArgumentList.Add(args[i]);
        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"dotnet {string.Join(" ", args)} failed ({proc.ExitCode}):\n{stdout}\n{stderr}");
    }

    private static string BuildProbeDll(string csprojPath, string outDir, string assemblyName, params string[] extraProps)
    {
        Directory.CreateDirectory(outDir);
        var args = new List<string> { "build", csprojPath, "-c", "Release", "--no-restore", "-o", outDir, $"-p:AssemblyName={assemblyName}" };
        args.AddRange(extraProps);
        RunDotnet(args.ToArray());
        string dll = Path.Combine(outDir, assemblyName + ".dll");
        Assert.True(File.Exists(dll), $"Expected compiled DLL at '{dll}'.");
        return dll;
    }

    private static void ForceCollect()
    {
        for (int i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static HashSet<string> SnapshotValhallaAlcNames() =>
        new HashSet<string>(
            System.Runtime.Loader.AssemblyLoadContext.All
                .Where(a => a.Name != null && a.Name.StartsWith("ValhallaBot_", StringComparison.Ordinal))
                .Select(a => a.Name),
            StringComparer.Ordinal);

    // =========================================================================
    // P0 #1: Valhalla Bot Sandbox Hardening (Pre-Hash Verify + Per-Instance ALC)
    // =========================================================================

    [Fact]
    public void P0_1_ValhallaVerify_ChecksSha256AndMetadataBeforeExecutingUntrustedDll()
    {
        using var tmp = new TempDirectory("aeth-w2-p01-verify-");
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string njordrAsm = typeof(IStrategicBrain).Assembly.Location;

        // 1. Tactical: valid bot + CIL-audit-clean poison bot whose .cctor/.ctor throws a sentinel exception.
        string tacProjDir = Path.Combine(tmp.Path, "tac-proj");
        string tacCsproj = WriteTempFile(Path.Combine(tacProjDir, "TacVerifyProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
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

public sealed class VerifyProbeTacticalBrain : IEinherjarBrain
{
#if POISON_CTOR
    static VerifyProbeTacticalBrain()
    {
        throw new InvalidOperationException(""POISON_CCTOR_RAN_BEFORE_HASH_CHECK"");
    }
    public VerifyProbeTacticalBrain()
    {
        throw new InvalidOperationException(""POISON_CTOR_RAN_BEFORE_HASH_CHECK"");
    }
#endif
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }
    public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
}
");
        RunDotnet(new[] { "restore", tacCsproj });

        string validTacDll = BuildProbeDll(tacCsproj, Path.Combine(tmp.Path, "tac-valid"), "ValidTacBot");
        string poisonTacDll = BuildProbeDll(tacCsproj, Path.Combine(tmp.Path, "tac-poison"), "PoisonTacBot", "-p:DefineConstants=POISON_CTOR");

        string tacReplayDir = Path.Combine(tmp.Path, "tac-replays");
        var runTac = RunValhallaCli(new[]
        {
            "tactical", "--league", "duelist-1v1",
            "--bots", "dll:" + validTacDll, "builtin:utility",
            "--seeds", "1", "--mirrors", "1", "--max-sim-seconds", "0.5",
            "--code-rev", "w2-p01-rev", "--replay-dir", tacReplayDir
        });
        Assert.Equal(0, runTac.ExitCode);

        string tacReplay = Path.Combine(tacReplayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope tacEnv;
        using (var fs = File.OpenRead(tacReplay)) tacEnv = ValhallaReplayEnvelope.Read(fs);
        string tacBotId = tacEnv.SideBotIds[0];

        // 1a. Tampered DLL with mismatched SHA-256: must reject with exit 3 on SHA-256 BEFORE loading or running .cctor/.ctor.
        HashSet<string> alcBefore = SnapshotValhallaAlcNames();
        var hashFail = RunValhallaCli(new[]
        {
            "verify", "--replay", tacReplay,
            "--bot", $"{tacBotId}=dll:{poisonTacDll}",
            "--code-rev", "w2-p01-rev"
        });
        Assert.Equal(3, hashFail.ExitCode);
        Assert.Contains("Submission SHA-256 mismatch", hashFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("POISON_CCTOR_RAN_BEFORE_HASH_CHECK", hashFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("POISON_CTOR_RAN_BEFORE_HASH_CHECK", hashFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("DLL instantiation failed", hashFail.Stderr, StringComparison.Ordinal);

        // 1b. Wrong CodeRev: must reject with exit 6 (MetadataMismatch) BEFORE loading or running untrusted DLL.
        var revFail = RunValhallaCli(new[]
        {
            "verify", "--replay", tacReplay,
            "--bot", $"{tacBotId}=dll:{poisonTacDll}",
            "--code-rev", "wrong-rev"
        });
        Assert.Equal(6, revFail.ExitCode);
        Assert.DoesNotContain("POISON_CCTOR_RAN_BEFORE_HASH_CHECK", revFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("POISON_CTOR_RAN_BEFORE_HASH_CHECK", revFail.Stderr, StringComparison.Ordinal);

        // 2. Strategic: tampered DLL with mismatched SHA-256 must reject before running .cctor/.ctor.
        string strProjDir = Path.Combine(tmp.Path, "str-proj");
        string strCsproj = WriteTempFile(Path.Combine(strProjDir, "StrVerifyProbe.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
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

public sealed class VerifyProbeStrategicBrain : IStrategicBrain
{
#if POISON_CTOR
    static VerifyProbeStrategicBrain()
    {
        throw new InvalidOperationException(""STR_POISON_CCTOR_RAN_BEFORE_HASH_CHECK"");
    }
    public VerifyProbeStrategicBrain()
    {
        throw new InvalidOperationException(""STR_POISON_CTOR_RAN_BEFORE_HASH_CHECK"");
    }
#endif
    public string BrainKind => ""verify-probe"";
    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => Array.Empty<StrategicOrderDraft>();
}
");
        RunDotnet(new[] { "restore", strCsproj });
        string validStrDll = BuildProbeDll(strCsproj, Path.Combine(tmp.Path, "str-valid"), "ValidStrBot");
        string poisonStrDll = BuildProbeDll(strCsproj, Path.Combine(tmp.Path, "str-poison"), "PoisonStrBot", "-p:DefineConstants=POISON_CTOR");

        string strReplayDir = Path.Combine(tmp.Path, "str-replays");
        var runStr = RunValhallaCli(new[]
        {
            "strategic", "--bots", "dll:" + validStrDll, "builtin:passive",
            "--seeds", "1", "--mirrors", "1", "--ticks", "2",
            "--code-rev", "w2-p01-srev", "--replay-dir", strReplayDir
        });
        Assert.Equal(0, runStr.ExitCode);

        string strReplay = Path.Combine(strReplayDir, "fixture-0000-seed-0.vhlr");
        ValhallaReplayEnvelope strEnv;
        using (var fs = File.OpenRead(strReplay)) strEnv = ValhallaReplayEnvelope.Read(fs);
        string strBotId = strEnv.SideBotIds[0];

        var strHashFail = RunValhallaCli(new[]
        {
            "verify", "--replay", strReplay,
            "--bot", $"{strBotId}=dll:{poisonStrDll}",
            "--code-rev", "w2-p01-srev"
        });
        Assert.Equal(3, strHashFail.ExitCode);
        Assert.Contains("Submission SHA-256 mismatch", strHashFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("STR_POISON_CCTOR_RAN_BEFORE_HASH_CHECK", strHashFail.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("STR_POISON_CTOR_RAN_BEFORE_HASH_CHECK", strHashFail.Stderr, StringComparison.Ordinal);

        ForceCollect();
        HashSet<string> alcAfter = SnapshotValhallaAlcNames();
        alcAfter.ExceptWith(alcBefore);
        Assert.Empty(alcAfter);
    }

    [Fact]
    public void P0_1_PerInstanceIsolatedAlc_BlocksStaticCollusionMirrorSmugglingAndParallelRaces()
    {
        using var tmp = new TempDirectory("aeth-w2-p01-iso-");
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string njordrAsm = typeof(IStrategicBrain).Assembly.Location;

        string tacProjDir = Path.Combine(tmp.Path, "smuggler-tac");
        string tacCsproj = WriteTempFile(Path.Combine(tacProjDir, "StaticSmuggler.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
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

        // Audit-clean C# bot using a `static readonly` mutable array (passes FieldAttributes.InitOnly audit)
        // to attempt smuggling state across sides, mirrors, and parallel workers.
        WriteTempFile(Path.Combine(tacProjDir, "SmugglerBot.cs"), @"
using GameCult.Einherjar;

public sealed class StaticSmugglerBrain : IEinherjarBrain
{
    // [0] = resetCount, [1] = decideCount, [2] = firstTeamId, [3] = colludedAcrossTeams
    private static readonly int[] s_state = new int[4];

    public BrainKey Key => default;

    public void Reset(int matchSeed, uint actorId, uint teamId)
    {
        s_state[0]++;
        int t = unchecked((int)teamId);
        if (s_state[2] == 0) s_state[2] = t;
        else if (s_state[2] != t) s_state[3] = 1;
    }

    public TacticalIntent Decide(in EinheriObservation obs)
    {
        s_state[1]++;
        uint reason = s_state[3] != 0 ? 9999u : (uint)(s_state[0] * 1000 + s_state[1]);
        return TacticalIntent.Hold(reasonCode: reason);
    }
}
");
        RunDotnet(new[] { "restore", tacCsproj });
        string smugglerDll = BuildProbeDll(tacCsproj, Path.Combine(tmp.Path, "smuggler-out"), "StaticSmugglerBot");

        // 1. Direct LoadedBotSet isolation + GC unload check.
        HashSet<string> alcBaseline = SnapshotValhallaAlcNames();
        AssertDirectTacticalStaticIsolationAndUnload(smugglerDll);
        ForceCollect();
        HashSet<string> alcAfterDirect = SnapshotValhallaAlcNames();
        alcAfterDirect.ExceptWith(alcBaseline);
        Assert.Empty(alcAfterDirect);

        // 2. Self-play tournament with --mirrors 2 --parallel 2: every side & every mirror must have
        //    fresh zeroed statics so standalone valhalla verify succeeds with exit 0 on BOTH mirrors
        //    and neither side ever observes ReasonCode == 9999 (cross-team collusion).
        string replayDir = Path.Combine(tmp.Path, "smuggler-replays");
        var tourney = RunValhallaCli(new[]
        {
            "tactical", "--league", "duelist-1v1",
            "--bots", "dll:" + smugglerDll,
            "--seeds", "1", "--mirrors", "2", "--parallel", "2",
            "--max-sim-seconds", "0.4",
            "--code-rev", "w2-iso-rev",
            "--replay-dir", replayDir
        });
        Assert.Equal(0, tourney.ExitCode);

        string[] replays = Directory.GetFiles(replayDir, "*.vhlr").OrderBy(p => p, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, replays.Length);

        foreach (string replayPath in replays)
        {
            ValhallaReplayEnvelope env;
            using (var fs = File.OpenRead(replayPath)) env = ValhallaReplayEnvelope.Read(fs);
            Assert.Equal(2, env.SideBotIds.Count);
            Assert.Equal(env.SideBotIds[0], env.SideBotIds[1]);
            string botId = env.SideBotIds[0];

            // Verify standalone replay passes with exit 0 (fails with exit 5 Diverged if static leaked across mirrors/sides).
            var verify = RunValhallaCli(new[]
            {
                "verify", "--replay", replayPath,
                "--bot", $"{botId}=dll:{smugglerDll}",
                "--code-rev", "w2-iso-rev"
            });
            Assert.True(verify.ExitCode == 0, $"Replay '{Path.GetFileName(replayPath)}' failed verify ({verify.ExitCode}): {verify.Stdout} {verify.Stderr}");

            // Inspect every recorded command frame: no side ever saw cross-team collusion (9999) or s_resetCount > 1.
            Assert.NotEmpty(env.CommandFrames);
            foreach (var frame in env.CommandFrames)
            {
                using var ms = new MemoryStream(frame.Payload);
                using var br = new BinaryReader(ms, Encoding.UTF8);
                Assert.Equal("aetheria.tactical.cmd.v1", br.ReadString());
                _ = br.ReadInt32(); // sideId
                int count = br.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    _ = br.ReadInt32(); // actorOrd
                    byte recKind = br.ReadByte();
                    if (recKind == 0)
                    {
                        _ = br.ReadByte(); // Kind
                        _ = br.ReadInt32(); // TargetOrd
                        for (int f = 0; f < 6; f++) _ = br.ReadSingle(); // TargetPos + SecondaryPos
                        _ = br.ReadUInt64(); // Affordance
                        _ = br.ReadByte(); // FirePolicy
                        _ = br.ReadUInt32(); // LootFilter
                        _ = br.ReadSingle(); // SpeedScale
                        uint reason = unchecked((uint)br.ReadInt32());
                        Assert.NotEqual(9999u, reason);
                        Assert.True(reason < 2000u, $"Static state leaked across resets/mirrors: reasonCode={reason}");
                    }
                }
            }
        }

        // 3. Strategic DLL per-instance ALC isolation.
        string strProjDir = Path.Combine(tmp.Path, "smuggler-str");
        string strCsproj = WriteTempFile(Path.Combine(strProjDir, "StrSmuggler.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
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
        WriteTempFile(Path.Combine(strProjDir, "StrSmuggler.cs"), @"
using System;
using System.Collections.Generic;
using GameCult.Njordr;

public sealed class StaticSmugglerStrategicBrain : IStrategicBrain
{
    private static readonly int[] s_instances = new int[1];
    private readonly int _id;
    public StaticSmugglerStrategicBrain() => _id = ++s_instances[0];
    public string BrainKind => ""smuggler-"" + _id;
    public IReadOnlyList<StrategicOrderDraft> Decide(StrategicFactsView facts) => Array.Empty<StrategicOrderDraft>();
}
");
        RunDotnet(new[] { "restore", strCsproj });
        string strSmugglerDll = BuildProbeDll(strCsproj, Path.Combine(tmp.Path, "str-smuggler-out"), "StrSmugglerBot");
        AssertDirectStrategicStaticIsolation(strSmugglerDll);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertDirectTacticalStaticIsolationAndUnload(string smugglerDll)
    {
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using LoadedBotSet<IEinherjarBrain> set = ValhallaBotLoader.LoadTacticalForRun(new[] { "dll:" + smugglerDll }, err, out int code);
        Assert.Equal(0, code);
        Assert.NotNull(set);
        string botId = set.BotIds[0];

        var b0 = set.GetBrain(botId);
        var b1 = set.GetBrain(botId);
        try
        {
            b0.Reset(1, 1, teamId: 1);
            b1.Reset(1, 2, teamId: 2);
            EinheriObservation emptyObs = default;
            var i0 = b0.Decide(in emptyObs);
            var i1 = b1.Decide(in emptyObs);
            var i0Second = b0.Decide(in emptyObs);

            // Each instance lives in its own ALC with independent static counters starting from 0.
            Assert.Equal(1001u, i0.ReasonCode);
            Assert.Equal(1001u, i1.ReasonCode);
            Assert.Equal(1002u, i0Second.ReasonCode);
        }
        finally
        {
            (b0 as IDisposable)?.Dispose();
            (b1 as IDisposable)?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertDirectStrategicStaticIsolation(string strSmugglerDll)
    {
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using LoadedBotSet<IStrategicBrain> set = ValhallaBotLoader.LoadStrategicForRun(
            new[] { "dll:" + strSmugglerDll },
            () => AetheriaStrategicHost.CreateCatalogQuartermasterConfig(RepoRoot),
            err,
            out int code);
        Assert.Equal(0, code);
        string botId = set.BotIds[0];

        var s0 = set.GetBrain(botId);
        var s1 = set.GetBrain(botId);
        try
        {
            Assert.Equal("smuggler-1", s0.BrainKind);
            Assert.Equal("smuggler-1", s1.BrainKind);
        }
        finally
        {
            (s0 as IDisposable)?.Dispose();
            (s1 as IDisposable)?.Dispose();
        }
    }

    // =========================================================================
    // P0 #5: Replay RawOverride Persistence, Aim=(0,1,0) & 3.4e38f Sanitization
    // =========================================================================

    private sealed class ScriptedTacticalBrain : IEinherjarBrain
    {
        private readonly Func<int, EinheriObservation, TacticalIntent> _decide;
        private int _tick;
        public ScriptedTacticalBrain(Func<int, EinheriObservation, TacticalIntent> decide) => _decide = decide;
        public BrainKey Key => default;
        public void Reset(int matchSeed, uint actorId, uint teamId) => _tick = 0;
        public TacticalIntent Decide(in EinheriObservation obs) => _decide(_tick++, obs);
    }

    [Fact]
    public void P0_5_TacticalHost_PersistsRawOverridePayloadInReplayFrames()
    {
        using var assets = AetheriaArenaAssets.Load(RepoRoot);
        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 0.25 });
        var config = league.CreateVerseConfig("w2-p05-rev", assets.CatalogRev, HostDeterminismClass.Current());
        var fixture = new MatchFixture(0, "raw-replay", seed: 7, variantTag: string.Empty, league.Roster.Sides.ToArray(), new[] { "rawA", "hold" });

        var rawA = new EinheriRawInput(
            moveAxis: new Vector3(0.75f, 0f, -0.5f),
            aimDirection: new Vector3(0.6f, 0f, 0.8f),
            primaryFire: 1f,
            secondaryFire: 0.25f,
            actionMask: 0xA5u,
            hasAimDirection: true);

        var rawB = new EinheriRawInput(
            moveAxis: new Vector3(-0.25f, 0f, 0.9f),
            aimDirection: new Vector3(-0.8f, 0f, 0.6f),
            primaryFire: 0f,
            secondaryFire: 0.75f,
            actionMask: 0x5Au,
            hasAimDirection: true);

        MatchFixtureResult resA;
        using (var hostA = new AetheriaTacticalHost(assets, league, config))
        {
            resA = ValhallaMatchRunner.Run(hostA, fixture, new IEinherjarBrain[]
            {
                new ScriptedTacticalBrain((_, _) => TacticalIntent.RawOverride(rawA)),
                new ScriptedTacticalBrain((_, _) => TacticalIntent.Hold())
            }, captureReplay: true);
        }

        MatchFixtureResult resB;
        using (var hostB = new AetheriaTacticalHost(assets, league, config))
        {
            resB = ValhallaMatchRunner.Run(hostB, fixture, new IEinherjarBrain[]
            {
                new ScriptedTacticalBrain((_, _) => TacticalIntent.RawOverride(rawB)),
                new ScriptedTacticalBrain((_, _) => TacticalIntent.Hold())
            }, captureReplay: true);
        }

        Assert.NotNull(resA.Replay);
        Assert.NotNull(resB.Replay);
        var frameA = resA.Replay.CommandFrames.First(f => f.SideId == 0);
        var frameB = resB.Replay.CommandFrames.First(f => f.SideId == 0);
        Assert.NotEqual(frameA.Payload, frameB.Payload);

        // Parse frameA to prove all RawInput fields are persisted verbatim.
        using var ms = new MemoryStream(frameA.Payload);
        using var br = new BinaryReader(ms, Encoding.UTF8);
        Assert.Equal("aetheria.tactical.cmd.v1", br.ReadString());
        Assert.Equal(0, br.ReadInt32());
        Assert.Equal(1, br.ReadInt32());
        _ = br.ReadInt32(); // actorOrdinal
        Assert.Equal((byte)0, br.ReadByte());
        Assert.Equal((byte)TacticalIntentKind.RawOverride, br.ReadByte());
        _ = br.ReadInt32(); // targetOrdinal
        for (int i = 0; i < 6; i++) _ = br.ReadSingle(); // targetPos + secondaryPos
        _ = br.ReadUInt64(); // affordance
        _ = br.ReadByte(); // firePolicy
        _ = br.ReadUInt32(); // lootFilter
        _ = br.ReadSingle(); // speedScale
        _ = br.ReadInt32(); // reasonCode

        Assert.Equal(rawA.MoveAxis.X, br.ReadSingle(), 5);
        Assert.Equal(rawA.MoveAxis.Y, br.ReadSingle(), 5);
        Assert.Equal(rawA.MoveAxis.Z, br.ReadSingle(), 5);
        Assert.Equal(rawA.HasAimDirection, br.ReadBoolean());
        Assert.Equal(rawA.AimDirection.X, br.ReadSingle(), 5);
        Assert.Equal(rawA.AimDirection.Y, br.ReadSingle(), 5);
        Assert.Equal(rawA.AimDirection.Z, br.ReadSingle(), 5);
        Assert.Equal(rawA.PrimaryFire, br.ReadSingle(), 5);
        Assert.Equal(rawA.SecondaryFire, br.ReadSingle(), 5);
        Assert.Equal(rawA.ActionMask, br.ReadUInt32());
        Assert.Equal(ms.Length, ms.Position);
    }

    [Fact]
    public void P0_5_VerticalAimNonFiniteAndOverflowCoords_RejectedByFireControlPilotAndHost()
    {
        // 1. FireControl.InArc & Solution reject (0, 1, 0) and non-finite vectors (never bypassing narrow arcs).
        var e = Build(TestSettings(firingArc: 60f), SolidShape(3, 3), equipTargeting: false, hardpointArc: 60f);
        e.Shooter.SetTarget(TargetRef.None);
        e.Shooter.Aim = float3(0f, 1f, 0f);
        Assert.False(FireControl.InArc(e.WeaponItem, float3(0f, 1f, 0f)));
        Assert.False(FireControl.InArc(e.WeaponItem, float3(0f, -1f, 0f)));
        Assert.False(FireControl.InArc(e.WeaponItem, float3(float.NaN, 0f, 1f)));
        Assert.False(FireControl.InArc(e.WeaponItem, float3(float.PositiveInfinity, 0f, 0f)));
        Assert.False(FireControl.Solution(e.Weapon, e.Shooter, TargetRef.None).Free);
        Assert.False(FireControl.ArcPermitsFire(e.Weapon, e.Shooter));

        // Co-located planar target (0, 0, 0) and overhead co-located target on different LayerHeight still bear.
        Assert.True(FireControl.InArc(e.WeaponItem, float3.zero));
        e.Target.Position = float3(e.Shooter.Position.x, e.Shooter.Position.y + 40f, e.Shooter.Position.z);
        e.Shooter.SetTarget(e.Target);
        Assert.True(FireControl.Bears(e.Weapon, e.Shooter, e.Target, out _));

        // 2. PilotApplier sanitizes vertical (0,1,0) aim, non-finite Movement/Turn/Aim, and 3.4e38f headings.
        e.Shooter.Aim = float3(0f, 0f, -1f);
        e.Shooter.Command.Aim = float3(0f, 1f, 0f);
        e.Shooter.Command.Movement = float2(float.NaN, float.PositiveInfinity);
        e.Shooter.Command.Turn = TurnCommand.Toward(float2(float.NaN, 0f));
        e.Shooter.Command.Tractor = float.NaN;
        PilotApplier.Apply(e.Shooter);

        Assert.Equal(float3(0f, 0f, -1f), e.Shooter.Aim);
        Assert.Equal(float2.zero, e.Shooter.MovementDirection);
        Assert.Equal(0f, e.Shooter.Turn);
        Assert.Equal(0f, e.Shooter.TractorCommand);

        e.Shooter.Command.Turn = TurnCommand.Toward(float2(3.4e38f, 0f));
        e.Shooter.Command.Aim = float3(3.4e38f, 0f, 0f);
        e.Shooter.Command.Movement = float2(3.4e38f, 0f);
        PilotApplier.Apply(e.Shooter);
        Assert.True(float.IsFinite(e.Shooter.Turn));
        Assert.True(float.IsFinite(e.Shooter.Aim.x) && float.IsFinite(e.Shooter.Aim.y) && float.IsFinite(e.Shooter.Aim.z));
        Assert.True(float.IsFinite(e.Shooter.MovementDirection.x) && float.IsFinite(e.Shooter.MovementDirection.y));

        // 3. AetheriaTacticalHost: vertical RawOverride clears stuck turn & blocks (0,1,0), and 3.4e38f MoveTo/EngageTarget never injects NaN.
        using var assets = AetheriaArenaAssets.Load(RepoRoot);
        var league = new DuelistLeague(new DuelistOptions { MaxSimSeconds = 1.0, BaseSeparation = 180f });
        var config = league.CreateVerseConfig("w2-p05-host", assets.CatalogRev, HostDeterminismClass.Current());
        var fixture = new MatchFixture(0, "exploit-probe", seed: 13, variantTag: string.Empty, league.Roster.Sides.ToArray(), new[] { "hostile", "hold" });

        using var host = new AetheriaTacticalHost(assets, league, config);
        var hostileBrain = new ScriptedTacticalBrain((tick, obs) =>
        {
            if (tick == 0)
            {
                // Tick 0: command a lateral turn via valid RawOverride.
                return TacticalIntent.RawOverride(new EinheriRawInput(
                    Vector3.Zero, new Vector3(1f, 0f, 0f), primaryFire: 0f, hasAimDirection: true));
            }
            if (tick == 1)
            {
                // Tick 1: try vertical Aim=(0,1,0) exploit with PrimaryFire=1f.
                return TacticalIntent.RawOverride(new EinheriRawInput(
                    Vector3.Zero, new Vector3(0f, 1f, 0f), primaryFire: 1f, hasAimDirection: true));
            }
            if (tick == 2)
            {
                // Tick 2: MoveTo with huge finite 3.4e38f coordinate (overflowed diff/dist to NaN in OrbitalNavigation).
                return TacticalIntent.MoveTo(new Vector3(3.4e38f, 0f, 0f));
            }
            ulong enemyHandle = obs.Contacts.Length > 0 ? obs.Contacts[0].HandleId : 0UL;
            return enemyHandle != 0UL
                ? TacticalIntent.EngageTarget(enemyHandle, new Vector3(3.4e38f, 0f, 0f), new Vector3(3.4e38f, 0f, 0f))
                : TacticalIntent.MoveTo(new Vector3(-3.4e38f, 0f, 3.4e38f));
        });

        host.InitializeForFixture(fixture, new IEinherjarBrain[]
        {
            hostileBrain,
            new ScriptedTacticalBrain((_, _) => TacticalIntent.Hold())
        });

        Ship side0Ship = host.Zone.Entities.OfType<Ship>().First(s => host.GetAdapterForShip(0, s) != null);
        // Ensure side0Ship has negative X so 3.4e38f - ship.Position.x overflows float32 if unsanitized.
        side0Ship.Position = float3(-100f, side0Ship.Position.y, side0Ship.Position.z);

        for (int t = 0; t < 6; t++)
        {
            host.Step(config.FixedDt);
            Assert.True(float.IsFinite(side0Ship.MovementDirection.x) && float.IsFinite(side0Ship.MovementDirection.y),
                $"Tick {t}: NaN/Inf MovementDirection={side0Ship.MovementDirection}");
            Assert.True(float.IsFinite(side0Ship.Turn), $"Tick {t}: NaN/Inf Turn={side0Ship.Turn}");
            Assert.True(float.IsFinite(side0Ship.Aim.x) && float.IsFinite(side0Ship.Aim.y) && float.IsFinite(side0Ship.Aim.z),
                $"Tick {t}: NaN/Inf Aim={side0Ship.Aim}");
            Assert.True(float.IsFinite(side0Ship.Position.x) && float.IsFinite(side0Ship.Position.z),
                $"Tick {t}: NaN/Inf Position={side0Ship.Position}");
            Assert.True(float.IsFinite(side0Ship.Velocity.x) && float.IsFinite(side0Ship.Velocity.y),
                $"Tick {t}: NaN/Inf Velocity={side0Ship.Velocity}");

            if (t == 1)
            {
                // On vertical RawOverride tick: Aim must NOT become (0,1,0) and prior turn must NOT stay stuck.
                Assert.False(abs(side0Ship.Aim.x) < 1e-3f && abs(side0Ship.Aim.z) < 1e-3f && abs(side0Ship.Aim.y) > 0.5f,
                    $"Vertical Aim=(0,1,0) leaked onto ship: {side0Ship.Aim}");
                Assert.Equal(0f, side0Ship.Turn);
            }
        }
    }

    // =========================================================================
    // P0 #6: TurretController Post-PowerBus.Step Conservation
    // =========================================================================

    [Fact]
    public void P0_6_TurretControllerBeforeConstantWeapon_ZeroPowerDealsZeroBeamDps()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "TurretHull", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 10000, Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape(), FiringArc = 360f },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(1, 1), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(2, 1), Shape = new Shape() }
            }
        };
        cache.Upsert(hull);
        cache.Upsert(ToolGear("TurretCtrl", new TurretControllerData()));
        cache.Upsert(ToolGear("Reactor100", new ReactorData
        {
            Charge = Constant(100f), Efficiency = Constant(1f), OverloadEfficiency = Constant(1f), ThrottlingFactor = Constant(2f)
        }));
        cache.Upsert(new WeaponItemData
        {
            Name = "Beam", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 100,
            MinimumTemperature = 0, MaximumTemperature = 10000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors =
            {
                new ConstantWeaponData
                {
                    Damage = Constant(100f), Energy = Constant(100f), Range = Constant(200f),
                    MinRange = Constant(0f), Velocity = Constant(0f), Spread = Constant(0f), DamageSpread = Constant(0f)
                }
            }
        });
        cache.FlushAsync().Wait();

        var settings = TestSettings(beamResolveInterval: 0.05f, agentMinHitProbability: 0f);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TurretBeamZero", Owner = null }, null);
        var shooter = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        var target = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings()) { Position = float3(0f, 0f, 50f) };

        // Equip TurretController BEFORE ConstantWeapon and with reactor DISABLED (0 W / 0 J ship).
        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<GearData>("TurretCtrl"))));
        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<WeaponItemData>("Beam"))));
        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Reactor100"))));
        zone.Admit(shooter, piloted: false);
        zone.Admit(target, piloted: false);

        var reactor = shooter.GetBehavior<Reactor>();
        reactor.Item.Enabled.Value = false;

        shooter.SetTarget(target);
        shooter.VisibleEntities.Add(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);

        var beam = shooter.GetBehavior<ConstantWeapon>();
        var beamShots = 0;
        beam.OnBeamShot += _ => beamShots++;
        var hullBefore = target.Hull.Durability;

        for (var i = 0; i < 20; i++)
            zone.Update(0.05f);

        Assert.Equal(0, beamShots);
        Assert.Equal(hullBefore, target.Hull.Durability, 3);

        // Now turn on the 100 W reactor: Tick 1 activates/defers (0 unbilled shots), Tick 2+ fires cleanly with PowerBus billing.
        reactor.Item.Enabled.Value = true;
        zone.Update(0.05f);
        zone.Update(0.05f);
        Assert.True(beamShots >= 1, "Powered turret beam should fire once PowerBus bills it.");
        Assert.True(shooter.PowerBus.TotalGrant >= 4.99f, $"Expected PowerBus to bill 5 J for 0.05s of 100 W beam, got {shooter.PowerBus.TotalGrant}");
    }

    [Fact]
    public void P0_6_TurretControllerBeforeAutoWeapon_ZeroPowerCannotFabricateEnergy()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "AutoTurretHull", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 10000, Mass = 1000,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape(), FiringArc = 360f },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(1, 1), Shape = new Shape() }
            }
        };
        cache.Upsert(hull);
        cache.Upsert(ToolGear("TurretCtrl", new TurretControllerData()));
        cache.Upsert(new WeaponItemData
        {
            Name = "FastAuto", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 100,
            MinimumTemperature = 0, MaximumTemperature = 10000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors =
            {
                new AutoWeaponData
                {
                    Count = Constant(1f), BurstTime = Constant(0f), Cooldown = Constant(0.01f),
                    Damage = Constant(10f), Energy = Constant(100f), Range = Constant(200f),
                    MinRange = Constant(0f), Velocity = Constant(0f), Spread = Constant(0f), DamageSpread = Constant(0f)
                }
            }
        });
        cache.FlushAsync().Wait();

        var settings = TestSettings(agentMinHitProbability: 0f);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "TurretAutoZero", Owner = null }, null);
        var shooter = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        var target = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings()) { Position = float3(0f, 0f, 50f) };

        // Equip TurretController BEFORE AutoWeapon with 0 W reactor and 0 J bus capacitors.
        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<GearData>("TurretCtrl"))));
        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<WeaponItemData>("FastAuto"))));
        zone.Admit(shooter, piloted: false);
        zone.Admit(target, piloted: false);

        // Warm up stats and pre-fill the weapon's own 100 J input capacitor (enough for 1 round only).
        zone.Update(0f);
        var auto = shooter.GetBehavior<AutoWeapon>();
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(auto)!;
        cap.AddCharge(100f);
        Assert.Equal(100f, cap.Charge, 3);

        shooter.SetTarget(target);
        shooter.VisibleEntities.Add(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);

        var shotsFired = 0;
        auto.OnFire += _ => shotsFired++;

        // Tick 1 (dt = 0.1f): formerly fabricated 1,000 J out of thin air and fired 10 rounds at 0 J billed!
        // Must fire at most 1 round (paid by the pre-filled 100 J capacitor) and leave Charge == 0.
        zone.Update(0.1f);
        Assert.Equal(1, shotsFired);
        Assert.Equal(0f, cap.Charge, 4);

        // Subsequent ticks on 0 W ship must fire 0 additional rounds.
        for (var i = 0; i < 5; i++) zone.Update(0.1f);
        Assert.Equal(1, shotsFired);
    }

    // =========================================================================
    // P0 #7: InstantWeapon & ChargedWeapon Multi-Round Energy Burst Sizing
    // =========================================================================

    [Theory]
    [InlineData(5, 100f, 0.2f)]
    [InlineData(5, 100f, 0f)]
    [InlineData(7, 10f, 0.14f)] // non-power-of-two prime burst count ULP check
    public void P0_7_MultiRoundEnergyBurst_SingleAmmoFalse_FiresAllRoundsAndSpendsFullEnergy(int count, float energy, float burstTime)
    {
        var r = BuildRig(burstCount: count, burstTime: burstTime, cooldown: 1.0f, energy: energy,
            singleAmmoBurst: false, range: 200f, targetRange: 60f);
        var gun = (InstantWeapon)r.Gun.Weapon;
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gun)!;

        // Fill capacitor over 1 full cooldown -> must hold full burst energy (not energy / count).
        r.Zone.Update(1.0f);
        Assert.Equal(energy, cap.Capacity, 4);
        Assert.Equal(energy, cap.Charge, 4);

        // Disable reactor during burst so only the already-banked capacitor charge pays for all N rounds.
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;

        var fired = 0;
        gun.OnFire += _ => fired++;
        gun.Activate();
        gun.Deactivate();

        for (var i = 0; i < 20; i++)
            r.Zone.Update(0.02f);

        Assert.Equal(count, fired);
        Assert.Equal(0f, cap.Charge, 3);
    }

    [Fact]
    public void P0_7_MultiRoundEnergyBurst_SingleAmmoTrue_PaysFullBurstEnergyNotOneOverN()
    {
        var r = BuildRig(burstCount: 5, burstTime: 0.2f, cooldown: 1.0f, energy: 100f,
            singleAmmoBurst: true, range: 200f, targetRange: 60f);
        var gun = (InstantWeapon)r.Gun.Weapon;
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gun)!;

        // Start from empty capacitor so we test partial charge (20 J = 1/5 of burst) vs full burst (100 J).
        cap.Clear();

        // Partial charge (20 J = 1/5 of burst): must NOT fire the burst for a 1/5 discount.
        r.Zone.Update(0.2f);
        Assert.Equal(20f, cap.Charge, 3);
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;

        var fired = 0;
        gun.OnFire += _ => fired++;
        gun.Activate();
        gun.Deactivate();
        r.Zone.Update(0.05f);
        Assert.Equal(0, fired);
        Assert.Equal(20f, cap.Charge, 3);

        // Full charge (100 J): fires all 5 rounds and drains the full 100 J (not 20 J).
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = true;
        r.Zone.Update(0.8f);
        Assert.Equal(100f, cap.Charge, 3);
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;

        gun.Activate();
        gun.Deactivate();
        for (var i = 0; i < 15; i++)
            r.Zone.Update(0.02f);

        Assert.Equal(5, fired);
        Assert.Equal(0f, cap.Charge, 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void P0_7_ChargedWeapon_BurstCountMultiplier_FiresAllChargedRoundsAndPaysFullEnergy(bool singleAmmoBurst)
    {
        var r = BuildRig(charged: true, burstCount: 1, burstTime: 0.2f, cooldown: 1.0f, energy: 40f,
            chargeTime: 1.0f, chargeHeat: 0f, chargeBurstMul: 4f, singleAmmoBurst: singleAmmoBurst,
            range: 200f, targetRange: 60f);
        var cw = (ChargedWeapon)r.Gun.Weapon;
        ((ChargedWeaponData)cw.WeaponData).ChargeEnergy = Constant(40f);
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cw)!;

        // Fill input capacitor to full 4-round charged burst capacity (4 * 40 = 160 J over 4s at 40 W).
        for (var i = 0; i < 4; i++) r.Zone.Update(1.0f);
        Assert.Equal(160f, cap.Capacity, 3);
        Assert.Equal(160f, cap.Charge, 3);

        var fired = 0;
        cw.OnFire += _ => fired++;

        cw.Activate();
        r.Zone.Update(1.0f); // reach full charge (1.0 -> BurstCount == 4)
        Assert.True(cw.Charge >= 1f);

        // Shut off reactor before release so only banked 160 J pays for the 4-round burst.
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;
        cw.Deactivate();
        for (var i = 0; i < 15; i++)
            r.Zone.Update(0.02f);

        Assert.Equal(4, fired);
        Assert.Equal(0f, cap.Charge, 3);
    }

    // =========================================================================
    // P0 #10: PowerBus & Shield Invulnerability / Free-Power Exploits
    // =========================================================================

    [Fact]
    public void P0_10_InputCapacitorAndShield_SubCentijouleMicroHitsDrainAndBreak()
    {
        // 1. Direct InputCapacitor: 0.005 J spends must deduct instead of short-circuiting < 0.01f.
        var cap = new InputCapacitor();
        cap.UpdateStats(energy: 10f, cooldown: 1f);
        cap.AddCharge(0.05f);

        for (var i = 0; i < 10; i++)
            Assert.True(cap.TrySpend(0.005f), $"Micro-spend {i + 1}/10 should succeed.");
        Assert.InRange(cap.Charge, 0f, 1e-6f);
        Assert.False(cap.TrySpend(0.005f));

        // Negative and NaN costs must be rejected without adding charge.
        Assert.False(cap.CanSpend(-1f));
        Assert.False(cap.TrySpend(-1f));
        Assert.False(cap.CanSpend(float.NaN));
        Assert.False(cap.TrySpend(float.NaN));
        Assert.Equal(0f, cap.Charge, 6);

        // High-reserve micro-hits must still deduct accurately without float32 ULP stall.
        cap.UpdateStats(energy: 10000f, cooldown: 1f);
        cap.AddCharge(10000f);
        for (var i = 0; i < 1000; i++)
            Assert.True(cap.TrySpend(0.0001f));
        Assert.Equal(9999.9f, cap.Charge, 3);

        // 2. Live Shield on 0 W ship holding 0.05 J reserve: repeated 0.005 damage hits drain reserve to 0 and fail CanTakeHit.
        var e = Build(TestSettings(), SolidShape(5, 5), equipShield: true, shieldCapacity: 10f, chargeShield: false);
        var shield = e.Target.Shield;
        var shieldReserve = (InputCapacitor)typeof(Shield).GetField("_reserve", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shield)!;
        e.Zone.Update(0f);
        shieldReserve.Clear();
        shieldReserve.AddCharge(0.05f);
        Assert.Equal(0.05f, shield.ReserveCharge, 5);

        for (var i = 0; i < 10; i++)
        {
            Assert.True(shield.CanTakeHit(DamageType.Kinetic, 0.005f));
            shield.TakeHit(DamageType.Kinetic, 0.005f);
        }
        Assert.InRange(shield.ReserveCharge, 0f, 1e-6f);
        Assert.False(shield.CanTakeHit(DamageType.Kinetic, 0.005f));
    }

    [Fact]
    public void P0_10_ThermostatClosedShield_CannotAbsorbDirectOrBlastHits()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        var hull = new HullData
        {
            Name = "ThermoShieldHull", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 1000, Mass = 1000, Armor = 0,
            Hardpoints =
            {
                new HardpointData { Type = HardpointType.Sensors, Position = new int2(0, 0), Shape = new Shape() },
                new HardpointData { Type = HardpointType.Tool, Position = new int2(1, 1), Shape = new Shape() }
            }
        };
        cache.Upsert(hull);
        cache.Upsert(ToolGear("ThermoShield",
            new ThermotoggleData { Group = 0, TargetTemperature = 100f, HighPass = false }, // closed on 280 K hull
            new ShieldData
            {
                Group = 0, Efficiency = Constant(1f), EnergyUsage = Constant(1f),
                Capacity = Constant(100f), RefillDuration = Constant(1f), RestoreDuration = Constant(5f)
            }));
        cache.Upsert(new WeaponItemData
        {
            Name = "DirectGun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 100,
            MinimumTemperature = 0, MaximumTemperature = 10000, OptimalTemperature = 280, PlateauWidth = 400,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Count = Constant(1f), Cooldown = Constant(1f), Damage = Constant(100f),
                    Range = Constant(200f), MinRange = Constant(0f), Velocity = Constant(0f), Spread = Constant(0f)
                }
            }
        });
        cache.Upsert(new WeaponItemData
        {
            Name = "BlastGun", Hardpoint = HardpointType.Sensors, Shape = new Shape(), Durability = 100,
            MinimumTemperature = 0, MaximumTemperature = 10000, OptimalTemperature = 280, PlateauWidth = 400,
            Fuse = WeaponFuse.Contact, BlastRadius = 30f,
            Behaviors =
            {
                new InstantWeaponData
                {
                    Count = Constant(1f), Cooldown = Constant(1f), Damage = Constant(100f),
                    Range = Constant(200f), MinRange = Constant(0f), Velocity = Constant(0f), Spread = Constant(0f)
                }
            }
        });
        cache.FlushAsync().Wait();

        var settings = TestSettings(unaidedAccuracy: 1f);
        var items = new ItemManager(1u, cache, new ProvenanceLedger(), settings, _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ThermoShield", Owner = null }, null);
        var shooter = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        var target = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings()) { Position = float3(0f, 0f, 40f) };

        Assert.True(shooter.TryEquip(Mint(cache, items, cache.GetByName<WeaponItemData>("DirectGun"))));
        Assert.True(target.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ThermoShield"))));
        zone.Admit(shooter, piloted: false);
        zone.Admit(target, piloted: false);

        shooter.SetTarget(target);
        shooter.VisibleEntities.Add(target);
        shooter.EntityInfoGathered[target] = 1f;
        shooter.SetIff(target, true);
        shooter.Aim = float3(0f, 0f, 1f);

        zone.Update(0.1f);
        var shield = target.Shield;
        Assert.NotNull(shield);
        Assert.True(shield.Item.Active.Value);
        Assert.False(shield.IsOperational);
        Assert.False(shield.CanTakeHit(DamageType.Kinetic, 1e6f));

        // Direct hit must bypass thermostat-closed shield and damage hull.
        var directResolved = new List<ShotOutcome>();
        using var sub = zone.ShotResolved.Subscribe(directResolved.Add);
        var hullBefore = target.Hull.Durability;
        var directGun = shooter.GetBehavior<InstantWeapon>();
        FireControl.Fire(directGun, directGun.Item, shooter);
        zone.Update(0.05f);

        Assert.Single(directResolved);
        Assert.True(directResolved[0].Hit);
        Assert.False(directResolved[0].Shielded);
        Assert.True(target.Hull.Durability < hullBefore, "Direct hit must damage hull when shield is closed by Thermotoggle.");

        // Blast hit must also bypass thermostat-closed shield and damage hull.
        var blastShooter = new Ship(items, zone, Mint(cache, items, hull), new EntitySettings());
        Assert.True(blastShooter.TryEquip(Mint(cache, items, cache.GetByName<WeaponItemData>("BlastGun"))));
        zone.Admit(blastShooter, piloted: false);
        blastShooter.SetTarget(target);
        blastShooter.VisibleEntities.Add(target);
        blastShooter.EntityInfoGathered[target] = 1f;
        blastShooter.SetIff(target, true);
        blastShooter.Aim = float3(0f, 0f, 1f);
        zone.Update(0.05f);

        var hullBeforeBlast = target.Hull.Durability;
        var blastGun = blastShooter.GetBehavior<InstantWeapon>();
        FireControl.Fire(blastGun, blastGun.Item, blastShooter);
        zone.Update(0.05f);
        Assert.True(target.Hull.Durability < hullBeforeBlast, "Blast hit must damage hull when shield is closed by Thermotoggle.");
    }

    [Fact]
    public void P0_10_ThermostatClosedReactor_GeneratesZeroPower()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("ThermoReactor",
            new ThermotoggleData { Group = 0, TargetTemperature = 100f, HighPass = false }, // closed at 280 K
            new ReactorData
            {
                Group = 0, Charge = Constant(1000f), Efficiency = Constant(0.1f),
                OverloadEfficiency = Constant(0.1f), ThrottlingFactor = Constant(1f)
            }));
        cache.Upsert(ToolGear("Drain", new EnergyDrawData { EnergyDraw = Constant(500f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "ThermoReactor", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ThermoReactor"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain"))));
        zone.Admit(ship, piloted: false);

        var drainItem = ship.Equipment.Single(i => i.Data.Name == "Drain");
        var toggle = ship.GetBehavior<Thermotoggle>();

        // Closed thermostat: Reactor.Execute does not run -> PowerBus must harvest 0 W (no zero-heat power).
        ship.Update(1f);
        Assert.Equal(0f, ship.PowerBus.TotalGeneration, 4);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 4);
        Assert.Equal(0f, drainItem.PowerSupply, 4);

        // Open thermostat: Reactor generates 1000 W, supplies 500 W drain, and emits real heat.
        var tempBefore = ship.GetBehavior<Reactor>().Item.Temperature;
        toggle.TargetTemperature = 500f;
        ship.Update(1f);
        Assert.Equal(1000f, ship.PowerBus.TotalGeneration, 3);
        Assert.Equal(500f, ship.PowerBus.TotalGrant, 3);
        Assert.Equal(1f, drainItem.PowerSupply, 4);
        Assert.True(ship.GetBehavior<Reactor>().Item.Temperature > tempBefore);
    }

    [Fact]
    public void P0_10_DestroyedDisabledOrThermostatClosedCapacitor_ExcludedFromPowerBus()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("ThermoCap",
            new ThermotoggleData { Group = 0, TargetTemperature = 500f, HighPass = false }, // open at 280 K initially
            new CapacitorData { Group = 0, Capacity = Constant(1000f), Efficiency = Constant(1f) }));
        cache.Upsert(ToolGear("Drain", new EnergyDrawData { EnergyDraw = Constant(100f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "DeadCap", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("ThermoCap"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain"))));
        zone.Admit(ship, piloted: false);

        ship.Update(0f);
        var cap = ship.GetBehavior<Capacitor>();
        var toggle = ship.GetBehavior<Thermotoggle>();
        var drainItem = ship.Equipment.Single(i => i.Data.Name == "Drain");
        cap.AddCharge(500f);

        // 1. Destroyed capacitor (Durability == 0) must deliver 0 J.
        cap.Item.EquippableItem.Durability = 0f;
        ship.Update(1f);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 4);
        Assert.Equal(0f, drainItem.PowerSupply, 4);
        Assert.Equal(500f, cap.Charge, 3);

        // 2. Repaired but disabled (Enabled == false) must deliver 0 J.
        cap.Item.EquippableItem.Durability = 100f;
        cap.Item.Enabled.Value = false;
        ship.Update(1f);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 4);
        Assert.Equal(0f, drainItem.PowerSupply, 4);
        Assert.Equal(500f, cap.Charge, 3);

        // 3. Enabled but closed by Thermotoggle must deliver 0 J.
        cap.Item.Enabled.Value = true;
        toggle.TargetTemperature = 100f;
        ship.Update(1f);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 4);
        Assert.Equal(0f, drainItem.PowerSupply, 4);
        Assert.Equal(500f, cap.Charge, 3);

        // 4. Open, enabled, undamaged capacitor delivers 100 J normally.
        toggle.TargetTemperature = 500f;
        ship.Update(1f);
        Assert.Equal(100f, ship.PowerBus.TotalGrant, 3);
        Assert.Equal(1f, drainItem.PowerSupply, 4);
        Assert.Equal(400f, cap.Charge, 3);

        // 5. P1 #3: Thermally shut-down capacitor (overheated past MaximumTemperature -> ThermalOnline == false)
        //    with Enabled == true and Thermotoggle OPEN must still deliver 0 J.
        toggle.TargetTemperature = 1e6f;
        var capPart = ship.Parts[cap.Item.PartIndex];
        for (int x = 0; x < capPart.Temperature.GetLength(0); x++)
            for (int y = 0; y < capPart.Temperature.GetLength(1); y++)
                capPart.Temperature[x, y] = 20000f;
        ship.Update(0.01f);
        Assert.True(cap.Item.Enabled.Value);
        Assert.False(PowerBus.IsClosedByThermostat(cap.Item, cap));
        Assert.False(cap.Item.ThermalOnline.Value);
        Assert.False(cap.Item.Active.Value);
        Assert.Equal(0f, ship.PowerBus.TotalGrant, 4);
        Assert.Equal(0f, drainItem.PowerSupply, 4);
        Assert.Equal(400f, cap.Charge, 3);
    }

    // =========================================================================
    // Soul Follow-Up Regressions: P1 #1–#5, econr7 DrainEvenly, and P2 #6–#9
    // =========================================================================

    [Theory]
    [InlineData(5, 1f, 0.2f)]
    [InlineData(7, 1f, 0.14f)]
    public void SoulP1_1_MultiRoundEnergyBurst_Float32DriftNeverAbortsLastRound(int count, float energy, float burstTime)
    {
        var r = BuildRig(burstCount: count, burstTime: burstTime, cooldown: 1.0f, energy: energy,
            singleAmmoBurst: false, range: 200f, targetRange: 60f);
        var gun = (InstantWeapon)r.Gun.Weapon;
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gun)!;

        r.Zone.Update(1.0f);
        Assert.Equal(energy, cap.Capacity, 6);
        Assert.Equal(energy, cap.Charge, 6);
        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;

        var fired = 0;
        gun.OnFire += _ => fired++;
        gun.Activate();
        gun.Deactivate();

        for (var i = 0; i < 20; i++)
            r.Zone.Update(0.02f);

        Assert.Equal(count, fired);
        Assert.Equal(0f, cap.Charge, 6);
    }

    [Fact]
    public void SoulP1_1_ChargedWeapon12RoundBurst_Energy1_FiresAll12WithZeroResidual()
    {
        var r = BuildRig(charged: true, burstCount: 3, burstTime: 0.24f, cooldown: 1.0f, energy: 1f,
            chargeTime: 1.0f, chargeHeat: 0f, chargeBurstMul: 4f, singleAmmoBurst: false,
            range: 200f, targetRange: 60f);
        var cw = (ChargedWeapon)r.Gun.Weapon;
        ((ChargedWeaponData)cw.WeaponData).ChargeEnergy = Constant(4f);
        var cap = (InputCapacitor)typeof(InstantWeapon).GetField("_capacitor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cw)!;

        // Full 12-round charged burst = 4.0 J (12 * 1/3 J).
        r.Zone.Update(1.0f);
        Assert.Equal(4f, cap.Capacity, 5);
        Assert.Equal(4f, cap.Charge, 5);

        var fired = 0;
        cw.OnFire += _ => fired++;
        cw.Activate();
        r.Zone.Update(1.0f);
        Assert.True(cw.Charge >= 1f);

        r.Shooter.GetBehavior<Reactor>().Item.Enabled.Value = false;
        cw.Deactivate();
        for (var i = 0; i < 20; i++)
            r.Zone.Update(0.02f);

        Assert.Equal(12, fired);
        Assert.Equal(0f, cap.Charge, 6);
    }

    [Fact]
    public void SoulP1_2_TinyVerticalTinyRearwardAndHugeYAim_SanitizedAndArcGated()
    {
        var e = Build(TestSettings(firingArc: 60f), SolidShape(3, 3), equipTargeting: false, hardpointArc: 60f);
        e.Shooter.SetTarget(TargetRef.None);

        // 1. Pure-vertical tiny Y (0, 1e-20f, 0) must be rejected by InArc and PilotApplier.
        Assert.False(FireControl.InArc(e.WeaponItem, float3(0f, 1e-20f, 0f)));
        e.Shooter.Aim = float3(0f, 0f, -1f);
        e.Shooter.Command.Aim = float3(0f, 1e-20f, 0f);
        PilotApplier.Apply(e.Shooter);
        Assert.Equal(float3(0f, 0f, -1f), e.Shooter.Aim);

        // 2. Tiny rearward vector (0, 0, -1e-4f) must be rejected by InArc / Solution.Free / ArcPermitsFire.
        Assert.False(FireControl.InArc(e.WeaponItem, float3(0f, 0f, -1e-4f)));
        e.Shooter.Aim = float3(0f, 0f, -1e-4f);
        Assert.False(FireControl.Solution(e.Weapon, e.Shooter, TargetRef.None).Free);
        Assert.False(FireControl.ArcPermitsFire(e.Weapon, e.Shooter));

        e.Shooter.Command.Aim = float3(0f, 0f, -1e-4f);
        PilotApplier.Apply(e.Shooter);
        Assert.Equal(float3(0f, 0f, -1f), e.Shooter.Aim);
        Assert.False(FireControl.ArcPermitsFire(e.Weapon, e.Shooter));

        // 3. Huge Y (1f, 1e16f, 0f) must normalize planarly to (1, 0, 0), NOT crush X/Z to (0, 1, 0).
        e.Shooter.Command.Aim = float3(1f, 1e16f, 0f);
        PilotApplier.Apply(e.Shooter);
        Assert.Equal(1f, e.Shooter.Aim.x, 5);
        Assert.Equal(0f, e.Shooter.Aim.y, 5);
        Assert.Equal(0f, e.Shooter.Aim.z, 5);
        Assert.False(FireControl.InArc(e.WeaponItem, e.Shooter.Aim));
    }

    [Fact]
    public void SoulP1_4_And_P1_5_ShieldTinyEfficiencyFiniteHeatAndDisabledCanTakeHit()
    {
        var e = Build(TestSettings(), SolidShape(5, 5), equipShield: true, shieldCapacity: 100f, chargeShield: true);
        var shield = e.Target.Shield;
        var shieldData = (ShieldData)shield.Data;

        // P1 #5: Disabled shield returns false from CanTakeHit even when reserve is full.
        Assert.True(shield.ReserveCharge > 50f);
        Assert.True(shield.CanTakeHit(DamageType.Kinetic, 10f));
        shield.Item.Enabled.Value = false;
        Assert.False(shield.IsOperational);
        Assert.False(shield.CanTakeHit(DamageType.Kinetic, 10f));
        shield.Item.Enabled.Value = true;
        Assert.True(shield.CanTakeHit(DamageType.Kinetic, 10f));

        // P1 #4: Tiny positive Efficiency (1e-38f) must not inject +Infinity/NaN heat into Temperature grid.
        shieldData.Efficiency = Constant(1e-38f);
        e.Zone.Update(0.05f);
        shield.TakeHit(DamageType.Kinetic, 10f);
        foreach (var part in e.Target.Parts)
        {
            var grid = part.Temperature;
            for (var x = 0; x < grid.GetLength(0); x++)
                for (var y = 0; y < grid.GetLength(1); y++)
                    Assert.True(float.IsFinite(grid[x, y]), $"Non-finite temperature {grid[x, y]} at ({x},{y})");
        }
    }

    [Fact]
    public void EconR7_PowerBusDrainEvenly_SubCentijouleCapacitorDrainsToZeroWithNoPerpetualMotion()
    {
        using var cache = OpenTempCatalog();
        cache.Upsert(new VerseGrammar { Revision = 1 });
        cache.Upsert(new HullData { Name = "Skiff", HullType = HullType.Ship, Shape = SolidShape(5, 5), Durability = 100, Mass = 1000 });
        cache.Upsert(ToolGear("Cap", new CapacitorData { Capacity = Constant(100f), Efficiency = Constant(1f) }));
        cache.Upsert(ToolGear("Drain40", new EnergyDrawData { EnergyDraw = Constant(40f), PerSecond = true }));
        cache.FlushAsync().Wait();

        var items = new ItemManager(1u, cache, new ProvenanceLedger(), TestSettings(), _ => { });
        var zone = new Zone(items, new PlanetSettings(), new ZonePack(), new GalaxyZone { Name = "SubCentiCap", Owner = null }, null);
        var ship = new Ship(items, zone, Mint(cache, items, cache.GetByName<HullData>("Skiff")), new EntitySettings());
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Cap"))));
        Assert.True(ship.TryEquip(Mint(cache, items, cache.GetByName<GearData>("Drain40"))));
        zone.Admit(ship, piloted: false);

        ship.Update(0f);
        var cap = ship.GetBehavior<Capacitor>();
        var drainItem = ship.Equipment.Single(i => i.Data.Name == "Drain40");
        cap.AddCharge(0.005f);
        Assert.Equal(0.005f, cap.Charge, 6);

        // Tick 1: drains exact 0.005 J -> cap.Charge == 0f, TotalGrant == 0.005f (never phantom energy).
        ship.Update(1f);
        Assert.Equal(0f, cap.Charge, 6);
        Assert.Equal(0.005f, ship.PowerBus.TotalGrant, 6);

        // Ticks 2..10: 0 W reactor + 0 J cap must grant exact 0 J and 0 PowerSupply forever (no perpetual motion).
        for (var i = 0; i < 9; i++)
        {
            ship.Update(1f);
            Assert.Equal(0f, cap.Charge, 6);
            Assert.Equal(0f, ship.PowerBus.TotalGrant, 6);
            Assert.Equal(0f, drainItem.PowerSupply, 6);
        }
    }

    [Fact]
    public void SoulP2_6_7_9_ConstantWeaponBilledDtCap_ShieldBilledFill_AndInputCapacitorOverflowClamp()
    {
        // P2 #9: InputCapacitor RequestedFill/RequestedStepFill clamp to float.MaxValue instead of +Infinity.
        var cap = new InputCapacitor();
        cap.UpdateStats(energy: float.MaxValue, cooldown: 0.5f, rateOverride: float.MaxValue);
        var fill = cap.RequestedFill(10f);
        var stepFill = cap.RequestedStepFill(10f);
        Assert.True(float.IsFinite(fill) && fill > 0f);
        Assert.True(float.IsFinite(stepFill) && stepFill > 0f);

        // P2 #7: Shield.Update without PowerRequest(dt) credits 0 J (cannot fabricate unbilled reserve).
        var e = Build(TestSettings(), SolidShape(5, 5), equipShield: true, shieldCapacity: 100f, chargeShield: false);
        var shield = e.Target.Shield;
        var shieldReserve = (InputCapacitor)typeof(Shield).GetField("_reserve", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shield)!;
        e.Zone.Update(0f);
        shieldReserve.Clear();
        shield.Item.PowerSupply = 1f;
        shield.Update(1f); // no PowerRequest was called -> billedFill == 0f
        Assert.Equal(0f, shield.ReserveCharge, 6);

        // P2 #6: ConstantWeapon caps firedDt to billedDt from PowerRequest(dt).
        var r = BuildRig(beam: true, energy: 100f, damage: 100f, beamResolveInterval: 0.05f, range: 200f, targetRange: 50f);
        var beam = (ConstantWeapon)r.Gun.Weapon;
        var beamShots = 0;
        beam.OnBeamShot += _ => beamShots++;
        beam.Activate();
        beam.Item.PowerSupply = 1f;
        var req = beam.PowerRequest(0.05f);
        Assert.True(req > 0f);
        // Calling Execute with 10x dt (0.5f) after only billing 0.05f must fire at most 1 interval (0.05s), not 10!
        beam.Execute(0.5f);
        Assert.Equal(1, beamShots);
    }

    [Fact]
    public void SoulP2_8_VerifyRejectsTamperedBuiltInHashBeforeLoadingDll()
    {
        using var tmp = new TempDirectory("aeth-w2-p28-");
        string einherjarAsm = typeof(IEinherjarBrain).Assembly.Location;
        string projDir = Path.Combine(tmp.Path, "p28-proj");
        string csproj = WriteTempFile(Path.Combine(projDir, "P28Bot.csproj"), $@"<Project Sdk=""Microsoft.NET.Sdk"">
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
        WriteTempFile(Path.Combine(projDir, "Bot.cs"), @"
using System;
using GameCult.Einherjar;
public sealed class P28PoisonBrain : IEinherjarBrain
{
    public P28PoisonBrain() => throw new InvalidOperationException(""P28_CTOR_RAN_DESPITE_BAD_BUILTIN_HASH"");
    public BrainKey Key => default;
    public void Reset(int matchSeed, uint actorId, uint teamId) { }
    public TacticalIntent Decide(in EinheriObservation obs) => TacticalIntent.Hold();
}
");
        RunDotnet(new[] { "restore", csproj });
        string poisonDll = BuildProbeDll(csproj, Path.Combine(tmp.Path, "p28-out"), "P28PoisonBot");

        // Pre-compute poisonDll's real SHA-256 so side 1 hash matches, while side 0 (builtin:utility) has a tampered hash.
        string poisonSha;
        using (var sha = System.Security.Cryptography.SHA256.Create())
            poisonSha = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(poisonDll))).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

        var env = new ValhallaReplayEnvelope(
            verseId: "aetheria.tactical",
            verseRev: 1,
            leagueId: "duelist-1v1",
            codeRev: "p28-rev",
            catalogRev: "cat",
            ontologyDigest: AetheriaSmartObjects.Ontology.ComputeCanonicalDigest(),
            scenarioId: "duelist-1v1",
            seed: 0,
            variantTag: string.Empty,
            roster: VerseRosterSpec.Symmetric(2, 1, "duelist"),
            sideBotIds: new[] { "builtin:utility", "dll:P28PoisonBot-00000000" },
            endReason: MatchEndReason.Timeout,
            maxSimSeconds: 1.0,
            simTime: 1.0,
            tickCount: 1,
            fixedDt: SimClock.GameStep,
            cpuBudgetMs: 0.0,
            cpuPolicy: CpuBudgetPolicy.Advisory,
            hostClass: HostDeterminismClass.Current(),
            submissionHashes: new[] { new string('f', 64), poisonSha },
            commandFrames: Array.Empty<ReplayCommandFrame>(),
            digestFrames: Array.Empty<ReplayDigestFrame>(),
            systemEvents: Array.Empty<ReplaySystemEvent>(),
            finalDigest: 0UL);

        var bindings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dll:P28PoisonBot-00000000"] = "dll:" + poisonDll
        };
        using var err = new StringWriter(CultureInfo.InvariantCulture);
        using var res = ValhallaBotLoader.LoadTacticalForVerify(env, bindings, err, out int exitCode);
        Assert.Null(res);
        Assert.Equal(3, exitCode);
        Assert.Contains("Submission SHA-256 mismatch", err.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("P28_CTOR_RAN_DESPITE_BAD_BUILTIN_HASH", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SoulP2_8_VerifyRejectsOverflowingTacticalTimingWithExitCode6()
    {
        using var tmp = new TempDirectory("aeth-w2-p28-meta-");
        var badEnv = new ValhallaReplayEnvelope(
            verseId: "aetheria.tactical",
            verseRev: 1,
            leagueId: "escort-convoy",
            codeRev: "p28-rev",
            catalogRev: "cat",
            ontologyDigest: AetheriaSmartObjects.Ontology.ComputeCanonicalDigest(),
            scenarioId: "escort-convoy",
            seed: 0,
            variantTag: string.Empty,
            roster: VerseRosterSpec.Asymmetric(new SideSpec("defender", 1), new SideSpec("raider", 1)),
            sideBotIds: new[] { "builtin:utility", "builtin:utility" },
            endReason: MatchEndReason.Timeout,
            maxSimSeconds: 1e308,
            simTime: 1.0,
            tickCount: 1,
            fixedDt: 1e-10,
            cpuBudgetMs: 0.0,
            cpuPolicy: CpuBudgetPolicy.Advisory,
            hostClass: HostDeterminismClass.Current(),
            submissionHashes: Array.Empty<string>(),
            commandFrames: Array.Empty<ReplayCommandFrame>(),
            digestFrames: Array.Empty<ReplayDigestFrame>(),
            systemEvents: Array.Empty<ReplaySystemEvent>(),
            finalDigest: 0UL);
        string path = Path.Combine(tmp.Path, "overflow-timing.vhlr");
        File.WriteAllBytes(path, badEnv.ToBytes());

        var res = RunValhallaCli(new[] { "verify", "--replay", path, "--code-rev", "p28-rev" });
        Assert.Equal(6, res.ExitCode);
    }
}
