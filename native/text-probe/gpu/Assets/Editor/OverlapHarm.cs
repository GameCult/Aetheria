// Do glyph overlaps harm the render? Every Krypton glyph through the shipped hb-gpu HLSL, drawn twice: the shipped outline
// (atp_draw_encode) and the overlap-removed outline (atp_draw_encode_path of overlaps.simplified), plus the original
// outline through the same path feed, so the only difference between two renders is the outline.
// Run: Unity -batchmode -force-d3d11 -projectPath <this dir> -executeMethod OverlapHarm.Run -harmOut <dir>
// Inputs (copied by Setup): GeneratedData/aetheria_text_probe.dll, Krypton.ttf, outlines-{default,wght-max,controls}.{bin,json}.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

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
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EncPathD(IntPtr f, byte[] v, uint nv, float[] p, uint np, byte[] o, uint cap, out Ext e);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate uint NominalD(IntPtr f, uint cp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ShapeD(IntPtr f, byte[] u, uint len, IntPtr feat, uint[] gids, int[] adv, uint cap);
    static OpenD open; static FaceU upem; static AxisD axis; static SetVarD setVar; static EncD enc; static EncPathD encPath; static NominalD nominal; static ShapeD shape;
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
        setVar = Get<SetVarD>(m, "atp_set_variations"); enc = Get<EncD>(m, "atp_draw_encode"); encPath = Get<EncPathD>(m, "atp_draw_encode_path");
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
        public byte[] EncodePath(byte[] v, float[] p, out Ext e) { int n = encPath(h, v, (uint)v.Length, p, (uint)(p.Length / 2), buf, (uint)buf.Length, out e); return Take(n); }
        byte[] Take(int n) { if (n < 0) throw new Exception("encode failed " + n); var r = new byte[n]; Array.Copy(buf, r, n); return r; }
        public uint Nominal(uint cp) { return nominal(h, cp); }
        public int Shape(string s, uint[] g, int[] adv) { var u = Encoding.UTF8.GetBytes(s); return shape(h, u, (uint)u.Length, IntPtr.Zero, g, adv, (uint)g.Length); }
    }
}

static class Json
{
    public static object Parse(string s) { int i = 0; return Val(s, ref i); }
    static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
    static object Val(string s, ref int i)
    {
        Ws(s, ref i);
        char c = s[i];
        if (c == '{') { var d = new Dictionary<string, object>(); i++; Ws(s, ref i); if (s[i] == '}') { i++; return d; } while (true) { Ws(s, ref i); var k = (string)Val(s, ref i); Ws(s, ref i); i++; d[k] = Val(s, ref i); Ws(s, ref i); if (s[i++] == '}') return d; } }
        if (c == '[') { var l = new List<object>(); i++; Ws(s, ref i); if (s[i] == ']') { i++; return l; } while (true) { l.Add(Val(s, ref i)); Ws(s, ref i); if (s[i++] == ']') return l; } }
        if (c == '"') { var sb = new StringBuilder(); i++; while (s[i] != '"') { if (s[i] == '\\') { i++; char e = s[i]; if (e == 'u') { sb.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; } else sb.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e); } else sb.Append(s[i]); i++; } i++; return sb.ToString(); }
        if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
        if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
        if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
        int j = i; while (j < s.Length && "+-0123456789.eE".IndexOf(s[j]) >= 0) j++;
        var num = double.Parse(s.Substring(i, j - i), CultureInfo.InvariantCulture); i = j; return num;
    }
}

class Glyph
{
    public int id; public string name; public bool cmap, flagged, oppo, ctrl;
    public int[] loc = { -1, -1, -1 }; public Ext[] ext = new Ext[3]; public bool[] has = new bool[3];   // 0 shipped, 1 original through the path feed, 2 removed
    public bool blobEqual;   // shipped blob bytes equal the original-through-path blob bytes
    public Ext Anchor { get { return has[0] ? ext[0] : has[1] ? ext[1] : ext[2]; } }
}

class Inst
{
    public string label; public Atp.Face face; public List<Glyph> glyphs = new List<Glyph>(); public Dictionary<int, Glyph> byId = new Dictionary<int, Glyph>();
    public ComputeBuffer buf; public double encodeSeconds; public long atlasBytes;
}

class Row { public int id; public float max, pos, neg, orMax, soMax; public int n4, n8, n16; }

class Batch { public int W, H, C, cols; public float[] raw; public Color32[] disp; public float[] cx, cy; }

public static class OverlapHarm
{
    const float Sx = 0.37f, Sy = 0.61f;   // the one subpixel origin of every cell
    static readonly int[] Sizes = { 12, 16, 24, 48 };
    static readonly int[] Rots = { 0, 15, 45 };
    static Material mat; static string outDir, dataDir;
    static readonly List<string> gpuSamples = new List<string>();
    static readonly StringBuilder log = new StringBuilder();

    static string F(float v) { return v.ToString("0.#####", CultureInfo.InvariantCulture); }
    static string Q(string s) { return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }

    static void Gpu(string label)
    {
        string r = "?";
        try
        {
            var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=utilization.gpu,memory.used,driver_version,name --format=csv,noheader,nounits") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            r = p.StandardOutput.ReadToEnd().Trim(); p.WaitForExit();
        }
        catch (Exception e) { r = "nvidia-smi failed " + e.Message; }
        gpuSamples.Add("{\"label\":" + Q(label) + ",\"util_pct_mem_mib_driver_name\":" + Q(r) + "}");
        Debug.Log("GPU " + label + ": " + r);
    }

