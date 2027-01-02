/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GameCult.Caching;
using MessagePack;
using UniRx;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using Random = CultMath.Random;

public static class ZoneGenerator
{
	private class Circle
	{
		public float2 Center;
		public float Radius;

		public float Area => PI * Radius * Radius;

		public Circle(float2 center, float radius)
		{
			Center = center;
			Radius = radius;
		}

		public float DistanceTo(float2 point) => length(point - Center) - Radius;
		public float DistanceTo(Circle other) => length(other.Center - Center) - Radius - other.Radius;
	}

	private const int MaximumPlacementSamples = 32;

	// entranceStations: the stations the scenario's arena must hold (Scenario.EntranceStations); the orders apply only
	// when galaxyZone == galaxy.Entrance and are then its ambient stations exactly. Null or empty seats the zone's dealt
	// cards like any other's: every zone, the entrance included, seats what StationDeck.Deal gives it.
	// ambient: false keeps the planets, orbits and stations but generates no ship and no turret, so nothing wanders
	// into a scenario's authored conditions (docs/scenarios-cut.md, 2.1). The rule is applied here, not by pruning.
	// Generates only the zone's deterministic bodies, orbits, belts, trojan swarms, and laned belts (no stations, ships, or turrets).
	// Shared by GenerateZone and RunStart's scenario entrance probe so probed belts/lighting match the committed arena bit-for-bit.
	internal static ZonePack GenerateZoneBodies(
		CultCache cache,
		ZoneGenerationSettings zoneSettings,
		PlanetSettings planetSettings,
		Galaxy galaxy,
		GalaxyZone galaxyZone)
	{
		var (pack, _, _, _, _, _) = GenerateBodies(cache, zoneSettings, planetSettings, galaxy, galaxyZone);
		return pack;
	}

	private static ulong ZoneKeySeed(uint galaxySeed, uint zoneSeed) => ((ulong) galaxySeed << 32) | zoneSeed;

	private static CultRecordRef<OrbitData> UpsertNewOrbit(CultCache cache, OrbitData orbit, ulong zoneKeySeed, string kind, int index)
	{
		var baseKey = $"orbit:{zoneKeySeed:x16}:{kind}:{index}";
		var candidate = new CultRecordKey(baseKey);
		for (var revision = 1; cache.Get<OrbitData>(candidate) != null; revision++)
			candidate = new CultRecordKey($"{baseKey}:r{revision}");
		return cache.Upsert(orbit, candidate);
	}

	private const int MaxSatelliteExpansions = 1024;

	internal static uint NonZeroSeed(uint s) => s == 0u ? 1u : s;

