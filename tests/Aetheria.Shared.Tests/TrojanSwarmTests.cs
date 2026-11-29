using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using GameCult.Caching.MessagePack;
using MessagePack;
using Xunit;
using Xunit.Abstractions;
using static CultMath.math;
using float2 = CultMath.float2;

// Trojan swarms (rulings trojans-first, trojans-ride-host-period-with-stations; map B60, B61): a belt on a copy of its host's
// rail whose rocks round L4 and L5 ride the rail's period, so the swarm keeps its shape, adds nothing to the well tree, and
// leaves every other draw in the zone where it was.
public class TrojanSwarmTests
{
    private const uint First = 1, Last = 6;
    private readonly ITestOutputHelper _out;
    public TrojanSwarmTests(ITestOutputHelper output) => _out = output;

    private static bool IsSwarm(BodyData body) => body is AsteroidBeltData { RidesRail: true };

    private static IEnumerable<(Orbit Host, Orbit Rail, AsteroidBelt Swarm)> Swarms(Zone zone)
    {
        foreach (var (key, belt) in zone.AsteroidBelts.Where(b => b.Value.Data.RidesRail))
        {
            var rail = zone.Orbits[zone.Planets[key].Orbit.Key];
            var host = zone.Planets.Values.Where(b => !(b is AsteroidBeltData)).Select(b => zone.Orbits[b.Orbit.Key])
                .Single(o => o.Data.Parent.Key.Equals(rail.Data.Parent.Key) && o.Data.Distance == rail.Data.Distance && o.Data.Phase == rail.Data.Phase);
            yield return (host, rail, belt);
        }
    }

    private static HashSet<CultRecordKey> SwarmRails(Zone zone) =>
        zone.AsteroidBelts.Where(x => x.Value.Data.RidesRail).Select(x => zone.Planets[x.Key].Orbit.Key).ToHashSet();

    private static float Turn(float2 p) => frac((float) (Math.Atan2(p.y, p.x) / (2 * Math.PI)));
    private static float Wrap(float t) => t - (float) Math.Round(t);

    // A standing binary leaves a bodyless node with a parent and its pair's mass, heavy enough to pass the host mass filter; a
    // swarm round it would ride a rail no body is on (finding swarm-on-bodyless-node). StationPlacementTests' binary tuning with a
    // swarm drawn for every eligible host: every swarm's rail copies a body's orbit.
    [Fact]
    public void NoSwarmRidesABinarysBodylessNode()
    {
        using var zones = new ChildrenWithinReachTests.Zones(First, Last, z =>
        {
            z.SatelliteCreationProbability = 1;
            z.BinaryCreationProbability = 1;
            z.ZoneRadius.Minimum *= 3; z.ZoneRadius.Maximum *= 3;
            z.ZoneMass.Minimum *= .1f; z.ZoneMass.Maximum *= .1f;
            z.TrojanProbability = 1;
        });
        int binaries = 0, swarms = 0, bodyless = 0;
        foreach (var (seed, zone) in zones.All)
        {
            var bodyOrbits = zone.Planets.Values.Select(b => b.Orbit.Key).ToHashSet();
            binaries += zone.Orbits.Count(o => o.Value.Data.Parent.IsSet() && !bodyOrbits.Contains(o.Key) && zone.Wells.Reach(o.Key) > 0f);
            var bodies = zone.Planets.Values.Where(b => !(b is AsteroidBeltData)).Select(b => zone.Orbits[b.Orbit.Key].Data).ToList();
            foreach (var rail in zone.AsteroidBelts.Where(b => b.Value.Data.RidesRail).Select(b => zone.Orbits[zone.Planets[b.Key].Orbit.Key].Data))
            {
                swarms++;
                if (!bodies.Any(o => o.Parent.Key.Equals(rail.Parent.Key) && o.Distance == rail.Distance && o.Phase == rail.Phase)) bodyless++;
            }
        }
        _out.WriteLine($"zones {zones.All.Count}, bodyless nodes {binaries}, swarms {swarms}, on a bodyless node {bodyless}");
        Assert.True(binaries > 5 && swarms > 10, $"{binaries} bodyless nodes and {swarms} swarms: the seeds do not exercise the rule");
        Assert.Equal(0, bodyless);
    }