    // ---- inputs ----
    static void LoadOutlines(string file, Inst inst, Dictionary<int, object> index, bool ctrl)
    {
        using (var br = new BinaryReader(File.OpenRead(file)))
        {
            if (new string(br.ReadChars(4)) != "ATPO" || br.ReadUInt32() != 1) throw new Exception("bad outline file " + file);
            uint n = br.ReadUInt32();
            var ids = new List<Glyph>();
            for (uint gi = 0; gi < n; gi++)
            {
                int gid = (int)br.ReadUInt32();
                blobs[0] = blobs[1] = blobs[2] = null;
                byte[][] vs = new byte[2][]; float[][] ps = new float[2][];
                for (int k = 0; k < 2; k++)
                {
                    int nv = (int)br.ReadUInt32(), np = (int)br.ReadUInt32();
                    vs[k] = br.ReadBytes(nv); br.ReadBytes((4 - nv % 4) % 4);
                    ps[k] = new float[np * 2]; for (int i = 0; i < ps[k].Length; i++) ps[k][i] = br.ReadSingle();
                }
                var info = (Dictionary<string, object>)index[gid];
                var g = new Glyph { id = ctrl ? 100000 + gid : gid, name = (string)info["name"], cmap = !ctrl && (bool)info["cmap"], flagged = (bool)info["flagged"], oppo = (bool)info["opposite_partial"], ctrl = ctrl };
                Ext e;
                if (!ctrl) { var b = inst.face.Encode((uint)gid, out e); if (b.Length > 0) Put(inst, g, 0, b, e); }
                if (vs[0].Length > 0) { var b = inst.face.EncodePath(vs[0], ps[0], out e); if (b.Length > 0) Put(inst, g, 1, b, e); }
                if (vs[1].Length > 0) { var b = inst.face.EncodePath(vs[1], ps[1], out e); if (b.Length > 0) Put(inst, g, 2, b, e); }
                if (ctrl && g.has[1]) { g.loc[0] = g.loc[1]; g.ext[0] = g.ext[1]; g.has[0] = true; }
                if (g.has[0] && g.has[1] && !ctrl) g.blobEqual = ReferenceEquals(blobs[0], blobs[1]) || Equal(blobs[0], blobs[1]);
                inst.glyphs.Add(g); inst.byId[g.id] = g;
            }
        }
    }
    static List<int> atlas; static byte[][] blobs = new byte[3][];
    static bool Equal(byte[] a, byte[] b) { if (a == null || b == null || a.Length != b.Length) return false; for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false; return true; }
    static void Put(Inst inst, Glyph g, int v, byte[] b, Ext e)
    {
        if (b.Length % 8 != 0) throw new Exception("blob is not whole texels");
        g.loc[v] = atlas.Count / 4; g.ext[v] = e; g.has[v] = true; blobs[v] = b;
        for (int i = 0; i < b.Length; i += 2) atlas.Add(BitConverter.ToInt16(b, i));
        inst.atlasBytes += b.Length;
    }

    static Inst Build(string label, Atp.Face face)
    {
        var inst = new Inst { label = label, face = face };
        atlas = new List<int>();
        var sw = Stopwatch.StartNew();
        string ddir = Path.Combine(Directory.GetCurrentDirectory(), "GeneratedData");
        var idx = (Dictionary<string, object>)Json.Parse(File.ReadAllText(Path.Combine(ddir, "outlines-" + label + ".json")));
        LoadOutlines(Path.Combine(ddir, "outlines-" + label + ".bin"), inst, ToIndex(idx), false);
        if (label == "default")
        {
            var cidx = (Dictionary<string, object>)Json.Parse(File.ReadAllText(Path.Combine(ddir, "outlines-controls.json")));
            LoadOutlines(Path.Combine(ddir, "outlines-controls.bin"), inst, ToIndex(cidx), true);
        }
        inst.encodeSeconds = sw.Elapsed.TotalSeconds;
        inst.buf = new ComputeBuffer(atlas.Count / 4, 16, ComputeBufferType.Structured);
        inst.buf.SetData(atlas.ToArray());
        atlas = null;
        return inst;
    }
    static Dictionary<int, object> ToIndex(Dictionary<string, object> idx)
    {
        var d = new Dictionary<int, object>();
        foreach (Dictionary<string, object> g in (List<object>)idx["glyphs"]) d[(int)(double)g["gid"]] = g;
        return d;
    }

