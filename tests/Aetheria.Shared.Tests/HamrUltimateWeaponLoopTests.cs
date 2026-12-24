using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GameCult.Einherjar;
using GameCult.Hamr;
using Xunit;
using Xunit.Abstractions;

public sealed class HamrUltimateWeaponLoopTests : IClassFixture<ArenaAssetsFixture>
{
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly AetheriaArenaAssets _assets;
    private readonly ITestOutputHelper _output;

    public HamrUltimateWeaponLoopTests(ArenaAssetsFixture fixture, ITestOutputHelper output)
    {
        _assets = fixture.Assets;
        _output = output;
    }

    private sealed class TempSessionDir : IDisposable
    {
        public string Path { get; }

        public TempSessionDir(string prefix = "aeth-hamr-lz-")
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"))).FullName;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static HamrSession CreateHeadlessSession(AetheriaLivingZoneHamrHost host, string sessionDir, double idleTimeoutS = 60.0)
    {
        var opts = new HamrSessionOptions(sessionDir)
        {
            InitialSettleFrames = 0,
            WindowEndSettleFrames = 0,
            MaxObservationContacts = 32,
            EnableVideoEncoding = false,
            IdleTimeoutSec = idleTimeoutS,
            DefaultCaptureFps = 10.0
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
                throw new TimeoutException($"HamrSession step {stepIndex} exceeded 30000 iterations (phase={session.Phase}).");

            if (session.Phase == HamrSessionPhase.RunningWindow)
            {
                session.StepProcessFrame(fixedDt);
                if (session.Phase == HamrSessionPhase.RunningWindow)
                    session.StepSimulationTick(fixedDt);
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
            Assert.InRange(bytes[i], (byte)0x09, (byte)0x7E);
        return JsonDocument.Parse(bytes);
    }

    private static JsonElement ExtractSingleLivingZoneState(JsonDocument stateDoc, int maxExpectedSnapshots = 1)
    {
        var events = stateDoc.RootElement.GetProperty("events");
        JsonElement? found = null;
        int count = 0;
        foreach (var ev in events.EnumerateArray())
        {
            string s = ev.GetString() ?? "";
            if (s.StartsWith("living_zone_state:", StringComparison.Ordinal))
            {
                count++;
                using var doc = JsonDocument.Parse(s.Substring("living_zone_state:".Length));
                found = doc.RootElement.Clone();
            }
        }
        Assert.InRange(count, 1, maxExpectedSnapshots);
        Assert.True(found.HasValue, "Expected living_zone_state event in state JSON.");
        return found.Value;
    }

    private static bool HasEventPrefix(JsonDocument stateDoc, string prefix)
    {
        foreach (var ev in stateDoc.RootElement.GetProperty("events").EnumerateArray())
        {
            string s = ev.GetString() ?? "";
            if (s.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static JsonElement FindEquippedWeapon(JsonElement lzState, string name)
    {
        foreach (var item in lzState.GetProperty("equipped").EnumerateArray())
        {
            if (string.Equals(item.GetProperty("name").GetString(), name, StringComparison.Ordinal))
                return item;
        }
        throw new InvalidOperationException($"Equipped weapon '{name}' not found in living_zone_state.");
    }

    private static string RoleBandOf(JsonElement item, string role)
    {
        foreach (var rb in item.GetProperty("role_bands").EnumerateArray())
        {
            if (string.Equals(rb.GetProperty("role").GetString(), role, StringComparison.Ordinal))
                return rb.GetProperty("band").GetString() ?? "";
        }
        return "";
    }

    private static string CustomOpCmd(object opPayload, double durationS = 0.0, string intentKind = "Hold", ulong targetHandle = 0, float[] targetPos = null, string lootFilter = null, string firePolicy = null)
    {
        string opJson = JsonSerializer.Serialize(opPayload);
        var payload = new Dictionary<string, object>
        {
            ["duration_s"] = durationS,
            ["dev_ops"] = new[] { new { custom_op = opJson } }
        };
        if (!string.IsNullOrEmpty(intentKind))
        {
            var intent = new Dictionary<string, object> { ["kind"] = intentKind };
            if (targetHandle != 0) intent["target_handle"] = targetHandle;
            if (targetPos != null) intent["position"] = targetPos;
            if (!string.IsNullOrEmpty(lootFilter)) intent["loot_filter"] = lootFilter;
            if (!string.IsNullOrEmpty(firePolicy)) intent["fire_policy"] = firePolicy;
            payload["intent"] = intent;
        }
        return JsonSerializer.Serialize(payload);
    }

    private static string IntentCmd(string kind, double durationS, ulong targetHandle = 0, float[] targetPos = null, float[] secondaryPos = null, string lootFilter = null, string firePolicy = null, bool quit = false)
    {
        var intent = new Dictionary<string, object> { ["kind"] = kind };
        if (targetHandle != 0) intent["target_handle"] = targetHandle;
        if (targetPos != null) intent["position"] = targetPos;
        if (secondaryPos != null) intent["secondary_position"] = secondaryPos;
        if (!string.IsNullOrEmpty(lootFilter)) intent["loot_filter"] = lootFilter;
        if (!string.IsNullOrEmpty(firePolicy)) intent["fire_policy"] = firePolicy;
        var payload = new Dictionary<string, object>
        {
            ["duration_s"] = durationS,
            ["intent"] = intent
        };
        if (quit) payload["quit"] = true;
        return JsonSerializer.Serialize(payload);
    }

    [Fact]
    public void EndToEndPlaythroughBuildsTraceableUltimateWeaponViaHamrProtocol()
    {
        using var dir = new TempSessionDir();
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42);
        var session = CreateHeadlessSession(host, dir.Path);

        int step = 1;
        JsonElement lzState;
        using (var initDoc = ReadPureAsciiJson(Path.Combine(dir.Path, "state_0000.json")))
        {
            lzState = ExtractSingleLivingZoneState(initDoc, maxExpectedSnapshots: 1);
        }

        int startCredits = lzState.GetProperty("credits").GetInt32();
        var startLmg = FindEquippedWeapon(lzState, "Light Machine Gun");
        string lmgItemId = startLmg.GetProperty("item_id").GetString();
        string startBarrelBand = RoleBandOf(startLmg, "barrel");
        string startFeedBand = RoleBandOf(startLmg, "feed mechanism");
        var startStats = startLmg.GetProperty("stats");
        float startDamage = startStats.GetProperty("damage").GetSingle();
        float startRange = startStats.GetProperty("range").GetSingle();
        float startEffRange = startStats.GetProperty("effective_range").GetSingle();
        float startVelocity = startStats.GetProperty("velocity").GetSingle();
        float startCooldown = startStats.GetProperty("cooldown").GetSingle();
        float startEnergy = startStats.GetProperty("energy").GetSingle();
        float startHeat = startStats.GetProperty("heat").GetSingle();
        float startVisibility = startStats.GetProperty("visibility").GetSingle();
        float startSpread = startStats.GetProperty("spread").GetSingle();

        // Client helper: scan a contact solely via scan_target + Hold IPC loop.
        void ScanContact(ulong handleId)
        {
            using var startScanDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "scan_target", handle_id = handleId }));
            lzState = ExtractSingleLivingZoneState(startScanDoc, maxExpectedSnapshots: 1);
            Assert.Equal("scan_target:ok", lzState.GetProperty("last_action_result").GetString());

            bool completed = false;
            for (int w = 0; w < 25; w++)
            {
                using var holdDoc = RunSessionCommand(host, session, step++, IntentCmd("Hold", 1.0));
                bool scanDone = HasEventPrefix(holdDoc, $"scan_completed:{handleId}");
                lzState = ExtractSingleLivingZoneState(holdDoc, maxExpectedSnapshots: 1);
                if (scanDone)
                {
                    completed = true;
                    break;
                }
            }
            Assert.True(completed, $"Scan did not complete for contact {handleId}.");
        }

        // Client helper: fly within docking range and dock solely via MoveTo + dock IPC.
        void FlyAndDock(ulong stationHandle)
        {
            float[] lastKnownPos = null;
            for (int w = 0; w < 120; w++)
            {
                var st = lzState.GetProperty("visible_contacts").EnumerateArray()
                    .FirstOrDefault(c => c.GetProperty("handle_id").GetUInt64() == stationHandle);
                if (st.ValueKind == JsonValueKind.Object)
                {
                    var posArr = st.GetProperty("position");
                    lastKnownPos = new[] { posArr[0].GetSingle(), posArr[1].GetSingle(), posArr[2].GetSingle() };
                    float dist = st.GetProperty("distance_m").GetSingle();
                    if (dist <= 55f) break;
                }
                Assert.NotNull(lastKnownPos);
                using var moveDoc = RunSessionCommand(host, session, step++, IntentCmd("MoveTo", 1.0, targetPos: lastKnownPos));
                lzState = ExtractSingleLivingZoneState(moveDoc, maxExpectedSnapshots: 1);
            }

            using var dockDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "dock", handle_id = stationHandle }));
            lzState = ExtractSingleLivingZoneState(dockDoc, maxExpectedSnapshots: 1);
            Assert.Equal("dock:ok", lzState.GetProperty("last_action_result").GetString());
        }