	private static (ZonePack pack, List<GeneratorPlanet> planets, Dictionary<GeneratorPlanet, OrbitData> orbitMap,
		Dictionary<GeneratorPlanet, AsteroidBeltData> beltOf, uint seed, Random random) GenerateBodies(
		CultCache cache,
		ZoneGenerationSettings zoneSettings,
		PlanetSettings planetSettings,
		Galaxy galaxy,
		GalaxyZone galaxyZone)
	{
		var pack = new ZonePack();

		var seed = galaxyZone.Name.StableHash() ^ (uint) pcg3d(galaxyZone.Position).x;
		var orbitKeySeed = ZoneKeySeed(galaxy.Seed, seed);
		var random = new Random(NonZeroSeed(seed));

		var density = saturate(galaxy.Background.CloudDensity(galaxyZone.Position)/2);
		pack.Radius = zoneSettings.ZoneRadius.Evaluate(density);
		pack.Mass = zoneSettings.ZoneMass.Evaluate(density);
		var targetSubzoneCount = zoneSettings.SubZoneCount.Evaluate(density);

		//Debug.Log($"Generating zone at position {zone.Position} with radius {zoneRadius} and mass {zoneMass}");

		var planets = new List<GeneratorPlanet>();
		if (targetSubzoneCount > 1)
		{
			var zoneBoundary = new Circle(float2.zero, pack.Radius * zoneSettings.ZoneBoundaryRadius);
			float boundaryTangentRadius(float2 point) => -zoneBoundary.DistanceTo(point);

			var occupiedAreas = new List<Circle>();
			float tangentRadius(float2 point) => min(boundaryTangentRadius(point), occupiedAreas.Min(circle => circle.DistanceTo(point)));

			var startPosition = random.NextFloat(pack.Radius * .25f, pack.Radius * .5f) * random.NextFloat2Direction();
			occupiedAreas.Add(new Circle(startPosition, boundaryTangentRadius(startPosition)));

			int samples = 0;
			while (occupiedAreas.Count < targetSubzoneCount && samples < MaximumPlacementSamples)
			{
				samples = 0;
				for (int i = 0; i < MaximumPlacementSamples; i++)
				{
					var samplePos = random.NextFloat2(-pack.Radius, pack.Radius);
					var rad = tangentRadius(samplePos);
					if (rad > 0)
					{
						occupiedAreas.Add(new Circle(samplePos, rad));
						break;
					}

					samples++;
				}
			}

			var totalArea = occupiedAreas.Sum(c => c.Area);
			// Every area root is massive, so a root's reach is Reach x its nearest area's centre (WellTree.SubzoneReach)
			var centres = occupiedAreas.Select(c => c.Center).ToList();
			for (var k = 0; k < occupiedAreas.Count; k++)
			{
				var c = occupiedAreas[k];
				planets.AddRange(GenerateEntities(zoneSettings, planetSettings, ref random, c.Area / totalArea * pack.Mass, c.Radius, c.Center,
					WellTree.SubzoneReach(centres, k)));
			}
		}
		else
			planets.AddRange(GenerateEntities(zoneSettings, planetSettings, ref random, pack.Mass, pack.Radius, float2.zero, float.PositiveInfinity));

        // Every orbit is a record; parents link to records, so each orbit holds its key before any child names it
        var orbitMap = new Dictionary<GeneratorPlanet, OrbitData>();
        for (var i = 0; i < planets.Count; i++)
        {
            var planet = planets[i];
            orbitMap[planet] = new OrbitData
            {
	            FixedPosition = planet.FixedPosition,
                Distance = planet.Distance,
                Phase = planet.Phase
            };
            UpsertNewOrbit(cache, orbitMap[planet], orbitKeySeed, "planet", i);
        }
        foreach (var planet in planets.Where(p => p.Parent != null))
        {
            orbitMap[planet].Parent = cache.RefOf(orbitMap[planet.Parent]);
            cache.Upsert(orbitMap[planet]);
        }
        pack.Orbits = planets.Select(planet => cache.RefOf(orbitMap[planet])).ToList();

        var beltOf = new Dictionary<GeneratorPlanet, AsteroidBeltData>();
        pack.Planets = planets.Where(p=>!p.Empty).Select((planet, index) =>
        {
	        BodyType bodyType = planet.Belt ? BodyType.Asteroid :
		        planet.Mass > zoneSettings.SunMass ? BodyType.Sun :
		        planet.Mass > zoneSettings.GasGiantMass ? BodyType.GasGiant :
		        planet.Mass > zoneSettings.PlanetMass ? BodyType.Planet : BodyType.Planetoid;

	        BodyData planetData;
	        switch (bodyType)
	        {
		        case BodyType.Asteroid:
			        planetData = new AsteroidBeltData();
			        break;
		        case BodyType.Planetoid:
		        case BodyType.Planet:
			        planetData = new PlanetData();
			        break;
		        case BodyType.GasGiant:
			        planetData = new GasGiantData();
			        break;
		        case BodyType.Sun:
			        planetData = new SunData();
			        break;
		        default:
			        throw new ArgumentOutOfRangeException();
	        }

	        planetData.Mass = planet.Mass;
	        planetData.Orbit = cache.RefOf(orbitMap[planet]);
            if (planetData is AsteroidBeltData beltData)
            {
	            beltOf[planet] = beltData;
	            var asteroidCount = Math.Max(1, (int) zoneSettings.AsteroidCount.Evaluate(beltData.Mass * orbitMap[planet].Distance));
	            beltData.Asteroids =
		            Enumerable.Range(0, asteroidCount)
			            .Select(_ => new Asteroid
			            {
				            Distance = orbitMap[planet].Distance + random.NextFloat()*(random.NextFloat()-.5f)*2*planet.BeltHalfWidth,
				            Phase = random.NextFloat(),
				            Size = random.NextFloat(),
				            RotationSpeed = zoneSettings.AsteroidRotationSpeed.Evaluate(random.NextFloat())
			            })
			            //.OrderByDescending(a=>a.Size)
			            .ToArray();
            }
            else if (planetData is GasGiantData gas)
            {
	            if (gas is SunData sun)
	            {
		            var hueDraw = random.NextFloat();
		            float primary = ColorMath.HueOutsideBand(hueDraw, zoneSettings.SunHueExcludedStart, zoneSettings.SunHueExcludedEnd);
		            float secondary = ColorMath.SecondaryHueOutsideBand(hueDraw, random.NextFloat() > .5, zoneSettings.SunSecondaryColorDistance,
			            zoneSettings.SunHueExcludedStart, zoneSettings.SunHueExcludedEnd);
		            gas.Colors = new []
		            {
			            float4(ColorMath.HsvToRgb(float3(primary, zoneSettings.SunColorSaturation, .5f)), 0),
			            float4(ColorMath.HsvToRgb(float3(secondary, zoneSettings.SunColorSaturation, 1)), 1)
		            };
		            sun.FogTintColor = ColorMath.HsvToRgb(float3(primary, zoneSettings.SunFogTintSaturation, 1));
			        sun.LightColor = ColorMath.HsvToRgb(float3(primary, zoneSettings.SunLightSaturation, 1));
		            gas.FirstOffsetDomainRotationSpeed = 5;
	            }
	            else
	            {
		            // Define primary color and two adjacent colors
		            float primary = random.NextFloat();
		            float right = frac(primary + zoneSettings.GasGiantBandColorSeparation);
		            float left = frac(primary + 1 - zoneSettings.GasGiantBandColorSeparation);

		            // Create n time keys from 0 to 1
		            var bandCount = Math.Max(2, (int) (zoneSettings.GasGiantBandCount.Evaluate(random.NextFloat()) + .5f));
		            var times = Enumerable.Range(0, bandCount)
			            .Select(i => (float) i / (bandCount-1));

		            // Each band has a chance of being either the primary or one of the adjacent hues
		            // Saturation and Value are random with curves applied
		            gas.Colors = times
			            .Select(time => float4(ColorMath.HsvToRgb(float3(
				            random.NextFloat() > zoneSettings.GasGiantBandAltColorChance ? primary : (random.NextFloat() > .5f ? right : left),
				            zoneSettings.GasGiantBandSaturation.Evaluate(random.NextFloat()),
				            zoneSettings.GasGiantBandSaturation.Evaluate(random.NextFloat()))),time))
			            .ToArray();

		            gas.FirstOffsetDomainRotationSpeed = 0;
	            }
	            gas.AlbedoRotationSpeed = -3;
	            gas.FirstOffsetRotationSpeed = 5;
	            gas.SecondOffsetRotationSpeed = 10;
	            gas.SecondOffsetDomainRotationSpeed = -25;
            }

            planetData.Site = planetData is AsteroidBeltData ? $"{seed}:belt:{index}" : $"{seed}:body:{index}";
            planetData.Name = BodyData.NameOf(planetData.Site);
            var held = cache.Upsert(planetData);
            if (planetData is AsteroidBeltData generatedBelt) FieldKinds.Ensure(planetData.Site, generatedBelt, cache, galaxyZone.Province?.Type ?? default);
            return held;
        }).ToList();

        // Trojan swarms (rulings trojans-first, trojans-ride-host-period-with-stations): a belt on a copy of its host's rail, its
        // rocks round both L4 and L5. Drawn from a stream of its own, so no other draw in the zone moves; not a GeneratorPlanet,
        // so it takes no slot and no station candidacy sees it. A standing binary leaves a bodyless node (Empty) that keeps its
        // pair's mass and a parent, so the Empty guard is what keeps a swarm off a rail no body is on.
        var swarmRandom = new Random(NonZeroSeed(seed ^ TrojanStream));
        var swarmHosts = new HashSet<GeneratorPlanet>();
        foreach (var host in planets.Where(p => p.Parent != null && !p.Parent.Empty && !p.Empty && !p.Belt && p.Distance > 0
                     && p.Mass > zoneSettings.PlanetMass && p.Mass <= zoneSettings.SunMass))
        {
            if (swarmRandom.NextFloat() >= zoneSettings.TrojanProbability) continue;
            swarmHosts.Add(host);
            var hostOrbit = orbitMap[host];
            var rail = new OrbitData { Parent = hostOrbit.Parent, Distance = hostOrbit.Distance, Phase = hostOrbit.Phase };
            pack.Orbits.Add(UpsertNewOrbit(cache, rail, orbitKeySeed, "swarm", swarmHosts.Count));
            var swarm = new AsteroidBeltData
            {
                Orbit = cache.RefOf(rail), RidesRail = true,
                Asteroids = TrojanRocks(zoneSettings, ref swarmRandom, rail.Distance, rail.Phase)
            };
            BodyData swarmBody = swarm;
            swarm.Site = $"{seed}:swarm:{swarmHosts.Count}";
            swarm.Name = BodyData.NameOf(swarm.Site);
            pack.Planets.Add(cache.Upsert(swarmBody));
            FieldKinds.Ensure(swarm.Site, swarm, cache, galaxyZone.Province?.Type ?? default);
        }

        // Laned belts (rulings belt-shapes-direction, lanes-two-sided-visual-margin): a belt candidate that kept its body carries
        // an annulus on a copy of its rail that fills its slot less a lane round the body, rocks on both sides. The lane is sized
        // against the body the player sees (LaneBodyRadii body radii a side), and only a body whose slot holds a band at least
        // that wide on both sides gets one. One belt shape per parent, and none on a swarm host. Drawn from a stream of its own,
        // so no other draw in the zone moves; its rocks sit inside the host's slot, below the next sibling's spacing, so they
        // raise no L_F and no support: the lane moves no well, period or height.
        var laneRandom = new Random(NonZeroSeed(seed ^ LaneStream));
        var shaped = new HashSet<GeneratorPlanet>(planets.Where(p => p.Belt).Select(p => p.Parent));
        foreach (var host in planets.Where(p => p.BeltCandidate && !p.Belt))
        {
            if (laneRandom.NextFloat() >= zoneSettings.LaneProbability) continue;
            var lane = zoneSettings.LaneBodyRadii * planetSettings.BodyRadius.Evaluate(host.Mass);
            if (swarmHosts.Contains(host) || shaped.Contains(host.Parent) || !LaneHost(host, lane)) continue;
            shaped.Add(host.Parent);
            var hostOrbit = orbitMap[host];
            var rail = new OrbitData { Parent = hostOrbit.Parent, Distance = hostOrbit.Distance, Phase = hostOrbit.Phase };
            pack.Orbits.Add(UpsertNewOrbit(cache, rail, orbitKeySeed, "lane", shaped.Count));
            var laned = new AsteroidBeltData
            {
                Orbit = cache.RefOf(rail),
                Asteroids = LaneRocks(zoneSettings, ref laneRandom, host.Mass, rail.Distance, lane, host.SlotInner, host.SlotOuter)
            };
            BodyData lanedBody = laned;
            laned.Site = $"{seed}:lane:{shaped.Count}";
            laned.Name = BodyData.NameOf(laned.Site);
            pack.Planets.Add(cache.Upsert(lanedBody));
            FieldKinds.Ensure(laned.Site, laned, cache, galaxyZone.Province?.Type ?? default);
        }

        return (pack, planets, orbitMap, beltOf, seed, random);
	}

