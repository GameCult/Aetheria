/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

public struct DioramaPlanetSurfaceParams
{
    public Color Tint;
    public float SeaLevel;
    public float OceanPresence;
    public float DisplacementStrength;
    public Color OceanShallowColor;
    public Color OceanDeepColor;
    public Color RimColor;
    public float RimIntensity;

    public static DioramaPlanetSurfaceParams Default => new DioramaPlanetSurfaceParams
    {
        Tint = Color.white,
        SeaLevel = 0.42f,
        OceanPresence = 1.0f,
        DisplacementStrength = 0.12f,
        OceanShallowColor = new Color(0.14f, 0.56f, 0.62f, 1f),
        OceanDeepColor = new Color(0.04f, 0.16f, 0.32f, 1f),
        RimColor = new Color(0.45f, 0.72f, 1.0f, 1f),
        RimIntensity = 0.42f,
    };
}

// Deterministic per-planet GPU cubemap baker for rocky PlanetData bodies (cut-t13b).
// Bakes _AlbedoCube (RGB albedo + A smoothness) and _DisplacementCube (R height + G metallic + B biome + A AO)
// once on LoadPlanet from BodyData.SiteOr(key) and hands lifetime ownership to PlanetObject.
public sealed class DioramaPlanetBaker : IDisposable
{
    private const string BakeShaderName = "Aetheria/DioramaPlanetBake";
    private const int PlanetFaceSize = 512;
    private const int PlanetoidFaceSize = 256;

    private static readonly int FaceIndexId = Shader.PropertyToID("_FaceIndex");
    private static readonly int SeedOffsetId = Shader.PropertyToID("_SeedOffset");
    private static readonly int MacroParamsId = Shader.PropertyToID("_MacroParams");
    private static readonly int CraterParamsId = Shader.PropertyToID("_CraterParams");
    private static readonly int MaterialParamsId = Shader.PropertyToID("_MaterialParams");
    private static readonly int DeepColorId = Shader.PropertyToID("_DeepColor");
    private static readonly int LowlandColorId = Shader.PropertyToID("_LowlandColor");
    private static readonly int HighlandColorId = Shader.PropertyToID("_HighlandColor");
    private static readonly int PeakColorId = Shader.PropertyToID("_PeakColor");
    private static readonly int AccentColorId = Shader.PropertyToID("_AccentColor");
    private static readonly int TerrainBrushId = Shader.PropertyToID("_TerrainBrush");
    private static readonly int CraterBrushId = Shader.PropertyToID("_CraterBrush");
    private static readonly int RockNormalBrushId = Shader.PropertyToID("_RockNormalBrush");

    private Material _bakeMaterial;
    private Shader _cachedShader;

    private struct DeterministicRng
    {
        private uint _state;

        public DeterministicRng(uint seed)
        {
            _state = seed == 0u ? 0x9E3779B9u : seed;
        }

        public uint NextUInt()
        {
            uint z = (_state += 0x9E3779B9u);
            z = (z ^ (z >> 16)) * 0x85EBCA6Bu;
            z = (z ^ (z >> 13)) * 0xC2B2AE35u;
            return z ^ (z >> 16);
        }

        public float NextFloat() => (NextUInt() & 0x00FFFFFFu) / 16777216.0f;

        public float Range(float min, float max) => min + (max - min) * NextFloat();

        public int RangeInt(int minInclusive, int maxExclusive)
        {
            int span = maxExclusive - minInclusive;
            if (span <= 1) return minInclusive;
            return minInclusive + (int)(NextUInt() % (uint)span);
        }
    }

