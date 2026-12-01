// First launch of the probe project: copies the generated inputs in, pins linear colour space, checks Direct3D 11 and
// the shader. Run: Unity -batchmode -force-d3d11 -projectPath <this dir> -executeMethod Setup.Configure
//   -atpHlsl <dir with the four hb-gpu .hlsl> -atpData <dir with aetheria_text_probe.dll, Krypton.ttf, outlines-*>
using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

public static class Setup
{
    public static string Arg(string name)
    {
        var a = Environment.GetCommandLineArgs();
        for (int i = 0; i < a.Length - 1; i++) if (a[i] == name) return a[i + 1];
        return null;
    }

    static void CopyAll(string from, string to, string pattern)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from, pattern)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
    }

    public static void Configure()
    {
        int code = 0;
        try
        {
            string proj = Directory.GetCurrentDirectory();
            CopyAll(Arg("-atpHlsl"), Path.Combine(proj, "Assets", "Generated", "hlsl"), "hb-gpu-*.hlsl");
            string data = Path.Combine(proj, "GeneratedData");
            Directory.CreateDirectory(data);
            foreach (var n in new[] { "aetheria_text_probe.dll", "atp_gpu_timer.dll", "Krypton.ttf", "Twemoji.ttf" })
            {
                string src = Path.Combine(Arg("-atpData"), n);
                if (File.Exists(src)) File.Copy(src, Path.Combine(data, n), true); else Debug.LogWarning("SETUP input absent: " + n);
            }
            CopyAll(Arg("-atpData"), data, "outlines-*");
            Directory.CreateDirectory(Path.Combine(proj, "Assets", "Generated", "Fonts"));
            File.Copy(Path.Combine(data, "Krypton.ttf"), Path.Combine(proj, "Assets", "Generated", "Fonts", "Krypton.ttf"), true);
            if (File.Exists(Path.Combine(proj, "Assets", "TextMesh Pro", "Resources", "TMP Settings.asset"))) { Finish(); return; }
            // TMP Essential Resources: the probe project only (gitignored). The import runs on later editor ticks, so Finish waits for it.
            string tmpPkg = Directory.GetFiles(Path.Combine(proj, "Library", "PackageCache"), "TMP Essential Resources.unitypackage", SearchOption.AllDirectories)[0];
            AssetDatabase.importPackageCompleted += n => Finish();
            AssetDatabase.importPackageFailed += (n, e) => { Debug.LogError("SETUP FAILED TMP import " + e); EditorApplication.Exit(1); };
            AssetDatabase.importPackageCancelled += n => { Debug.LogError("SETUP FAILED TMP import cancelled"); EditorApplication.Exit(1); };
            AssetDatabase.ImportPackage(tmpPkg, false);
            return;
        }
        catch (Exception e) { Debug.LogError("SETUP FAILED " + e); code = 1; }
        EditorApplication.Exit(code);
    }

    static void Finish()
    {
        int code = 0;
        try
        {
            PlayerSettings.colorSpace = ColorSpace.Linear;
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            AssetDatabase.SaveAssets();
            Debug.Log("SETUP graphicsDeviceType=" + SystemInfo.graphicsDeviceType + " device=" + SystemInfo.graphicsDeviceName
                + " colorSpace(setting)=" + PlayerSettings.colorSpace + " unity=" + Application.unityVersion);
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) throw new Exception("not Direct3D 11");
            if (!File.Exists("Assets/TextMesh Pro/Resources/TMP Settings.asset")) throw new Exception("TMP Essential Resources not imported");
            foreach (var name in new[] { "HbGpuDraw", "HbGpuPaint", "Calib" })
            {
                var sh = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/" + name + ".shader");
                if (sh == null) throw new Exception("shader missing: " + name);
                var msgs = ShaderUtil.GetShaderMessages(sh);
                int errors = 0;
                foreach (var m in msgs) { Debug.Log("SHADER " + name + " " + m.severity + " " + m.message + " " + m.messageDetails); if (m.severity.ToString() == "Error") errors++; }
                bool has = ShaderUtil.ShaderHasError(sh);
                Debug.Log("SETUP shader " + name + " errors=" + errors + " ShaderHasError=" + has + " isSupported=" + sh.isSupported);
                if (errors > 0 || has) throw new Exception("shader has errors: " + name);
            }
        }
        catch (Exception e) { Debug.LogError("SETUP FAILED " + e); code = 1; }
        EditorApplication.Exit(code);
    }
}