        // 1. Identify and covertly scan the passing neutral hauler.
        ulong haulerHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("entity_kind").GetString(), "ship", StringComparison.Ordinal) &&
                        !c.GetProperty("hostile").GetBoolean())
            .GetProperty("handle_id").GetUInt64();
        ScanContact(haulerHandle);

        var observedShips = lzState.GetProperty("observed_ships");
        Assert.True(observedShips.GetArrayLength() >= 1);
        var haulerIntel = observedShips[0];
        Assert.True(haulerIntel.GetProperty("haul").ValueKind == JsonValueKind.Object);
        var sleeperCargo = haulerIntel.GetProperty("cargo").EnumerateArray()
            .First(item => string.Equals(item.GetProperty("design_name").GetString(), "Charged Scattergun", StringComparison.Ordinal));
        Assert.Equal("Common", sleeperCargo.GetProperty("band").GetString());
        string sleeperFeedBand = sleeperCargo.GetProperty("role_bands").EnumerateArray()
            .First(rb => string.Equals(rb.GetProperty("role").GetString(), "feed mechanism", StringComparison.Ordinal))
            .GetProperty("band").GetString();
        Assert.Equal("Legendary", sleeperFeedBand);

        // 2. Scan visible stations to discover the elite Gun Barrel supplier and the salvage Workshop station.
        var stationHandles = lzState.GetProperty("visible_contacts").EnumerateArray()
            .Where(c => string.Equals(c.GetProperty("entity_kind").GetString(), "station", StringComparison.Ordinal))
            .Select(c => c.GetProperty("handle_id").GetUInt64())
            .ToArray();
        Assert.True(stationHandles.Length >= 4);

        foreach (ulong stHandle in stationHandles)
            ScanContact(stHandle);

        string supplierOrbit = null;
        string workshopOrbit = null;
        foreach (var stIntel in lzState.GetProperty("observed_stations").EnumerateArray())
        {
            if (stIntel.GetProperty("has_operational_workshop").GetBoolean())
                workshopOrbit = stIntel.GetProperty("orbit_key").GetString();

            bool offersEliteBarrel = stIntel.GetProperty("offered").EnumerateArray().Any(o =>
                string.Equals(o.GetProperty("design_name").GetString(), "Gun Barrel", StringComparison.Ordinal) &&
                string.Equals(o.GetProperty("band").GetString(), "Legendary", StringComparison.Ordinal));
            if (offersEliteBarrel)
                supplierOrbit = stIntel.GetProperty("orbit_key").GetString();
        }
        Assert.False(string.IsNullOrEmpty(supplierOrbit));
        Assert.False(string.IsNullOrEmpty(workshopOrbit));

        ulong supplierHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("orbit_key").GetString(), supplierOrbit, StringComparison.Ordinal))
            .GetProperty("handle_id").GetUInt64();
        ulong workshopHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("orbit_key").GetString(), workshopOrbit, StringComparison.Ordinal))
            .GetProperty("handle_id").GetUInt64();

        // 3. Fly to supplier station, dock, buy elite Gun Barrel, undock.
        FlyAndDock(supplierHandle);
        var offeredBarrel = lzState.GetProperty("docked_station").GetProperty("offered").EnumerateArray()
            .First(o => string.Equals(o.GetProperty("name").GetString(), "Gun Barrel", StringComparison.Ordinal));
        string barrelOfferedId = offeredBarrel.GetProperty("item_id").GetString();

        using (var buyDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "buy_item", item_id = barrelOfferedId, quantity = 1 })))
        {
            lzState = ExtractSingleLivingZoneState(buyDoc, maxExpectedSnapshots: 1);
            Assert.Equal("buy_item:ok", lzState.GetProperty("last_action_result").GetString());
        }
        int creditsAfterBuy = lzState.GetProperty("credits").GetInt32();
        Assert.True(creditsAfterBuy < startCredits);

        string boughtBarrelId = lzState.GetProperty("cargo").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("name").GetString(), "Gun Barrel", StringComparison.Ordinal))
            .GetProperty("item_id").GetString();

        using (var undockDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "undock" })))
        {
            lzState = ExtractSingleLivingZoneState(undockDoc, maxExpectedSnapshots: 1);
            Assert.Equal("undock:ok", lzState.GetProperty("last_action_result").GetString());
        }

        // 4. Reacquire hauler contact (sensors reset on undock, so hold until re-acquired),
        //    declare hostile (>= 1 sim tick before EngageTarget), destroy, and tractor sleeper drop.
        JsonElement haulerContactOpt = default;
        for (int w = 0; w < 20; w++)
        {
            haulerContactOpt = lzState.GetProperty("visible_contacts").EnumerateArray()
                .FirstOrDefault(c => string.Equals(c.GetProperty("entity_kind").GetString(), "ship", StringComparison.Ordinal));
            if (haulerContactOpt.ValueKind == JsonValueKind.Object)
                break;

            using var waitDoc = RunSessionCommand(host, session, step++, IntentCmd("Hold", 1.0));
            lzState = ExtractSingleLivingZoneState(waitDoc, maxExpectedSnapshots: 1);
        }
        Assert.Equal(JsonValueKind.Object, haulerContactOpt.ValueKind);
        haulerHandle = haulerContactOpt.GetProperty("handle_id").GetUInt64();

        using (var iffDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "declare_hostile", handle_id = haulerHandle })))
        {
            lzState = ExtractSingleLivingZoneState(iffDoc, maxExpectedSnapshots: 1);
            Assert.Equal("declare_hostile:pending_tick", lzState.GetProperty("last_action_result").GetString());
        }

        using (var tickDoc = RunSessionCommand(host, session, step++, IntentCmd("Hold", 0.1)))
        {
            lzState = ExtractSingleLivingZoneState(tickDoc, maxExpectedSnapshots: 1);
            var haulerContact = lzState.GetProperty("visible_contacts").EnumerateArray()
                .First(c => c.GetProperty("handle_id").GetUInt64() == haulerHandle);
            Assert.True(haulerContact.GetProperty("hostile").GetBoolean());
        }

        bool haulerDestroyed = false;
        float[] lastHaulerPos = null;
        for (int w = 0; w < 60; w++)
        {
            var hc = lzState.GetProperty("visible_contacts").EnumerateArray()
                .FirstOrDefault(c => c.GetProperty("handle_id").GetUInt64() == haulerHandle);
            if (hc.ValueKind == JsonValueKind.Object)
            {
                var posArr = hc.GetProperty("position");
                lastHaulerPos = new[] { posArr[0].GetSingle(), posArr[1].GetSingle(), posArr[2].GetSingle() };
            }
            using var engageDoc = RunSessionCommand(host, session, step++,
                IntentCmd("EngageTarget", 1.0, targetHandle: haulerHandle, targetPos: lastHaulerPos, secondaryPos: lastHaulerPos, firePolicy: "FireWhenAligned"));
            lzState = ExtractSingleLivingZoneState(engageDoc, maxExpectedSnapshots: 1);
            bool stillVisible = lzState.GetProperty("visible_contacts").EnumerateArray()
                .Any(c => c.GetProperty("handle_id").GetUInt64() == haulerHandle);
            if (!stillVisible)
            {
                haulerDestroyed = true;
                break;
            }
        }
        Assert.True(haulerDestroyed, "Neutral hauler was not destroyed within combat budget.");

        bool lootedSleeper = false;
        for (int w = 0; w < 45; w++)
        {
            using var lootDoc = RunSessionCommand(host, session, step++,
                IntentCmd("LootNearest", 1.0, lootFilter: "Weapon"));
            lzState = ExtractSingleLivingZoneState(lootDoc, maxExpectedSnapshots: 1);
            if (lzState.GetProperty("cargo").EnumerateArray()
                .Any(c => string.Equals(c.GetProperty("name").GetString(), "Charged Scattergun", StringComparison.Ordinal)))
            {
                lootedSleeper = true;
                break;
            }
        }
        Assert.True(lootedSleeper, "Failed to tractor-loot sleeper Charged Scattergun.");

        string sleeperItemId = lzState.GetProperty("cargo").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("name").GetString(), "Charged Scattergun", StringComparison.Ordinal))
            .GetProperty("item_id").GetString();

        // 5. Fly to salvage Workshop station, dock, retrofit barrel + feed mechanism onto LMG, undock.
        FlyAndDock(workshopHandle);
        Assert.True(lzState.GetProperty("docked_station").GetProperty("has_workshop").GetBoolean());
        Assert.Equal("Legendary", lzState.GetProperty("docked_station").GetProperty("workshop_quality_band").GetString());

        using (var retroBarrelDoc = RunSessionCommand(host, session, step++,
            CustomOpCmd(new { op = "retrofit_from_part", target_item_id = lmgItemId, role = "barrel", part_item_id = boughtBarrelId })))
        {
            lzState = ExtractSingleLivingZoneState(retroBarrelDoc, maxExpectedSnapshots: 1);
            Assert.Equal("retrofit_from_part:ok", lzState.GetProperty("last_action_result").GetString());
        }

        using (var retroFeedDoc = RunSessionCommand(host, session, step++,
            CustomOpCmd(new { op = "retrofit_from_donor", target_item_id = lmgItemId, role = "feed mechanism", donor_item_id = sleeperItemId })))
        {
            lzState = ExtractSingleLivingZoneState(retroFeedDoc, maxExpectedSnapshots: 1);
            Assert.Equal("retrofit_from_donor:ok", lzState.GetProperty("last_action_result").GetString());
        }

        using (var undockFinalDoc = RunSessionCommand(host, session, step++, CustomOpCmd(new { op = "undock" })))
        {
            lzState = ExtractSingleLivingZoneState(undockFinalDoc, maxExpectedSnapshots: 1);
            Assert.Equal("undock:ok", lzState.GetProperty("last_action_result").GetString());
        }

        using (var settleDoc = RunSessionCommand(host, session, step++, IntentCmd("Hold", 0.1)))
        {
            lzState = ExtractSingleLivingZoneState(settleDoc, maxExpectedSnapshots: 1);
        }

        var finalLmg = FindEquippedWeapon(lzState, "Light Machine Gun");
        string finalBarrelBand = RoleBandOf(finalLmg, "barrel");
        string finalFeedBand = RoleBandOf(finalLmg, "feed mechanism");
        var finalStats = finalLmg.GetProperty("stats");
        float finalDamage = finalStats.GetProperty("damage").GetSingle();
        float finalRange = finalStats.GetProperty("range").GetSingle();
        float finalEffRange = finalStats.GetProperty("effective_range").GetSingle();
        float finalVelocity = finalStats.GetProperty("velocity").GetSingle();
        float finalCooldown = finalStats.GetProperty("cooldown").GetSingle();
        float finalEnergy = finalStats.GetProperty("energy").GetSingle();
        float finalHeat = finalStats.GetProperty("heat").GetSingle();
        float finalVisibility = finalStats.GetProperty("visibility").GetSingle();
        float finalSpread = finalStats.GetProperty("spread").GetSingle();

        Assert.Equal("Legendary", finalBarrelBand);
        Assert.Equal("Legendary", finalFeedBand);
        Assert.True(finalDamage > startDamage, $"Damage did not improve: {startDamage} -> {finalDamage}");
        Assert.True(finalRange > startRange, $"Range did not improve: {startRange} -> {finalRange}");
        Assert.True(finalEffRange > startEffRange, $"EffectiveRange did not improve: {startEffRange} -> {finalEffRange}");
        Assert.True(finalVelocity > startVelocity, $"Velocity did not improve: {startVelocity} -> {finalVelocity}");
        Assert.True(finalCooldown < startCooldown, $"Cooldown did not improve: {startCooldown} -> {finalCooldown}");
        Assert.True(finalSpread < startSpread, $"Spread did not improve: {startSpread} -> {finalSpread}");
        Assert.True(finalHeat < startHeat, $"Heat did not improve: {startHeat} -> {finalHeat}");
        Assert.True(finalEnergy < startEnergy, $"Energy did not improve: {startEnergy} -> {finalEnergy}");
        Assert.True(finalVisibility < startVisibility, $"Visibility did not improve: {startVisibility} -> {finalVisibility}");

        // Post-session ProvenanceLedger lineage verification.
        int finalLotId = host.Player.Weapons.First().Item.EquippableItem.Lot;
        var reachable = host.ItemManager.Lots.Reachable(new[] { finalLotId });
        Assert.True(reachable.Lots.Count >= 10, $"Expected deep provenance graph, got {reachable.Lots.Count} lots.");
        int depth = ComputeProvenanceDepth(reachable, finalLotId);
        Assert.True(depth >= 4, $"Expected provenance lineage depth >= 4, got {depth}.");

        using (var quitDoc = RunSessionCommand(host, session, step++, IntentCmd("Hold", 0.0, quit: true)))
        {
            Assert.True(quitDoc.RootElement.GetProperty("quit").GetBoolean());
        }
        Assert.True(host.ExitRequested);
        Assert.Equal(0, host.ExitCode);

        _output.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "Hamr Playthrough Trace: steps={0}, credits={1}->{2} (delta {3}), barrel={4}->{5}, feed={6}->{7}, " +
            "dmg={8:F2}->{9:F2}, range={10:F1}->{11:F1}, effRange={12:F1}->{13:F1}, vel={14:F1}->{15:F1}, " +
            "cd={16:F3}->{17:F3}, spread={18:F3}->{19:F3}, heat={20:F1}->{21:F1}, energy={22:F2}->{23:F2}, vis={24:F1}->{25:F1}, " +
            "provenance_lots={26}, provenance_depth={27}",
            step, startCredits, creditsAfterBuy, creditsAfterBuy - startCredits,
            startBarrelBand, finalBarrelBand, startFeedBand, finalFeedBand,
            startDamage, finalDamage, startRange, finalRange, startEffRange, finalEffRange, startVelocity, finalVelocity,
            startCooldown, finalCooldown, startSpread, finalSpread, startHeat, finalHeat, startEnergy, finalEnergy, startVisibility, finalVisibility,
            reachable.Lots.Count, depth));
    }

    private static int ComputeProvenanceDepth(ProvenanceLedger ledger, int rootLotId)
    {
        var memo = new Dictionary<int, int>();
        int Depth(int id)
        {
            if (id <= 0 || !ledger.Lots.TryGetValue(id, out var lot)) return 0;
            if (memo.TryGetValue(id, out int cached)) return cached;
            memo[id] = 1;
            int maxChild = 0;
            if (lot.Origin is Produced p && p.Inputs != null)
            {
                foreach (int inp in p.Inputs)
                    maxChild = Math.Max(maxChild, Depth(inp));
            }
            if (lot.Roles != null)
            {
                foreach (var rf in lot.Roles)
                    if (rf != null && rf.InputLot > 0)
                        maxChild = Math.Max(maxChild, Depth(rf.InputLot));
            }
            memo[id] = 1 + maxChild;
            return memo[id];
        }
        return Depth(rootLotId);
    }

    [Fact]
    public void SandboxForbidsCheatsHidesUnscannedFacilitiesAndSplitsTradePaths()
    {
        string expectedOntologyDigest = AetheriaSmartObjects.Ontology.ComputeCanonicalDigest();

        using var dir = new TempSessionDir();
        using var host = new AetheriaLivingZoneHamrHost(_assets, seed: 42);

        // 1. Verify unscanned stations emit zero Facility sub-contacts, SmartObjectSnapshot.Empty, healthRatio == 1f,
        // neutral value_score (1.0f), and identical InteractObjective behavior even when DockingBays.Count == 0.
        var stations = host.Zone.Entities.OfType<OrbitalEntity>().Where(e => e.Kind.IsSet()).ToList();
        Assert.True(stations.Count >= 2);
        var baylessStation = stations[0];
        var withBayStation = stations.First(s => !ReferenceEquals(s, baylessStation) && s.DockingBays.Count > 0);
        baylessStation.DockingBays.Clear();

        var session = CreateHeadlessSession(host, dir.Path);
        using (var probeState0 = ReadPureAsciiJson(Path.Combine(dir.Path, "state_0000.json")))
        {
            var probeLz0 = ExtractSingleLivingZoneState(probeState0, maxExpectedSnapshots: 1);
            foreach (var eq in probeLz0.GetProperty("equipped").EnumerateArray())
                Assert.NotEqual("Hull", eq.GetProperty("hardpoint_type").GetString());

            var obsSummaryContacts = probeState0.RootElement.GetProperty("observation_summary").GetProperty("contacts");
            int objectiveCount = 0;
            foreach (var c in obsSummaryContacts.EnumerateArray())
            {
                if (string.Equals(c.GetProperty("kind").GetString(), "objective", StringComparison.Ordinal))
                {
                    objectiveCount++;
                    Assert.Equal(1f, c.GetProperty("value_score").GetSingle());
                    Assert.Equal(1f, c.GetProperty("health_ratio").GetSingle());
                }
            }
            Assert.True(objectiveCount >= 2);
        }

        var probeAdapter = new AetheriaEinheriAdapter(host.Player, new PilotView(host.Player), livingZone: true);
        var probeObs = probeAdapter.Observe();
        bool sawBayless = false;
        bool sawWithBay = false;
        Assert.True(probeAdapter.TryGetHandle(baylessStation, out ulong baylessHandle));
        Assert.True(probeAdapter.TryGetHandle(withBayStation, out ulong withBayHandle));
        for (int i = 0; i < probeObs.Contacts.Length; i++)
        {
            ref readonly var c = ref probeObs.Contacts[i];
            if (c.Kind == EinheriContactKind.Objective)
            {
                Assert.False(c.SmartObject.HasArchetype);
                Assert.Equal(1f, c.HealthRatio);
                Assert.Equal(1f, c.ValueScore);
                Assert.Equal((ushort)0, c.SmartObject.ArchetypeId);
                if (c.HandleId == baylessHandle) sawBayless = true;
                if (c.HandleId == withBayHandle) sawWithBay = true;
            }
        }
        Assert.True(sawBayless);
        Assert.True(sawWithBay);

        var dockAffordance = AetheriaSmartObjects.DockStation.ToHandle();
        var baylessInteractFb = probeAdapter.Execute(TacticalIntent.InteractObjective(
            baylessHandle,
            new Vector3(baylessStation.Position.x, baylessStation.LayerHeight, baylessStation.Position.z),
            affordance: dockAffordance));
        var withBayInteractFb = probeAdapter.Execute(TacticalIntent.InteractObjective(
            withBayHandle,
            new Vector3(withBayStation.Position.x, withBayStation.LayerHeight, withBayStation.Position.z),
            affordance: dockAffordance));
        Assert.Equal(EinheriIntentStatus.InProgress, baylessInteractFb.Status);
        Assert.Equal(EinheriFailureReason.None, baylessInteractFb.FailureReason);
        Assert.False(baylessInteractFb.IsTerminal);
        Assert.Equal(withBayInteractFb.Status, baylessInteractFb.Status);
        Assert.Equal(withBayInteractFb.FailureReason, baylessInteractFb.FailureReason);
        Assert.Equal(withBayInteractFb.IsTerminal, baylessInteractFb.IsTerminal);
        probeAdapter.Dispose();

        // Re-create clean host for protocol checks.
        host.Dispose();
        using var cleanDir = new TempSessionDir();
        using var cleanHost = new AetheriaLivingZoneHamrHost(_assets, seed: 42);
        var cleanSession = CreateHeadlessSession(cleanHost, cleanDir.Path);
        int step = 1;

        JsonElement lzState;
        using (var initDoc = ReadPureAsciiJson(Path.Combine(cleanDir.Path, "state_0000.json")))
            lzState = ExtractSingleLivingZoneState(initDoc);

        // 2. Teleport & SwapArchetype forbidden in sandbox.
        string devOpCmd = JsonSerializer.Serialize(new
        {
            duration_s = 0.0,
            dev_ops = new object[]
            {
                new { teleport = new[] { 100f, 100f } },
                new { swap_archetype = "other" }
            }
        });
        using (var devDoc = RunSessionCommand(cleanHost, cleanSession, step++, devOpCmd))
        {
            Assert.True(HasEventPrefix(devDoc, "dev_op:forbidden_in_sandbox"));
            lzState = ExtractSingleLivingZoneState(devDoc);
        }

        // 3. Out-of-range dock & undocked ops fail loudly.
        ulong stationHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("entity_kind").GetString(), "station", StringComparison.Ordinal) &&
                        c.GetProperty("distance_m").GetSingle() > 100f)
            .GetProperty("handle_id").GetUInt64();
        using (var farDock = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "dock", handle_id = stationHandle })))
        {
            lzState = ExtractSingleLivingZoneState(farDock);
            Assert.Equal("dock:out_of_range", lzState.GetProperty("last_action_result").GetString());
        }

        string lmgId = FindEquippedWeapon(lzState, "Light Machine Gun").GetProperty("item_id").GetString();
        using (var undockedOp = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "unequip", item_id = lmgId })))
        {
            lzState = ExtractSingleLivingZoneState(undockedOp);
            Assert.Equal("unequip:not_docked", lzState.GetProperty("last_action_result").GetString());
        }

        // 4. Missing/inactive Scanner returns Blocked(PreconditionNotMet, isTerminal: true).
        foreach (var scanner in cleanHost.Player.GetBehaviors<Scanner>())
            scanner.Item.Enabled.Value = false;
        using (var offDoc = RunSessionCommand(cleanHost, cleanSession, step++, IntentCmd("Hold", 0.04)))
            lzState = ExtractSingleLivingZoneState(offDoc);
        ulong shipHandle = lzState.GetProperty("visible_contacts").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("entity_kind").GetString(), "ship", StringComparison.Ordinal))
            .GetProperty("handle_id").GetUInt64();
        using (var noScannerDoc = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "scan_target", handle_id = shipHandle }, durationS: 0.03)))
        {
            var fb = noScannerDoc.RootElement.GetProperty("execution_feedback");
            Assert.Equal("blocked", fb.GetProperty("status").GetString());
            Assert.Equal("precondition_not_met", fb.GetProperty("failure_reason").GetString());
            Assert.True(fb.GetProperty("is_terminal").GetBoolean());
        }

        // 5. Dock at supplier station, advance sim while docked (alive-when-docked), and test TrySellPart vs TrySell split.
        foreach (var stContact in lzState.GetProperty("visible_contacts").EnumerateArray()
            .Where(c => string.Equals(c.GetProperty("entity_kind").GetString(), "station", StringComparison.Ordinal)).ToArray())
        {
            ulong sh = stContact.GetProperty("handle_id").GetUInt64();
            var posArr = stContact.GetProperty("position");
            float[] tPos = { posArr[0].GetSingle(), posArr[1].GetSingle(), posArr[2].GetSingle() };
            for (int w = 0; w < 120; w++)
            {
                var cur = lzState.GetProperty("visible_contacts").EnumerateArray()
                    .FirstOrDefault(c => c.GetProperty("handle_id").GetUInt64() == sh);
                if (cur.ValueKind == JsonValueKind.Object && cur.GetProperty("distance_m").GetSingle() <= 55f) break;
                using var moveDoc = RunSessionCommand(cleanHost, cleanSession, step++, IntentCmd("MoveTo", 1.0, targetPos: tPos));
                lzState = ExtractSingleLivingZoneState(moveDoc);
            }
            using var dockDoc = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "dock", handle_id = sh }));
            lzState = ExtractSingleLivingZoneState(dockDoc);
            Assert.Equal("dock:ok", lzState.GetProperty("last_action_result").GetString());
            if (lzState.GetProperty("docked_station").GetProperty("offered").EnumerateArray()
                .Any(o => o.GetProperty("is_compound").GetBoolean()))
                break;
            using var undockTmp = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "undock" }));
            lzState = ExtractSingleLivingZoneState(undockTmp);
        }

        double simBefore = 0;
        using (var dockedStepDoc = RunSessionCommand(cleanHost, cleanSession, step++, IntentCmd("Hold", 0.2)))
        {
            simBefore = dockedStepDoc.RootElement.GetProperty("sim_time_s").GetDouble();
            float health = dockedStepDoc.RootElement.GetProperty("observation_summary").GetProperty("self").GetProperty("health_ratio").GetSingle();
            Assert.True(health > 0f);
            lzState = ExtractSingleLivingZoneState(dockedStepDoc);
        }
        using (var dockedStepDoc2 = RunSessionCommand(cleanHost, cleanSession, step++, IntentCmd("Hold", 0.2)))
        {
            double simAfter = dockedStepDoc2.RootElement.GetProperty("sim_time_s").GetDouble();
            Assert.True(simAfter > simBefore);
            lzState = ExtractSingleLivingZoneState(dockedStepDoc2);
        }

        // Sell SimpleCommodity (Ammo) -> TrySellPart (never throws; returns NotWanted or ok)
        string ammoId = lzState.GetProperty("cargo").EnumerateArray()
            .First(c => string.Equals(c.GetProperty("name").GetString(), "Ammo", StringComparison.Ordinal))
            .GetProperty("item_id").GetString();
        using (var sellSimple = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "sell_item", item_id = ammoId })))
        {
            lzState = ExtractSingleLivingZoneState(sellSimple);
            string res = lzState.GetProperty("last_action_result").GetString() ?? "";
            Assert.True(res.StartsWith("sell_item:refused:", StringComparison.Ordinal) || res.StartsWith("sell_item:ok:", StringComparison.Ordinal));
        }

        // Buy CompoundCommodity (Gun Barrel) & sell via TrySellPart (never throws)
        var compoundOffer = lzState.GetProperty("docked_station").GetProperty("offered").EnumerateArray()
            .First(o => o.GetProperty("is_compound").GetBoolean());
        string compoundOfferId = compoundOffer.GetProperty("item_id").GetString();
        using (var buyComp = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "buy_item", item_id = compoundOfferId, quantity = 1 })))
        {
            lzState = ExtractSingleLivingZoneState(buyComp);
            Assert.Equal("buy_item:ok", lzState.GetProperty("last_action_result").GetString());
        }
        string boughtCompId = lzState.GetProperty("cargo").EnumerateArray()
            .First(c => c.GetProperty("is_compound").GetBoolean())
            .GetProperty("item_id").GetString();
        using (var sellComp = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "sell_item", item_id = boughtCompId })))
        {
            lzState = ExtractSingleLivingZoneState(sellComp);
            string res = lzState.GetProperty("last_action_result").GetString() ?? "";
            Assert.True(res.StartsWith("sell_item:refused:", StringComparison.Ordinal) || res.StartsWith("sell_item:ok:", StringComparison.Ordinal));
        }

        // Unequip LMG while docked & sell via TrySell (non-stack CraftedItemInstance)
        using (var unequipDoc = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "unequip", item_id = lmgId })))
        {
            lzState = ExtractSingleLivingZoneState(unequipDoc);
            Assert.Equal("unequip:ok", lzState.GetProperty("last_action_result").GetString());
        }
        using (var sellGear = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "sell_item", item_id = lmgId })))
        {
            lzState = ExtractSingleLivingZoneState(sellGear);
            string res = lzState.GetProperty("last_action_result").GetString() ?? "";
            Assert.True(res == "sell_item:ok" || res == "sell_item:no_room", res);
        }

        // 6. CustomOp with duration_s > 0 emits exactly 1 snapshot; dev_op:reset emits its event and resets cleanly.
        using (var timedCustomOpDoc = RunSessionCommand(cleanHost, cleanSession, step++, CustomOpCmd(new { op = "observe" }, durationS: 0.1)))
        {
            ExtractSingleLivingZoneState(timedCustomOpDoc, maxExpectedSnapshots: 1);
        }

        string resetCmd = JsonSerializer.Serialize(new
        {
            duration_s = 0.0,
            dev_ops = new object[] { new { reset = true } }
        });
        using (var resetDoc = RunSessionCommand(cleanHost, cleanSession, step++, resetCmd))
        {
            Assert.True(HasEventPrefix(resetDoc, "dev_op:reset"));
            ExtractSingleLivingZoneState(resetDoc, maxExpectedSnapshots: 1);
        }

        Assert.Equal(expectedOntologyDigest, AetheriaSmartObjects.Ontology.ComputeCanonicalDigest());
    }

    [Fact]
    public async Task HamrCommand_SandboxMode_ValidatesCliAndQuitsCleanly()
    {
        using var dir = new TempSessionDir();
        string root = AetherDb.FindRoot();

        // Validation failures -> exit code 2
        var invalidArgsCases = new[]
        {
            new[] { "--mode", "sandbox", "--seed", "1" },
            new[] { "--mode", "sandbox", "--session-dir", dir.Path },
            new[] { "--mode", "sandbox", "--seed", "1", "--session-dir", dir.Path, "--league", "duelist-1v1" },
            new[] { "--mode", "sandbox", "--seed", "1", "--session-dir", dir.Path, "--opponent", "goap" },
            new[] { "--mode", "sandbox", "--seed", "1", "--session-dir", dir.Path, "--side", "0" },
            new[] { "--mode", "sandbox", "--seed", "1", "--session-dir", dir.Path, "--sides", "4" },
            new[] { "--mode", "sandbox", "--seed", "1", "--session-dir", dir.Path, "--max-sim-seconds", "10" },
            new[] { "--mode", "bogus", "--seed", "1", "--session-dir", dir.Path }
        };

        foreach (var badArgs in invalidArgsCases)
        {
            using var err = new StringWriter();
            using var outW = new StringWriter();
            int exit = HamrCommand.Run(badArgs, outW, err, root);
            Assert.Equal(2, exit);
        }

        string runDir = Path.Combine(dir.Path, "cli-run");
        using var cliOut = new StringWriter();
        using var cliErr = new StringWriter();
        Task<int> runTask = Task.Run(() => HamrCommand.Run(
            new[] { "--mode", "sandbox", "--seed", "42", "--session-dir", runDir, "--idle-timeout-s", "30" },
            cliOut, cliErr, root));

        string readyPath = Path.Combine(runDir, "ready.json");
        string state0Path = Path.Combine(runDir, "state_0000.json");
        for (int i = 0; i < 600 && (!File.Exists(readyPath) || !File.Exists(state0Path)); i++)
            await Task.Delay(50);

        Assert.True(File.Exists(readyPath), "ready.json not created.");
        Assert.True(File.Exists(state0Path), "state_0000.json not created.");

        using (var state0Doc = ReadPureAsciiJson(state0Path))
            ExtractSingleLivingZoneState(state0Doc, maxExpectedSnapshots: 1);

        File.WriteAllText(Path.Combine(runDir, "cmd_0001.json"), "{\"quit\":true,\"duration_s\":0.0}", Utf8NoBom);
        int exitCode = await runTask;
        Assert.Equal(0, exitCode);
    }
}
