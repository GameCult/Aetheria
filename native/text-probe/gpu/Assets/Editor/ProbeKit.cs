// Shared helpers of the probe's Unity harnesses (OverlapHarm, GpuLoads): the native ABI wrapper, the quad vertex layout,
// the PNG writer and the nvidia-smi reading. One owner per helper.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

[StructLayout(LayoutKind.Sequential)] struct Ext { public int xb, yb, w, h; }
[StructLayout(LayoutKind.Sequential)] struct Vtx { public float x0, yb, x1, yt, aex, aey, aox, aoy; public uint loc, p1, p2, p3; }

static class Atp
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string p);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr m, string n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr OpenD(IntPtr d, uint len, uint idx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint FaceU(IntPtr f);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int AxisD(IntPtr f, uint i, out uint tag, out float mn, out float df, out float mx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SetVarD(IntPtr f, uint[] tags, float[] vals, uint n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EncD(IntPtr f, uint gid, byte[] o, uint cap, out Ext e);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int PaintD(IntPtr f, uint gid, uint pal, byte[] o, uint cap, out Ext e);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EncPathD(IntPtr f, byte[] v, uint nv, float[] p, uint np, byte[] o, uint cap, out Ext e);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint NominalD(IntPtr f, uint cp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ShapeD(IntPtr f, byte[] u, uint len, IntPtr feat, uint[] gids, int[] adv, uint cap);
    static OpenD open; static FaceU upem; static AxisD axis; static SetVarD setVar; static EncD enc; static EncPathD encPath; static PaintD paint; static NominalD nominal; static ShapeD shape;
    static T Get<T>(IntPtr m, string n) where T : class
    {
        var p = GetProcAddress(m, n);
        if (p == IntPtr.Zero) throw new Exception("missing export " + n);
        return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
    }
    public static void Load(string dll)
    {
        var m = LoadLibraryW(dll);
        if (m == IntPtr.Zero) throw new Exception("LoadLibrary failed " + Marshal.GetLastWin32Error());
        open = Get<OpenD>(m, "atp_face_open"); upem = Get<FaceU>(m, "atp_face_upem"); axis = Get<AxisD>(m, "atp_face_axis");
        setVar = Get<SetVarD>(m, "atp_set_variations"); enc = Get<EncD>(m, "atp_draw_encode"); encPath = Get<EncPathD>(m, "atp_draw_encode_path"); paint = Get<PaintD>(m, "atp_paint_encode");
        nominal = Get<NominalD>(m, "atp_nominal_glyph"); shape = Get<ShapeD>(m, "atp_shape");
    }
    public sealed class Face
    {
        public IntPtr h; public int upem; IntPtr mem;
        public Face(byte[] ttf)
        {
            mem = Marshal.AllocHGlobal(ttf.Length); Marshal.Copy(ttf, 0, mem, ttf.Length);
            h = open(mem, (uint)ttf.Length, 0);
            if (h == IntPtr.Zero) throw new Exception("atp_face_open failed");
            upem = (int)Atp.upem(h);
        }
        public bool WghtMax(out float v) { v = 0; for (uint i = 0; i < 16; i++) { uint t; float a, b, c; if (axis(h, i, out t, out a, out b, out c) == 0) break; if (t == 0x77676874u) { v = c; return true; } } return false; }
        public void Variations(uint[] t, float[] v) { setVar(h, t, v, (uint)t.Length); }
        byte[] buf = new byte[1 << 22];
        public byte[] Encode(uint gid, out Ext e) { int n = enc(h, gid, buf, (uint)buf.Length, out e); return Take(n); }
        public byte[] EncodePaint(uint gid, uint palette, out Ext e) { int n = paint(h, gid, palette, buf, (uint)buf.Length, out e); return Take(n); }
        public byte[] EncodePath(byte[] v, float[] p, out Ext e) { int n = encPath(h, v, (uint)v.Length, p, (uint)(p.Length / 2), buf, (uint)buf.Length, out e); return Take(n); }
        byte[] Take(int n) { if (n < 0) throw new Exception("encode failed " + n); var r = new byte[n]; Array.Copy(buf, r, n); return r; }
        public uint Nominal(uint cp) { return nominal(h, cp); }
        public int Shape(string s, uint[] g, int[] adv) { var u = Encoding.UTF8.GetBytes(s); return shape(h, u, (uint)u.Length, IntPtr.Zero, g, adv, (uint)g.Length); }
    }
}

public static class ProbeKit
{
    static uint[] crcT;
    internal static uint Crc(byte[] d, int o, int n, uint c = 0xFFFFFFFFu)
    {
        if (crcT == null) { crcT = new uint[256]; for (uint i = 0; i < 256; i++) { uint v = i; for (int j = 0; j < 8; j++) v = (v & 1) != 0 ? 0xEDB88320u ^ (v >> 1) : v >> 1; crcT[i] = v; } }
        for (int i = 0; i < n; i++) c = crcT[(c ^ d[o + i]) & 0xFF] ^ (c >> 8);
        return c;
    }
    internal static void Chunk(Stream s, string type, byte[] data)
    {
        var len = BitConverter.GetBytes((uint)data.Length); Array.Reverse(len); s.Write(len, 0, 4);
        var td = new byte[4 + data.Length]; Encoding.ASCII.GetBytes(type, 0, 4, td, 0); Array.Copy(data, 0, td, 4, data.Length);
        s.Write(td, 0, td.Length);
        var crc = BitConverter.GetBytes(Crc(td, 0, td.Length) ^ 0xFFFFFFFFu); Array.Reverse(crc); s.Write(crc, 0, 4);
    }
    // top-down RGBA rows
    internal static void WritePng(string path, Color32[] topDown, int w, int h)
    {
        var raw = new byte[h * (w * 3 + 1)];
        for (int y = 0; y < h; y++) { int o = y * (w * 3 + 1); raw[o] = 0; for (int x = 0; x < w; x++) { var c = topDown[y * w + x]; raw[o + 1 + x * 3] = c.r; raw[o + 2 + x * 3] = c.g; raw[o + 3 + x * 3] = c.b; } }
        var z = new MemoryStream(); z.WriteByte(0x78); z.WriteByte(0x9C);
        using (var df = new DeflateStream(z, System.IO.Compression.CompressionLevel.Fastest, true)) df.Write(raw, 0, raw.Length);
        uint a = 1, bsum = 0; foreach (var x in raw) { a = (a + x) % 65521; bsum = (bsum + a) % 65521; }
        var ad = BitConverter.GetBytes((bsum << 16) | a); Array.Reverse(ad); z.Write(ad, 0, 4);
        using (var f = File.Create(path))
        {
            f.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
            var ih = new byte[13]; var bw = BitConverter.GetBytes((uint)w); Array.Reverse(bw); var bh = BitConverter.GetBytes((uint)h); Array.Reverse(bh);
            Array.Copy(bw, 0, ih, 0, 4); Array.Copy(bh, 0, ih, 4, 4); ih[8] = 8; ih[9] = 2;
            Chunk(f, "IHDR", ih); Chunk(f, "IDAT", z.ToArray()); Chunk(f, "IEND", new byte[0]);
        }
    }
    internal static void SavePng(string path, Color32[] topDown, int W, int H, int maxUp = 8)
    {
        int u = Mathf.Clamp(1600 / Mathf.Max(W, 1), 1, maxUp);
        while (W * u > 8000 || H * u > 8000) u--;
        var td = new Color32[W * u * H * u];
        for (int y = 0; y < H * u; y++) { int sy = y / u; for (int x = 0; x < W * u; x++) td[y * W * u + x] = topDown[sy * W + x / u]; }
        WritePng(path, td, W * u, H * u);
    }

    // The nvidia-smi reading of the GPU: utilization.gpu, memory.used, driver_version, name (CSV line).
    internal static string Nvsmi()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=utilization.gpu,memory.used,driver_version,name --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            var r = p.StandardOutput.ReadToEnd().Trim(); p.WaitForExit();
            return r;
        }
        catch (Exception e) { return "nvidia-smi failed " + e.Message; }
    }
}
