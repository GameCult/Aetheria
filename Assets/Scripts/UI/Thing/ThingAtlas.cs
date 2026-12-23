using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Aetheria.Thing
{
    public interface IThingAtlasSink
    {
        uint TotalTexels { get; }
        void Reset(uint totalTexels);
        unsafe void WriteChunk(uint dstTexelOffset, uint texelLen, byte* srcBytes, uint byteLen);
    }

    /// <summary>
    /// Pure C# Thing atlas epoch / delta / full-reset state machine decoupled behind <see cref="IThingAtlasSink"/>.
    /// </summary>
    public sealed class ThingAtlasState
    {
        public const int BytesPerTexel = 16; // RGBA32I

        private readonly IThingAtlasSink _sink;

        public ThingAtlasState(IThingAtlasSink sink)
        {
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            TotalTexels = sink.TotalTexels;
            if (TotalTexels == 0u)
                throw new ArgumentOutOfRangeException(nameof(sink), "Atlas sink must have positive TotalTexels.");
        }

        public uint TotalTexels { get; }
        public ulong CurrentEpoch { get; private set; }
        public ulong LastFrameId { get; private set; }
        public uint LastChunkCount { get; private set; }
        public uint ResetCount { get; private set; }
        public ulong TotalChunksWritten { get; private set; }

        public unsafe void Apply(in ThingAtlasDelta delta)
        {
            if (delta.texel_format != ThingNative.THING_ATLAS_FORMAT_RGBA32I)
            {
                throw new NotSupportedException(
                    $"ThingAtlasState requires RGBA32I (1), got texel_format={delta.texel_format}.");
            }

            if (delta.full_reset != 0u)
            {
                _sink.Reset(TotalTexels);
                ResetCount++;
                CurrentEpoch = delta.epoch;
            }
            else if (CurrentEpoch == 0UL)
            {
                CurrentEpoch = delta.epoch;
            }
            else if (delta.epoch != CurrentEpoch)
            {
                throw new InvalidOperationException(
                    $"Atlas epoch changed from {CurrentEpoch} to {delta.epoch} without full_reset != 0.");
            }

            LastFrameId = delta.frame_id;
            LastChunkCount = delta.chunks_len;

            if (delta.chunks_len == 0u)
                return;

            if (delta.chunks_ptr == null)
                throw new ArgumentException("ThingAtlasDelta.chunks_ptr is null with non-zero chunks_len.");
            if (delta.staging_bytes_len > 0u && delta.staging_bytes_ptr == null)
                throw new ArgumentException("ThingAtlasDelta.staging_bytes_ptr is null with non-zero staging_bytes_len.");

            for (uint i = 0u; i < delta.chunks_len; i++)
            {
                ThingAtlasChunk chunk = delta.chunks_ptr[i];
                if (chunk.texel_len == 0u)
                    continue;

                ulong texelEnd = (ulong)chunk.dst_texel_offset + chunk.texel_len;
                if (texelEnd > TotalTexels)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(delta),
                        $"Atlas chunk [{chunk.dst_texel_offset}..{texelEnd}) exceeds TotalTexels={TotalTexels}.");
                }

                ulong expectedBytes = (ulong)chunk.texel_len * BytesPerTexel;
                if (chunk.byte_len != expectedBytes)
                {
                    throw new InvalidOperationException(
                        $"Atlas chunk byte_len={chunk.byte_len} != texel_len*16 ({expectedBytes}).");
                }

                ulong stagingEnd = (ulong)chunk.byte_offset + chunk.byte_len;
                if (stagingEnd > delta.staging_bytes_len || delta.staging_bytes_ptr == null)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(delta),
                        $"Atlas chunk staging range [{chunk.byte_offset}..{stagingEnd}) exceeds staging_bytes_len={delta.staging_bytes_len}.");
                }

                _sink.WriteChunk(
                    chunk.dst_texel_offset,
                    chunk.texel_len,
                    delta.staging_bytes_ptr + chunk.byte_offset,
                    chunk.byte_len);
                TotalChunksWritten++;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ThingAtlasTexel
    {
        public int r;
        public int g;
        public int b;
        public int a;
    }

    /// <summary>
    /// Unity GPU Linear RGBA32I <see cref="GraphicsBuffer"/> sink (stride 16 bytes) using <see cref="Buffer.MemoryCopy"/>.
    /// </summary>
    public sealed class UnityThingAtlasSink : IThingAtlasSink, IDisposable
    {
        private GraphicsBuffer _buffer;
        private ThingAtlasTexel[] _staging = Array.Empty<ThingAtlasTexel>();

        public UnityThingAtlasSink(uint totalTexels)
        {
            if (totalTexels == 0u)
                throw new ArgumentOutOfRangeException(nameof(totalTexels));

            TotalTexels = totalTexels;
            _buffer = CreateBuffer(totalTexels);
        }

        public uint TotalTexels { get; }
        public GraphicsBuffer BufferHandle => _buffer;

        public void Reset(uint totalTexels)
        {
            if (_buffer == null || _buffer.count != (int)totalTexels)
            {
                _buffer?.Dispose();
                _buffer = CreateBuffer(totalTexels);
            }
        }

        public unsafe void WriteChunk(uint dstTexelOffset, uint texelLen, byte* srcBytes, uint byteLen)
        {
            if (texelLen == 0u || _buffer == null)
                return;

            if (_staging.Length < (int)texelLen)
                _staging = new ThingAtlasTexel[texelLen];

            fixed (ThingAtlasTexel* dst = _staging)
            {
                ulong dstCapacity = (ulong)_staging.Length * ThingAtlasState.BytesPerTexel;
                System.Buffer.MemoryCopy(srcBytes, dst, dstCapacity, byteLen);
            }

            _buffer.SetData(_staging, 0, (int)dstTexelOffset, (int)texelLen);
        }

        public void Dispose()
        {
            _buffer?.Dispose();
            _buffer = null;
        }

        private static GraphicsBuffer CreateBuffer(uint totalTexels) =>
            new GraphicsBuffer(GraphicsBuffer.Target.Structured, (int)totalTexels, ThingAtlasState.BytesPerTexel);
    }
}
