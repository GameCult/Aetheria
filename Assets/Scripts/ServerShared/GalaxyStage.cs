using System;
using GameCult.Caching;
using MessagePack;
using static CultMath.math;
using Random = CultMath.Random;

// The galaxy half of a scenario's vocabulary (docs/scenarios-cut.md, R.4): the two kinds of galaxy the game generates,
// at the scenario's seed. The menu hands it the generation inputs; RunStart.Generate sets the seed and hands it to
// Scenario.Generate. The background's noise position derives from the same seed, so a fixed seed fixes the whole
// galaxy, and a clock seed makes every launch a new one.
public sealed class GalaxyStage
{
    private readonly SectorGenerationSettings _sector;
    private readonly SectorBackgroundSettings _sectorBackground;
    private readonly SectorBackgroundSettings _castBackground;
    private readonly CultCache _cache;
    private readonly Action<string> _log;
    private readonly Action<string> _progress;
    private readonly Func<uint> _clock;

    public GalaxyStage(
        SectorGenerationSettings sector,
        SectorBackgroundSettings sectorBackground,
        SectorBackgroundSettings castBackground,
        CultCache cache,
        Action<string> log,
        Action<string> progress = null,
        Func<uint> clock = null)
    {
        _sector = sector;
        _sectorBackground = sectorBackground;
        _castBackground = castBackground;
        _cache = cache;
        _log = log;
        _progress = progress;
        _clock = clock ?? (() => (uint) (DateTime.Now.Ticks % uint.MaxValue));
    }

    // The run's one minter: the scenario's seed, or the clock's when the scenario's is zero, never zero. Galaxy carries
    // what it mints and SavedGame keeps it, so Continue rolls the same drops.
    public uint Seed { get; private set; }

    internal void SeedFrom(Scenario scenario)
    {
        if (scenario.Seed != 0)
        {
            Seed = scenario.Seed;
            return;
        }
        var clock = _clock();
        Seed = clock != 0 ? clock : 1;
    }

    // A main galaxy: the sector settings, factions drawn from the catalog, an exit to reach.
    public Galaxy Main()
    {
        var background = Copy(_sectorBackground);
        var random = new Random(Seed);
        background.NoisePosition = random.NextFloat() * 1000;
        return new Galaxy(_sector, background, _cache, _log, _progress, Seed);
    }

    // A galaxy of the given fixed cast, centred in dense cloud.
    public Galaxy Cast(GalaxyCast cast)
    {
        var background = Copy(_castBackground);
        var random = new Random(Seed);
        const int maxAttempts = 10_000;
        var attempts = 0;
        float centerDensity;
        do
        {
            background.NoisePosition = random.NextFloat() * 1000;
            attempts++;
            _progress?.Invoke($"Finding Galaxy Position: iteration {attempts}");
            centerDensity = background.CloudDensity(float2(.5f));
            if (background.CloudAmplitude <= 0f || float.IsNaN(centerDensity) || float.IsInfinity(centerDensity) ||
                (centerDensity < .5f && attempts >= maxAttempts))
                throw new InvalidOperationException(
                    $"GalaxyStage.Cast({cast?.ProtagonistFaction ?? "null"}, ZoneCount={cast?.ZoneCount}): unable to find center cloud density >= 0.5 " +
                    $"(CloudAmplitude={background.CloudAmplitude}, centerDensity={centerDensity}, attempts={attempts}).");
        } while (centerDensity < .5f);
        return new Galaxy(cast, background, _cache, _log, _progress, Seed);
    }

    private static SectorBackgroundSettings Copy(SectorBackgroundSettings settings) =>
        MessagePackSerializer.Deserialize<SectorBackgroundSettings>(MessagePackSerializer.Serialize(settings));
}