	// Places a declarative sun-lit fallback belt inside a Sun's LightRadius (creating a fallback Sun if the zone has none),
	// reusing ZoneGenerator's belt rock construction and FieldKinds.Ensure so Scenario.EnsureEntrance never distorts procgen odds.
	private const uint FallbackBeltStream = 0xC2B2AE35u;

	internal static AsteroidBeltData PlaceSunLitBelt(
		CultCache cache,
		ZonePack pack,
		uint galaxySeed,
		GalaxyZone galaxyZone,
		ZoneGenerationSettings zoneSettings,
		PlanetSettings planetSettings,
		CultRecordRef<FieldKindData> kind = default)
	{
		var seed = galaxyZone.Name.StableHash() ^ (uint) pcg3d(galaxyZone.Position).x;
		var orbitKeySeed = ZoneKeySeed(galaxySeed, seed);
		var random = new Random(NonZeroSeed(seed ^ FallbackBeltStream));

		SunData sun = null;
		float bestLight = 0f;
		foreach (var bodyRef in pack.Planets)
		{
			if (cache.Get(bodyRef) is SunData candidate)
			{
				var light = planetSettings.LightRadius.Evaluate(candidate.Mass) * candidate.LightRadiusMultiplier;
				if (sun == null || light > bestLight)
				{
					sun = candidate;
					bestLight = light;
				}
			}
		}

		if (sun == null)
		{
			var sunOrbit = new OrbitData { FixedPosition = float2.zero, Distance = 0f, Phase = 0f };
			pack.Orbits.Add(UpsertNewOrbit(cache, sunOrbit, orbitKeySeed, "fallback-sun", 1));
			var hueDraw = random.NextFloat();
			float primary = ColorMath.HueOutsideBand(hueDraw, zoneSettings.SunHueExcludedStart, zoneSettings.SunHueExcludedEnd);
			float secondary = ColorMath.SecondaryHueOutsideBand(hueDraw, random.NextFloat() > .5f, zoneSettings.SunSecondaryColorDistance,
				zoneSettings.SunHueExcludedStart, zoneSettings.SunHueExcludedEnd);
			sun = new SunData
			{
				Mass = zoneSettings.SunMass * 1.5f,
				Orbit = cache.RefOf(sunOrbit),
				Colors = new[]
				{
					float4(ColorMath.HsvToRgb(float3(primary, zoneSettings.SunColorSaturation, .5f)), 0),
					float4(ColorMath.HsvToRgb(float3(secondary, zoneSettings.SunColorSaturation, 1)), 1)
				},
				FogTintColor = ColorMath.HsvToRgb(float3(primary, zoneSettings.SunFogTintSaturation, 1)),
				LightColor = ColorMath.HsvToRgb(float3(primary, zoneSettings.SunLightSaturation, 1)),
				AlbedoRotationSpeed = -3,
				FirstOffsetRotationSpeed = 5,
				FirstOffsetDomainRotationSpeed = 5,
				SecondOffsetRotationSpeed = 10,
				SecondOffsetDomainRotationSpeed = -25,
				Site = $"{seed}:fallback-sun:1"
			};
			sun.Name = BodyData.NameOf(sun.Site);
			BodyData sunBody = sun;
			pack.Planets.Add(cache.Upsert(sunBody));
			bestLight = planetSettings.LightRadius.Evaluate(sun.Mass) * sun.LightRadiusMultiplier;
		}

		var sunRadius = planetSettings.BodyRadius.Evaluate(sun.Mass);
		var distance = clamp(bestLight * 0.12f, sunRadius * 2.5f, max(sunRadius * 3f, bestLight * 0.25f));
		var halfWidth = clamp(distance * 0.08f, 20f, distance * 0.2f);
		var rail = new OrbitData { Parent = sun.Orbit, Distance = distance, Phase = random.NextFloat() };
		pack.Orbits.Add(UpsertNewOrbit(cache, rail, orbitKeySeed, "fallback-belt", 1));

		var beltMass = max(zoneSettings.PlanetMass * 0.5f, 1f);
		var rockCount = max(24, (int) zoneSettings.AsteroidCount.Evaluate(beltMass * distance));
		var belt = new AsteroidBeltData
		{
			Mass = beltMass,
			Orbit = cache.RefOf(rail),
			Kind = kind,
			Site = $"{seed}:fallback-belt:1",
			Asteroids = Enumerable.Range(0, rockCount)
				.Select(_ => new Asteroid
				{
					Distance = distance + random.NextFloat() * (random.NextFloat() - .5f) * 2f * halfWidth,
					Phase = random.NextFloat(),
					Size = random.NextFloat(),
					RotationSpeed = zoneSettings.AsteroidRotationSpeed.Evaluate(random.NextFloat())
				})
				.ToArray()
		};
		belt.Name = BodyData.NameOf(belt.Site);
		BodyData beltBody = belt;
		pack.Planets.Add(cache.Upsert(beltBody));
		FieldKinds.Ensure(belt.Site, belt, cache, galaxyZone.Province?.Type ?? default);
		return belt;
	}

