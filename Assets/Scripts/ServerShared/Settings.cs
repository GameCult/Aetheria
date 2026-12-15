/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections;
using System.Collections.Generic;
using MessagePack;
using Newtonsoft.Json;
using CultMath;
using static CultMath.math;

[Serializable, MessagePackObject(keyAsPropertyName:true), JsonObject]
public class PlanetSettings
{
    public ExponentialCurve LightRadius;
    public ExponentialCurve BodyRadius;

    // The closest a child may orbit its parent, in u, by the parent's mass, and the Plummer softening of the parent's
    // well (the steepest slope, 0.5 c / eps, sits at the Roche limit). Authored like BodyRadius, never per body.
    public ExponentialCurve RocheLimit = new ExponentialCurve();

    // A body's well strength by its mass (GravityField): c in u^2/s^2. The pull is c d / (d^2 + eps^2) inside a family and
    // c(family mass) beyond it (WellTree); eps is the Roche limit.
    public ExponentialCurve WellStrength = new ExponentialCurve();

    // The one global exaggeration of gravity height: height = potential / K, in u/s^2 per unit of height.
    public float HeightExaggeration = 1f;
    public ExponentialLerp AsteroidSize;
    public ExponentialLerp AsteroidHitpoints;
    public ExponentialLerp AsteroidRespawnTime;
    // Units of ore a whole rock of normalized size s gives (FireControl.Extract), however many hits break it.
    public ExponentialLerp AsteroidYield;
    // How far a rock's mix of its belt's ores strays from the kind's ratio: each ore's weight is scaled by
    // exp(variance x g), g in [-1, 1) a stable hash of (rock, ore). Zero reads the kind's ratio.
    public float ChunkCompositionVariance;
    public float SecureAreaRadiusMultiplier = .45f;


    // The global flow stardust and nebula follow and the sim knows (FlowField). Zero flow by default.
    public FlowSettings Flow = new FlowSettings();
}

[Serializable, MessagePackObject(keyAsPropertyName:true), JsonObject]
public class GalaxyShapeSettings
{
    public int Arms = 4;
    public float Twist = 10;
    public float TwistExponent = 2;
}

[Serializable, MessagePackObject(keyAsPropertyName:true), JsonObject]
public class SectorBackgroundSettings
{
    public float NoiseAmplitude;
    public float NoiseOffset;
    public float NoiseGain;
    public float NoiseLacunarity;
    public float NoiseFrequency;
    public float NoisePosition;
    public float CloudExponent;
    public float CloudAmplitude;
    
    public float fBm(float2 p, int octaves)
    {
        float freq = NoiseFrequency, amp = .5f;
        float sum = 0;	
        for(int i = 0; i < octaves; i++) 
        {
            if(i<4)
                sum += (1-abs(snoise(p * freq))) * amp;
            else sum += abs(snoise(p * freq)) * amp;
            freq *= NoiseLacunarity;
            amp *= NoiseGain;
        }
        return (sum + NoiseOffset)*NoiseAmplitude;
    }

    public float CloudDensity(float2 uv)
    {
        float noise = fBm(uv + NoisePosition, 10);
        return pow(noise, CloudExponent) * CloudAmplitude;
    }
}

[Serializable, MessagePackObject(keyAsPropertyName:true), JsonObject]
public class SectorGenerationSettings
{
    public float LinkDensity = .5f;
    public int ZoneCount = 128;
    // Zones per resource province (Provinces.Partition): calibration, not a gate.
    public int ProvinceZones = Provinces.DefaultZonesPerProvince;
    public int MegaCount;
    public int BossCount;
}

// The fixed cast of a galaxy a scenario generates through GalaxyStage.Cast: who plays which part, how big the galaxy is,
// and how far the factions' authored influence reaches (Galaxy.InfluenceOf). Held by the scenario that casts it; no
// asset or store holds one.
public class GalaxyCast
{
    public string ProtagonistFaction;
    public string AntagonistFaction;
    public string BufferFaction;
    public string[] NeutralFactions;
    public string QuestFaction;
    public float LinkDensity = .5f;
    public int ZoneCount = 32;
    // Zones per resource province (Provinces.Partition): calibration, not a gate.
    public int ProvinceZones = Provinces.DefaultZonesPerProvince;
    // Multiplies every faction's authored InfluenceDistance in this galaxy (rounding up); 1 leaves them as authored.
    public float InfluenceScale = 1;
}

[Serializable, MessagePackObject(keyAsPropertyName:true), JsonObject]
public class ZoneGenerationSettings
{
    