    [Fact]
    public void ASwarmKeepsItsShapeOverAnHour()
    {
        using var zones = new ChildrenWithinReachTests.Zones(First, Last, null);
        var s = zones.Settings;
        int swarms = 0, l4 = 0, l5 = 0;
        float drift = 0f, widest = 0f, longest = 0f;
        foreach (var (seed, zone) in zones.All)
            foreach (var (host, rail, swarm) in Swarms(zone))
            {
                swarms++;
                var d = host.Data.Distance;
                // The host is a planet or a gas giant: heavier than a moon, no heavier than a sun.
                var hostMass = zone.Planets.Values.Where(b => !(b is AsteroidBeltData) && zone.Orbits[b.Orbit.Key] == host).Select(b => b.Mass).Single();
                Assert.True(hostMass > s.PlanetMass && hostMass <= s.SunMass, $"seed {seed}: a swarm host of mass {hostMass}");
                Assert.Equal(2 * (int) s.TrojanCount.Evaluate(d), swarm.Data.Asteroids.Length);
                int sideA = 0, sideB = 0;
                for (var i = 0; i < swarm.Data.Asteroids.Length; i++)
                {
                    var rock = swarm.Data.Asteroids[i];
                    Assert.True(Math.Abs(rock.Distance / d - 1) <= s.TrojanHalfWidth * 1.0001f, $"seed {seed}: a rock sits {rock.Distance} from a rail at {d}");
                    widest = Math.Max(widest, Math.Abs(rock.Distance / d - 1));
                    float Offset(double t) => Wrap(Turn(swarm.Pose(i, t, float2.zero, 1).xy) - Turn(OrbitData.Evaluate((float) frac(t / host.Period + host.Data.Phase))));
                    var at0 = Offset(0);
                    var side = at0 > 0 ? 1f / 6 : -1f / 6;
                    if (side > 0) { l4++; sideA++; } else { l5++; sideB++; }
                    Assert.Equal(i % 2 == 0, side > 0); // even rocks round L4 (a sixth of a turn ahead), odd round L5
                    longest = Math.Max(longest, Math.Abs(at0 - side));
                    Assert.True(Math.Abs(at0 - side) <= s.TrojanArc / 2 + 1e-4f, $"seed {seed}: a rock sits {at0} turns from its host");
                    drift = Math.Max(drift, Math.Abs(Wrap(Offset(3600) - at0)));
                }
                Assert.Equal(sideA, sideB);
            }
        _out.WriteLine($"swarms {swarms}, rocks at L4 {l4}, L5 {l5}, largest drift against the host over an hour {drift} turns");
        Assert.True(swarms >= 10, $"only {swarms} swarms in seeds {First}-{Last}");
        Assert.True(l4 > 0 && l5 > 0);
        Assert.True(widest > s.TrojanHalfWidth / 2, $"the widest rock sits {widest} off its rail, half-width {s.TrojanHalfWidth}");
        Assert.True(longest > s.TrojanArc / 4, $"the farthest rock sits {longest} turns from its point, half-arc {s.TrojanArc / 2}");
        Assert.True(drift < 1e-3f, $"a swarm rock drifts {drift} turns against its host in an hour");
    }

    [Fact]
    public void StationsStillLandOnSwarmHosts()
    {
        using var zones = new ChildrenWithinReachTests.Zones(First, Last, null);
        var onSwarmHost = 0;
        foreach (var (seed, zone) in zones.All)
        {
            var hosts = Swarms(zone).Select(x => x.Host).ToHashSet();
            foreach (var station in zone.Entities.OfType<OrbitalEntity>())
            {
                var orbit = zone.Orbits[station.OrbitData].Data;
                if (hosts.Any(h => h.Data.Parent.Key.Equals(orbit.Parent.Key) && Math.Abs(h.Data.Distance - orbit.Distance) < .01f)) onSwarmHost++;
            }
        }
        _out.WriteLine($"orbital entities on a swarm host's rail {onSwarmHost}");
        Assert.True(onSwarmHost > 0, "no station or turret sits on a swarm host's rail");
    }

    // The widened digests (ZoneFingerprint with PopulatedRadius) were computed on Yggdrasil over the generator of cut laned-belts
    // C1 (one belt extent rule) with swarms off, over the zones of each seed; both samples draw no lane, so the base is the zone
    // with neither shape: a zone with no swarm is the base zone, and a zone with
    // swarms is the base zone plus them. The per-zone comparison leaves PopulatedRadius out, since a swarm's outer rock may grow it.
    private static readonly Dictionary<uint, string> LinuxBaseDigest = new Dictionary<uint, string>
    {
        [1] = "dcebeb47ac1c59bb0f8f73e8504014bdb363f78ad08eabc7796a0208de438b96",
        [2] = "79808bd63d6d876097b27805ffcb221050c4d6ac42c91f3933d2be46c4dad803",
        [3] = "515554c99eb0259134138bc3b496d3bb0afc488dc9efdaed1cd6d79eee270d80",
        [4] = "814b146ce255f821087cbc1c102d16e6247d0e429d3985c5f2b69fe5531def1c",
        [5] = "373cc2c52f4def302a97969db571af32334676978e26998166cd0cfb282208dc",
        [6] = "332b3a84ca40898681506c6cdb208d625739408f5552519160e1945112b79353",
    };