	public static ZonePack GenerateZone(
		ItemManager itemManager,
		ZoneGenerationSettings zoneSettings,
		PlanetSettings planetSettings,
		Galaxy galaxy,
		GalaxyZone galaxyZone,
		IReadOnlyList<EntranceStationOrder> entranceStations = null,
		bool ambient = true)
	{
		var cache = itemManager.ItemData;
		var (pack, planets, orbitMap, beltOf, seed, random) = GenerateBodies(cache, zoneSettings, planetSettings, galaxy, galaxyZone);
		var orbitKeySeed = ZoneKeySeed(galaxy.Seed, seed);

        // The generator's own well tree, for clearance only (the Zone builds its own): what a rail must stay out of is the body's
        // support, or its Roche margin if more. A belt's extent is the rule Zone reads (AsteroidBelt.Extent). Swarm and lane rails
        // are left out: a swarm's extent is its own rail, a copy of its host's, and a lane's outer rock sits inside its host's slot,
        // below the next sibling's spacing, so neither raises an L_F or a support.
        var wellNodes = planets.Select(p => new WellNode(cache.RefOf(orbitMap[p]).Key, p.Parent == null ? default : cache.RefOf(orbitMap[p.Parent]).Key,
            p.Distance, p.Phase, p.Empty || p.Belt ? 0f : p.Mass,
            p.Belt ? AsteroidBelt.Extent(beltOf[p], p.Distance) : p.Distance, p.FixedPosition)).ToList();
        var wells = WellTree.Build(wellNodes, planetSettings, pack.Radius);
        float Extent(GeneratorPlanet p)
        {
            var key = cache.RefOf(orbitMap[p]).Key;
            var roche = p.Empty || p.Belt ? 0f : WellTree.Curves(planetSettings, p.Mass).Softening * RocheMargin;
            return Math.Max(wells.Support(key), roche);
        }
        bool Massive(GeneratorPlanet p) => wells.Reach(cache.RefOf(orbitMap[p]).Key) > 0f;

        // Who holds the zone is StationDeck's rule (it deals the stations too); a galaxy with a gate antagonist is raided by it by
        // DemoPressure's curve (below), and inside its grace the zone's structures belong to the nearest faction that is not it.
        var nearestFaction = StationDeck.NearestFaction(galaxy, galaxyZone);
        var factionPresence = StationDeck.Presence(galaxy, galaxyZone);
        var antagonist = galaxy.Antagonist;
        var structureFaction = StationDeck.StructureFaction(galaxy, galaxyZone);

        var storyStations = galaxyZone.Locations.Where(story => story.Type == LocationType.Station).ToArray();
        // The zone's stations are the deal's: its story cards first, then its ambient ones. Enemy count below is based on the
        // dealt count, so an ordered entrance doesn't gain an enemy just because its orders replaced its dealt stations.
        var dealt = StationDeck.Deal(galaxy, cache, itemManager.Log)[Array.IndexOf(galaxy.Zones, galaxyZone)];
        var baseStationCount = dealt.Length;
        // Operator ruling, 2026-09-25 (docs/locomotion-cut.md): a scenario that declares entrance stations
        // (Scenario.EntranceStations) gets them in its entrance zone, deterministically, one per order after the story
        // stations, in place of the dealt ambient ones. A cast galaxy's halved influence and its lowest-influence unowned Entrance
        // otherwise deal 0 on every seed. galaxy.Entrance is reference-identity, not a name comparison.
        var orders = galaxyZone == galaxy.Entrance && entranceStations != null ? entranceStations : Array.Empty<EntranceStationOrder>();
        var orderFactions = new Faction[orders.Count];
        var orderKinds = new CultRecordRef<StationKindData>[orders.Count];
        for (var o = 0; o < orders.Count; o++)
        {
	        if (orders[o].Faction != null)
	        {
		        orderFactions[o] = galaxy.ResolveFaction(orders[o].Faction);
		        if (orderFactions[o] == null || !galaxy.Factions.Contains(orderFactions[o]))
			        throw new InvalidOperationException($"Entrance station order faction {orders[o].Faction} is not in the galaxy.");
	        }
	        if (orders[o].Kind != null)
	        {
		        orderKinds[o] = new CultRecordRef<StationKindData>(StationKindData.KeyOf(orders[o].Kind));
		        if (cache.Get(orderKinds[o]) == null)
			        throw new InvalidOperationException($"Entrance station order kind {orders[o].Kind} is not in the catalog.");
	        }
        }
        // Given orders are the entrance's ambient stations exactly: a scenario that orders a kind never also gets the deal's card of
        // it (ScenarioStage.Station and EconomyLoop.Boot refuse two stations of one kind). A null faction is the zone's structure
        // faction and a null kind the faction's first pool kind.
        var ambientCards = new StationCard[orders.Count > 0 ? orders.Count : dealt.Length - storyStations.Length];
        for (var o = 0; o < orders.Count; o++)
        {
	        var orderFaction = orderFactions[o] ?? structureFaction;
	        ambientCards[o] = new StationCard(orderFaction, orders[o].Kind != null ? orderKinds[o] : StationKinds.PoolOf(cache, orderFaction, itemManager.Log).FirstOrDefault());
        }
        if (orders.Count == 0) Array.Copy(dealt, storyStations.Length, ambientCards, 0, ambientCards.Length);
        var required = storyStations.Length + ambientCards.Length;
        // A station's source is a well-bearing body alone on its ring whose rail clears every massive sibling's extent (the
        // sibling's support, or its Roche margin if more) and the largest reach of any station or turret hull: whatever hull
        // is built there, its Lagrange orbit then sits clear of any other body.
        var cellSize = itemManager.GameplaySettings.SchematicCellSize;
        var largestReach = cache.GetAll<HullData>().Where(h => h.HullType == HullType.Station || h.HullType == HullType.Turret)
	        .Select(h => h.Reach(cellSize)).DefaultIfEmpty(0f).Max();
        var candidates = planets
	        .Where(p => p.Parent != null && !p.Empty && !p.Belt
		        && p.Parent.Children.TrueForAll(c => c == p || (abs(c.Distance - p.Distance) >= WellTree.RingWindow
			        && (!Massive(c) || abs(c.Distance - p.Distance) > Extent(c) + largestReach))))
	        .OrderBy(p => p.Distance)
	        .ToArray();
        // (the rail, how far a body on it keeps others out, whether it is a station's own orbit rather than a base's)
        var sources = candidates.Skip(candidates.Length / 2).Take(required)
	        .Select(p => (orbit: orbitMap[p], extent: Extent(p), direct: false)).ToArray();
        if (sources.Length < required)
        {
	        // A station the rails cannot seat orbits a root node, never at a ring member's distance and not at a Lagrange point (ruling
	        // overflow-station-clears-root-first). It seats where it adds the least to a family: a root with no massive child first, then a bodyless
	        // node, then a root with children, the most massive of each first, at its family's support or, with massive children, beyond
	        // their ring group ((1 + RingReach) x Beta x the innermost). Its own orbit raises that root's support to Beta x its distance and
	        // its reach floor to Beta squared x it, so in a zone of two or more massive roots the roots must lie far enough apart that the
	        // floor stays within Reach x the nearest massive root's distance (root-window-floor: subzones exactly isolated). Within the first kind that has a root, the one that
	        // asks the least spacing is the seat, the most massive on a tie; the zone's roots then move outward from its centre together
	        // by that factor, so the spacing reads the result. The shortfall shares the first one's phase (drawn once) spread evenly round the turn.
	        float FamilyMass(GeneratorPlanet n) => (n.Empty || n.Belt ? 0f : n.Mass) + n.Children.Sum(FamilyMass);
	        var roots = planets.Where(p => p.Parent == null).ToList();
	        var massiveRoots = roots.Where(r => FamilyMass(r) > 0f).ToList();
	        float SeatDistance(GeneratorPlanet r) => r.Children.Any(Massive) && (r.Empty || galaxyZone != galaxy.Entrance)
		        ? Math.Max(r.Empty ? 0f : Extent(r), (1 + GravityField.RingReach) * GravityField.Beta * r.Children.Where(Massive).Min(c => c.Distance))
		        : Extent(r);
	        // How far the roots must move apart for this root to take the station: 1 when it already clears.
	        float SpacingAt(GeneratorPlanet r, float at)
	        {
		        if (massiveRoots.Count < 2 || !massiveRoots.Contains(r)) return 1f;
		        var nearest = massiveRoots.Where(o => o != r).Min(o => length(o.FixedPosition - r.FixedPosition));
		        return Math.Max(1f, GravityField.Beta * GravityField.Beta * at / (GravityField.Reach * nearest) * (1 + 1e-3f));
	        }
	        float Spacing(GeneratorPlanet r) => SpacingAt(r, SeatDistance(r));
	        // The zone's boundary circle is fixed before any content, from its radius (zoneBoundary above), so the spacing must fit inside it: a
	        // root may only take the station while moving every root outward by its spacing leaves the outermost one within the boundary.
	        // The first kind with a root that fits seats it; if no root of any kind fits, the least spacing is taken, held at the boundary.
	        var kinds = new[]
	        {
		        roots.Where(r => !r.Empty && !r.Children.Any(Massive) && (roots.Count > 1 || r.Children.Count > 0)).ToList(), // a lone childless root has nothing to orbit: the zone refuses
		        roots.Where(r => r.Empty && r.Children.Any(Massive)).ToList(),
		        roots.Where(r => !r.Empty && r.Children.Any(Massive)).ToList(),
	        };
	        var outermost = roots.Max(r => length(r.FixedPosition));
	        var fits = outermost <= 0f ? float.PositiveInfinity : Math.Max(1f, pack.Radius * zoneSettings.ZoneBoundaryRadius / outermost);
	        var rootNode = kinds.Select(kind => kind.Where(r => Spacing(r) <= fits).OrderBy(Spacing).ThenByDescending(FamilyMass).FirstOrDefault()).FirstOrDefault(r => r != null);
	        // No root fits beyond its ring group: the station then orbits at its root's family extent instead, the closest seat that clears the family.
	        var tight = rootNode == null;
	        if (tight)
		        rootNode = kinds.SelectMany(kind => kind).Where(r => SpacingAt(r, Extent(r)) <= fits).OrderBy(r => SpacingAt(r, Extent(r))).ThenByDescending(FamilyMass).FirstOrDefault()
			        ?? kinds.SelectMany(kind => kind).OrderBy(r => SpacingAt(r, Extent(r))).ThenByDescending(FamilyMass).FirstOrDefault();
	        if (rootNode == null)
		        throw new InvalidOperationException(
			        $"Zone {galaxyZone.Name} must seat all {required} of its dealt stations, but it has no candidate orbit at all -- every planet in the zone is a parentless root.");
	        var distance = tight && !rootNode.Empty ? Extent(rootNode) : SeatDistance(rootNode);
	        var spacing = Math.Min(SpacingAt(rootNode, distance), fits);
	        if (spacing > 1f)
		        foreach (var root in roots)
		        {
			        root.FixedPosition *= spacing;
			        orbitMap[root].FixedPosition = root.FixedPosition;
			        cache.Upsert(orbitMap[root]);
		        }
	        var shortfall = required - sources.Length;
	        var phase = random.NextFloat();
	        var withDirect = sources.ToList();
	        for (var k = 0; k < shortfall; k++)
	        {
		        var direct = new OrbitData { Parent = cache.RefOf(orbitMap[rootNode]), Distance = distance, Phase = phase + (float) k / shortfall };
		        pack.Orbits.Add(UpsertNewOrbit(cache, direct, orbitKeySeed, "direct", k));
		        withDirect.Add((orbit: direct, extent: float.NegativeInfinity, direct: true));
	        }
	        sources = withDirect.ToArray();
        }
        var selectedStationOrbits = sources.Select(x => x.orbit).ToArray();
        var extentOf = sources.ToDictionary(x => x.orbit, x => x.extent);

        var loadoutGenerators = new Dictionary<Faction, LoadoutGenerator>();

        LoadoutGenerator GetLoadoutGenerator(Faction faction)
        {
	        if (!loadoutGenerators.ContainsKey(faction))
		        loadoutGenerators[faction] = new LoadoutGenerator(ref random, itemManager, galaxy, galaxyZone, faction, .5f);
	        return loadoutGenerators[faction];
        }

        // L4 or L5: 60 degrees (one sixth of a turn) ahead of or behind the planet on its orbit. Phase is in turns.
        var lagrangeCount = 0;
        OrbitData CreateLagrangeOrbit(OrbitData baseOrbit)
        {
	        if (sources.First(x => x.orbit == baseOrbit).direct) return baseOrbit;
	        var lagrangeOrbit = new OrbitData
	        {
		        Parent = baseOrbit.Parent,
		        Distance = baseOrbit.Distance,
		        Phase = baseOrbit.Phase + (random.NextFloat() < .5f ? -1f : 1f) / 6f,
	        };
	        pack.Orbits.Add(UpsertNewOrbit(cache, lagrangeOrbit, orbitKeySeed, "lagrange", lagrangeCount++));
	        return lagrangeOrbit;
        }

        // A turret co-orbits with its station, on one side of it (side is -1 behind, +1 ahead), clear of the body inside
        // it on that side by one of the turret's own radii: its centre sits innerReach + 2 turretReach beyond that
        // body's. Every body's reach counts, so turrets of differing reach clear each other. Phase is in turns, so the
        // arc length divides by the orbit's circumference. Returns where the turret sits (signed arc from the station)
        // and its reach, or null when there is no turret hull to generate, before any orbit is created.
        var turretCount = 0;
        (float arc, float reach, bool placed)? PlaceTurret(OrbitData orbit, LoadoutGenerator loadoutGenerator, float side, float innerArc, float innerReach,
	        OrbitData baseOrbit)
        {
	        var turret = loadoutGenerator.GenerateTurretLoadout();
	        if (turret == null) return null;
	        var turretReach = (itemManager.GetData(turret.Hull) as HullData).Reach(itemManager.GameplaySettings.SchematicCellSize);
	        var arc = innerArc + side * (innerReach + 2 * turretReach);
		        // A turret whose centre is within the base body's extent plus its own reach of the base is not placed: its side stops.
		        var phase = orbit.Phase + arc / (2 * PI * orbit.Distance);
		        if (2 * orbit.Distance * abs(sin(PI * (phase - baseOrbit.Phase))) < extentOf[baseOrbit] + turretReach)
		        {
			        itemManager.Log("A turret was not placed: its station's base body is within its reach (story-turret-tail-clearance).");
			        return (arc, turretReach, false);
		        }

	        var turretOrbit = new OrbitData
	        {
		        Parent = orbit.Parent,
		        Distance = orbit.Distance,
		        Phase = phase

	        };
	        pack.Orbits.Add(UpsertNewOrbit(cache, turretOrbit, orbitKeySeed, "turret", turretCount++));
	        turret.Orbit = cache.RefOf(turretOrbit);
	        pack.Entities.Add(turret);
	        return (arc, turretReach, true);
        }

        // Turrets flank the station alternately, behind then ahead, each side growing outward from the station.
        void PlaceTurrets(OrbitData orbit, LoadoutGenerator loadoutGenerator, int count, float stationReach, OrbitData baseOrbit)
        {
	        var arcs = new float[2];
		var stopped = new bool[2];
	        var reaches = new[] { stationReach, stationReach };
	        for(int t=0; t<count; t++)
	        {
		        var side = t % 2;
		        if (stopped[side]) continue;
		var placed = PlaceTurret(orbit, loadoutGenerator, side == 0 ? -1f : 1f, arcs[side], reaches[side], baseOrbit);
		if (placed == null) return;
		if (!placed.Value.placed) { stopped[side] = true; continue; }
		(arcs[side], reaches[side]) = (placed.Value.arc, placed.Value.reach);
	        }
        }

        float StationReach(OrbitalEntityPack station) =>
	        (itemManager.GetData(station.Hull) as HullData).Reach(itemManager.GameplaySettings.SchematicCellSize);

        for (var i = 0; i < storyStations.Length; i++)
        {
	        var story = storyStations[i];
	        var orbit = selectedStationOrbits[i];
	        var lagrangeOrbit = CreateLagrangeOrbit(orbit);
	        var station = GetLoadoutGenerator(story.Faction).GenerateStationLoadout(dealt[i].Kind);
	        if (station == null)
	        {
		        itemManager.Log($"Story station for {story.Faction?.Name} could not be generated; its story has nowhere to live!");
		        continue;
	        }
	        station.Orbit = cache.RefOf(lagrangeOrbit);
	        station.SecurityLevel = story.Security;
	        station.SecurityRadius = pack.Radius;
	        station.Story = i;
	        pack.Entities.Add(station);

	        if (ambient) PlaceTurrets(lagrangeOrbit, GetLoadoutGenerator(story.Faction), story.Turrets, StationReach(station), orbit);
        }

        for (var i = storyStations.Length; i < selectedStationOrbits.Length; i++)
        {
	        var orbit = selectedStationOrbits[i];
	        var security = (SecurityLevel) ((int) ((1f - pow(random.NextFloat(), factionPresence / 2f)) * 3f));

	        var slot = i - storyStations.Length;
	        var isOrder = slot < orders.Count;
	        var slotFaction = ambientCards[slot].Faction;
	        var slotKind = ambientCards[slot].Kind;
	        var lagrangeOrbit = CreateLagrangeOrbit(orbit);
	        var station = GetLoadoutGenerator(slotFaction).GenerateStationLoadout(slotKind);
	        if (station == null)
	        {
		        if (isOrder)
			        throw new InvalidOperationException(
				        $"The entrance station order for {slotFaction?.Name} ({slotKind.Key}) must always get a station, but it has no station loadout to generate.");
		        continue;
	        }
	        station.Orbit = cache.RefOf(lagrangeOrbit);
	        station.SecurityLevel = security;
	        station.SecurityRadius = pack.Radius;
	        pack.Entities.Add(station);

	        if (ambient) PlaceTurrets(lagrangeOrbit, GetLoadoutGenerator(slotFaction), 2, StationReach(station), orbit);
        }

        // A boss zone gets its faction's boss whether or not the zone is ambient: the boss is the run's goal, not
        // wandering traffic. The boss is its faction's boss Loadout, built whole by Loadouts.Materialize and never drawn
        // (ruling boss-gear-is-a-loadout); ChooseProduct only brands a design-only slot. RunGoal reads the mark; nothing
        // else decides whether a boss lives.
        foreach (var bossFaction in galaxy.BossZones.Where(entry => entry.Value == galaxyZone).Select(entry => entry.Key))
        {
	        var loadout = Loadouts.BossOf(itemManager.ItemData, bossFaction, out var refusal);
	        if (loadout == null)
	        {
		        itemManager.Log($"{bossFaction.Name} has no boss: it {Loadouts.Describe(refusal)}. Its boss zone has no boss to kill.");
		        continue;
	        }
	        var failures = new List<string>();
	        var entity = Loadouts.Materialize(itemManager, null, loadout, design => GetLoadoutGenerator(bossFaction).ChooseProduct(design), failures); // the generator exists only once the Loadout is known to fit
	        if (entity == null)
	        {
		        itemManager.Log($"{bossFaction.Name}'s boss Loadout {loadout.Name} cannot be built: {string.Join("; ", failures)}");
		        continue;
	        }
	        entity.Faction = bossFaction;
	        var boss = EntitySerializer.Pack(entity);
	        boss.Boss = true;
	        pack.Entities.Add(boss);
	        pack.BossSpawned = true;
        }

        if (galaxyZone == galaxy.Exit && !pack.BossSpawned)
	        itemManager.Log("Galaxy.Exit has no boss: Galaxy.BossZones does not map a boss faction to the exit zone, or its boss Loadout is unset, missing or cannot be built (ZoneGenerator exit-without-boss). The exit gate stays sealed.");

        if (!ambient) return pack;

        // A galaxy with a gate antagonist is raided by it in proportion to depth toward the gate (DemoPressure owns the curve);
        // every other galaxy keeps the nearest faction's presence-sized patrol.
        if (antagonist != null)
        {
	        var pressure = DemoPressure.Of(galaxy, galaxyZone);
	        var raiders = GetLoadoutGenerator(antagonist);
	        var ceiling = pressure.Hostiles == 0 ? 0 : DemoPressure.PriceCeiling(raiders.OfferedShipHulls().Select(hull => hull.Price).ToArray(), pressure.Tier);
	        for (int i = 0; i < pressure.Hostiles; i++)
	        {
		        var ship = raiders.GenerateShipLoadout(hull => hull.Price <= ceiling);
		        if (ship == null) continue;
		        pack.Entities.Add(ship);
	        }
        }
        else
        {
	        var enemyCount = (int)(random.NextFloat() * factionPresence * 2) + baseStationCount;
	        for (int i = 0; i < enemyCount; i++)
	        {
		        var ship = GetLoadoutGenerator(nearestFaction).GenerateShipLoadout();
		        if (ship == null) continue;
		        pack.Entities.Add(ship);
	        }
        }

        // Neutral wanderers: ships belonging to a faction that neither owns the zone nor is its
        // nearest faction, so existing hostility rules leave them non-hostile to the player.
        // Testing affordance for hand-testing combat/targeting; none spawn if no faction qualifies.
        // The antagonist is no wanderer where DemoPressure raids: its presence is the curve's alone, and it is hostile.
        var eligibleWandererFactions = EligibleWandererFactions(galaxy.Factions, galaxyZone.Owner, nearestFaction).Where(f => f != antagonist).ToArray();
        if (zoneSettings.NeutralWandererCount > 0 && eligibleWandererFactions.Length > 0)
        {
	        var wandererFaction = eligibleWandererFactions[random.NextInt(eligibleWandererFactions.Length)];
	        var wandererLoadoutGenerator = GetLoadoutGenerator(wandererFaction);
	        for (int i = 0; i < zoneSettings.NeutralWandererCount; i++)
	        {
		        var ship = wandererLoadoutGenerator.GenerateShipLoadout();
		        if (ship == null) continue;
		        pack.Entities.Add(ship);
	        }
        }

        return pack;
	}