    public float MassFloor = 1;
    public float SunMass = 10000;
    public float GasGiantMass = 2000;
    public float PlanetMass = 100f;

    public int SatellitePasses = 4;
    public float SatelliteCreationMassFloor = 100;
    public float SatelliteCreationProbability = .25f;
    public float BinaryCreationProbability = .25f;
    public float RosetteProbability = .25f;

    public ExponentialLerp ZoneRadius;
    public ExponentialLerp ZoneMass;
    public ExponentialLerp SubZoneCount;
    public float ZoneBoundaryRadius;
    
    public float BeltProbability = .05f;
    public float BeltMassCeiling = 500f;

    public ExponentialCurve AsteroidBeltWidth;
    public ExponentialCurve AsteroidCount;
    public ExponentialLerp AsteroidRotationSpeed;

    // Trojan swarms (ruling trojans-ride-host-period-with-stations): the chance a planet or gas giant with a body for a parent
    // carries one, each swarm's length along the orbit (turns) and radial half-width (a fraction of the host's distance), and
    // the rocks round each of L4 and L5 by host distance. 0 here: a settings object built in code draws none.
    public float TrojanProbability = 0f;
    public float TrojanArc = .07f;
    public float TrojanHalfWidth = .06f;
    public ExponentialCurve TrojanCount = new ExponentialCurve { Exponent = 1f, Multiplier = .04f, Constant = 8f };

    // Laned belts (rulings lanes-two-sided-visual-margin, lane-narrow): the chance a belt candidate that kept its body and has
    // room on both sides carries a laned belt, and the lane's half-width in the host's body radii (1.5 by ruling). LaneProbability
    // is 0 here: a settings object built in code draws no lane.
    public float LaneProbability = 0f;
    public float LaneBodyRadii = 1.5f;

    public float ResourceDensityMinimum = .1f;
    public float ResourceDensityMaximum = 1.5f;

    public float SunColorSaturation = .75f;
    public float SunSecondaryColorDistance = .25f;
    public float SunLightSaturation = .5f;
    public float SunFogTintSaturation = .5f;
    // The green band no sun colour may take, as fractions of the hue circle (75 to 165 degrees: chartreuse through spring green).
    public float SunHueExcludedStart = 75f / 360f;
    public float SunHueExcludedEnd = 165f / 360f;
    
    public ExponentialLerp GasGiantBandCount;
    public float GasGiantBandColorSeparation = .25f;
    public float GasGiantBandAltColorChance = .25f;
    public ExponentialLerp GasGiantBandSaturation;
    public ExponentialLerp GasGiantBandBrightness;

    public string[] NameData;

    // Non-hostile ships for hand-testing combat/targeting: belong to a galaxy faction that is
    // neither the zone owner nor the zone's nearest faction, so derived hostility rules leave
    // them non-hostile to the player. Zero eligible factions means none are spawned.
    public int NeutralWandererCount = 2;
}

