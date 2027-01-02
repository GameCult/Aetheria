/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Fensalir.Contracts;
using Fensalir.D3D12;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Aetheria.Client.Rendering;

/// <summary>
/// Fullscreen Reverse-Z (depth == 0.0f) sky pass rendering Aetheria's luminous lavender/magenta
/// nebula sky dome and high-altitude starfield. Actual suns are rendered as 3D spherical entities in the zone.
/// </summary>
public sealed unsafe class AetheriaSkyPass : IDisposable
{
    private readonly BindlessHeap _bindless;
    private readonly ID3D12PipelineState _pso;
    private readonly ID3D12Resource[] _paramBuffers;
    private readonly BindlessSrv[] _paramSrvs;
    private readonly int _frameCount;
    private bool _disposed;

    public AetheriaSkyPass(
        FensalirDevice fensalirDevice,
        BindlessHeap bindless,
        int frameCount = FrameRing.DefaultFrameCount)
    {
        ArgumentNullException.ThrowIfNull(fensalirDevice);
        _bindless = bindless ?? throw new ArgumentNullException(nameof(bindless));
        ArgumentOutOfRangeException.ThrowIfLessThan(frameCount, 1);
        _frameCount = frameCount;

        _paramBuffers = new ID3D12Resource[frameCount];
        _paramSrvs = new BindlessSrv[frameCount];
        Array.Fill(_paramSrvs, BindlessSrv.Invalid);

        try
        {
            var shaderDir = Path.Combine(AppContext.BaseDirectory, "Shaders");
            var compiler = new DxcShaderCompiler();
            var vs = compiler.LoadOrCompile(Path.Combine(shaderDir, "AetheriaSky.vs.hlsl"), "main", DxcShaderCompiler.DefaultVertexProfile);
            var ps = compiler.LoadOrCompile(Path.Combine(shaderDir, "AetheriaSky.ps.hlsl"), "main", DxcShaderCompiler.DefaultPixelProfile);

            var depthState = DepthStencilDescription.Default;
            depthState.DepthWriteMask = DepthWriteMask.Zero;
            depthState.DepthFunc = ComparisonFunction.Equal;

            _pso = fensalirDevice.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = _bindless.RootSignature,
                VertexShader = vs.ToArray(),
                PixelShader = ps.ToArray(),
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = depthState,
                InputLayout = new InputLayoutDescription([]),
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [PbrMeshPass.HdrFormat],
                DepthStencilFormat = PbrMeshPass.DepthFormat,
                SampleDescription = new SampleDescription(1, 0),
            });
            _pso.Name = "Aetheria.SkyPassPso";

            var stride = (ulong)Unsafe.SizeOf<SkyParamsGpu>();
            for (var i = 0; i < frameCount; i++)
            {
                var buf = fensalirDevice.Device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(stride),
                    ResourceStates.GenericRead);
                buf.Name = $"Aetheria.SkyParams[{i}]";
                _paramBuffers[i] = buf;
                _paramSrvs[i] = _bindless.AllocateSrv(buf, new ShaderResourceViewDescription
                {
                    Format = Format.Unknown,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    Buffer = new BufferShaderResourceView
                    {
                        FirstElement = 0,
                        NumElements = 1,
                        StructureByteStride = (uint)stride,
                    },
                });
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Record(
        ID3D12GraphicsCommandList commandList,
        int frameSlotIndex,
        PbrMeshPass pbrPass,
        Matrix4x4 invViewProj,
        Vector3 horizonTint,
        Vector3 midSkyTint,
        Vector3 zenithTint,
        float timeSeconds,
        float starIntensity = 0.85f,
        float exposure = 1.05f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(commandList);
        ArgumentNullException.ThrowIfNull(pbrPass);
        ArgumentOutOfRangeException.ThrowIfNegative(frameSlotIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameSlotIndex, _frameCount);

        var gpu = new SkyParamsGpu
        {
            InvViewProj = invViewProj,
            HorizonTint = horizonTint,
            Exposure = float.IsFinite(exposure) ? exposure : 1.0f,
            MidSkyTint = midSkyTint,
            StarIntensity = float.IsFinite(starIntensity) ? starIntensity : 0f,
            ZenithTint = zenithTint,
            TimeSeconds = float.IsFinite(timeSeconds) ? timeSeconds : 0f,
        };

        void* mapped = null;
        _paramBuffers[frameSlotIndex].Map(0, null, &mapped);
        *(SkyParamsGpu*)mapped = gpu;
        _paramBuffers[frameSlotIndex].Unmap(0);

        pbrPass.HdrColor.Transition(commandList, ResourceStates.RenderTarget);
        pbrPass.DepthTarget.Transition(commandList, ResourceStates.DepthRead);

        commandList.OMSetRenderTargets(pbrPass.HdrRtv, pbrPass.DepthReadOnlyDsv);
        commandList.RSSetViewport(new Viewport(0, 0, pbrPass.Width, pbrPass.Height, 0f, 1f));
        commandList.RSSetScissorRect(new RectI(0, 0, (int)pbrPass.Width, (int)pbrPass.Height));
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

        _bindless.Bind(commandList);
        commandList.SetGraphicsRootSignature(_bindless.RootSignature);
        commandList.SetPipelineState(_pso);
        commandList.SetGraphicsRoot32BitConstant(0, _paramSrvs[frameSlotIndex].Index, 0);

        commandList.DrawInstanced(3, 1, 0, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        for (var i = 0; i < _frameCount; i++)
        {
            if (_paramSrvs[i].IsValid)
            {
                _bindless.Free(_paramSrvs[i]);
                _paramSrvs[i] = BindlessSrv.Invalid;
            }
            _paramBuffers[i]?.Dispose();
            _paramBuffers[i] = null;
        }
        _pso?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SkyParamsGpu
    {
        public Matrix4x4 InvViewProj;
        public Vector3 HorizonTint;
        public float Exposure;
        public Vector3 MidSkyTint;
        public float StarIntensity;
        public Vector3 ZenithTint;
        public float TimeSeconds;
    }
}