	// The neutral-wanderer faction pool: every galaxy faction except the zone owner and the nearest
	// faction (whose ships are already the zone's hostile-when-trespassing/enemy spawns). Extracted so
	// the selection rule is testable without running the full zone-generation pipeline.
	public static Faction[] EligibleWandererFactions(Faction[] factions, Faction owner, Faction nearest) =>
		factions.Where(f => f != owner && f != nearest).ToArray();

	public static GeneratorPlanet[] GenerateEntities(ZoneGenerationSettings settings, PlanetSettings planetSettings, ref Random random, float mass, float radius, float2 fixedPosition,
		float rootReach)
	{
		var root = new GeneratorPlanet
		{
			FixedPosition = fixedPosition,
			Settings = settings,
			Mass = mass
			};

		// There is some chance of generating a rosette or binary system
		// Probabilities which are fixed for the entire galaxy are in GlobalData, contained in the GameContext
		var rosette = random.NextFloat() < settings.RosetteProbability;

		if (rosette)
		{
			// Create a rosette with a number of vertices between 2 and 9 inclusive
			root.ExpandRosette(ref random, (int)(random.NextFloat(1, 5) + random.NextFloat(1, 5)));

			// Create a small number of less massive "captured" planets orbiting past the rosette
			root.ExpandSolar(
				ref random,
				count: (int)(random.NextFloat(1, 3) * random.NextFloat(1, 2)),
				massMulMin: .6f,
				massMulMax: .8f,
				jupiterJump: 1,
				massFraction: .1f);

			var averageChildMass = root.Children.Sum(p => p.Mass) / root.Children.Count;
			foreach(var p in root.Children.Where(c=>c.Mass>settings.GasGiantMass))
			{
				var m = p.Mass / averageChildMass;
				// Give each child in the rosette its own mini solar system
				p.ExpandSolar(
					ref random,
					count: (int) (random.NextFloat(1, 3 * m) + random.NextFloat(1, 3 * m)),
					massMulMin: 0.75f,
					massMulMax: 2.5f,
					jupiterJump: random.NextFloat() * random.NextFloat() * 10 + 1,
					massFraction: .5f
				);
			}
		}
		else
		{
			// Create a regular old boring solar system
			root.ExpandSolar(
				ref random,
				count: random.NextInt(5, 15),
				massMulMin: 0.75f,
				massMulMax: 2.5f,
				jupiterJump: random.NextFloat() * random.NextFloat() * 10 + 1,
				massFraction: .25f
			);
		}

		var alreadyExpanded = new HashSet<GeneratorPlanet>();
		var binaries = new HashSet<GeneratorPlanet>();
		var worklist = new Stack<GeneratorPlanet>();
		var expansions = 0;
		for (int i = 0; i < settings.SatellitePasses; i++)
		{
			// Explicit pre-order DFS avoids mutating a live LINQ enumerator while preserving exact seeded traversal order,
			// and bounds pathological zero-floor / 100%-binary configs against runaway recursion.
			worklist.Clear();
			worklist.Push(root);
			while (worklist.Count > 0)
			{
				var planet = worklist.Pop();
				var eligible = planet != root
					&& (!rosette || planet.Parent != root)
					&& planet.Mass > settings.SatelliteCreationMassFloor
					&& !alreadyExpanded.Contains(planet);
				if (eligible && expansions < MaxSatelliteExpansions)
				{
					// There's a chance of generating satellites for each qualified planet
					if (random.NextFloat() < settings.SatelliteCreationProbability)
					{
						// Sometimes the satellite is so massive that it forms a binary system (like Earth!)
						if (random.NextFloat() < settings.BinaryCreationProbability)
						{
							planet.ExpandRosette(ref random, 2);
							for (var c = 0; c < planet.Children.Count; c++)
								binaries.Add(planet.Children[c]);
						}
						// Otherwise, terrestrial planets get a couple satellites while gas giants get many
						else
						{
							planet.ExpandSolar(
								ref random,
								count: planet.Mass < settings.GasGiantMass ? random.NextInt(1, 3) : random.NextInt(2, 6),
								massMulMin: .75f,
								massMulMax: 1.5f,
								jupiterJump: 1,
								massFraction: .15f); // Planetary satellites are not nearly as massive as planets themselves
						}
						alreadyExpanded.Add(planet);
						expansions++;
					}
				}
				for (var c = planet.Children.Count - 1; c >= 0; c--)
					worklist.Push(planet.Children[c]);
			}
		}

		// Get all children that are below the belt creation mass floor and not rosette members, also exclude binaries
		var beltCandidates = rosette
			? root.AllPlanets().Where(p => p != root && p.Parent != root && p.Mass < settings.BeltMassCeiling && !binaries.Contains(p) && p.Children.Count == 0)
			: root.AllPlanets().Where(p => p != root && p.Mass < settings.BeltMassCeiling && !binaries.Contains(p) && p.Children.Count == 0);

		foreach(var planet in beltCandidates.Reverse())
		{
			planet.BeltCandidate = true;
			if (random.NextFloat() < settings.BeltProbability && !planet.Parent.Children.Any(p=>p.Belt))
				planet.Belt = true;
		}

		var totalMass = root.AllPlanets().Sum(p => p.Mass);
		var rootMass = root.Mass;
		foreach (var planet in root.AllPlanets())
			planet.Mass = (planet.Mass / totalMass) * rootMass;

				Place(root, planetSettings, radius, rootReach);

		return root.AllPlanets().ToArray();
	}