[Serializable, MessagePackObject(keyAsPropertyName: true), JsonObject]
public class GameplaySettings
{
    public EntitySettings DefaultEntitySettings;
    public RarityTier[] Tiers;
    public ExponentialLerp QualityPriceModifier;
    // What a station pays for goods, as a fraction of their price, scaled further by the item's condition.
    public float SellFraction = .5f;
    // What a station charges to restore worn gear, as a fraction of the price of the wear.
    public float RepairFraction = .25f;
    // Start rule (a sim-tuned knob, economy-numbers-are-sim-tuned-knobs): the derived price of the cheapest ballistic design above the
    // starter Light Machine Gun (a Slug Rifle, 3138), rounded up to a thousand. It buys one upgrade, not the ladder
    // (top-gear-within-one-region-run).
    public int StartingCredits = 4000;
    // A tuning tolerance, not a price: `economy balance` flags a chain link whose implied wage falls outside [median / k, median x k].
    public float EconomyWageSpread = 2;
    // Tuning targets like it, not gates: the band `economy balance --loop` checks the width of an offered Weapon or Gear ladder against
    // (dearest over cheapest offered design in a category; ruling ladder-band-weapons-and-gear, 10-30x), and the band of sorties at the
    // median net it takes to afford the dearest design of such a category (rulings top-tier-per-item and top-gear-within-one-region-run,
    // about 10-20 sorties). 0 means unset: the widths and sorties are reported and nothing is a fault.
    public float EconomyLadderMin = 10, EconomyLadderMax = 30;
    public float EconomySortiesMin = 10, EconomySortiesMax = 20;
    public float DurabilityQualityExponent = 2;
    public float DurabilityQualityMin = 2;
    public float DurabilityQualityMax = .25f;
    public float ThermalQualityExponent = 2;
    public float ThermalQualityMin = 2;
    public float ThermalQualityMax = .25f;
    public float DefaultShutdownPerformance = .25f;
    // Global flight tuning over every thruster's authored push (not its turning) and every hull's authored Drag. Push is a tenth, the
    // ratio gravity fell by in the honest-wells cut (aetheria-gravity:field-strength-ruled, 5 to 0.5 u/s^2): most ships
    // cannot climb straight out of a well and use orbits instead; an overspecced hull still can.
    public float ThrustScale = .1f;
    public float DragScale = 1f;
    // Free-floating bodies (floating items, mines): drag on a launch velocity, drag on the force-driven drift, and
    // how strongly the zone force accelerates it.
    public float FloatingBodyDrag = .05f;
    public float FloatingBodyLaunchDrag = .2f;
    public float FloatingBodyGravity = 1f;
    // Loot: the chance each equipped item (the hull excepted) drops when its carrier dies, the launch speed of a
    // dropped item, and how many seconds a floating item lasts.
    public float LootDropProbability = .25f;
    public float LootDropVelocity = 25f;
    public float FloatingItemLifetime = 30f;
    public float SevereHeatstrokeRiskThreshold = .25f;
    public float WormholeDepth = 1000;
    public float WormholeExitVelocity = 20;
    public float WormholeExitRadius = 50;
    // Wormholes sit at the zone's radius times this (Zone.Wormholes, the one owner of where they are).
    public float WormholeDistanceRatio = .75f;
    public float WormholeAnimationDuration = 4;
    public float WormholeExitCurveStart = .8f;
    public float ThermalWearExponent = .0005f;
    public float DeltaTempWearExponent = .0005f;
    public float QualityWearExponent = 2;
    public int WeaponGroupCount = 6;
    public float WarpDistance = 25;
    public float DockingDistance = 25;
    // Units per second one pilot gives to a ship within DockingDistance; a commodity unit or one crafted item.
    public float TransferRate = 2;
    public float ProductionPersonalityLerp = .05f;
    public float MessageDuration = 4f;
    public float TargetPersistenceDuration = 3;
    public ExponentialLerp StartingGearQuality;
    public float HeatRadiationExponent = 1;
    public float HeatRadiationMultiplier = 1;
    public float HeatConductionMultiplier = 1;
    public ExponentialCurve TemperatureEmissionCurve;
    public float HeatstrokeTemperature = 330;
    public float HeatstrokeMultiplier = .00001f;
    public float HeatstrokeExponent = 2;
    public float HeatstrokeRecoverySpeed = .2f;
    public float HeatstrokeControlLimit = .75f;
    public float HypothermiaTemperature = 273;
    public float HypothermiaMultiplier = .00001f;
    public float HypothermiaExponent = 2;
    public float HypothermiaRecoverySpeed = .2f;
    public float HypothermiaControlLimit = .75f;
    public float LockIndicatorNoiseAmplitude = 50f;
    public ExponentialLerp LockIndicatorFrequency;
    public ExponentialLerp LockSpinSpeed;
    public float TorqueMultiplier;
    // Reference mass (kg) above which hull rotational authority scales down as (TorqueMassReference / Mass)^0.75,
    // approximating moment-of-inertia growth so heavy haulers/cruisers turn heavier than light fighters. 0 disables.
    public float TorqueMassReference = 4500f;
    public float VisibilityDecay;
    // Seconds a reveal's bearing keeps a ship Detected after its last act with no track (Entity.ContactOf).
    public float BearingMemory = 6;
    public float TargetInfoDecay;
    public float TargetDetectionInfoThreshold;
    // Also the Identified threshold: the track level at which a ship's hull class, and with it its layout, is known.
    public float TargetGearInfoThreshold;
    public float ConvergenceMinimumDistance;
    public float FiringArc = 120;
    // Cut 2 (docs/fire-control-cut.md, Q4): what an entity with no working targeting system fires with --
    // the ceiling FireControl.Accuracy falls back to (Resolution 1, Precision 0 alongside it). Authored low
    // on purpose ("really, really bad," operator 2026-09-19): .05 against the two catalog designs' own
    // Accuracy ranges (the authoring spec this cut produces proposes .45-.6 for the 1-cell design and
    // .65-.85 for the 2-cell one) leaves unaided fire capable of hitting something close, slow and
    // unaware, and little else. One authored setting, easy to find and turn -- the operator rules the real
    // figure in play.
    public float UnaidedAccuracy = .05f;
    // Cut 5 (docs/fire-control-cut.md, 5.1, Soul finding 3): the unaided fallback for Tracking, alongside
    // UnaidedAccuracy above -- an entity with no working targeting system used to fall back to Tracking 0,
    // which Commit turned into a hard wall (any nonzero deviation was an automatic miss). Ten world units of
    // fire-time-projection deviation forgiveness is the first guess and the operator's knob, the same shape
    // as UnaidedAccuracy: authored deliberately bad, not authored broken.
    public float UnaidedTracking = 10f;
    // Cut 6d (docs/fire-control-cut.md): the unaided fallback for Precision, alongside UnaidedAccuracy and
    // UnaidedTracking above -- FireControl.Precision falls back to this the same way it already falls back to
    // UnaidedAccuracy/UnaidedTracking. Precision is now a grouping tightness (FireControl.Sigma = 1/Precision,
    // in hull-schematic cell units), not the old coin-flip probability, so the unaided floor has to be
    // authored on that scale. .3 -> sigma 3.33 cells: against the live catalog's own hulls (Longinus 6x17,
    // Zenith 12x12, Turret 8x8) that puts pOnHull at the hull's own centre of mass around .5-.84 -- broadly
    // sprayed across the whole silhouette (sigma is a large fraction of the hull's own width) while still
    // landing on the ship more often than not. A tighter floor (e.g. .1, sigma 10) was tried first and
    // rejected: it drove pOnHull for the same hulls down to .08-.18, reading as "can't hit the broad side of a
    // barn" rather than "sprays the silhouette." First guess, the same deliberately-bad shape as its two
    // siblings; the operator rules the real figure in play.
    public float UnaidedPrecision = .3f;
    public float AgentRangeExponent = .25f;
    public float AgentForwardLerp = .5f;
    public float AgentMaxForwardDistance = 50;

