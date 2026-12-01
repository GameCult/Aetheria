// GPU time per frame for four hb-gpu loads on this machine's GPU (Starfire's GTX 1070): small text against TMP, giant glyphs,
// every glyph animating wght/wdth/slnt through a snapped, budgeted encode cache at three steps, and a Twemoji line through the
// paint shader. Numbers and captures only; nothing here decides anything. Glyphs encode as shipped.
// Run: Unity -batchmode -force-d3d11 -projectPath <this dir> -executeMethod GpuLoads.Run -loadsOut <dir> [-loadsOnly calib,load1,...]
// Inputs (copied by Setup): GeneratedData/aetheria_text_probe.dll, atp_gpu_timer.dll, Krypton.ttf, Twemoji.ttf, ../data/*.txt.
// GPU time: D3D11 timestamp queries issued by atp_gpu_timer.dll through CommandBuffer.IssuePluginEventAndData (main thread).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TMPro;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

[StructLayout(LayoutKind.Sequential)] struct I4 { public int x, y, z, w; }

public static class GpuLoads
{
    const int W = 1920, H = 1080;
    const long Budget = 256L << 20;                       // atlas bytes (GPU side, 16 B per texel)
    static readonly Color Ground = new Color(0.02f, 0.02f, 0.03f, 1);   // part 1's ground
    static readonly Vector4 White = new Vector4(1, 1, 1, 1), Black = new Vector4(0, 0, 0, 1);