	// Placement (tail-taming-law-r3-band-loose-cusp, c4-proceed-and-fly): a child sits at least RocheMargin of its parent's Roche
	// limits out; a massive child of a body also far enough that its own pull peak beats CuspMargin times its parent's pull there;
	// siblings sit SiblingSpacing of a reach apart. Every other number is a GravityField constant.
	public const float RocheMargin = 1.5f;

	private const uint TrojanStream = 0x9E3779B9u;

	// A swarm's rocks: alternately round L4 and L5 of the rail at `distance` and `phase`, each within half an arc of its point
	// along the orbit and a half-width of the rail across it, thickest at the point.
	public static Asteroid[] TrojanRocks(ZoneGenerationSettings settings, ref Random random, float distance, float phase)
	{
		var rocks = new Asteroid[2 * Math.Max(1, (int) settings.TrojanCount.Evaluate(distance))];
		for (var i = 0; i < rocks.Length; i++)
			rocks[i] = new Asteroid
			{
				Distance = distance * (1 + random.NextFloat() * (random.NextFloat() - .5f) * 2 * settings.TrojanHalfWidth),
				Phase = frac(phase + (i % 2 == 0 ? 1f : -1f) / 6f + random.NextFloat() * (random.NextFloat() - .5f) * settings.TrojanArc),
				Size = random.NextFloat(),
				RotationSpeed = settings.AsteroidRotationSpeed.Evaluate(random.NextFloat())
			};
		return rocks;
	}