    // Re-pinned at region-chain-deck (the deal removed the zone-stream count draw and seats every dealt station, so each swarmless zone's stations and
    // every later draw moved) and again for seeds 2-4 when the overflow seat began moving the roots of a zone with two or more massive roots apart: linux-x64 seeds 1-6 measured on Yggdrasil, windows-x64 on Starfire; the old and new readings are in those commits.
    // The generator's zones come out different on Windows than on Linux (measured; the cause is not traced), so the swarmless zones' digests are
    // per host class (ruling replays-per-host-class); the linux table above was computed on Yggdrasil. The windows table is the
    // same cut's tree measured on windows-x64 (at d0fc8adb7, where the linux table was set, it measured identically).
    private static readonly Dictionary<string, Dictionary<uint, string>> BaseDigests = new()
    {
        ["linux-x64"] = LinuxBaseDigest,
        ["windows-x64"] = new Dictionary<uint, string>
        {
            [1] = "74ffae158aa8e3ab9a10239f3d97cfce352c0f622836d393768ef0b801be22c2",
            [2] = "2072e67adfbe4635934b20cf1abe0306d5184042fd081899eab36fd2dff32e03",
            [3] = "4beb6475d3d777a505c30d3bcf0d148497ce951454146313797085a4d6f5e615",
            [4] = "ff37d9ec97a3b56a99f6bb09329c2bb5ea14981e48ea270c508ef636af36e8b7",
            [5] = "e7ff9fd51d3bde839bc4a9b8d1dca05bcc4b1a467b99f29796d01ef102af54d7",
            [6] = "42298028cf78a5e5428418cb4017278a0260e515d9e2b11bad50f48e83ccf91a",
        },
    };

    [Fact]
    public void ASwarmMovesNothingElseInTheZone()
    {
        using var swarmless = new ChildrenWithinReachTests.Zones(First, Last, z => { z.TrojanProbability = 0; z.LaneProbability = 0; });
        using var live = new ChildrenWithinReachTests.Zones(First, Last, z => z.LaneProbability = 0);
        Assert.Equal(swarmless.All.Count, live.All.Count);
        int swarms = 0, grew = 0;
        var host = RunStartTests.HostClass();
        Assert.True(BaseDigests.TryGetValue(host, out var baseDigest), $"swarmless zone digests: host class {host} has no pin; measured " + string.Join(",", LinuxBaseDigest.Keys.Select(seed => seed + "=" + ZoneFingerprint.Of(swarmless.All.Where(x => x.Seed == seed).Select(x => x.Zone).ToList(), _ => false, _ => false, true))));
        foreach (var seed in baseDigest.Keys)
        {
            var a = swarmless.All.Where(x => x.Seed == seed).Select(x => x.Zone).ToList();
            var b = live.All.Where(x => x.Seed == seed).Select(x => x.Zone).ToList();
            Assert.Empty(a.SelectMany(z => z.AsteroidBelts.Where(x => x.Value.Data.RidesRail)));
            Assert.Equal(baseDigest[seed], ZoneFingerprint.Of(a, _ => false, _ => false, true));
            string Swarmed(Zone z) => ZoneFingerprint.Of(new[] { z }, SwarmRails(z).Contains, IsSwarm, false);
            for (var n = 0; n < a.Count; n++)
            {
                Assert.Equal(ZoneFingerprint.Of(new[] { a[n] }, _ => false, _ => false, false), Swarmed(b[n]));
                swarms += SwarmRails(b[n]).Count;
                Assert.True(b[n].PopulatedRadius >= a[n].PopulatedRadius, $"seed {seed}: a swarm shrank the populated radius");
                if (b[n].PopulatedRadius > a[n].PopulatedRadius) grew++;
            }
        }
        _out.WriteLine($"zones {live.All.Count}, swarms {swarms}, populated radius grown by a swarm's outer rock in {grew}");
        Assert.True(swarms > 0);
    }

    // A pack saved before key 11 existed holds the belt as an 11-slot array; it reads as the annulus it was.
    [Fact]
    public void ABeltSavedBeforeTheFlagIsAnAnnulus()
    {
        var options = CultDocumentMessagePackSerialization.OptionsFor(typeof(ZonePack).Assembly);
        var saved = MessagePackSerializer.Serialize(new AsteroidBeltData { Mass = 5, Asteroids = new[] { new Asteroid { Distance = 3, Phase = .2f } } }, options);
        // keys 0-11 are the belt's own and key 23 is BodyData.Site, so the array is 24 slots (array16) with keys 12-23 nil
        Assert.Equal(0xDC, saved[0]);
        Assert.Equal(24, (saved[1] << 8) | saved[2]);
        Assert.All(saved[^12..], slot => Assert.Equal(0xC0, slot));
        Assert.Equal(0xC2, saved[^13]); // RidesRail, false
        var old = new byte[] { 0x9B }.Concat(saved[3..^13]).ToArray();
        var belt = MessagePackSerializer.Deserialize<AsteroidBeltData>(old, options);
        Assert.False(belt.RidesRail);
        Assert.Equal(3f, belt.Asteroids[0].Distance);
        Assert.Equal(7f, AsteroidBelt.Extent(belt, 7f));
        Assert.Equal(3f, AsteroidBelt.Extent(belt, 2f));
        var swarm = MessagePackSerializer.Deserialize<AsteroidBeltData>(MessagePackSerializer.Serialize(
            new AsteroidBeltData { Asteroids = belt.Asteroids, RidesRail = true }, options), options);
        Assert.True(swarm.RidesRail);
        Assert.Equal(2f, AsteroidBelt.Extent(swarm, 2f));
    }
}