    public void BakeAndApply(PlanetObject planet, string site, float mass, bool isPlanetoid)
    {
        if (planet == null) return;

        Shader shader = planet.BakeShader != null ? planet.BakeShader : Shader.Find(BakeShaderName);
        if (shader == null || !shader.isSupported)
        {
            Debug.LogWarning($"DioramaPlanetBaker: shader '{BakeShaderName}' unavailable; skipping bake for site '{site}'.");
            return;
        }

        if (_bakeMaterial == null || _cachedShader != shader)
        {
            DestroyMaterial();
            _cachedShader = shader;
            _bakeMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
        }

        uint seed = string.IsNullOrEmpty(site) ? 0x5A17C0DEu : site.StableHash();
        var rng = new DeterministicRng(seed);
        int archetype = PickArchetype(ref rng, isPlanetoid, mass);

        var surfaceParams = ConfigureBakeMaterial(_bakeMaterial, planet, ref rng, archetype, isPlanetoid);
        int faceSize = isPlanetoid ? PlanetoidFaceSize : PlanetFaceSize;

        RenderTexture albedoCube = CreateCubemapRT(faceSize, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB, $"PlanetAlbedo_{seed:x8}");
        RenderTextureFormat dispFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
            ? RenderTextureFormat.ARGBHalf
            : RenderTextureFormat.ARGB32;
        RenderTexture dispCube = CreateCubemapRT(faceSize, dispFormat, RenderTextureReadWrite.Linear, $"PlanetDisp_{seed:x8}");

        RenderCubeFaces(_bakeMaterial, 0, albedoCube);
        RenderCubeFaces(_bakeMaterial, 1, dispCube);

        planet.ApplyMaps(albedoCube, dispCube, surfaceParams);
    }

    private static int PickArchetype(ref DeterministicRng rng, bool isPlanetoid, float mass)
    {
        if (isPlanetoid)
        {
            // Planetoids favor cratered iron, desert canyon, glacial, and volcanic silhouettes.
            float roll = rng.NextFloat();
            if (roll < 0.42f) return 5; // Cratered Iron Planetoid
            if (roll < 0.64f) return 1; // Desert Canyon
            if (roll < 0.84f) return 2; // Glacial / Frozen
            return 3;                   // Volcanic Basalt
        }

        // Larger planets span all 6 diorama archetypes with strong ocean/continent variety.
        int pick = rng.RangeInt(0, 6);
        if (mass > 220f && pick == 5 && rng.NextFloat() < 0.5f)
            pick = rng.RangeInt(0, 5);
        return pick;
    }