	private const uint LaneStream = 0x85EBCA6Bu;

	// Whether a placed body can carry a lane of half-width `lane`: its slot holds a band at least that wide on both sides
	// (ruling lanes-two-sided-visual-margin), and it is not its parent's outermost child (ruling lane-not-outermost). Place
	// stretches the chain to the window, so an outermost child's outer side is the window, not a sibling's spacing; a lane's outer
	// band there would reach past every sibling's extent and raise its parent's support, and lanes move nothing else in the zone.
	// An only child is its parent's outermost.
	public static bool LaneHost(GeneratorPlanet host, float lane) =>
		host.Parent.Children.Any(c => c.Distance > host.Distance)
		&& host.SlotInner <= host.Distance - 2 * lane && host.SlotOuter >= host.Distance + 2 * lane;

	// A laned belt's rocks: the count an annulus of the host's mass at `distance` would draw, over the bands [inner, distance - lane]
	// and [distance + lane, outer], each rock in a band by its area and drawn across it as the annulus draws across its width.
	public static Asteroid[] LaneRocks(ZoneGenerationSettings settings, ref Random random, float mass, float distance, float lane, float inner, float outer)
	{
		float Sq(float x) => x * x;
		var innerArea = Sq(distance - lane) - Sq(inner);
		var totalArea = innerArea + Sq(outer) - Sq(distance + lane);
		var share = totalArea > 0f ? innerArea / totalArea : 0.5f;
		var rocks = new Asteroid[Math.Max(1, (int) settings.AsteroidCount.Evaluate(mass * distance))];
		for (var i = 0; i < rocks.Length; i++)
		{
			var innerBand = random.NextFloat() < share;
			var a = innerBand ? inner : distance + lane;
			var b = innerBand ? distance - lane : outer;
			rocks[i] = new Asteroid
			{
				Distance = (a + b) / 2 + random.NextFloat() * (random.NextFloat() - .5f) * (b - a),
				Phase = random.NextFloat(),
				Size = random.NextFloat(),
				RotationSpeed = settings.AsteroidRotationSpeed.Evaluate(random.NextFloat())
			};
		}
		return rocks;
	}
	public const float CuspMargin = 1.5f;
	public const float SiblingSpacing = .5f;