    // Cut 3 (docs/fire-control-cut.md): first guesses: the headless fixture is the tuning harness, the
    // operator smoke is the arbiter (§ Risks).
    //
    // How long before impact a shot's outcome commits (R4). Deviation counts up to this horizon; after it
    // the result is frozen and the rest of the flight is pure choreography.
    public float CommitHorizon = .5f;

    // The window of fire control's solution: how far ahead a target's reach counts (Reach, Evasion) and the time
    // constant of the manoeuvre track that observes it. A fire-control constant, not a weapon or missile stat. First
    // guess; the operator rules the real figure in play.
    public float SolutionWindow = .75f;

    // World units per hull-schematic cell, used only by FireControl.HitProbability's angular-size term
    // (pSpread) to turn a hull's cell footprint into a real-world silhouette size at range.
    public float SchematicCellSize = 2f;

    // Restitution of a hull striking a hull (Contacts.Step): the speed at which a pair separates along the contact
    // normal is this times the speed at which it closed. 0 is perfectly inelastic, 1 perfectly elastic.
    public float ContactRestitution = .5f;

    // Heights above the field of the ship plane, the orbital layer (stations, turrets: every OrbitalEntity) and the floater
    // layer (loot, mines): orbitals above ships and floaters below them, so no ship ever touches either (ruling
    // aetheria-gravity:orbitals-above-floaters-below).
    public float ShipLayerHeight = 3f;
    public float OrbitalLayerHeight = 15f;
    public float FloaterLayerHeight = 0f;

    // The floor an AI's own predicted hit probability (FireControl.HitProbability) must clear before it counts
    // a firing solution worth taking (Combat.cs, TurretController.cs). Player fire is gated on arc alone
    // (Weapon.ArcAllowsFire, Q2) -- this threshold is an AI fire-discipline heuristic, not part of the roll.
    public float AgentMinHitProbability = .2f;

    // Cut 4 (docs/fire-control-cut.md): how often a continuous weapon (ConstantWeapon) rolls a discrete
    // outcome for Damage * this interval, through the same FireControl.Fire/Step pair a discrete shot uses --
    // a beam is a sequence of rolls, not a continuous truth. First guess; the headless fixture is the tuning
    // harness, the operator smoke is the arbiter, same as Cut 3's other first guesses.
    public float BeamResolveInterval = .25f;
}

[Serializable, MessagePackObject(keyAsPropertyName: true), JsonObject]
public class RarityTier
{
    public string Name;
    public float Quality;
    public float3 Color;
}