    private static DioramaPlanetSurfaceParams ConfigureBakeMaterial(
        Material mat,
        PlanetObject planet,
        ref DeterministicRng rng,
        int archetype,
        bool isPlanetoid)
    {
        Color deep, lowland, highland, peak, accent;
        Color oceanShallow, oceanDeep, rimColor;
        float seaLevel, oceanPresence, dispStrength, rimIntensity;
        float continentFreq, warpAmp, ridgeWeight, canyonStrength;
        float craterFreq, craterStrength, polarCaps, brushMix;
        float metallicBias, smoothnessBias, biomeContrast;

        switch (archetype)
        {
            case 0: // Temperate Archipelago
                deep = JitterColor(new Color(0.14f, 0.24f, 0.16f, 1f), ref rng, 0.05f);
                lowland = JitterColor(new Color(0.22f, 0.46f, 0.24f, 1f), ref rng, 0.06f);
                highland = JitterColor(new Color(0.56f, 0.46f, 0.30f, 1f), ref rng, 0.06f);
                peak = JitterColor(new Color(0.90f, 0.92f, 0.94f, 1f), ref rng, 0.03f);
                accent = JitterColor(new Color(0.76f, 0.66f, 0.44f, 1f), ref rng, 0.05f);
                oceanShallow = JitterColor(new Color(0.12f, 0.62f, 0.66f, 1f), ref rng, 0.05f);
                oceanDeep = JitterColor(new Color(0.03f, 0.16f, 0.34f, 1f), ref rng, 0.04f);
                rimColor = new Color(0.42f, 0.76f, 1.0f, 1f);
                seaLevel = rng.Range(0.40f, 0.50f);
                oceanPresence = 1.0f;
                dispStrength = rng.Range(0.10f, 0.14f);
                rimIntensity = rng.Range(0.42f, 0.62f);
                continentFreq = rng.Range(1.7f, 2.5f);
                warpAmp = rng.Range(0.38f, 0.55f);
                ridgeWeight = rng.Range(0.32f, 0.48f);
                canyonStrength = rng.Range(0.08f, 0.18f);
                craterFreq = rng.Range(3.6f, 5.0f);
                craterStrength = rng.Range(0.06f, 0.16f);
                polarCaps = rng.Range(0.35f, 0.60f);
                brushMix = 0.32f;
                metallicBias = 0.06f;
                smoothnessBias = 0.32f;
                biomeContrast = 1.1f;
                break;

            case 1: // Desert Canyon / Red Mesa
                deep = JitterColor(new Color(0.32f, 0.15f, 0.10f, 1f), ref rng, 0.05f);
                lowland = JitterColor(new Color(0.68f, 0.38f, 0.20f, 1f), ref rng, 0.06f);
                highland = JitterColor(new Color(0.82f, 0.56f, 0.32f, 1f), ref rng, 0.06f);
                peak = JitterColor(new Color(0.92f, 0.80f, 0.62f, 1f), ref rng, 0.04f);
                accent = JitterColor(new Color(0.86f, 0.46f, 0.22f, 1f), ref rng, 0.05f);
                oceanShallow = new Color(0.24f, 0.52f, 0.50f, 1f);
                oceanDeep = new Color(0.09f, 0.24f, 0.28f, 1f);
                rimColor = new Color(0.96f, 0.62f, 0.34f, 1f);
                oceanPresence = (!isPlanetoid && rng.NextFloat() < 0.35f) ? 1.0f : 0.0f;
                seaLevel = oceanPresence > 0.5f ? rng.Range(0.32f, 0.40f) : 0.30f;
                dispStrength = rng.Range(0.11f, 0.15f);
                rimIntensity = rng.Range(0.30f, 0.50f);
                continentFreq = rng.Range(1.8f, 2.7f);
                warpAmp = rng.Range(0.35f, 0.52f);
                ridgeWeight = rng.Range(0.28f, 0.44f);
                canyonStrength = rng.Range(0.28f, 0.46f);
                craterFreq = rng.Range(3.4f, 5.2f);
                craterStrength = rng.Range(0.20f, 0.38f);
                polarCaps = rng.Range(0.05f, 0.22f);
                brushMix = 0.38f;
                metallicBias = 0.12f;
                smoothnessBias = 0.24f;
                biomeContrast = 1.15f;
                break;

            case 2: // Glacial / Frozen World
                deep = JitterColor(new Color(0.22f, 0.32f, 0.42f, 1f), ref rng, 0.04f);
                lowland = JitterColor(new Color(0.56f, 0.72f, 0.82f, 1f), ref rng, 0.05f);
                highland = JitterColor(new Color(0.78f, 0.88f, 0.94f, 1f), ref rng, 0.04f);
                peak = JitterColor(new Color(0.95f, 0.98f, 1.00f, 1f), ref rng, 0.02f);
                accent = JitterColor(new Color(0.42f, 0.68f, 0.88f, 1f), ref rng, 0.05f);
                oceanShallow = new Color(0.26f, 0.66f, 0.82f, 1f);
                oceanDeep = new Color(0.06f, 0.20f, 0.38f, 1f);
                rimColor = new Color(0.62f, 0.88f, 1.0f, 1f);
                oceanPresence = rng.NextFloat() < 0.65f ? 1.0f : 0.0f;
                seaLevel = oceanPresence > 0.5f ? rng.Range(0.36f, 0.46f) : 0.32f;
                dispStrength = rng.Range(0.09f, 0.13f);
                rimIntensity = rng.Range(0.44f, 0.64f);
                continentFreq = rng.Range(1.6f, 2.4f);
                warpAmp = rng.Range(0.32f, 0.48f);
                ridgeWeight = rng.Range(0.36f, 0.52f);
                canyonStrength = rng.Range(0.18f, 0.34f);
                craterFreq = rng.Range(3.8f, 5.6f);
                craterStrength = rng.Range(0.14f, 0.28f);
                polarCaps = rng.Range(0.55f, 0.85f);
                brushMix = 0.28f;
                metallicBias = 0.10f;
                smoothnessBias = 0.58f;
                biomeContrast = 1.05f;
                break;

            case 3: // Volcanic Basalt
                deep = JitterColor(new Color(0.12f, 0.10f, 0.11f, 1f), ref rng, 0.03f);
                lowland = JitterColor(new Color(0.24f, 0.20f, 0.20f, 1f), ref rng, 0.04f);
                highland = JitterColor(new Color(0.42f, 0.26f, 0.20f, 1f), ref rng, 0.05f);
                peak = JitterColor(new Color(0.68f, 0.42f, 0.26f, 1f), ref rng, 0.05f);
                accent = JitterColor(new Color(0.92f, 0.42f, 0.14f, 1f), ref rng, 0.06f);
                oceanShallow = new Color(0.88f, 0.38f, 0.10f, 1f);
                oceanDeep = new Color(0.36f, 0.10f, 0.04f, 1f);
                rimColor = new Color(0.95f, 0.48f, 0.22f, 1f);
                oceanPresence = rng.NextFloat() < 0.45f ? 1.0f : 0.0f;
                seaLevel = oceanPresence > 0.5f ? rng.Range(0.33f, 0.41f) : 0.30f;
                dispStrength = rng.Range(0.11f, 0.16f);
                rimIntensity = rng.Range(0.34f, 0.52f);
                continentFreq = rng.Range(1.9f, 2.8f);
                warpAmp = rng.Range(0.42f, 0.60f);
                ridgeWeight = rng.Range(0.44f, 0.62f);
                canyonStrength = rng.Range(0.26f, 0.44f);
                craterFreq = rng.Range(3.6f, 5.4f);
                craterStrength = rng.Range(0.24f, 0.42f);
                polarCaps = 0.0f;
                brushMix = 0.40f;
                metallicBias = 0.24f;
                smoothnessBias = 0.28f;
                biomeContrast = 1.2f;
                break;

            case 4: // Alien Verdant / Teal-Ochre
                deep = JitterColor(new Color(0.12f, 0.28f, 0.26f, 1f), ref rng, 0.05f);
                lowland = JitterColor(new Color(0.24f, 0.54f, 0.44f, 1f), ref rng, 0.06f);
                highland = JitterColor(new Color(0.46f, 0.36f, 0.56f, 1f), ref rng, 0.06f);
                peak = JitterColor(new Color(0.86f, 0.80f, 0.64f, 1f), ref rng, 0.05f);
                accent = JitterColor(new Color(0.88f, 0.68f, 0.28f, 1f), ref rng, 0.06f);
                oceanShallow = JitterColor(new Color(0.22f, 0.72f, 0.58f, 1f), ref rng, 0.06f);
                oceanDeep = JitterColor(new Color(0.06f, 0.22f, 0.28f, 1f), ref rng, 0.04f);
                rimColor = new Color(0.46f, 0.92f, 0.78f, 1f);
                seaLevel = rng.Range(0.38f, 0.48f);
                oceanPresence = 1.0f;
                dispStrength = rng.Range(0.10f, 0.14f);
                rimIntensity = rng.Range(0.46f, 0.66f);
                continentFreq = rng.Range(1.6f, 2.4f);
                warpAmp = rng.Range(0.44f, 0.62f);
                ridgeWeight = rng.Range(0.34f, 0.50f);
                canyonStrength = rng.Range(0.14f, 0.26f);
                craterFreq = rng.Range(3.5f, 4.8f);
                craterStrength = rng.Range(0.10f, 0.22f);
                polarCaps = rng.Range(0.20f, 0.42f);
                brushMix = 0.34f;
                metallicBias = 0.14f;
                smoothnessBias = 0.36f;
                biomeContrast = 1.15f;
                break;

            default: // 5: Cratered Iron Planetoid
                deep = JitterColor(new Color(0.24f, 0.23f, 0.22f, 1f), ref rng, 0.04f);
                lowland = JitterColor(new Color(0.42f, 0.40f, 0.37f, 1f), ref rng, 0.05f);
                highland = JitterColor(new Color(0.58f, 0.54f, 0.48f, 1f), ref rng, 0.05f);
                peak = JitterColor(new Color(0.76f, 0.72f, 0.66f, 1f), ref rng, 0.04f);
                accent = JitterColor(new Color(0.74f, 0.62f, 0.46f, 1f), ref rng, 0.05f);
                oceanShallow = new Color(0.20f, 0.24f, 0.28f, 1f);
                oceanDeep = new Color(0.10f, 0.12f, 0.16f, 1f);
                rimColor = new Color(0.68f, 0.72f, 0.78f, 1f);
                seaLevel = 0.35f;
                oceanPresence = 0.0f;
                dispStrength = rng.Range(0.12f, 0.17f);
                rimIntensity = rng.Range(0.16f, 0.30f);
                continentFreq = rng.Range(1.7f, 2.6f);
                warpAmp = rng.Range(0.28f, 0.45f);
                ridgeWeight = rng.Range(0.26f, 0.42f);
                canyonStrength = rng.Range(0.16f, 0.30f);
                craterFreq = rng.Range(3.2f, 5.0f);
                craterStrength = rng.Range(0.42f, 0.68f);
                polarCaps = 0.0f;
                brushMix = 0.45f;
                metallicBias = 0.30f;
                smoothnessBias = 0.26f;
                biomeContrast = 1.15f;
                break;
        }

        if (isPlanetoid)
            dispStrength = Mathf.Min(dispStrength * 1.15f, 0.18f);

        mat.SetVector(SeedOffsetId, new Vector4(
            rng.Range(-40f, 40f),
            rng.Range(-40f, 40f),
            rng.Range(-40f, 40f),
            0f));
        mat.SetVector(MacroParamsId, new Vector4(continentFreq, warpAmp, ridgeWeight, canyonStrength));
        mat.SetVector(CraterParamsId, new Vector4(craterFreq, craterStrength, polarCaps, brushMix));
        mat.SetVector(MaterialParamsId, new Vector4(seaLevel, metallicBias, smoothnessBias, biomeContrast));
        mat.SetColor(DeepColorId, deep);
        mat.SetColor(LowlandColorId, lowland);
        mat.SetColor(HighlandColorId, highland);
        mat.SetColor(PeakColorId, peak);
        mat.SetColor(AccentColorId, accent);

        if (planet.TerrainBrush != null) mat.SetTexture(TerrainBrushId, planet.TerrainBrush);
        if (planet.CraterBrush != null) mat.SetTexture(CraterBrushId, planet.CraterBrush);
        if (planet.RockNormalBrush != null) mat.SetTexture(RockNormalBrushId, planet.RockNormalBrush);

        return new DioramaPlanetSurfaceParams
        {
            Tint = Color.white,
            SeaLevel = seaLevel,
            OceanPresence = oceanPresence,
            DisplacementStrength = dispStrength,
            OceanShallowColor = oceanShallow,
            OceanDeepColor = oceanDeep,
            RimColor = rimColor,
            RimIntensity = rimIntensity,
        };
    }