	/// <summary>
	/// The one placement pass: gives every generated node its distance and every belt its half width, top-down. A body's children
	/// are laid inside-out at the nearest the rules allow, the lightest family is folded into the parent (its mass kept) while the
	/// outermost overflows the window, and the rest are stretched geometrically so the outermost sits at the window's edge. A
	/// non-root's window ends before its own fade (Gamma x Reach x its distance); a root's, in a zone of several, ends under
	/// rootReach / Beta so its support never meets another root's (root-window-floor), and is 0.75 x the area radius at most.
	/// A rosette's ring is one orbit, and a member may itself be bodyless, which counts as one body of its family's mass; once its members have settled (their own children folded in), it folds into its node,
	/// which becomes a body, if it cannot keep its heaviest member outside its Roche margin. Ported from docs/research/gravity-well-law/replace.py.
	/// </summary>
	public static void Place(GeneratorPlanet root, PlanetSettings planetSettings, float radius, float rootReach)
	{
		var q = 1 / (1 - SiblingSpacing * GravityField.Reach);
		float Roche(float mass) => WellTree.Curves(planetSettings, mass).Softening;
		float Strength(float mass) => WellTree.Curves(planetSettings, mass).Strength;
		float WellMass(GeneratorPlanet p) => p.Empty || p.Belt ? 0f : p.Mass;
		float Family(GeneratorPlanet p) => (p.Empty ? 0f : p.Mass) + p.Children.Sum(c => Family(c));
		// A bodyless node pulls from afar as one body of its family's mass, which it becomes if its ring cannot stand (binaries-orbited-from-afar)
		float OneBody(GeneratorPlanet p) => p.Empty ? Family(p) : WellMass(p);
		// A folded family joins its target: a body takes its mass, a bodyless node (whose own Mass is no mass) takes it as a child,
		// which its own Settle then places.
		void Fold(GeneratorPlanet node, GeneratorPlanet into)
		{
			node.Parent.Children.Remove(node);
			if (into.Empty) { node.Parent = into; into.Children.Add(node); }
			else into.Mass += Family(node);
		}

		void PlaceChildren(List<GeneratorPlanet> children, Func<float> lower, float upper, GeneratorPlanet into)
		{
			upper *= 1 - 1e-6f;
			float AtLeast(GeneratorPlanet child, float edge)
			{
				var m = OneBody(child);
				var mInto = OneBody(into);
				return m <= 0 || mInto <= 0 ? edge : Math.Max(edge, 2 * CuspMargin * Roche(m) * Strength(mInto) / Strength(m));
			}

			var lo = 0f;
			var positions = new List<float>();
			while (children.Count > 0)
			{
				lo = lower();
				positions.Clear();
				for (var k = 0; k < children.Count; k++)
					positions.Add(AtLeast(children[k], k == 0 ? lo : Math.Max(lo, positions[k - 1] * q)));
				if (positions[positions.Count - 1] <= upper) break;
				var lightest = children.OrderBy(c => Family(c)).First();
				Fold(lightest, into);
				children.Remove(lightest);
			}
			if (children.Count == 0) return;

			var g = children.Count > 1 ? pow(upper / positions[positions.Count - 1], 1f / (children.Count - 1)) : 1f;
			for (var k = 0; k < children.Count; k++)
				children[k].Distance = positions[k] * pow(g, k);
			// Every child's slot: from the lower bound and the previous sibling's spacing out to the next sibling's spacing and the
			// window. Place is the only writer of a slot; a belt fills its own, and the lane pass reads a body's. A belt is an
			// interval inside its slot, the authored width the widest it may be.
			var outer = 0f;
			for (var k = 0; k < children.Count; k++)
			{
				var c = children[k];
				c.SlotInner = Math.Max(lo, outer * q);
				c.SlotOuter = k + 1 < children.Count ? Math.Min(upper, children[k + 1].Distance / q) : upper;
				if (!c.Belt) { outer = c.Distance; continue; }
				var inner = c.SlotInner;
				var outerLimit = c.SlotOuter;
				c.Distance = (inner + outerLimit) / 2;
				var half = Math.Max(0f, Math.Min(c.Settings.AsteroidBeltWidth.Evaluate(c.Distance), outerLimit - inner) / 2);
				c.BeltHalfWidth = half;
				outer = c.Distance + half;
			}
		}

		var chordCap = new Dictionary<GeneratorPlanet, float>(); // a ring member's children stay within .2 of the nearest partner's chord
		void Settle(GeneratorPlanet node)
		{
			var isRoot = node.Parent == null;
			var reach = isRoot ? rootReach : GravityField.Reach * node.Distance;
			var share = isRoot ? 1 / GravityField.Beta : GravityField.Gamma;
			var cap = isRoot ? .75f * radius : float.PositiveInfinity;
			var upper = Math.Min(cap, share * reach / Math.Max(GravityField.Beta, 1 + GravityField.Reach));
			if (chordCap.TryGetValue(node, out var chord)) upper = Math.Min(upper, chord);
			if (WellMass(node) > 0)
			{
				PlaceChildren(node.Children.ToList(), () => RocheMargin * Roche(WellMass(node)), upper, node);
				foreach (var child in node.Children.ToList()) Settle(child);
				return;
			}

			var ring = node.Children.Where(c => c.Ring && OneBody(c) > 0).ToList();
			if (ring.Count == 0) { foreach (var child in node.Children.ToList()) Settle(child); return; }
			var heavy = ring.OrderByDescending(OneBody).First();
			var ringDistance = Math.Min(.5f * cap, share * reach / (GravityField.Beta * GravityField.Beta * (1 + GravityField.RingReach)));
			PlaceChildren(node.Children.Where(c => !ring.Contains(c)).ToList(),
				() => (1 + GravityField.RingReach) * ringDistance * GravityField.Beta, upper, heavy);
			foreach (var member in ring)
			{
				member.Distance = ringDistance;
				chordCap[member] = .2f * 2 * ringDistance * sin(PI / ring.Count);
				Settle(member);
			}
			// A member's mass is final only once it has settled (its own overflowing children fold into it).
			if (ringDistance < RocheMargin * Roche(ring.Max(OneBody)))
			{
				// The ring cannot keep its heaviest member outside its Roche margin inside its node's reach: the node is one body.
				node.Empty = false;
				node.Mass = 0;
				foreach (var child in node.Children.ToList()) Fold(child, node);
				return;
			}
			foreach (var child in node.Children.Where(c => !ring.Contains(c)).ToList()) Settle(child);
		}

		Settle(root);
	}
}

// All orbiting bodies are referred to here as "Planets"
// This goes back to the original etymology for the word planet, which is traveler,
// Because they were objects we observed to move in the sky instead of remaining fixed like the stars
public class GeneratorPlanet
{
	public ZoneGenerationSettings Settings;
	public float Distance;
	public float Phase;
	public float Mass;
	// A belt's half width, written by ZoneGenerator.Place: the belt fills the slot between its siblings' spacing, the parent's
	// Roche margin and the parent's window, up to the authored width (ruling belt-fills-its-slot).
	public float BeltHalfWidth;
	public bool Empty = false;
	public bool Belt = false;
	// The interval Place gives a child between its previous sibling's spacing and the next sibling's spacing or the window; zero
	// on a ring member, which has no slot.
	public float SlotInner, SlotOuter;
	// A childless light body, not a binary or root rosette member, that could have become a belt (set by GenerateEntities).
	public bool BeltCandidate;
	// A member of a rosette's ring, which Place puts on one orbit round its bodyless parent.
	public bool Ring = false;
	public List<GeneratorPlanet> Children = new List<GeneratorPlanet>(); // Planets orbiting this one are referred to as children
	public GeneratorPlanet Parent;
	public float2 FixedPosition;

	// Recursively gather all planets in the hierarchy
	public IEnumerable<GeneratorPlanet> AllPlanets()
	{
		return new[]{this}.Concat(Children.SelectMany(c=>c.AllPlanets()));
	}

	// Create children that fill a single orbit, equally spaced; Place sets the orbit's radius
	// https://en.wikipedia.org/wiki/Klemperer_rosette
	public void ExpandRosette(ref Random random, int vertices)
	{
		// Rosette children replace the parent, parent orbital node is left empty
		Empty = true;

		// Masses in a rosette alternate, so every sequential pair has the same shared mass
		var sharedMass = Mass / vertices * 2;

		// Proportion of the masses of sequential pairs is random, but only for even vertex counts
		var proportion = vertices % 2 == 0 ? random.NextFloat(.5f,.95f) : .5f;

		for (int i = 0; i < vertices; i++)
		{
			Children.Add(new GeneratorPlanet
			{
				Settings = Settings,
				Parent = this,
				Mass = sharedMass * (i % 2 == 0 ? proportion : 1 - proportion), // Masses alternate
				Phase = (float) i / vertices,
				Ring = true
			});
		}
	}

	// Create children that mimic the distribution of planetary masses in the solar system, inside-out in list order;
	// Place gives them their distances
	public void ExpandSolar(ref Random random, int count, float massMulMin, float massMulMax, float jupiterJump, float massFraction)
	{
		if (count == 0)
			return;

		var masses = new float[count];

		// Accumulate total mass
		// Initialize first mass, actual number doesn't matter since total mass will be divided proportionally
		float massTotal = masses[0] = 1;

		// Masses multiply from one planet to the next
		// Mass typically increases exponentially as you go further out
		// jupiterJump is an additional mass multiplier applied after half of the planets
		for (var i = 1; i < count; i++)
			massTotal += masses[i] = masses[i - 1] * random.NextFloat(massMulMin, massMulMax) * (count/2==i ? jupiterJump : 1);

		// Add some randomness to child masses
		for (var i = 0; i < masses.Length; i++)
			masses[i] *= random.NextFloat(.1f, 1f);

		// Normalize the masses of the children
		for (var i = 0; i < count; i++)
			masses[i] = masses[i] / massTotal * Mass * massFraction;

		for (var i = 0; i < count; i++)
		{
			// Only instantiate children above the mass floor
			if (masses[i] > Settings.MassFloor)
				Children.Add(new GeneratorPlanet
				{
					Settings = Settings,
					Parent = this,
					Mass = masses[i],
					Phase = random.NextFloat()
				});
		}
	}
}
