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
            foreach (var n in new[] { "aetheria_text_probe.dll", "Krypton.ttf" })
            {
                string src = Path.Combine(Arg("-atpData"), n);
                if (File.Exists(src)) File.Copy(src, Path.Combine(data, n), true); else Debug.LogWarning("SETUP input absent: " + n);
            }
            CopyAll(Arg("-atpData"), data, "outlines-*");
            PlayerSettings.colorSpace = ColorSpace.Linear;
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            AssetDatabase.SaveAssets();
            Debug.Log("SETUP graphicsDeviceType=" + SystemInfo.graphicsDeviceType + " device=" + SystemInfo.graphicsDeviceName
                + " colorSpace(setting)=" + PlayerSettings.colorSpace + " unity=" + Application.unityVersion);
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) throw new Exception("not Direct3D 11");
            var sh = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/HbGpuDraw.shader");
            if (sh == null) throw new Exception("shader missing");
            var msgs = ShaderUtil.GetShaderMessages(sh);
            int errors = 0;
            foreach (var m in msgs) { Debug.Log("SHADER " + m.severity + " " + m.message + " " + m.messageDetails); if (m.severity.ToString() == "Error") errors++; }
            bool has = ShaderUtil.ShaderHasError(sh);
            Debug.Log("SETUP shader errors=" + errors + " ShaderHasError=" + has + " isSupported=" + sh.isSupported);
            if (errors > 0 || has) throw new Exception("shader has errors");
        }
        catch (Exception e) { Debug.LogError("SETUP FAILED " + e); code = 1; }
        EditorApplication.Exit(code);
    }
}