    private static Color JitterColor(Color c, ref DeterministicRng rng, float amount)
    {
        return new Color(
            Mathf.Clamp01(c.r + rng.Range(-amount, amount)),
            Mathf.Clamp01(c.g + rng.Range(-amount, amount)),
            Mathf.Clamp01(c.b + rng.Range(-amount, amount)),
            1f);
    }

    private static RenderTexture CreateCubemapRT(int size, RenderTextureFormat format, RenderTextureReadWrite readWrite, string name)
    {
        var rt = new RenderTexture(size, size, 0, format, readWrite)
        {
            name = name,
            dimension = TextureDimension.Cube,
            useMipMap = true,
            autoGenerateMips = true,
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Trilinear,
            anisoLevel = 4,
        };
        rt.Create();
        return rt;
    }

    private static void RenderCubeFaces(Material mat, int pass, RenderTexture cubeTarget)
    {
        RenderTexture previous = RenderTexture.active;
        try
        {
            for (int face = 0; face < 6; face++)
            {
                mat.SetInt(FaceIndexId, face);
                Graphics.SetRenderTarget(cubeTarget, 0, (CubemapFace)face);
                GL.PushMatrix();
                GL.LoadOrtho();
                mat.SetPass(pass);
                GL.Begin(GL.QUADS);
                GL.TexCoord2(0f, 0f); GL.Vertex3(0f, 0f, 0f);
                GL.TexCoord2(1f, 0f); GL.Vertex3(1f, 0f, 0f);
                GL.TexCoord2(1f, 1f); GL.Vertex3(1f, 1f, 0f);
                GL.TexCoord2(0f, 1f); GL.Vertex3(0f, 1f, 0f);
                GL.End();
                GL.PopMatrix();
            }
        }
        finally
        {
            RenderTexture.active = previous;
        }
    }

    private void DestroyMaterial()
    {
        if (_bakeMaterial == null) return;
        if (Application.isPlaying)
            Object.Destroy(_bakeMaterial);
        else
            Object.DestroyImmediate(_bakeMaterial);
        _bakeMaterial = null;
        _cachedShader = null;
    }

    public void Dispose()
    {
        DestroyMaterial();
    }
}