    // ---- drawing ----
    static void AddQuad(List<Vtx> v, int loc, Ext e, float ox, float oy, float aex, float aey)
    {
        float yt = e.yb, yb = e.yb + e.h;   // hb extents: y_bearing is the top, height is negative
        if (yb > yt) { var t = yb; yb = yt; yt = t; }
        v.Add(new Vtx { x0 = e.xb, yb = yb, x1 = e.xb + e.w, yt = yt, aex = aex, aey = aey, aox = ox, aoy = oy, loc = (uint)loc });
    }
    static void Draw(Inst inst, List<Vtx> verts, RenderTexture rt, float k, float angDeg, int pass, Color clear)
    {
        float a = angDeg * Mathf.Deg2Rad;
        var qb = new ComputeBuffer(verts.Count, 48, ComputeBufferType.Structured); qb.SetData(verts);
        var prev = RenderTexture.active;
        Graphics.SetRenderTarget(rt);
        GL.Clear(false, true, clear);
        mat.SetBuffer("hb_gpu_atlas", inst.buf);
        mat.SetVector("_Geom", new Vector4(k, Mathf.Cos(a), Mathf.Sin(a), 0));
        mat.SetVector("_View", new Vector4(rt.width, rt.height, 0, 0));
        mat.SetBuffer("_Quads", qb);
        if (!mat.SetPass(pass)) throw new Exception("SetPass failed for pass " + pass);
        Graphics.DrawProceduralNow(MeshTopology.Triangles, 6, verts.Count);
        RenderTexture.active = prev;
        qb.Release();
    }
    static float[] ReadRaw(RenderTexture rt)
    {
        var t = new Texture2D(rt.width, rt.height, TextureFormat.RFloat, false, true);
        var prev = RenderTexture.active; RenderTexture.active = rt;
        t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); t.Apply(false);
        RenderTexture.active = prev;
        var a = t.GetRawTextureData<float>().ToArray();
        UnityEngine.Object.DestroyImmediate(t);
        return a;
    }
    static Color32[] ReadDisp(RenderTexture rt)
    {
        var t = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false, false);
        var prev = RenderTexture.active; RenderTexture.active = rt;
        t.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0); t.Apply(false);
        RenderTexture.active = prev;
        var a = t.GetPixels32();
        UnityEngine.Object.DestroyImmediate(t);
        return a;
    }

    static int CellSide(List<Glyph> gl, float k)
    {
        float r = 0;
        foreach (var g in gl) for (int v = 0; v < 3; v++) if (g.has[v]) r = Mathf.Max(r, 0.5f * Mathf.Sqrt((float)g.ext[v].w * g.ext[v].w + (float)g.ext[v].h * g.ext[v].h));
        return Mathf.CeilToInt(2 * r * k) + 8;
    }
    // colVariant[c] says which of shipped(0), original-through-path(1), removed(2) goes into column c of each glyph's triple.
    static Batch Render(Inst inst, List<Glyph> gl, int[] colVariant, int C, int cols, float size, float angDeg, bool display)
    {
        float k = size / inst.face.upem;
        int rows = (gl.Count + cols - 1) / cols;
        var b = new Batch { C = C, cols = cols, W = cols * 3 * C, H = rows * C, cx = new float[gl.Count], cy = new float[gl.Count] };
        if (gl.Count < cols) b.W = gl.Count * 3 * C;
        if (b.W > 4096 || b.H > 4096) throw new Exception("render target too large " + b.W + "x" + b.H);
        var verts = new List<Vtx>(gl.Count * 12);
        for (int i = 0; i < gl.Count; i++)
        {
            var g = gl[i]; var an = g.Anchor;
            float aex = an.xb + an.w * 0.5f, aey = an.yb + an.h * 0.5f;
            b.cx[i] = (i % cols) * 3 * C; b.cy[i] = (i / cols) * C;
            for (int c = 0; c < 3; c++)
            {
                int v = colVariant[c];
                if (v < 0 || !g.has[v]) continue;
                float x0 = b.cx[i] + c * C, y0 = b.cy[i];
                AddQuad(verts, g.loc[v], g.ext[v], x0 + C / 2 + Sx, y0 + C / 2 + Sy, aex, aey);
            }
        }
        var rt = new RenderTexture(b.W, b.H, 0, display ? RenderTextureFormat.ARGB32 : RenderTextureFormat.RFloat, display ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear) { antiAliasing = 1 };
        rt.Create();
        if (verts.Count > 0) Draw(inst, verts, rt, k, angDeg, display ? 1 : 0, new Color(0.02f, 0.02f, 0.03f, 1));
        else { Graphics.SetRenderTarget(rt); GL.Clear(false, true, Color.black); }
        if (display) b.disp = ReadDisp(rt); else b.raw = ReadRaw(rt);
        rt.Release(); UnityEngine.Object.DestroyImmediate(rt);
        return b;
    }
    static int At(Batch b, float cellX, float cellY, int px, int py) { return ((int)cellY + py) * b.W + (int)cellX + px; }   // the readback is top-down: row 0 is object y 0

    static Row Stats(Batch b, int i, int[] colVariant)
    {
        int cs = Array.IndexOf(colVariant, 0), co = Array.IndexOf(colVariant, 1), cr = Array.IndexOf(colVariant, 2);
        var r = new Row();
        int C = b.C; float t4 = 4f / 255f, t8 = 8f / 255f, t16 = 16f / 255f;
        for (int py = 0; py < C; py++)
            for (int px = 0; px < C; px++)
            {
                float s = cs >= 0 ? b.raw[At(b, b.cx[i] + cs * C, b.cy[i], px, py)] : 0, o = co >= 0 ? b.raw[At(b, b.cx[i] + co * C, b.cy[i], px, py)] : 0, m = cr >= 0 ? b.raw[At(b, b.cx[i] + cr * C, b.cy[i], px, py)] : 0;
                float d = m - s, ad = Mathf.Abs(d);
                if (ad > r.max) r.max = ad;
                if (d > r.pos) r.pos = d;
                if (d < r.neg) r.neg = d;
                if (ad >= t4) r.n4++;
                if (ad >= t8) r.n8++;
                if (ad >= t16) r.n16++;
                if (co >= 0) { r.orMax = Mathf.Max(r.orMax, Mathf.Abs(m - o)); r.soMax = Mathf.Max(r.soMax, Mathf.Abs(o - s)); }
            }
        return r;
    }

    // ---- PNG (no image module needed) ----
    static uint[] crcT;
    static uint Crc(byte[] d, int o, int n, uint c = 0xFFFFFFFFu)
    {
        if (crcT == null) { crcT = new uint[256]; for (uint i = 0; i < 256; i++) { uint v = i; for (int j = 0; j < 8; j++) v = (v & 1) != 0 ? 0xEDB88320u ^ (v >> 1) : v >> 1; crcT[i] = v; } }
        for (int i = 0; i < n; i++) c = crcT[(c ^ d[o + i]) & 0xFF] ^ (c >> 8);
        return c;
    }
    static void Chunk(Stream s, string type, byte[] data)
    {
        var len = BitConverter.GetBytes((uint)data.Length); Array.Reverse(len); s.Write(len, 0, 4);
        var td = new byte[4 + data.Length]; Encoding.ASCII.GetBytes(type, 0, 4, td, 0); Array.Copy(data, 0, td, 4, data.Length);
        s.Write(td, 0, td.Length);
        var crc = BitConverter.GetBytes(Crc(td, 0, td.Length) ^ 0xFFFFFFFFu); Array.Reverse(crc); s.Write(crc, 0, 4);
    }
    // top-down RGBA rows
    static void WritePng(string path, Color32[] topDown, int w, int h)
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
    static void SavePng(string path, Color32[] topDown, int W, int H, int maxUp = 8)
    {
        int u = Mathf.Clamp(1600 / Mathf.Max(W, 1), 1, maxUp);
        while (W * u > 8000 || H * u > 8000) u--;
        var td = new Color32[W * u * H * u];
        for (int y = 0; y < H * u; y++) { int sy = y / u; for (int x = 0; x < W * u; x++) td[y * W * u + x] = topDown[sy * W + x / u]; }
        WritePng(path, td, W * u, H * u);
    }

    // ---- sheets: original | removed | |delta| x8 for each glyph ----
    static void Sheet(Inst inst, List<Glyph> gl, int size, float ang, string file)
    {
        if (gl.Count == 0) return;
        float k = (float)size / inst.face.upem;
        int C = CellSide(gl, k);
        int cols = Mathf.Max(1, Mathf.Min(6, 4096 / (3 * C)));
        while ((gl.Count + cols - 1) / cols * C > 4096 && gl.Count > 1) gl = gl.GetRange(0, gl.Count - 1);
        var vs = new[] { 0, 2, -1 };
        var raw = Render(inst, gl, vs, C, cols, size, ang, false);
        var dsp = Render(inst, gl, vs, C, cols, size, ang, true);
        var img = dsp.disp;
        for (int i = 0; i < gl.Count; i++)
            for (int py = 0; py < C; py++)
                for (int px = 0; px < C; px++)
                {
                    float d = Mathf.Abs(raw.raw[At(raw, raw.cx[i] + C, raw.cy[i], px, py)] - raw.raw[At(raw, raw.cx[i], raw.cy[i], px, py)]);
                    byte v = (byte)Mathf.Clamp(Mathf.RoundToInt(d * 8 * 255), 0, 255);
                    img[At(dsp, dsp.cx[i] + 2 * C, dsp.cy[i], px, py)] = new Color32(v, v, v, 255);
                }
        SavePng(Path.Combine(outDir, "captures", file + ".png"), img, dsp.W, dsp.H);
        var sb = new StringBuilder("row-major glyphs (original | removed | delta x8), " + cols + " per row, " + size + " px, rotation " + ang + "\n");
        for (int i = 0; i < gl.Count; i++) sb.Append(i / cols).Append(' ').Append(i % cols).Append(' ').Append(gl[i].id).Append(' ').Append(gl[i].name).Append('\n');
        File.WriteAllText(Path.Combine(outDir, "captures", file + ".txt"), sb.ToString());
    }

    // ---- a configuration: all glyphs at one size and rotation ----
    class Config { public List<string> specks = new List<string>(); public string inst; public int size, rot, C; public List<Row> rows = new List<Row>(); public Dictionary<int, Row> byId = new Dictionary<int, Row>(); public float bInterior, rInterior; }

    static Config RunConfig(Inst inst, List<Glyph> gl, int size, int rot)
    {
        var cfg = new Config { inst = inst.label, size = size, rot = rot };
        float k = (float)size / inst.face.upem;
        int C = CellSide(gl, k); cfg.C = C;
        int cols = Mathf.Max(1, 4096 / (3 * C)), maxRows = 4096 / C, per = cols * maxRows;
        var vs = new[] { 0, 1, 2 };
        for (int s0 = 0; s0 < gl.Count; s0 += per)
        {
            var part = gl.GetRange(s0, Mathf.Min(per, gl.Count - s0));
            var b = Render(inst, part, vs, C, cols, size, rot, false);
            for (int i = 0; i < part.Count; i++)
            {
                var r = Stats(b, i, vs); r.id = part[i].id;
                cfg.rows.Add(r); cfg.byId[r.id] = r;
                if (part[i].name == "ctrl-b-cancel-opposite-wound") Interior(b, i, part[i], k, rot, cfg);
                if (r.max > 0.1f) Specks(b, i, part[i], k, rot, cfg);
            }
        }
        return cfg;
    }
    // Where the shipped and removed renders differ by more than 0.1: em position of the pixel centre and the three coverages.
    static void Specks(Batch b, int i, Glyph g, float k, float rotDeg, Config cfg)
    {
        float a = rotDeg * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a), C = b.C;
        var an = g.Anchor; float aex = an.xb + an.w * 0.5f, aey = an.yb + an.h * 0.5f;
        int n = 0;
        for (int py = 0; py < b.C && n < 6; py++)
            for (int px = 0; px < b.C && n < 6; px++)
            {
                float sv = b.raw[At(b, b.cx[i], b.cy[i], px, py)], ov = b.raw[At(b, b.cx[i] + C, b.cy[i], px, py)], rv = b.raw[At(b, b.cx[i] + 2 * C, b.cy[i], px, py)];
                if (Mathf.Abs(rv - sv) <= 0.1f) continue;
                float dx = px + 0.5f - (C / 2 + Sx), dy = py + 0.5f - (C / 2 + Sy);
                float ex = aex + (c * dx + s * dy) / k, ey = aey - (-s * dx + c * dy) / k;
                cfg.specks.Add("[" + g.id + "," + F(ex) + "," + F(ey) + "," + F(sv) + "," + F(ov) + "," + F(rv) + "]"); n++;
            }
    }
    // Coverage of the cancelled interior of control (b), by inverse mapping pixel centres to em space.
    static void Interior(Batch b, int i, Glyph g, float k, float rotDeg, Config cfg)
    {
        float a = rotDeg * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a), C = b.C;
        var an = g.Anchor; float aex = an.xb + an.w * 0.5f, aey = an.yb + an.h * 0.5f;
        for (int py = 0; py < b.C; py++)
            for (int px = 0; px < b.C; px++)
            {
                float dx = px + 0.5f - (C / 2 + Sx), dy = py + 0.5f - (C / 2 + Sy);
                float ex = aex + (c * dx + s * dy) / k, ey = aey - (-s * dx + c * dy) / k;
                if (ex < 850 || ex > 1150 || ey < 850 || ey > 1150) continue;   // inside the overlap 750..1250 (sketch 300..500 at 2.5x), inset 100 units
                cfg.bInterior = Mathf.Max(cfg.bInterior, b.raw[At(b, b.cx[i], b.cy[i], px, py)]);
                cfg.rInterior = Mathf.Max(cfg.rInterior, b.raw[At(b, b.cx[i] + 2 * C, b.cy[i], px, py)]);
            }
    }

    static float Key(Row r) { return r.n8 + r.max; }   // worst-first ordering: pixels moved by 8/255 or more, then the largest pixel
    static string Pct(List<float> sorted, float p) { return sorted.Count == 0 ? "0" : F(sorted[Mathf.Min(sorted.Count - 1, (int)(p * sorted.Count))]); }

    // ---- paragraph ----
    static string Paragraph(Inst inst, int size)
    {
        string text = File.ReadAllText(Path.Combine(Directory.GetCurrentDirectory(), "..", "data", "paragraph.txt")).Replace("\r", "");
        var lines = text.Split('\n'); float k = (float)size / inst.face.upem;
        var gl = new List<List<KeyValuePair<Glyph, float>>>(); float maxW = 0;
        foreach (var ln in lines)
        {
            if (ln.Length == 0) { gl.Add(new List<KeyValuePair<Glyph, float>>()); continue; }
            var gids = new uint[ln.Length * 2 + 8]; var adv = new int[gids.Length];
            int n = inst.face.Shape(ln, gids, adv);
            var l = new List<KeyValuePair<Glyph, float>>(); float pen = 0;
            for (int i = 0; i < n; i++) { l.Add(new KeyValuePair<Glyph, float>(inst.byId[(int)gids[i]], pen)); pen += adv[i] * k; }
            maxW = Mathf.Max(maxW, pen); gl.Add(l);
        }
        int W = Mathf.CeilToInt(maxW) + 24, lineH = Mathf.CeilToInt(size * 1.4f), H = lineH * gl.Count + 16;
        var outRows = new StringBuilder();
        float[][] rawv = new float[2][];
        for (int pass = 0; pass < 2; pass++)
            foreach (bool display in new[] { false, true })
            {
                int variant = pass == 0 ? 0 : 2;
                var verts = new List<Vtx>();
                for (int li = 0; li < gl.Count; li++)
                    foreach (var kv in gl[li])
                        if (kv.Key.has[variant]) AddQuad(verts, kv.Key.loc[variant], kv.Key.ext[variant], 12 + kv.Value, 8 + (li + 1) * lineH - size * 0.3f, 0, 0);
                var rt = new RenderTexture(W, H, 0, display ? RenderTextureFormat.ARGB32 : RenderTextureFormat.RFloat, display ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                rt.Create();
                Draw(inst, verts, rt, k, 0, display ? 1 : 0, new Color(0.02f, 0.02f, 0.03f, 1));
                if (display) SavePng(Path.Combine(outDir, "captures", "paragraph-" + size + "-" + (pass == 0 ? "original" : "removed") + ".png"), ReadDisp(rt), W, H, 2);
                else rawv[pass] = ReadRaw(rt);
                rt.Release(); UnityEngine.Object.DestroyImmediate(rt);
            }
        float mx = 0; int n4 = 0, n8 = 0, n16 = 0;
        for (int i = 0; i < rawv[0].Length; i++) { float d = Mathf.Abs(rawv[1][i] - rawv[0][i]); mx = Mathf.Max(mx, d); if (d >= 4f / 255) n4++; if (d >= 8f / 255) n8++; if (d >= 16f / 255) n16++; }
        // Attribute the differing pixels to the glyph instance whose box holds them: the flagged glyphs against the rest.
        var fl = new List<float>(); var un = new List<float>();
        for (int li = 0; li < gl.Count; li++)
            foreach (var kv in gl[li])
            {
                var g = kv.Key; if (!g.has[0] && !g.has[2]) continue;
                var e = g.has[0] ? g.ext[0] : g.ext[2];
                int x0 = Mathf.FloorToInt(12 + kv.Value + k * e.xb) - 1, x1 = Mathf.CeilToInt(12 + kv.Value + k * (e.xb + e.w)) + 1;
                float base_ = 8 + (li + 1) * lineH - size * 0.3f;
                int y0 = Mathf.FloorToInt(base_ - k * Mathf.Max(e.yb, e.yb + e.h)) - 1, y1 = Mathf.CeilToInt(base_ - k * Mathf.Min(e.yb, e.yb + e.h)) + 1, c = 0;
                for (int y = Mathf.Max(0, y0); y < Mathf.Min(H, y1); y++) for (int x = Mathf.Max(0, x0); x < Mathf.Min(W, x1); x++) if (Mathf.Abs(rawv[1][y * W + x] - rawv[0][y * W + x]) >= 8f / 255) c++;
                (g.flagged ? fl : un).Add(c);
            }
        fl.Sort(); un.Sort();
        Func<List<float>, string> sum = l => "{\"instances\":" + l.Count + ",\"px_ge_8_255_total\":" + F(l.Sum()) + ",\"per_instance_median\":" + Pct(l, 0.5f) + ",\"per_instance_p99\":" + Pct(l, 0.99f) + ",\"per_instance_max\":" + (l.Count > 0 ? F(l[l.Count - 1]) : "0") + "}";
        return "{\"size\":" + size + ",\"width\":" + W + ",\"height\":" + H + ",\"max_delta\":" + F(mx) + ",\"px_ge_4_255\":" + n4 + ",\"px_ge_8_255\":" + n8 + ",\"px_ge_16_255\":" + n16 + ",\"flagged_glyph_instances\":" + sum(fl) + ",\"unflagged_glyph_instances\":" + sum(un) + "}";
    }

    // ---- the run ----
    public static void Run()
    {
        int code = 0;
        try { RunInner(); }
        catch (Exception e) { Debug.LogError("HARM FAILED " + e); code = 1; }
        EditorApplication.Exit(code);
    }

    static void RunInner()
    {
        outDir = Setup.Arg("-harmOut");
        Directory.CreateDirectory(Path.Combine(outDir, "captures"));
        dataDir = Path.Combine(Directory.GetCurrentDirectory(), "GeneratedData");
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) throw new Exception("device is " + SystemInfo.graphicsDeviceType);
        if (QualitySettings.activeColorSpace != ColorSpace.Linear) throw new Exception("colour space is " + QualitySettings.activeColorSpace);
        Debug.Log("HARM device=" + SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName + " colorSpace=" + QualitySettings.activeColorSpace + " unity=" + Application.unityVersion);
        var sh = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/HbGpuDraw.shader");
        mat = new Material(sh);
        Gpu("run start");
        var total = Stopwatch.StartNew();
        string dll = Path.Combine(dataDir, "aetheria_text_probe.dll");
        Atp.Load(dll);
        var ttf = File.ReadAllBytes(Path.Combine(dataDir, "Krypton.ttf"));
        var insts = new List<Inst>();
        foreach (var label in new[] { "default", "wght-max" })
        {
            var face = new Atp.Face(ttf);
            if (label == "wght-max") { float mx; if (!face.WghtMax(out mx)) throw new Exception("no wght axis"); face.Variations(new[] { 0x77676874u }, new[] { mx }); }
            var inst = Build(label, face);
            insts.Add(inst);
            Debug.Log("HARM built " + label + ": " + inst.glyphs.Count + " glyphs, atlas " + inst.atlasBytes + " blob bytes, " + inst.encodeSeconds.ToString("0.0") + " s");
        }
        var sbOut = new StringBuilder();
        sbOut.Append("{\n\"unity\":" + Q(Application.unityVersion) + ",\"graphics_device\":" + Q(SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName) + ",\"color_space\":" + Q(QualitySettings.activeColorSpace.ToString()));
        sbOut.Append(",\n\"dll_sha256\":" + Q(Hex(SHA256.Create().ComputeHash(File.ReadAllBytes(dll)))) + ",\"krypton_sha256\":" + Q(Hex(SHA256.Create().ComputeHash(ttf))));
        sbOut.Append(",\n\"hlsl_sha256\":{");
        var hl = Directory.GetFiles(Path.Combine(Directory.GetCurrentDirectory(), "Assets", "Generated", "hlsl"), "*.hlsl"); Array.Sort(hl);
        for (int i = 0; i < hl.Length; i++) sbOut.Append((i > 0 ? "," : "") + Q(Path.GetFileName(hl[i])) + ":" + Q(Hex(SHA256.Create().ComputeHash(File.ReadAllBytes(hl[i])))));
        sbOut.Append("},\n\"sizes_px\":[12,16,24,48],\"rotations_deg\":[0,15,45],\"large_size_px\":400,\"subpixel_origin\":[" + F(Sx) + "," + F(Sy) + "]");
        sbOut.Append(",\n\"row_columns\":[\"id\",\"max_abs_delta\",\"max_pos\",\"max_neg\",\"px_ge_4_255\",\"px_ge_8_255\",\"px_ge_16_255\",\"removed_vs_original_path_max\",\"original_path_vs_shipped_max\"]");

        var cfgJson = new StringBuilder(); var tests = new StringBuilder();
        var ctrlBy = new Dictionary<int, float[]>();
        var worst24 = new Dictionary<string, Dictionary<int, float>>();   // instance -> id -> max delta at 24 px over rotations
        float pathFeedMax = 0; int blobEqual = 0, blobsCompared = 0;
        foreach (var inst in insts)
        {
            var cm = new List<Glyph>(); foreach (var g in inst.glyphs) if (g.cmap && (g.has[0] || g.has[2])) cm.Add(g);
            if (inst.label == "default") { foreach (var g in cm) if (g.has[0] && g.has[1]) { blobsCompared++; if (g.blobEqual) blobEqual++; } }
            var all = new List<Glyph>(cm); foreach (var g in inst.glyphs) if (g.ctrl) all.Add(g);
            var named = new List<Glyph>(); foreach (var n in new[] { "A", "Aacute" }) foreach (var g in cm) if (g.name == n) named.Add(g);
            foreach (var g in inst.glyphs) if (g.ctrl) named.Add(g);
            worst24[inst.label] = new Dictionary<int, float>();
            foreach (int size in Sizes)
                foreach (int rot in Rots)
                {
                    Gpu(inst.label + " " + size + "px r" + rot + " before");
                    var sw = Stopwatch.StartNew();
                    var cfg = RunConfig(inst, inst.label == "default" ? all : cm, size, rot);
                    Gpu(inst.label + " " + size + "px r" + rot + " after");
                    // Noise, controls, floor. A glyph's reading is the number of pixels whose |delta| is at least 8/255: the largest single
                    // pixel is moved by up to 0.5 by pixel-aligned corners whenever the outline is segmented differently, overlap or not.
                    var un = new List<float>(); var fl = new List<float>(); var unA = new List<float>(); var flA = new List<float>(); int flag = 0, above = 0, oppoAbove = 0, oppo = 0, unAbove = 0;
                    float noise = 0, noiseN = 0;
                    foreach (var g in cm) { var r = cfg.byId[g.id]; (g.flagged ? flA : unA).Add(r.max); if (!g.flagged) { un.Add(r.n8); noiseN = Mathf.Max(noiseN, r.n8); noise = Mathf.Max(noise, r.max); } if (r.soMax > pathFeedMax && inst.label == "default") pathFeedMax = r.soMax; }
                    un.Sort();
                    int key = size * 100 + rot;
                    if (inst.label == "default")
                    {
                        float sm = 0, sn = 0, cm2 = 0, cn = 0, nm = 0, nn = 0;
                        foreach (var g in inst.glyphs) if (g.ctrl) { var r = cfg.byId[g.id]; if (g.name.StartsWith("ctrl-a")) { sm = r.max; sn = r.n8; } else if (g.name.StartsWith("ctrl-b")) { cm2 = r.max; cn = r.n8; } else { nm = r.max; nn = r.n8; } }
                        ctrlBy[key] = new[] { sm, sn, cm2, cn, nm, nn, cfg.bInterior, cfg.rInterior };
                    }
                    var cr = ctrlBy[key];
                    float seam = cr[0], seamN = cr[1];
                    float noiseEffN = Mathf.Max(noiseN, 1f);
                    float floor = Mathf.Sqrt(noiseEffN * Mathf.Max(seamN, 1f));
                    bool sepOk = floor / noiseEffN >= 1.2f && seamN / floor >= 1.2f;
                    foreach (var g in cm)
                    {
                        var r = cfg.byId[g.id];
                        worst24[inst.label][g.id] = Mathf.Max(worst24[inst.label].ContainsKey(g.id) ? worst24[inst.label][g.id] : 0, size == 24 ? Key(r) : 0);
                        if (g.oppo) oppo++;
                        if (g.flagged) { flag++; fl.Add(r.n8); if (r.n8 > floor) { above++; if (g.oppo) oppoAbove++; } }
                        else if (r.n8 > floor) unAbove++;
                    }
                    fl.Sort(); unA.Sort(); flA.Sort();
                    cfgJson.Append(cfgJson.Length > 0 ? ",\n" : "").Append("{\"instance\":" + Q(inst.label) + ",\"size\":" + size + ",\"rotation\":" + rot + ",\"cell_px\":" + cfg.C + ",\"seconds\":" + F((float)sw.Elapsed.TotalSeconds));
                    cfgJson.Append(",\"reading\":\"pixels with |delta| >= 8/255 per glyph\",\"noise_unflagged_max_px\":" + F(noiseN) + ",\"noise_unflagged_p99_px\":" + Pct(un, 0.99f) + ",\"noise_unflagged_max_abs_delta\":" + F(noise));
                    cfgJson.Append(",\"max_abs_delta_unflagged_p50_p99\":[" + Pct(unA, 0.5f) + "," + Pct(unA, 0.99f) + "],\"max_abs_delta_flagged_p50_p90_p99\":[" + Pct(flA, 0.5f) + "," + Pct(flA, 0.9f) + "," + Pct(flA, 0.99f) + "]");
                    cfgJson.Append(",\"seam_ctrl_a_px\":" + F(seamN) + ",\"seam_ctrl_a_max_abs_delta\":" + F(seam) + ",\"cancel_ctrl_b_px\":" + F(cr[3]) + ",\"cancel_ctrl_b_max_abs_delta\":" + F(cr[2]) + ",\"null_ctrl_c_px\":" + F(cr[5]) + ",\"null_ctrl_c_max_abs_delta\":" + F(cr[4]));
                    cfgJson.Append(",\"ctrl_b_interior_shipped_max\":" + F(cr[6]) + ",\"ctrl_b_interior_removed_max\":" + F(cr[7]));
                    cfgJson.Append(",\"floor_px\":" + F(floor) + ",\"floor_over_noise\":" + F(floor / noiseEffN) + ",\"seam_over_floor\":" + F(seamN / Mathf.Max(floor, 1e-9f)) + ",\"separation_ok\":" + (sepOk ? "true" : "false"));
                    cfgJson.Append(",\"flagged_glyphs\":" + flag + ",\"flagged_above_floor\":" + above + ",\"flagged_median_px\":" + Pct(fl, 0.5f) + ",\"flagged_p90_px\":" + Pct(fl, 0.9f) + ",\"flagged_max_px\":" + (fl.Count > 0 ? F(fl[fl.Count - 1]) : "0") + ",\"unflagged_above_floor\":" + unAbove + ",\"opposite_partial_glyphs\":" + oppo + ",\"opposite_partial_above_floor\":" + oppoAbove);
                    cfgJson.Append(",\"specks_id_x_y_shipped_origpath_removed\":[" + string.Join(",", cfg.specks.GetRange(0, Mathf.Min(300, cfg.specks.Count)).ToArray()) + "]");
                    cfgJson.Append(",\"rows\":[");
                    for (int i = 0; i < cfg.rows.Count; i++) { var r = cfg.rows[i]; cfgJson.Append(i > 0 ? "," : "").Append("[" + r.id + "," + F(r.max) + "," + F(r.pos) + "," + F(r.neg) + "," + r.n4 + "," + r.n8 + "," + r.n16 + "," + F(r.orMax) + "," + F(r.soMax) + "]"); }
                    cfgJson.Append("]}");
                    Debug.Log("HARM " + inst.label + " " + size + "px r" + rot + ": noise_px " + F(noiseN) + " seam_px " + F(seamN) + " floor_px " + F(floor) + " sep_ok " + sepOk + " flagged above floor " + above + "/" + flag + " (" + sw.Elapsed.TotalSeconds.ToString("0.0") + " s)");
                    // sheets: the 24 worst flagged by this configuration's delta
                    var fg = new List<Glyph>(); foreach (var g in cm) if (g.flagged) fg.Add(g);
                    fg.Sort((x, y) => Key(cfg.byId[y.id]).CompareTo(Key(cfg.byId[x.id])));
                    Sheet(inst, fg.GetRange(0, Mathf.Min(24, fg.Count)), size, rot, "worst24-" + inst.label + "-" + size + "px-r" + rot);
                    Sheet(inst, named, size, rot, "named-" + inst.label + "-" + size + "px-r" + rot);
                }
        }
        // 400 px: the 64 worst glyphs at 24 px plus the named ones
        var big = new StringBuilder();
        foreach (var inst in insts)
        {
            var cm = new List<Glyph>(); foreach (var g in inst.glyphs) if (g.cmap && (g.has[0] || g.has[2]) && Mathf.Abs(g.Anchor.w) <= 2400 && Mathf.Abs(g.Anchor.h) <= 2400) cm.Add(g);   // a 400 px cell must fit the 4096 target
            cm.Sort((x, y) => worst24[inst.label][y.id].CompareTo(worst24[inst.label][x.id]));
            var set = cm.GetRange(0, 64);
            foreach (var n in new[] { "A", "Aacute" }) foreach (var g in cm) if (g.name == n && !set.Contains(g)) set.Add(g);
            var named = new List<Glyph>(); foreach (var g in set) if (g.name == "A" || g.name == "Aacute") named.Add(g);
            if (inst.label == "default") foreach (var g in inst.glyphs) if (g.ctrl) { set.Add(g); named.Add(g); }
            foreach (int rot in Rots)
            {
                Gpu(inst.label + " 400px r" + rot + " before");
                var cfg = RunConfig(inst, set, 400, rot);
                Gpu(inst.label + " 400px r" + rot + " after");
                big.Append(big.Length > 0 ? ",\n" : "").Append("{\"instance\":" + Q(inst.label) + ",\"size\":400,\"rotation\":" + rot + ",\"cell_px\":" + cfg.C + ",\"ctrl_b_interior_shipped_max\":" + F(cfg.bInterior) + ",\"ctrl_b_interior_removed_max\":" + F(cfg.rInterior) + ",\"rows\":[");
                for (int i = 0; i < cfg.rows.Count; i++) { var r = cfg.rows[i]; big.Append(i > 0 ? "," : "").Append("[" + r.id + "," + F(r.max) + "," + F(r.pos) + "," + F(r.neg) + "," + r.n4 + "," + r.n8 + "," + r.n16 + "," + F(r.orMax) + "," + F(r.soMax) + "]"); }
                big.Append("]}");
                var worst = new List<Glyph>(); foreach (var g in set) if (!g.ctrl) worst.Add(g);
                worst.Sort((x, y) => Key(cfg.byId[y.id]).CompareTo(Key(cfg.byId[x.id])));
                Sheet(inst, worst.GetRange(0, 8), 400, rot, "worst8-" + inst.label + "-400px-r" + rot);
                Sheet(inst, named, 400, rot, "named-" + inst.label + "-400px-r" + rot);
            }
        }
        // paragraph at 12 and 16 px
        var par = new StringBuilder();
        foreach (int size in new[] { 12, 16 }) par.Append(par.Length > 0 ? "," : "").Append(Paragraph(insts[0], size));
        Gpu("run end");
        // glyph names for the rows
        var names = new StringBuilder("{");
        bool first = true;
        foreach (var g in insts[0].glyphs) if (g.cmap || g.ctrl) { names.Append(first ? "" : ",").Append("\"" + g.id + "\":[" + Q(g.name) + "," + (g.flagged ? 1 : 0) + "," + (g.oppo ? 1 : 0) + "]"); first = false; }
        names.Append("}");
        sbOut.Append(",\n\"path_feed\":{\"cmap_glyphs_with_both_blobs\":" + blobsCompared + ",\"blobs_byte_equal\":" + blobEqual + ",\"max_rendered_delta_default_instance\":" + F(pathFeedMax) + ",\"tolerance\":" + F(1f / 1024f) + "}");
        sbOut.Append(",\n\"glyph_names_flagged_oppo\":" + names);
        sbOut.Append(",\n\"gpu_samples\":[" + string.Join(",\n", gpuSamples.ToArray()) + "]");
        sbOut.Append(",\n\"paragraph\":[" + par + "]");
        sbOut.Append(",\n\"configs\":[\n" + cfgJson + "\n]");
        sbOut.Append(",\n\"large\":[\n" + big + "\n]");
        sbOut.Append(",\n\"total_seconds\":" + F((float)total.Elapsed.TotalSeconds) + "\n}\n");
        File.WriteAllText(Path.Combine(outDir, "gpu-overlap.json"), sbOut.ToString());
        Debug.Log("HARM DONE " + total.Elapsed.TotalSeconds.ToString("0") + " s");
    }
    static string Hex(byte[] b) { var s = new StringBuilder(); foreach (var x in b) s.Append(x.ToString("x2")); return s.ToString(); }
}
