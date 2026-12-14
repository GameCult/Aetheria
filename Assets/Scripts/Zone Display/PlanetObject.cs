/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using UnityEngine;

public class PlanetObject : MonoBehaviour
{
    private static readonly int AlbedoCubeId = Shader.PropertyToID("_AlbedoCube");
    private static readonly int DisplacementCubeId = Shader.PropertyToID("_DisplacementCube");
    private static readonly int ColorId = Shader.PropertyToID("_Color");
    private static readonly int SeaLevelId = Shader.PropertyToID("_SeaLevel");
    private static readonly int OceanPresenceId = Shader.PropertyToID("_OceanPresence");
    private static readonly int DisplacementStrengthId = Shader.PropertyToID("_DisplacementStrength");
    private static readonly int OceanShallowColorId = Shader.PropertyToID("_OceanShallowColor");
    private static readonly int OceanDeepColorId = Shader.PropertyToID("_OceanDeepColor");
    private static readonly int RimColorId = Shader.PropertyToID("_RimColor");
    private static readonly int RimIntensityId = Shader.PropertyToID("_RimIntensity");

    public MeshRenderer Body;
    public MeshRenderer Icon;

    [Header("Diorama Planet Bake")]
    public Shader BakeShader;
    public Texture2D TerrainBrush;
    public Texture2D CraterBrush;
    public Texture2D RockNormalBrush;

    private RenderTexture _albedoCube;
    private RenderTexture _displacementCube;
    private MaterialPropertyBlock _propertyBlock;

    public void ApplyMaps(Texture albedoCube, Texture dispCube, Color tint)
    {
        var surface = DioramaPlanetSurfaceParams.Default;
        surface.Tint = tint;
        ApplyMaps(albedoCube, dispCube, surface);
    }

    public void ApplyMaps(Texture albedoCube, Texture dispCube, DioramaPlanetSurfaceParams surface)
    {
        ReleaseResources();

        _albedoCube = albedoCube as RenderTexture;
        _displacementCube = dispCube as RenderTexture;

        if (Body == null) return;

        if (_propertyBlock == null)
            _propertyBlock = new MaterialPropertyBlock();

        Body.GetPropertyBlock(_propertyBlock);
        if (albedoCube != null) _propertyBlock.SetTexture(AlbedoCubeId, albedoCube);
        if (dispCube != null) _propertyBlock.SetTexture(DisplacementCubeId, dispCube);
        _propertyBlock.SetColor(ColorId, surface.Tint);
        _propertyBlock.SetFloat(SeaLevelId, surface.SeaLevel);
        _propertyBlock.SetFloat(OceanPresenceId, surface.OceanPresence);
        _propertyBlock.SetFloat(DisplacementStrengthId, surface.DisplacementStrength);
        _propertyBlock.SetColor(OceanShallowColorId, surface.OceanShallowColor);
        _propertyBlock.SetColor(OceanDeepColorId, surface.OceanDeepColor);
        _propertyBlock.SetColor(RimColorId, surface.RimColor);
        _propertyBlock.SetFloat(RimIntensityId, surface.RimIntensity);
        Body.SetPropertyBlock(_propertyBlock);
    }

    public void ReleaseResources()
    {
        if (Body != null && _propertyBlock != null)
        {
            _propertyBlock.Clear();
            Body.SetPropertyBlock(null);
        }

        ReleaseRT(ref _albedoCube);
        ReleaseRT(ref _displacementCube);
    }

    private static void ReleaseRT(ref RenderTexture rt)
    {
        if (rt == null) return;
        if (rt.IsCreated())
            rt.Release();
        if (Application.isPlaying)
            Destroy(rt);
        else
            DestroyImmediate(rt);
        rt = null;
    }

    private void OnDestroy()
    {
        ReleaseResources();
    }
}