    // ---- timer plugin ----
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string p);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr m, string n);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr CbD();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ReadD(int slot, out ulong ticks, out ulong freq, out int disjoint);
    static IntPtr tcb; static ReadD timerRead;

    static string outDir, dataDir, projDir;
    static Material mDraw, mPaint, mCalib;
    static RenderTexture rt, rtF;
    static readonly List<string> smi = new List<string>();
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string F(double v) { return v.ToString("0.#####", Inv); }
    static string Q(string s) { return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""; }
    static string Hex(byte[] b) { var s = new StringBuilder(); foreach (var x in b) s.Append(x.ToString("x2")); return s.ToString(); }
    static string Sha(string path) { using (var h = SHA256.Create()) return Hex(h.ComputeHash(File.ReadAllBytes(path))); }
    static void Smi(string label) { var r = ProbeKit.Nvsmi(); smi.Add("{\"label\":" + Q(label) + ",\"util_pct_mem_mib_driver_name\":" + Q(r) + "}"); Debug.Log("GPU " + label + ": " + r); }

    static double Med(List<double> l) { return Pct(l, 0.5); }
    static double Pct(List<double> l, double p) { if (l.Count == 0) return 0; var s = l.OrderBy(v => v).ToList(); return s[Math.Min(s.Count - 1, (int)(p * s.Count))]; }

    // ---- sampling ----
    class Sm { public double gpu, wall, rec; public bool bad; }
    static readonly Stopwatch sw = new Stopwatch();

    static Sm Sample(RenderTexture target, Action<CommandBuffer> body, bool closedEarly = false, Action render = null)
    {
        var cb = new CommandBuffer();
        cb.SetRenderTarget(target); cb.ClearRenderTarget(false, true, Ground);
        sw.Restart();
        cb.IssuePluginEventAndData(tcb, 1, IntPtr.Zero);
        if (closedEarly) cb.IssuePluginEventAndData(tcb, 2, IntPtr.Zero);
        if (body != null) body(cb);
        if (render != null) { Graphics.ExecuteCommandBuffer(cb); cb.Clear(); cb.SetRenderTarget(target); render(); }   // begin event first, then the camera, then the end events
        if (!closedEarly) cb.IssuePluginEventAndData(tcb, 2, IntPtr.Zero);
        cb.IssuePluginEventAndData(tcb, 3, IntPtr.Zero);
        var s = new Sm { rec = sw.Elapsed.TotalMilliseconds };
        if (render == null) sw.Restart();
        Graphics.ExecuteCommandBuffer(cb);
        Read1(target);
        s.wall = sw.Elapsed.TotalMilliseconds;
        cb.Release();
        ulong ticks, freq; int dj;
        int ok = timerRead(0, out ticks, out freq, out dj);
        s.bad = ok == 0 || dj != 0 || freq == 0;
        s.gpu = freq == 0 ? 0 : ticks * 1000.0 / freq;
        return s;
    }
    static Texture2D one;
    static void Read1(RenderTexture target)
    {
        if (one == null) one = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
        var prev = RenderTexture.active; RenderTexture.active = target;
        one.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
        RenderTexture.active = prev;
    }

    // Clock pre-roll: the GPU idles at P8 (about 600 MHz) between bursts and reads 2-2.6x slow until it boosts (run 2 against run 3, same loads),
    // so every reading and every animated frame's pair starts after a short burst of heavy draws on the float target.
    static void Burn(double seconds)
    {
        var s = Stopwatch.StartNew();
        while (s.Elapsed.TotalSeconds < seconds) Sample(rtF, cb => DrawCalib(cb, 2048));
    }

    class Rd { public double gpu, p10, p90, empty, wall, emptyWall, cpu; public int dropped, n; public double tickMs; }
    static Rd Measure(RenderTexture target, Action<CommandBuffer> body, bool closedEarly = false, Action render = null)
    {
        Burn(0.6);
        for (int i = 0; i < 2; i++) { Sample(target, body, closedEarly, render); Sample(target, null); }
        var d = new List<double>(); var e = new List<double>(); var w = new List<double>(); var c = new List<double>(); var ew = new List<double>(); int dropped = 0;
        for (int i = 0; i < 21; i++)
        {
            Sm a, b;
            if (i % 2 == 0) { a = Sample(target, body, closedEarly, render); b = Sample(target, null); }
            else { b = Sample(target, null); a = Sample(target, body, closedEarly, render); }
            if (a.bad || b.bad) { dropped++; continue; }
            d.Add(a.gpu - b.gpu); e.Add(b.gpu); w.Add(a.wall); ew.Add(b.wall); c.Add(a.rec);
        }
        ulong ticks, freq; int dj; timerRead(0, out ticks, out freq, out dj);
        return new Rd { gpu = Med(d), p10 = Pct(d, 0.1), p90 = Pct(d, 0.9), empty = Med(e), wall = Med(w), emptyWall = Med(ew), cpu = Med(c), dropped = dropped, n = d.Count, tickMs = freq == 0 ? 0 : 1000.0 / freq };
    }
    static string RdJson(Rd r)
    {
        return "{\"gpu_ms_median\":" + F(r.gpu) + ",\"p10\":" + F(r.p10) + ",\"p90\":" + F(r.p90) + ",\"empty_ms_median\":" + F(r.empty) + ",\"wall_ms_median\":" + F(r.wall) + ",\"empty_wall_ms_median\":" + F(r.emptyWall)
            + ",\"record_cpu_ms_median\":" + F(r.cpu) + ",\"pairs_used\":" + r.n + ",\"disjoint_samples_dropped\":" + r.dropped + "}";
    }

    // ---- drawing ----
    static void DrawQ(CommandBuffer cb, Material m, int pass, ComputeBuffer atlas, ComputeBuffer quads, int n, float k, Vector4 tint)
    {
        var p = new MaterialPropertyBlock();
        p.SetBuffer("hb_gpu_atlas", atlas); p.SetBuffer("_Quads", quads);
        p.SetVector("_Geom", new Vector4(k, 1, 0, 0)); p.SetVector("_View", new Vector4(W, H, 0, 0)); p.SetVector("_Tint", tint);
        cb.DrawProcedural(Matrix4x4.identity, m, pass, MeshTopology.Triangles, 6, n, p);
    }
    static Vtx MkQuad(int loc, Ext e, float ox, float oy, float pad = 0)   // pad: box growth in font units
    {
        float yt = e.yb, yb = e.yb + e.h;   // hb extents: y_bearing is the top, height is negative
        if (yb > yt) { var t = yb; yb = yt; yt = t; }
        return new Vtx { x0 = e.xb - pad, yb = yb - pad, x1 = e.xb + e.w + pad, yt = yt + pad, aex = 0, aey = 0, aox = ox, aoy = oy, loc = (uint)loc };
    }
    static void AddQuad(List<Vtx> v, int loc, Ext e, float ox, float oy, float pad = 0) { v.Add(MkQuad(loc, e, ox, oy, pad)); }
    static ComputeBuffer Quads(List<Vtx> v) { var b = new ComputeBuffer(Math.Max(1, v.Count), 48, ComputeBufferType.Structured); if (v.Count > 0) b.SetData(v); return b; }

    class Blob { public int loc = -1, texels; public Ext ext; }
    static List<int> pack = new List<int>();
    static Blob PutPack(byte[] b, Ext e)
    {
        if (b.Length % 8 != 0) throw new Exception("blob is not whole texels");
        var r = new Blob { loc = pack.Count / 4, texels = b.Length / 8, ext = e };
        for (int i = 0; i < b.Length; i += 2) pack.Add(BitConverter.ToInt16(b, i));
        return r;
    }
    static ComputeBuffer PackBuffer() { var b = new ComputeBuffer(Math.Max(1, pack.Count / 4), 16, ComputeBufferType.Structured); if (pack.Count > 0) b.SetData(pack.ToArray()); return b; }

    // ---- readback and captures ----
    static Color32[] ReadRt(RenderTexture r)
    {
        var t = new Texture2D(r.width, r.height, TextureFormat.RGBA32, false, false);
        var prev = RenderTexture.active; RenderTexture.active = r;
        t.ReadPixels(new Rect(0, 0, r.width, r.height), 0, 0); t.Apply(false);
        RenderTexture.active = prev;
        var a = t.GetPixels32();
        UnityEngine.Object.DestroyImmediate(t);
        return a;
    }
    static Color32[] Crop4x(Color32[] full)   // the 480x270 top-left crop at 4x, nearest
    {
        var o = new Color32[W * H];
        for (int y = 0; y < 270; y++) for (int x = 0; x < 480; x++) { var c = full[y * W + x]; for (int dy = 0; dy < 4; dy++) for (int dx = 0; dx < 4; dx++) o[(y * 4 + dy) * W + x * 4 + dx] = c; }
        return o;
    }
    static void SaveFull(string name, Color32[] px) { ProbeKit.WritePng(Path.Combine(outDir, "captures", name + ".png"), px, W, H); }
    static void SaveBoth(string name, Color32[] px) { SaveFull(name, px); SaveFull(name + "-crop4x", Crop4x(px)); }
    static void Plain(Action<CommandBuffer> body, Action render = null)   // clear, draw, no timing
    {
        var cb = new CommandBuffer(); cb.SetRenderTarget(rt); cb.ClearRenderTarget(false, true, Ground);
        body(cb); Graphics.ExecuteCommandBuffer(cb); cb.Release();
        if (render != null) render();
    }

    // ---- shared inputs ----
    static byte[] kryptonBytes;
    static Atp.Face NewKrypton() { return new Atp.Face(kryptonBytes); }
    static void Shape(Atp.Face f, string s, out uint[] g, out int[] adv, out int n)
    {
        g = new uint[s.Length * 2 + 8]; adv = new int[g.Length]; n = f.Shape(s, g, adv);
    }
    static readonly uint Wght = 0x77676874u, Wdth = 0x77647468u, Slnt = 0x736C6E74u;

    // ---- the run ----
    public static void Run()
    {
        int code = 0;
        try { code = RunInner(); }
        catch (Exception e) { Debug.LogError("LOADS FAILED " + e); code = 1; }
        EditorApplication.Exit(code);
    }

    static readonly string[] PhaseOrder = { "versions", "calibration", "load1", "load2", "load4", "load3", "aetheria" };
    static HashSet<string> only;
    static bool Want(string p) { return only == null || only.Contains(p); }
    static void Part(string name, string json)
    {
        Directory.CreateDirectory(Path.Combine(outDir, "parts"));
        File.WriteAllText(Path.Combine(outDir, "parts", name + ".json"), json);
        Debug.Log("LOADS part " + name + " written (" + json.Length + " chars)");
    }
    static void Merge()
    {
        var sb = new StringBuilder("{\n");
        bool first = true;
        foreach (var p in PhaseOrder.Concat(new[] { "nvidia_smi" }))
        {
            var f = Path.Combine(outDir, "parts", p + ".json");
            if (!File.Exists(f)) continue;
            sb.Append(first ? "" : ",\n").Append(Q(p)).Append(":").Append(File.ReadAllText(f)); first = false;
        }
        sb.Append("\n}\n");
        File.WriteAllText(Path.Combine(outDir, "gpu-loads.json"), sb.ToString());
    }

    static int RunInner()
    {
        outDir = Setup.Arg("-loadsOut");
        var o = Setup.Arg("-loadsOnly"); if (o != null) only = new HashSet<string>(o.Split(','));
        Directory.CreateDirectory(Path.Combine(outDir, "captures"));
        projDir = Directory.GetCurrentDirectory(); dataDir = Path.Combine(projDir, "GeneratedData");
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) throw new Exception("device is " + SystemInfo.graphicsDeviceType);
        if (QualitySettings.activeColorSpace != ColorSpace.Linear) throw new Exception("colour space is " + QualitySettings.activeColorSpace);
        if (SystemInfo.renderingThreadingMode != UnityEngine.Rendering.RenderingThreadingMode.SingleThreaded) throw new Exception("threading is " + SystemInfo.renderingThreadingMode);
        Debug.Log("LOADS device=" + SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName + " colorSpace=" + QualitySettings.activeColorSpace + " threading=" + SystemInfo.renderingThreadingMode + " unity=" + Application.unityVersion);
        mDraw = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/HbGpuDraw.shader"));
        mPaint = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/HbGpuPaint.shader"));
        mCalib = new Material(AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/Calib.shader"));
        rt = new RenderTexture(W, H, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB); rt.Create();
        rtF = new RenderTexture(W, H, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear); rtF.Create();
        Smi("run start");

        string dll = Path.Combine(dataDir, "aetheria_text_probe.dll"), tdll = Path.Combine(dataDir, "atp_gpu_timer.dll");
        Atp.Load(dll);
        var tm = LoadLibraryW(tdll);
        if (tm == IntPtr.Zero) throw new Exception("timer LoadLibrary failed " + Marshal.GetLastWin32Error());
        var cbp = (CbD)Marshal.GetDelegateForFunctionPointer(GetProcAddress(tm, "atp_gpu_timer_callback"), typeof(CbD));
        timerRead = (ReadD)Marshal.GetDelegateForFunctionPointer(GetProcAddress(tm, "atp_gpu_timer_read"), typeof(ReadD));
        tcb = cbp();
        { var cb = new CommandBuffer(); cb.IssuePluginEventAndData(tcb, 0, rt.GetNativeTexturePtr()); Graphics.ExecuteCommandBuffer(cb); cb.Release(); }
        kryptonBytes = File.ReadAllBytes(Path.Combine(dataDir, "Krypton.ttf"));

        if (Want("versions")) Part("versions", Versions(dll, tdll));
        if (Want("calibration"))
        {
            bool ok; Part("calibration", Calibrate(out ok));
            if (!ok) { Smi("run end (calibration failed)"); Part("nvidia_smi", "[" + string.Join(",\n", smi.ToArray()) + "]"); Merge(); Debug.Log("LOADS CALIBRATION BOUND FAILED: stopping before the loads"); return 3; }
        }
        if (Want("load1")) { Smi("load1 before"); Part("load1", Load1()); Smi("load1 after"); }
        if (Want("load2")) { Smi("load2 before"); Part("load2", Load2()); Smi("load2 after"); }
        if (Want("load4")) { Smi("load4 before"); Part("load4", Load4()); Smi("load4 after"); }
        if (Want("load3")) { Smi("load3 before"); Part("load3", Load3()); Smi("load3 after"); }
        if (Want("aetheria")) { Smi("aetheria before"); Part("aetheria", Aeth()); Smi("aetheria after"); }
        Smi("run end");
        Part("nvidia_smi", "[" + string.Join(",\n", smi.ToArray()) + "]");
        Merge();
        Debug.Log("LOADS DONE");
        return 0;
    }

    static string Versions(string dll, string tdll)
    {
        var sb = new StringBuilder("{\"unity\":" + Q(Application.unityVersion) + ",\"graphics_device\":" + Q(SystemInfo.graphicsDeviceType + " " + SystemInfo.graphicsDeviceName) + ",\"color_space\":" + Q(QualitySettings.activeColorSpace.ToString())
            + ",\"rendering_threading_mode\":" + Q(SystemInfo.renderingThreadingMode.ToString()) + ",\"driver_and_utilization\":" + Q(ProbeKit.Nvsmi())
            + ",\"probe_dll_sha256\":" + Q(Sha(dll)) + ",\"timer_dll_sha256\":" + Q(Sha(tdll))
            + ",\"krypton_sha256\":" + Q(Sha(Path.Combine(dataDir, "Krypton.ttf"))) + ",\"twemoji_sha256\":" + Q(Sha(Path.Combine(dataDir, "Twemoji.ttf")))
            + ",\"target\":\"1920x1080 ARGB32 sRGB, linear colour space, ground (0.02,0.02,0.03)\",\"hlsl_sha256\":{");
        var hl = Directory.GetFiles(Path.Combine(projDir, "Assets", "Generated", "hlsl"), "*.hlsl"); Array.Sort(hl);
        for (int i = 0; i < hl.Length; i++) sb.Append((i > 0 ? "," : "") + Q(Path.GetFileName(hl[i])) + ":" + Q(Sha(hl[i])));
        sb.Append("},\"paint_output\":\"hb_gpu_paint returns premultiplied colour (acc = src + acc * (1 - src.a)); the paint display pass blends One OneMinusSrcAlpha\"");
        sb.Append(",\"draw_output\":\"hb_gpu_draw coverage; display pass blends SrcAlpha OneMinusSrcAlpha with a tint\"");
        sb.Append(",\"clock_preroll\":\"0.6 s of heavy Calib draws before every reading and 0.3 s before every load 3 frame pair (Burn): the GPU idles at P8 and reads 2-2.6x slow until it boosts\",\"bracket\":\"target cleared before event 1; the bracket holds the draws only; 21 interleaved load/empty pairs after 2 warm-ups\"}");
        return sb.ToString();
    }

    // ---- calibration ----
    static void DrawCalib(CommandBuffer cb, int n)
    {
        var p = new MaterialPropertyBlock(); p.SetInt("_Iters", n);
        cb.DrawProcedural(Matrix4x4.identity, mCalib, 0, MeshTopology.Triangles, 3, 1, p);
    }
    static string Calibrate(out bool ok)
    {
        int n = 64; Rd rn;
        var seq = new StringBuilder();
        while (true)
        {
            int nn = n;
            rn = Measure(rtF, cb => DrawCalib(cb, nn));
            seq.Append((seq.Length > 0 ? "," : "") + "{\"n\":" + n + ",\"gpu_ms\":" + F(rn.gpu) + "}");
            Debug.Log("CALIB N=" + n + " gpu_ms=" + F(rn.gpu) + " wall=" + F(rn.wall) + " empty=" + F(rn.empty));
            if (rn.gpu >= 2.0) break;
            n *= 2; if (n > (1 << 22)) throw new Exception("calibration never reached 2 ms");
        }
        int N = n;
        var r2 = Measure(rtF, cb => DrawCalib(cb, 2 * N));
        var mi = Measure(rtF, cb => DrawCalib(cb, N));                         // iters-ignored: the 2N draw uses N
        var mc = Measure(rtF, cb => DrawCalib(cb, N), true);                   // closed-early: event 2 before the draw
        double r = r2.gpu / rn.gpu, rMut = mi.gpu / rn.gpu;
        double m = rn.gpu / rn.wall, mMut = Math.Max(mc.gpu, mc.tickMs) / mc.wall;   // a zero mutant reading is one timer tick
        double rB = Math.Sqrt(r * rMut), mB = Math.Sqrt(m * mMut);
        double rS1 = r / rB, rS2 = rB / rMut, mS1 = m / mB, mS2 = mB / mMut;
        ok = r > rB && m > mB && rS1 >= 1.2 && rS2 >= 1.2 && mS1 >= 1.2 && mS2 >= 1.2;
        Debug.Log("CALIB r=" + F(r) + " rMut=" + F(rMut) + " bound=" + F(rB) + " | m=" + F(m) + " mMut=" + F(mMut) + " bound=" + F(mB) + " ok=" + ok);
        return "{\"n_doubling\":[" + seq + "],\"N\":" + N + ",\"T_N\":" + RdJson(rn) + ",\"T_2N\":" + RdJson(r2)
            + ",\"mutant_iters_ignored\":" + RdJson(mi) + ",\"mutant_closed_early\":" + RdJson(mc) + ",\"timer_tick_ms\":" + F(rn.tickMs)
            + ",\"r\":" + F(r) + ",\"r_mutant\":" + F(rMut) + ",\"r_bound\":" + F(rB) + ",\"r_separation_shipped_over_bound\":" + F(rS1) + ",\"r_separation_bound_over_mutant\":" + F(rS2)
            + ",\"m\":" + F(m) + ",\"m_mutant\":" + F(mMut) + ",\"m_bound\":" + F(mB) + ",\"m_separation_shipped_over_bound\":" + F(mS1) + ",\"m_separation_bound_over_mutant\":" + F(mS2)
            + ",\"definitions\":\"r = (T(2N)-empty)/(T(N)-empty); m = (T(N)-empty)/wall(N); bound = sqrt(shipped x mutant); zero mutant reading = one timer tick\",\"ok\":" + (ok ? "true" : "false") + "}";
    }

    // ---- load 1: small text, hb-gpu against TMP ----
    class Inst { public int gid, row; public float x; }
    static string Load1()
    {
        const float Size = 12f, Pitch = 14.4f; const int Rows = 75;
        var face = NewKrypton(); float k = Size / face.upem;
        uint[] g; int[] adv; int n;
        Shape(face, "M", out g, out adv, out n);
        int cols = (int)Math.Floor(W / (adv[0] * k));
        string para = File.ReadAllText(Path.Combine(projDir, "..", "data", "paragraph.txt")).Replace("\r", "").Replace('\n', ' ');
        var sbt = new StringBuilder(); while (sbt.Length < cols * Rows) sbt.Append(para);
        var rows = new string[Rows]; for (int r = 0; r < Rows; r++) rows[r] = sbt.ToString(r * cols, cols);
        // layout and encode (CPU numbers)
        var t0 = Stopwatch.StartNew();
        var insts = new List<Inst>(); var blobs = new Dictionary<int, Blob>(); pack = new List<int>(); int glyphs = 0, spaces = 0, blankNonSpace = 0;
        double shapeMs = 0, encMs = 0;
        for (int r = 0; r < Rows; r++)
        {
            var s0 = Stopwatch.StartNew();
            Shape(face, rows[r], out g, out adv, out n);
            shapeMs += s0.Elapsed.TotalMilliseconds;
            float pen = 0;
            for (int i = 0; i < n; i++)
            {
                glyphs++;
                int gid = (int)g[i];
                if (!blobs.ContainsKey(gid))
                {
                    var e0 = Stopwatch.StartNew(); Ext e; var b = face.Encode((uint)gid, out e); encMs += e0.Elapsed.TotalMilliseconds;
                    blobs[gid] = b.Length > 0 ? PutPack(b, e) : new Blob();
                }
                if (blobs[gid].texels > 0) insts.Add(new Inst { gid = gid, row = r, x = pen }); else { spaces++; if (i < rows[r].Length && rows[r][i] != ' ') blankNonSpace++; }
                pen += adv[i] * k;
            }
        }
        double buildMs = t0.Elapsed.TotalMilliseconds;
        var atlas = PackBuffer();
        Func<float, float, float, List<Vtx>> quads = (dx, dy, pad) =>
        {
            var v = new List<Vtx>(insts.Count);
            foreach (var q in insts) { var b = blobs[q.gid]; AddQuad(v, b.loc, b.ext, q.x + dx, (q.row + 1) * Pitch - 3.6f + dy, pad); }
            return v;
        };
        var qb = Quads(quads(0, 0, 0)); var qs = Quads(quads(1, 1, 1 / k));
        var m1a = Measure(rt, cb => DrawQ(cb, mDraw, 1, atlas, qb, insts.Count, k, White));
        var m1b = Measure(rt, cb => { DrawQ(cb, mDraw, 1, atlas, qs, insts.Count, k, Black); DrawQ(cb, mDraw, 1, atlas, qb, insts.Count, k, White); });
        Plain(cb => DrawQ(cb, mDraw, 1, atlas, qb, insts.Count, k, White)); SaveBoth("1a-hbgpu", ReadRt(rt));
        Plain(cb => { DrawQ(cb, mDraw, 1, atlas, qs, insts.Count, k, Black); DrawQ(cb, mDraw, 1, atlas, qb, insts.Count, k, White); }); SaveBoth("1b-hbgpu-shadow", ReadRt(rt));
        string head = "{\"font\":\"Monaspace Krypton, default instance (fvar defaults wght 200, wdth 100, slnt 0)\",\"size_px\":12,\"upem\":" + face.upem + ",\"advance_M_font_units\":" + adv[0] + ",\"cols\":" + cols + ",\"rows\":" + Rows + ",\"pitch_px\":" + F(Pitch)
            + ",\"glyphs_shaped\":" + glyphs + ",\"instances_non_space\":" + insts.Count + ",\"space_glyphs_without_quad\":" + spaces + ",\"nonspace_characters_with_blank_glyph\":" + blankNonSpace + ",\"unique_glyph_blobs\":" + blobs.Count + ",\"atlas_blob_bytes\":" + (pack.Count / 4 * 8)
            + ",\"cpu_shape_ms_total\":" + F(shapeMs) + ",\"cpu_encode_ms_total\":" + F(encMs) + ",\"cpu_build_ms_total\":" + F(buildMs)
            + ",\"1a_hbgpu\":" + RdJson(m1a) + ",\"1b_hbgpu_shadow\":" + RdJson(m1b) + ",\"shadow_pass\":\"same quads offset +1 px in x and y, boxes dilated 1 px, tint black, drawn first\"";
        string tmpJson = TmpLoad(rows, insts.Count);
        atlas.Release(); qb.Release(); qs.Release();
        return head + "," + tmpJson + "}";
    }

    // TMP: the same rows through TextMeshPro (3D, orthographic) rendered by an orthographic camera into the same target
    // (the camera supplies _ScreenParams and the projection the SDF shader reads; Unity handles the render-texture flip).
    static string TmpLoad(string[] rows, int hbInstances)
    {
        var font = AssetDatabase.LoadAssetAtPath<Font>("Assets/Generated/Fonts/Krypton.ttf");
        if (font == null) throw new Exception("Krypton Font asset missing");
        var fa = TMP_FontAsset.CreateFontAsset(font, 90, 9, UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA, 1024, 1024, AtlasPopulationMode.Dynamic);
        string joined = string.Join("\n", rows);
        string missing; fa.TryAddCharacters(joined, out missing);
        fa.material.shader = Shader.Find("TextMeshPro/Distance Field");   // the game's TMP shader (its materials reference this one)
        var go = new GameObject("tmp-load1");
        var t = go.AddComponent<TextMeshPro>();
        t.isOrthographic = true; t.font = fa; t.fontSize = 12; t.textWrappingMode = TextWrappingModes.NoWrap; t.overflowMode = TextOverflowModes.Overflow;
        t.alignment = TextAlignmentOptions.TopLeft; t.richText = false; t.color = Color.white; t.rectTransform.sizeDelta = new Vector2(W, H);
        t.text = joined;
        var swt = Stopwatch.StartNew(); t.ForceMeshUpdate(); double meshMs = swt.Elapsed.TotalMilliseconds;
        float pitch = Mathf.Abs(t.textInfo.lineInfo[1].baseline - t.textInfo.lineInfo[0].baseline);
        for (int it = 0; it < 2; it++)
        {
            t.lineSpacing += (14.4f - pitch) / (12f * 0.01f);
            t.ForceMeshUpdate();
            pitch = Mathf.Abs(t.textInfo.lineInfo[1].baseline - t.textInfo.lineInfo[0].baseline);
        }
        int visible = 0; for (int i = 0; i < t.textInfo.characterCount; i++) if (t.textInfo.characterInfo[i].isVisible) visible++;
        go.transform.position = new Vector3(W / 2f, H / 2f, 0);
        var cgo = new GameObject("tmp-cam"); var cam = cgo.AddComponent<Camera>();
        cam.orthographic = true; cam.orthographicSize = H / 2f; cam.aspect = W / (float)H; cam.nearClipPlane = 0.1f; cam.farClipPlane = 100;
        cgo.transform.position = new Vector3(W / 2f, H / 2f, -10); cam.clearFlags = CameraClearFlags.Nothing; cam.allowHDR = false; cam.allowMSAA = false;
        cam.targetTexture = rt; cam.enabled = false;
        Action render = () => cam.Render();
        foreach (var at in fa.atlasTextures) at.Apply(false, false);
        DumpAtlas(fa, "tmp-atlas");
        var m1c = Measure(rt, null, false, render);
        Plain(cb => { }, render); SaveBoth("1c-tmp-plain", FlipRows(ReadRt(rt)));
        // underlay at the game's live values (UbuntuMono-R SDF.mat: offset 1,-1, dilate 1, softness 1, colour black)
        var u = new Material(fa.material);
        u.EnableKeyword("UNDERLAY_ON");
        u.SetColor("_UnderlayColor", new Color(0, 0, 0, 1)); u.SetFloat("_UnderlayOffsetX", 1); u.SetFloat("_UnderlayOffsetY", -1); u.SetFloat("_UnderlayDilate", 1); u.SetFloat("_UnderlaySoftness", 1);
        t.fontSharedMaterial = u; t.UpdateMeshPadding(); t.ForceMeshUpdate(true);
        foreach (var at in fa.atlasTextures) at.Apply(false, false);
        var mat = t.fontSharedMaterial;
        var m1d = Measure(rt, null, false, render);
        Plain(cb => { }, render); SaveBoth("1d-tmp-underlay", FlipRows(ReadRt(rt)));
        string res = "\"1c_tmp_plain\":" + RdJson(m1c) + ",\"1d_tmp_underlay\":" + RdJson(m1d)
            + ",\"tmp\":{\"visible_characters\":" + visible + ",\"hbgpu_instances\":" + hbInstances + ",\"missing_characters\":" + Q(missing ?? "") + ",\"mesh_update_ms\":" + F(meshMs) + ",\"line_pitch_px\":" + F(pitch)
            + ",\"font_asset\":\"CreateFontAsset(Krypton.ttf, sampling 90, padding 9, SDFAA, 1024x1024, Dynamic)\",\"shader\":" + Q(mat.shader.name) + ",\"underlay_keyword\":" + (mat.IsKeywordEnabled("UNDERLAY_ON") ? "true" : "false") + ",\"atlas_textures\":" + fa.atlasTextures.Length
            + ",\"render\":\"orthographic Camera.Render into the same 1920x1080 target; the clear and the begin event come first, the bracket covers the camera's draws\"}";
        UnityEngine.Object.DestroyImmediate(go); UnityEngine.Object.DestroyImmediate(cgo);
        return res;
    }
    static void DumpAtlas(TMP_FontAsset fa, string name)
    {
        var a = fa.atlasTextures[0];
        Debug.Log("TMPATLAS format=" + a.format + " readable=" + a.isReadable + " " + a.width + "x" + a.height + " glyphs=" + fa.glyphTable.Count + " gradientScale=" + fa.material.GetFloat("_GradientScale") + " texW=" + fa.material.GetFloat("_TextureWidth") + " shader=" + fa.material.shader.name);
        if (a.format == TextureFormat.Alpha8 || a.format == TextureFormat.R8)
        {
            var raw = a.GetRawTextureData<byte>(); var px = new Color32[a.width * a.height];
            for (int y = 0; y < a.height; y++) for (int x = 0; x < a.width; x++) { byte v = raw[(a.height - 1 - y) * a.width + x]; px[y * a.width + x] = new Color32(v, v, v, 255); }
            ProbeKit.WritePng(Path.Combine(outDir, "captures", name + ".png"), px, a.width, a.height);
        }
    }
    static Color32[] FlipRows(Color32[] p) { var o = new Color32[p.Length]; for (int y = 0; y < H; y++) Array.Copy(p, (H - 1 - y) * W, o, y * W, W); return o; }

    // ---- load 2: giant glyphs ----
    static string Load2()
    {
        var face = NewKrypton(); float k = 1000f / face.upem;
        uint[] g; int[] adv; int n;
        Shape(face, "AETHERIA", out g, out adv, out n);
        var sb = new StringBuilder("{\"em_px\":1000,\"grid\":\"4x2 cells of 480x540, each glyph box centred on its cell\"");
        var a = Giant(face, g.Take(n).Select(v => (int)v).ToList(), k, "2a-aetheria");
        sb.Append(",\"2a_aetheria\":" + a);
        // the eight cmap glyphs with the largest default draw blob whose width is at most 1.5 em
        var cp = new Dictionary<int, int>();
        for (int c = 0; c <= 0x10FFFF; c++) { uint gid = face.Nominal((uint)c); if (gid != 0xFFFFFFFFu && gid != 0 && !cp.ContainsKey((int)gid)) cp[(int)gid] = c; }
        var cand = new List<KeyValuePair<int, int>>();   // gid, blob bytes
        foreach (var kv in cp) { Ext e; var b = face.Encode((uint)kv.Key, out e); if (b.Length > 0 && e.w <= 1.5f * face.upem) cand.Add(new KeyValuePair<int, int>(kv.Key, b.Length)); }
        cand.Sort((x, y) => y.Value != x.Value ? y.Value.CompareTo(x.Value) : x.Key.CompareTo(y.Key));
        var pick = cand.GetRange(0, 8);
        var names = string.Join(",", pick.Select(p => "{\"gid\":" + p.Key + ",\"first_codepoint\":\"U+" + cp[p.Key].ToString("X4") + "\",\"blob_bytes\":" + p.Value + "}").ToArray());
        sb.Append(",\"cmap_glyphs_total\":" + cp.Count + ",\"cmap_glyphs_with_blob_and_width_le_1_5_em\":" + cand.Count + ",\"2b_glyphs\":[" + names + "],\"2b_largest_blobs\":" + Giant(face, pick.Select(p => p.Key).ToList(), k, "2b-largest-blobs") + "}");
        return sb.ToString();
    }
    static string Giant(Atp.Face face, List<int> gids, float k, string capture)
    {
        pack = new List<int>(); var vs = new List<Vtx>(); var cover = new int[W * H]; long total = 0; var perQuad = new List<string>();
        for (int i = 0; i < gids.Count; i++)
        {
            Ext e; var b = face.Encode((uint)gids[i], out e); var bl = PutPack(b, e);
            float cx = (i % 4 + 0.5f) * 480, cy = (i / 4 + 0.5f) * 540;
            float yt = e.yb, yb = e.yb + e.h; if (yb > yt) { var t = yb; yb = yt; yt = t; }
            float ox = cx - k * (e.xb + e.w / 2f), oy = cy + k * ((yt + yb) / 2f);
            AddQuad(vs, bl.loc, e, ox, oy);
            int x0 = Mathf.Max(0, Mathf.FloorToInt(ox + k * e.xb)), x1 = Mathf.Min(W, Mathf.CeilToInt(ox + k * (e.xb + e.w)));
            int y0 = Mathf.Max(0, Mathf.FloorToInt(oy - k * yt)), y1 = Mathf.Min(H, Mathf.CeilToInt(oy - k * yb));
            long area = 0; for (int y = y0; y < y1; y++) for (int x = x0; x < x1; x++) { cover[y * W + x]++; area++; }
            total += area; perQuad.Add("{\"gid\":" + gids[i] + ",\"blob_bytes\":" + b.Length + ",\"clipped_quad_px\":" + area + "}");
        }
        long covered = 0; foreach (var c in cover) if (c > 0) covered++;
        var atlas = PackBuffer(); var qb = Quads(vs);
        var m = Measure(rt, cb => DrawQ(cb, mDraw, 1, atlas, qb, vs.Count, k, White));
        Plain(cb => DrawQ(cb, mDraw, 1, atlas, qb, vs.Count, k, White)); SaveFull(capture, ReadRt(rt));
        atlas.Release(); qb.Release();
        return "{\"glyphs\":" + gids.Count + ",\"quads\":[" + string.Join(",", perQuad.ToArray()) + "],\"covered_px\":" + covered + ",\"sum_clipped_quad_px\":" + total + ",\"overdraw\":" + F(covered == 0 ? 0 : (double)total / covered) + ",\"gpu\":" + RdJson(m) + "}";
    }

    // ---- load 4: Twemoji through the paint shader ----
    static string Load4()
    {
        var face = new Atp.Face(File.ReadAllBytes(Path.Combine(dataDir, "Twemoji.ttf")));
        string line = File.ReadAllText(Path.Combine(projDir, "..", "data", "emoji-line.txt")).Replace("\r", "").Replace("\n", "");
        uint[] g; int[] adv; int n; Shape(face, line, out g, out adv, out n);
        float k = 32f / face.upem; const float Pitch = 38.4f;
        pack = new List<int>(); var blobs = new Dictionary<int, Blob>(); int empty = 0; long blobBytesLine = 0;
        var pens = new float[n]; float pen = 0;
        var t0 = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            pens[i] = pen; pen += adv[i] * k; int gid = (int)g[i];
            if (!blobs.ContainsKey(gid)) { Ext e; var b = face.EncodePaint((uint)gid, 0, out e); blobs[gid] = b.Length > 0 ? PutPack(b, e) : new Blob(); }
            if (blobs[gid].texels == 0) empty++; blobBytesLine += blobs[gid].texels * 8;
        }
        double encMs = t0.Elapsed.TotalMilliseconds;
        var atlas = PackBuffer();
        Func<int, List<Vtx>> build = rowsN => { var v = new List<Vtx>(); for (int r = 0; r < rowsN; r++) for (int i = 0; i < n; i++) { var b = blobs[(int)g[i]]; if (b.texels > 0) AddQuad(v, b.loc, b.ext, pens[i], (r + 1) * Pitch - 8f); } return v; };
        int rows = (int)Math.Floor(H / Pitch);
        var v1 = build(1); var vN = build(rows); var q1 = Quads(v1); var qN = Quads(vN);
        var m4a = Measure(rt, cb => DrawQ(cb, mPaint, 0, atlas, q1, v1.Count, k, White));
        Plain(cb => DrawQ(cb, mPaint, 0, atlas, q1, v1.Count, k, White)); SaveBoth("4a-emoji-line", ReadRt(rt));
        var m4b = Measure(rt, cb => DrawQ(cb, mPaint, 0, atlas, qN, vN.Count, k, White));
        Plain(cb => DrawQ(cb, mPaint, 0, atlas, qN, vN.Count, k, White)); SaveFull("4b-emoji-rows", ReadRt(rt));
        atlas.Release(); q1.Release(); qN.Release();
        return "{\"em_px\":32,\"upem\":" + face.upem + ",\"palette\":0,\"line_glyphs\":" + n + ",\"unique_glyphs\":" + blobs.Count + ",\"glyphs_with_empty_paint_blob\":" + empty + ",\"woman_technologist_gid\":" + (int)g[0]
            + ",\"paint_blob_bytes_line\":" + blobBytesLine + ",\"paint_blob_bytes_unique\":" + (pack.Count / 4 * 8) + ",\"cpu_encode_ms_unique\":" + F(encMs) + ",\"rows_4b\":" + rows + ",\"instances_4b\":" + vN.Count
            + ",\"4a_one_row\":" + RdJson(m4a) + ",\"4b_rows\":" + RdJson(m4b) + ",\"4b_gpu_ns_per_glyph\":" + F(m4b.gpu * 1e6 / vN.Count) + "}";
    }

    // ---- load 3: every glyph animating through a snapped, budgeted cache ----
    struct Step { public string name; public double w, d, s; }
    static readonly Step[] Steps = { new Step { name = "half", w = 12.5, d = 1.25, s = 0.5 }, new Step { name = "named", w = 25, d = 2.5, s = 1 }, new Step { name = "double", w = 50, d = 5, s = 2 } };
    static void Waves(double t, int c, int r, out double wg, out double wd, out double sl)
    {
        wg = 500 + 300 * Math.Sin(2 * Math.PI * (t / 2 + c / 48.0));
        wd = 112.5 + 12.5 * Math.Sin(2 * Math.PI * (t / 3 + r / 30.0));
        sl = -5.5 + 5.5 * Math.Sin(2 * Math.PI * (t / 5 + (c + r) / 64.0));
    }
    static int Snap(double v, double step) { return (int)Math.Floor(v / step + 0.5); }
    static void Snapped(Step st, double wg, double wd, double sl, out int wi, out int di, out int si, out float sw_, out float sd, out float ss)
    {
        wi = Snap(wg, st.w); di = Snap(wd, st.d); si = Snap(sl, st.s);
        sw_ = (float)Math.Max(200, Math.Min(800, wi * st.w)); sd = (float)Math.Max(100, Math.Min(125, di * st.d)); ss = (float)Math.Max(-11, Math.Min(0, si * st.s));
    }
    static ulong KeyOf(int gid, int wi, int di, int si) { return ((ulong)(uint)gid << 32) | ((ulong)(uint)(wi + 64) << 20) | ((ulong)(uint)(di + 64) << 10) | (uint)(si + 64); }
    static void SetAxes(Atp.Face f, float w, float d, float s) { f.Variations(new[] { Wght, Wdth, Slnt }, new[] { w, d, s }); }

    class Entry { public int loc, texels; public Ext ext; public bool failed; }

    static string Load3()
    {
        var face = NewKrypton(); float k = 12f / face.upem;
        // layout from load 1's rows, default-instance pen positions, not re-shaped per frame
        uint[] g; int[] adv; int n;
        Shape(face, "M", out g, out adv, out n);
        int cols = (int)Math.Floor(W / (adv[0] * k)); const int Rows = 75; const float Pitch = 14.4f;
        string para = File.ReadAllText(Path.Combine(projDir, "..", "data", "paragraph.txt")).Replace("\r", "").Replace('\n', ' ');
        var sbt = new StringBuilder(); while (sbt.Length < cols * Rows) sbt.Append(para);
        var gid = new List<int>(); var px = new List<float>(); var py = new List<float>(); var col = new List<int>(); var row = new List<int>();
        var blank = new HashSet<int>(); var seen = new HashSet<int>();
        for (int r = 0; r < Rows; r++)
        {
            Shape(face, sbt.ToString(r * cols, cols), out g, out adv, out n);
            float pen = 0;
            for (int i = 0; i < n; i++)
            {
                int gd = (int)g[i];
                if (seen.Add(gd)) { Ext e; var b = face.Encode((uint)gd, out e); if (b.Length == 0) blank.Add(gd); }
                if (!blank.Contains(gd)) { gid.Add(gd); px.Add(pen); py.Add((r + 1) * Pitch - 3.6f); col.Add(i); row.Add(r); }
                pen += adv[i] * k;
            }
        }
        face.Variations(new uint[0], new float[0]);
        int count = gid.Count;
        var quads = new ComputeBuffer(count, 48, ComputeBufferType.Structured);
        var atlas = new ComputeBuffer((int)(Budget / 16), 16, ComputeBufferType.Structured);
        var mirror = new NativeArray<I4>((int)(Budget / 16), Allocator.Persistent);
        NativeArray<I4> mirror2 = default(NativeArray<I4>);
        var results = new StringBuilder("{\"instances\":" + count + ",\"cols\":" + cols + ",\"rows\":" + Rows + ",\"budget_bytes\":" + Budget + ",\"atlas_bytes_definition\":\"texels x 16 (the GPU structured buffer); blob bytes are half of it\",\"steps\":[");
        var verts = new Vtx[count];
        var tests = new StringBuilder();
        for (int si_ = 0; si_ < Steps.Length; si_++)
        {
            var st = Steps[si_];
            var cache = new Dictionary<ulong, Entry>(); int used = 0; var prev = new HashSet<ulong>();
            var wi = new int[count]; var di = new int[count]; var ss_ = new int[count]; var keys = new ulong[count];
            var rows = new StringBuilder(); var gpuDiffs = new List<double>(); int dropped = 0, rebuilds = 0, failTotal = 0; long maxAtlas = 0;
            var encMsL = new List<double>(); var setCallsL = new List<double>(); var missL = new List<double>(); var newL = new List<double>(); var upL = new List<double>(); var setMsL = new List<double>(); var uniqL = new List<double>(); var atlasL = new List<double>();
            double cold = 0; string coldJson = "";
            var framesDir = Path.Combine(outDir, "sequences", "load3-" + st.name); Directory.CreateDirectory(framesDir);
            for (int f = 1; f <= 120; f++)
            {
                double t = (f - 1) / 60.0;
                var frameKeys = new HashSet<ulong>(); var miss = new Dictionary<uint, List<int>>(); var order = new List<ulong>(); var missKey = new HashSet<ulong>();
                for (int i = 0; i < count; i++)
                {
                    double wg, wd, sl; Waves(t, col[i], row[i], out wg, out wd, out sl);
                    float a, b, c; Snapped(st, wg, wd, sl, out wi[i], out di[i], out ss_[i], out a, out b, out c);
                    ulong key = KeyOf(gid[i], wi[i], di[i], ss_[i]); keys[i] = key;
                    if (frameKeys.Add(key)) { order.Add(key); if (!cache.ContainsKey(key)) { uint ak = (uint)((wi[i] + 64) << 20 | (di[i] + 64) << 10 | (ss_[i] + 64)); List<int> l; if (!miss.TryGetValue(ak, out l)) miss[ak] = l = new List<int>(); l.Add(gid[i]); missKey.Add(key); } }
                }
                int newSincePrev = 0; foreach (var kk in frameKeys) if (!prev.Contains(kk)) newSincePrev++;
                prev = frameKeys;
                // encode the misses, grouped by axis key
                var encoded = new List<KeyValuePair<ulong, KeyValuePair<byte[], Ext>>>(); int failures = 0; long missTexels = 0;
                var es = Stopwatch.StartNew();
                foreach (var kv in miss)
                {
                    int w_ = (int)((kv.Key >> 20) & 1023) - 64, d_ = (int)((kv.Key >> 10) & 1023) - 64, s_ = (int)(kv.Key & 1023) - 64;
                    float a, b, c; int x1, x2, x3; Snapped(st, w_ * st.w, d_ * st.d, s_ * st.s, out x1, out x2, out x3, out a, out b, out c);
                    SetAxes(face, a, b, c);
                    foreach (int gd in kv.Value)
                    {
                        ulong key = KeyOf(gd, w_, d_, s_); byte[] blob = null; Ext e = default(Ext);
                        try { blob = face.Encode((uint)gd, out e); }
                        catch (Exception ex) { failures++; Debug.Log("ENCODE FAILED gid=" + gd + " wght=" + a + " wdth=" + b + " slnt=" + c + " " + ex.Message); }
                        encoded.Add(new KeyValuePair<ulong, KeyValuePair<byte[], Ext>>(key, new KeyValuePair<byte[], Ext>(blob, e)));
                        if (blob != null) missTexels += blob.Length / 8;
                    }
                }
                double encMs = es.Elapsed.TotalMilliseconds; failTotal += failures;
                // atlas: append, or rebuild when the misses would pass the budget
                bool rebuild = ((long)used + missTexels) * 16 > Budget;
                int upStart = used; var ups = Stopwatch.StartNew(); double setMs = 0; int uploadTexels;
                if (rebuild)
                {
                    rebuilds++;
                    if (!mirror2.IsCreated) mirror2 = new NativeArray<I4>((int)(Budget / 16), Allocator.Persistent);
                    var next = new Dictionary<ulong, Entry>(); int u2 = 0;
                    foreach (var key in order)
                    {
                        Entry old; if (!cache.TryGetValue(key, out old)) continue;
                        if (old.texels > 0) NativeArray<I4>.Copy(mirror, old.loc, mirror2, u2, old.texels);
                        next[key] = new Entry { loc = u2, texels = old.texels, ext = old.ext, failed = old.failed }; u2 += old.texels;
                    }
                    var tmp = mirror; mirror = mirror2; mirror2 = tmp; cache = next; used = u2; upStart = 0;
                }
                foreach (var kv in encoded)
                {
                    var en = new Entry();
                    if (kv.Value.Key == null) en.failed = true;
                    else if (kv.Value.Key.Length > 0)
                    {
                        var b = kv.Value.Key; en.loc = used; en.texels = b.Length / 8; en.ext = kv.Value.Value;
                        if ((long)(used + en.texels) * 16 > Budget) throw new Exception("one frame's keys exceed the budget");
                        for (int o = 0; o < en.texels; o++) mirror[used + o] = new I4 { x = BitConverter.ToInt16(b, o * 8), y = BitConverter.ToInt16(b, o * 8 + 2), z = BitConverter.ToInt16(b, o * 8 + 4), w = BitConverter.ToInt16(b, o * 8 + 6) };
                        used += en.texels;
                    }
                    cache[kv.Key] = en;
                }
                uploadTexels = used - upStart;
                if (uploadTexels > 0) { var us = Stopwatch.StartNew(); atlas.SetData(mirror, upStart, upStart, uploadTexels); setMs = us.Elapsed.TotalMilliseconds; }
                long atlasBytes = (long)used * 16; maxAtlas = Math.Max(maxAtlas, atlasBytes);
                // quads for this frame
                var qs = Stopwatch.StartNew(); int nq = 0;
                for (int i = 0; i < count; i++)
                {
                    var en = cache[keys[i]]; if (en.texels == 0) continue;
                    verts[nq++] = MkQuad(en.loc, en.ext, px[i], py[i]);
                }
                quads.SetData(verts, 0, 0, nq); double quadsMs = qs.Elapsed.TotalMilliseconds;
                string row_ = "{\"frame\":" + f + ",\"instances\":" + count + ",\"quads\":" + nq + ",\"unique_keys\":" + frameKeys.Count + ",\"misses\":" + encoded.Count + ",\"keys_new_since_previous_frame\":" + newSincePrev + ",\"set_variations_calls\":" + miss.Count
                    + ",\"encode_ms\":" + F(encMs) + ",\"upload_bytes\":" + ((long)uploadTexels * 16) + ",\"atlas_setdata_ms\":" + F(setMs) + ",\"quads_setdata_ms\":" + F(quadsMs) + ",\"atlas_bytes\":" + atlasBytes + ",\"rebuild\":" + (rebuild ? "true" : "false") + ",\"encode_failures\":" + failures;
                // GPU time over frames 61-120: one pair per frame after an empty resolve that flushes the upload
                if (f >= 61)
                {
                    Burn(0.3);
                    Sample(rt, null);
                    var nqq = nq; Action<CommandBuffer> body = cb => DrawQ(cb, mDraw, 1, atlas, quads, nqq, k, White);
                    Sm a2, b2;
                    if (f % 2 == 0) { a2 = Sample(rt, body); b2 = Sample(rt, null); } else { b2 = Sample(rt, null); a2 = Sample(rt, body); }
                    if (a2.bad || b2.bad) dropped++; else { gpuDiffs.Add(a2.gpu - b2.gpu); row_ += ",\"gpu_ms\":" + F(a2.gpu - b2.gpu); }
                    encMsL.Add(encMs); setCallsL.Add(miss.Count); missL.Add(encoded.Count); newL.Add(newSincePrev); upL.Add((long)uploadTexels * 16); setMsL.Add(setMs); uniqL.Add(frameKeys.Count); atlasL.Add(atlasBytes);
                }
                rows.Append((rows.Length > 0 ? ",\n" : "") + row_ + "}");
                if (f == 1) { cold = encMs; coldJson = "{\"unique_keys\":" + frameKeys.Count + ",\"misses\":" + encoded.Count + ",\"set_variations_calls\":" + miss.Count + ",\"encode_ms\":" + F(encMs) + ",\"upload_bytes\":" + ((long)uploadTexels * 16) + ",\"atlas_setdata_ms\":" + F(setMs) + ",\"atlas_bytes\":" + atlasBytes + "}"; }
                // cache exactness at frames 1, 60, 120
                if (f == 1 || f == 60 || f == 120)
                {
                    var brute = new HashSet<Tuple<int, int, int, int>>();
                    for (int i = 0; i < count; i++) { double wg, wd, sl; Waves(t, col[i], row[i], out wg, out wd, out sl); brute.Add(Tuple.Create(gid[i], (int)Math.Floor(wg / st.w + 0.5), (int)Math.Floor(wd / st.d + 0.5), (int)Math.Floor(sl / st.s + 0.5))); }
                    int sampled = 0, bad = 0, stride = Math.Max(1, count / 64);
                    for (int i = 0; i < count && sampled < 64; i += stride, sampled++)
                    {
                        var en = cache[keys[i]]; float a, b, c; int x1, x2, x3; double wg, wd, sl; Waves(t, col[i], row[i], out wg, out wd, out sl);
                        Snapped(st, wg, wd, sl, out x1, out x2, out x3, out a, out b, out c);
                        SetAxes(face, a, b, c); byte[] fresh = null; Ext fe = default(Ext);
                        try { fresh = face.Encode((uint)gid[i], out fe); } catch (Exception) { fresh = null; }
                        bool same = fresh == null ? en.failed : (!en.failed && fresh.Length / 8 == en.texels);
                        if (same && fresh != null) for (int o = 0; o < en.texels && same; o++) { var m = mirror[en.loc + o]; same = m.x == BitConverter.ToInt16(fresh, o * 8) && m.y == BitConverter.ToInt16(fresh, o * 8 + 2) && m.z == BitConverter.ToInt16(fresh, o * 8 + 4) && m.w == BitConverter.ToInt16(fresh, o * 8 + 6); }
                        if (same && fresh != null && fresh.Length > 0) same = fe.xb == en.ext.xb && fe.yb == en.ext.yb && fe.w == en.ext.w && fe.h == en.ext.h;
                        if (!same) bad++;
                    }
                    face.Variations(new uint[0], new float[0]);
                    tests.Append((tests.Length > 0 ? "," : "") + "{\"step\":" + Q(st.name) + ",\"frame\":" + f + ",\"unique_keys_reported\":" + frameKeys.Count + ",\"unique_keys_brute\":" + brute.Count + ",\"sampled\":" + sampled + ",\"blob_mismatches\":" + bad + ",\"ok\":" + (brute.Count == frameKeys.Count && bad == 0 ? "true" : "false") + "}");
                }
                // picture for the sequence (the crop at 4x), and the stills at frame 60
                var nq2 = nq; Plain(cb => DrawQ(cb, mDraw, 1, atlas, quads, nq2, k, White));
                var px32 = ReadRt(rt);
                ProbeKit.WritePng(Path.Combine(framesDir, "f" + f.ToString("000") + ".png"), Crop4x(px32), W, H);
                if (f == 60) SaveBoth("3-" + st.name + "-frame60", px32);
            }
            Func<List<double>, string> sum = l => "{\"median\":" + F(Med(l)) + ",\"p90\":" + F(Pct(l, 0.9)) + ",\"max\":" + F(l.Count > 0 ? l.Max() : 0) + "}";
            results.Append((si_ > 0 ? ",\n" : "") + "{\"step\":" + Q(st.name) + ",\"wght\":" + F(st.w) + ",\"wdth\":" + F(st.d) + ",\"slnt\":" + F(st.s) + ",\"frame1_cold\":" + coldJson
                + ",\"frames_61_120\":{\"gpu_ms\":" + sum(gpuDiffs) + ",\"gpu_pairs_used\":" + gpuDiffs.Count + ",\"gpu_pairs_dropped\":" + dropped + ",\"encode_ms\":" + sum(encMsL) + ",\"set_variations_calls\":" + sum(setCallsL) + ",\"misses\":" + sum(missL)
                + ",\"keys_new_since_previous_frame\":" + sum(newL) + ",\"upload_bytes\":" + sum(upL) + ",\"atlas_setdata_ms\":" + sum(setMsL) + ",\"unique_keys\":" + sum(uniqL) + ",\"atlas_bytes\":" + sum(atlasL) + "}"
                + ",\"rebuild_frames\":" + rebuilds + ",\"encode_failures_total\":" + failTotal + ",\"max_atlas_bytes\":" + maxAtlas + ",\"budget_holds\":" + (maxAtlas <= Budget ? "true" : "false") + ",\"keys_cached_at_end\":" + cache.Count
                + ",\"frames\":[\n" + rows + "\n]}");
            Debug.Log("LOAD3 " + st.name + ": gpu median " + F(Med(gpuDiffs)) + " ms, encode median " + F(Med(encMsL)) + " ms, rebuilds " + rebuilds + ", cold encode " + F(cold) + " ms");
        }
        results.Append("],\n\"cache_exact_tests\":[" + tests + "]}");
        quads.Release(); atlas.Release(); mirror.Dispose(); if (mirror2.IsCreated) mirror2.Dispose();
        return results.ToString();
    }

    // ---- AETHERIA animated: each step and unsnapped (exact axes, encoded every frame) ----
    static string Aeth()
    {
        var face = NewKrypton(); float k = 1000f / face.upem;
        uint[] g; int[] adv; int n; Shape(face, "AETHERIA", out g, out adv, out n);
        var atlas = new ComputeBuffer(1 << 20, 16, ComputeBufferType.Structured); var qb = new ComputeBuffer(8, 48, ComputeBufferType.Structured);
        var names = new List<string>(); var cfgs = new List<Step>(Steps); cfgs.Add(new Step { name = "unsnapped" });
        var sb = new StringBuilder("{\"frames\":120,\"cells\":\"4x2 of 480x540; phase from cell column and row\",\"sequences\":[");
        foreach (var st in cfgs)
        {
            var dir = Path.Combine(outDir, "sequences", "aetheria-" + st.name); Directory.CreateDirectory(dir);
            var encL = new List<double>();
            for (int f = 1; f <= 120; f++)
            {
                double t = (f - 1) / 60.0; var vs = new List<Vtx>(); var data = new List<int>(); var sw2 = Stopwatch.StartNew();
                for (int i = 0; i < n; i++)
                {
                    int c = i % 4, r = i / 4; double wg, wd, sl; Waves(t, c, r, out wg, out wd, out sl);
                    float a, b, cc;
                    if (st.name == "unsnapped") { a = (float)wg; b = (float)wd; cc = (float)sl; }
                    else { int x1, x2, x3; Snapped(st, wg, wd, sl, out x1, out x2, out x3, out a, out b, out cc); }
                    SetAxes(face, a, b, cc);
                    Ext e; var blob = face.Encode(g[i], out e);
                    int loc = data.Count / 4; for (int o = 0; o < blob.Length; o += 2) data.Add(BitConverter.ToInt16(blob, o));
                    float yt = e.yb, yb = e.yb + e.h; if (yb > yt) { var tt = yb; yb = yt; yt = tt; }
                    float ox = (c + 0.5f) * 480 - k * (e.xb + e.w / 2f), oy = (r + 0.5f) * 540 + k * ((yt + yb) / 2f);
                    AddQuad(vs, loc, e, ox, oy);
                }
                encL.Add(sw2.Elapsed.TotalMilliseconds);
                atlas.SetData(data.ToArray()); qb.SetData(vs);
                var cnt = vs.Count; Plain(cb => DrawQ(cb, mDraw, 1, atlas, qb, cnt, k, White));
                ProbeKit.WritePng(Path.Combine(dir, "f" + f.ToString("000") + ".png"), ReadRt(rt), W, H);
            }
            sb.Append((sb.ToString().EndsWith("[") ? "" : ",") + "{\"name\":" + Q(st.name) + ",\"encode_ms_median\":" + F(Med(encL)) + "}");
        }
        face.Variations(new uint[0], new float[0]);
        atlas.Release(); qb.Release();
        return sb.Append("]}").ToString();
    }
}
