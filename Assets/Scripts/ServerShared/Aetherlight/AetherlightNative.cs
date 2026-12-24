using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Aetheria.Aetherlight
{
    public enum AlStatus : int
    {
        Ok = 0,
        BadInput = 1,
        NotCanonical = 2,
        PatchRejected = 3,
        ActionRejected = 4,
        RevisionMismatch = 5,
        AffordanceDenied = 6,
        Unauthorized = 7,
        CorruptJournal = 8,
        UnsupportedSchema = 9,
        HeadMismatch = 10,
        UnknownEntity = 11,
        Poisoned = 12,
        Panic = 13,
        InternalInvariant = 14,
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AlBuffer
    {
        public IntPtr Ptr;
        public UIntPtr Len;
    }

    internal sealed class AetherlightWorldHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private AetherlightWorldHandle() : base(ownsHandle: true)
        {
        }

        internal AetherlightWorldHandle(IntPtr preexistingHandle, bool ownsHandle)
            : base(ownsHandle)
        {
            SetHandle(preexistingHandle);
        }

        protected override bool ReleaseHandle()
        {
            AetherlightNative.al_free_world(handle);
            return true;
        }
    }

    internal static class AetherlightNative
    {
        private const string LibraryName = "aetherlight";
        internal const uint ExpectedAbiVersion = 1;

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint al_abi_version();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void al_free_buffer(AlBuffer buf);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void al_free_world(IntPtr world);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int al_create(
            [In] byte[] reqPtr,
            UIntPtr reqLen,
            out AetherlightWorldHandle outWorld,
            out AlBuffer outBuf,
            out AlBuffer outErr);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int al_open(
            [In] byte[] journalPtr,
            UIntPtr journalLen,
            [In] byte[] metaPtr,
            UIntPtr metaLen,
            out AetherlightWorldHandle outWorld,
            out AlBuffer outBuf,
            out AlBuffer outErr);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int al_submit(
            AetherlightWorldHandle world,
            [In] byte[] reqPtr,
            UIntPtr reqLen,
            out AlBuffer outBuf,
            out AlBuffer outErr);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int al_export(
            AetherlightWorldHandle world,
            out AlBuffer outBuf,
            out AlBuffer outErr);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int al_query(
            AetherlightWorldHandle world,
            [In] byte[] reqPtr,
            UIntPtr reqLen,
            out AlBuffer outBuf,
            out AlBuffer outErr);
    }

    internal readonly struct AlCallResult
    {
        public readonly AlStatus Status;
        public readonly byte[] OutputBytes;
        public readonly byte[] ErrorBytes;

        public AlCallResult(AlStatus status, byte[] outputBytes, byte[] errorBytes)
        {
            Status = status;
            OutputBytes = outputBytes ?? Array.Empty<byte>();
            ErrorBytes = errorBytes ?? Array.Empty<byte>();
        }
    }

    /// <summary>
    /// Owns single-threaded access to an <see cref="AetherlightWorldHandle"/> and ensures
    /// native <see cref="AlBuffer"/> outputs/errors are copied safely and freed in finally.
    /// </summary>
    internal sealed class AetherlightCallGate : IDisposable
    {
        private readonly AetherlightWorldHandle _handle;
        private volatile bool _disposed;
        private int _inCall;

        internal AetherlightCallGate(AetherlightWorldHandle handle)
        {
            if (handle == null) throw new ArgumentNullException(nameof(handle));
            _handle = handle;
        }

        internal static void EnsureAbiVersion()
        {
            uint version = AetherlightNative.al_abi_version();
            if (version != AetherlightNative.ExpectedAbiVersion)
            {
                throw new InvalidOperationException(
                    $"Aetherlight native ABI version mismatch: expected {AetherlightNative.ExpectedAbiVersion}, got {version}.");
            }
        }

        internal static AetherlightCallGate Create(byte[] requestBytes, out AlCallResult result)
        {
            if (requestBytes == null) throw new ArgumentNullException(nameof(requestBytes));
            EnsureAbiVersion();

            AlBuffer outBuf = default;
            AlBuffer outErr = default;
            AetherlightWorldHandle handle = null;
            try
            {
                AlStatus status = (AlStatus)AetherlightNative.al_create(
                    requestBytes,
                    checked((UIntPtr)(ulong)requestBytes.Length),
                    out handle,
                    out outBuf,
                    out outErr);
                byte[] outputBytes = ReadBuffer(outBuf);
                byte[] errorBytes = ReadBuffer(outErr);
                result = new AlCallResult(status, outputBytes, errorBytes);

                if (status == AlStatus.Ok && handle != null && !handle.IsInvalid)
                {
                    var gate = new AetherlightCallGate(handle);
                    handle = null;
                    return gate;
                }

                return null;
            }
            finally
            {
                handle?.Dispose();
                FreeAndZero(ref outBuf);
                FreeAndZero(ref outErr);
            }
        }

        internal static AetherlightCallGate Open(byte[] journalBytes, byte[] metaBytes, out AlCallResult result)
        {
            if (journalBytes == null) throw new ArgumentNullException(nameof(journalBytes));
            if (metaBytes == null) throw new ArgumentNullException(nameof(metaBytes));
            EnsureAbiVersion();

            AlBuffer outBuf = default;
            AlBuffer outErr = default;
            AetherlightWorldHandle handle = null;
            try
            {
                AlStatus status = (AlStatus)AetherlightNative.al_open(
                    journalBytes,
                    checked((UIntPtr)(ulong)journalBytes.Length),
                    metaBytes,
                    checked((UIntPtr)(ulong)metaBytes.Length),
                    out handle,
                    out outBuf,
                    out outErr);
                byte[] outputBytes = ReadBuffer(outBuf);
                byte[] errorBytes = ReadBuffer(outErr);
                result = new AlCallResult(status, outputBytes, errorBytes);

                if (status == AlStatus.Ok && handle != null && !handle.IsInvalid)
                {
                    var gate = new AetherlightCallGate(handle);
                    handle = null;
                    return gate;
                }

                return null;
            }
            finally
            {
                handle?.Dispose();
                FreeAndZero(ref outBuf);
                FreeAndZero(ref outErr);
            }
        }

        internal AlCallResult Submit(byte[] requestBytes)
        {
            if (requestBytes == null) throw new ArgumentNullException(nameof(requestBytes));
            BeginCall();
            AlBuffer outBuf = default;
            AlBuffer outErr = default;
            try
            {
                AlStatus status = (AlStatus)AetherlightNative.al_submit(
                    _handle,
                    requestBytes,
                    checked((UIntPtr)(ulong)requestBytes.Length),
                    out outBuf,
                    out outErr);
                return new AlCallResult(status, ReadBuffer(outBuf), ReadBuffer(outErr));
            }
            finally
            {
                FreeAndZero(ref outBuf);
                FreeAndZero(ref outErr);
                Interlocked.Exchange(ref _inCall, 0);
            }
        }

        internal AlCallResult Export()
        {
            BeginCall();
            AlBuffer outBuf = default;
            AlBuffer outErr = default;
            try
            {
                AlStatus status = (AlStatus)AetherlightNative.al_export(_handle, out outBuf, out outErr);
                return new AlCallResult(status, ReadBuffer(outBuf), ReadBuffer(outErr));
            }
            finally
            {
                FreeAndZero(ref outBuf);
                FreeAndZero(ref outErr);
                Interlocked.Exchange(ref _inCall, 0);
            }
        }

        internal AlCallResult Query(byte[] requestBytes)
        {
            if (requestBytes == null) throw new ArgumentNullException(nameof(requestBytes));
            BeginCall();
            AlBuffer outBuf = default;
            AlBuffer outErr = default;
            try
            {
                AlStatus status = (AlStatus)AetherlightNative.al_query(
                    _handle,
                    requestBytes,
                    checked((UIntPtr)(ulong)requestBytes.Length),
                    out outBuf,
                    out outErr);
                return new AlCallResult(status, ReadBuffer(outBuf), ReadBuffer(outErr));
            }
            finally
            {
                FreeAndZero(ref outBuf);
                FreeAndZero(ref outErr);
                Interlocked.Exchange(ref _inCall, 0);
            }
        }

        internal IDisposable EnterCallForTest()
        {
            BeginCall();
            return new CallScope(this);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _handle.Dispose();
        }

        private void BeginCall()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(AetherlightCallGate));
            }

            if (Interlocked.CompareExchange(ref _inCall, 1, 0) != 0)
            {
                throw new InvalidOperationException(
                    "Concurrent or re-entrant call on Aetherlight world handle is forbidden.");
            }

            if (_disposed)
            {
                Interlocked.Exchange(ref _inCall, 0);
                throw new ObjectDisposedException(nameof(AetherlightCallGate));
            }
        }

        private static byte[] ReadBuffer(AlBuffer buf)
        {
            if (buf.Ptr == IntPtr.Zero)
            {
                return Array.Empty<byte>();
            }

            ulong rawLen = buf.Len.ToUInt64();
            if (rawLen == 0)
            {
                return Array.Empty<byte>();
            }

            int len = checked((int)rawLen);
            byte[] copy = new byte[len];
            Marshal.Copy(buf.Ptr, copy, 0, len);
            return copy;
        }

        private static void FreeAndZero(ref AlBuffer buf)
        {
            if (buf.Ptr != IntPtr.Zero || buf.Len != UIntPtr.Zero)
            {
                AlBuffer toFree = buf;
                buf = default;
                AetherlightNative.al_free_buffer(toFree);
            }
            else
            {
                buf = default;
            }
        }

        private sealed class CallScope : IDisposable
        {
            private AetherlightCallGate _gate;

            public CallScope(AetherlightCallGate gate)
            {
                _gate = gate;
            }

            public void Dispose()
            {
                AetherlightCallGate gate = Interlocked.Exchange(ref _gate, null);
                if (gate != null)
                {
                    Interlocked.Exchange(ref gate._inCall, 0);
                }
            }
        }
    }
}
