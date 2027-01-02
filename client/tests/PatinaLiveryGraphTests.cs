/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using Fensalir.D3D12.Patina;
using StbImageSharp;

namespace Aetheria.Client.Tests;

public sealed class PatinaLiveryGraphTests
{
    private const int ExpectedMapSize = 2048;

    private static string FindPatinaDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "GameData", "Mods", "aetheria.naga-vayu", "patina");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate GameData/Mods/aetheria.naga-vayu/patina above '{AppContext.BaseDirectory}'.");
    }

    [Fact]
    public void NagaVayu_PatinaIrGraph_LoadsCleanly_WithCanonicalOutputs_AtlasFeeds_AndLiveryBindings()
    {
        var patinaDir = FindPatinaDir();
        var irPath = Path.Combine(patinaDir, "naga_vayu.patina.json");
        Assert.True(File.Exists(irPath), $"Missing Patina IR graph: {irPath}");

        IReadOnlyList<PatinaParamBinding> bindings =
        [
            new("hull_color", "hull_color.value", 0.0f, 1.0f),
            new("hull_metallic", "hull_metallic.value", 0.0f, 1.0f),
            new("hull_roughness", "hull_roughness.value", 0.0f, 1.0f),
            new("stripe_color", "stripe_color.value", 0.0f, 1.0f),
            new("stripe_metallic", "stripe_metallic.value", 0.0f, 1.0f),
            new("stripe_roughness", "stripe_roughness.value", 0.0f, 1.0f),
            new("trim_color", "trim_color.value", 0.0f, 1.0f),
            new("trim_metallic", "trim_metallic.value", 0.0f, 1.0f),
            new("wear_amount", "wear_amount.value", 0.0f, 1.0f),
            new("grime_amount", "grime_amount.value", 0.0f, 1.0f),
            new("dust_amount", "dust_amount.value", 0.0f, 1.0f),
        ];

        var graph = PatinaGraph.LoadIrFile(irPath, bindings);

        Assert.Equal(1, graph.SourceDocument.PatinaIrVersion);
        Assert.Equal("material", graph.SourceDocument.Kind);
        Assert.False(graph.SourceDocument.Wrap);

        // Verify all 4 mesh atlas feeds are declared, typed, and actively consumed by graph nodes.
        string[] expectedFeeds = ["mesh:id", "mesh:curvature", "mesh:ao", "mesh:normal_os"];
        Assert.NotNull(graph.SourceDocument.AtlasFeeds);
        foreach (var feed in expectedFeeds)
        {
            Assert.Contains(feed, graph.SourceDocument.AtlasFeeds);
            Assert.Contains(graph.Nodes, n => n.Inputs.Values.Any(r => r.NodeId == feed));
        }

        Assert.Equal(PatinaFieldType.Id, graph.GetOutputType(new PatinaNodeRef("mesh:id", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:curvature", "out")));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(new PatinaNodeRef("mesh:ao", "out")));
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(new PatinaNodeRef("mesh:normal_os", "out")));

        // Verify all 6 canonical material outputs exist with exact PatinaFieldType.
        foreach (var ch in PatinaGraph.CanonicalMaterialOutputs)
        {
            Assert.True(graph.Outputs.ContainsKey(ch), $"Missing canonical output '{ch}'.");
        }

        Assert.Equal(PatinaFieldType.Color, graph.GetOutputType(graph.Outputs["albedo"]));
        Assert.Equal(PatinaFieldType.Vec3, graph.GetOutputType(graph.Outputs["normal"]));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(graph.Outputs["roughness"]));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(graph.Outputs["metallic"]));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(graph.Outputs["ao"]));
        Assert.Equal(PatinaFieldType.Gray, graph.GetOutputType(graph.Outputs["height"]));

        // Verify every livery parameter binding resolved cleanly with expected node, param, and kind.
        Assert.Equal(bindings.Count, graph.ResolvedBindings.Count);
        foreach (var b in bindings)
        {
            Assert.True(graph.ResolvedBindings.TryGetValue(b.Name, out var resolved), $"Unresolved binding '{b.Name}'.");
            Assert.Equal(b.Name, resolved.NodeId);
            Assert.Equal("value", resolved.ParamName);
            var expectedType = b.Name.EndsWith("_color", StringComparison.Ordinal) ? "ColorParam" : "Float";
            Assert.Equal(expectedType, resolved.ParamType);
        }

        // Verify runtime metallic-blue racing stripe swap via PatinaOverrides matches bound parameter types & ranges.
        var metallicBlueLivery = new PatinaOverrides()
            .Set("stripe_color", new Vector3(0.04f, 0.22f, 0.85f))
            .Set("stripe_metallic", 0.92f)
            .Set("stripe_roughness", 0.22f)
            .Set("wear_amount", 0.50f)
            .Set("grime_amount", 0.35f);

        foreach (var (name, color) in metallicBlueLivery.ColorOverrides)
        {
            var resolved = graph.ResolvedBindings[name];
            Assert.Equal("ColorParam", resolved.ParamType);
            Assert.InRange(color.X, resolved.Binding.Min!.Value, resolved.Binding.Max!.Value);
            Assert.InRange(color.Y, resolved.Binding.Min!.Value, resolved.Binding.Max!.Value);
            Assert.InRange(color.Z, resolved.Binding.Min!.Value, resolved.Binding.Max!.Value);
        }

        foreach (var (name, scalar) in metallicBlueLivery.ScalarOverrides)
        {
            var resolved = graph.ResolvedBindings[name];
            Assert.Equal("Float", resolved.ParamType);
            Assert.InRange(scalar, resolved.Binding.Min!.Value, resolved.Binding.Max!.Value);
        }

        // Also confirm DirectX normal convention loads cleanly.
        var dxGraph = PatinaGraph.LoadIrFile(irPath, bindings, PatinaNormalConvention.DirectX);
        Assert.Equal(PatinaNormalConvention.DirectX, dxGraph.NormalConvention);
        Assert.Equal(graph.Outputs.Count, dxGraph.Outputs.Count);
    }

    [Fact]
    public void NagaVayu_BakedPatinaMaps_Exist_Are2048x2048_NonBlank_AndMatchLiveryZones()
    {
        var patinaDir = FindPatinaDir();
        var zonesPath = Path.Combine(patinaDir, "livery_zones.json");
        Assert.True(File.Exists(zonesPath), $"Missing livery_zones.json: {zonesPath}");

        var declaredIds = new HashSet<byte>();
        using (var zonesDoc = JsonDocument.Parse(File.ReadAllText(zonesPath)))
        {
            var root = zonesDoc.RootElement;
            Assert.Equal("aetheria.naga-vayu", root.GetProperty("asset_id").GetString());
            Assert.Equal("Encoded01", root.GetProperty("coordinate_frame").GetProperty("normal_encoding").GetString());

            foreach (var zoneEl in root.GetProperty("zones").EnumerateArray())
            {
                var id = zoneEl.GetProperty("id").GetInt32();
                Assert.InRange(id, 0, 255);
                Assert.True(declaredIds.Add((byte)id), $"Duplicate zone id {id} in livery_zones.json.");
            }
        }

        Assert.Equal(new HashSet<byte> { 0, 1, 2, 3, 4, 5, 6 }, declaredIds);

        // 1. livery_id.png — 2048x2048 8-bit grayscale (colorType=0), exact discrete zone IDs matching livery_zones.json.
        var liveryIdPath = Path.Combine(patinaDir, "livery_id.png");
        AssertPngHeader(liveryIdPath, ExpectedMapSize, ExpectedMapSize, expectedBitDepth: 8, expectedColorType: 0);
        var liveryImg = DecodePng(liveryIdPath, ColorComponents.Grey);
        Assert.Equal(ExpectedMapSize, liveryImg.Width);
        Assert.Equal(ExpectedMapSize, liveryImg.Height);

        var idHistogram = new int[256];
        foreach (var b in liveryImg.Data)
        {
            idHistogram[b]++;
        }

        var observedIds = new HashSet<byte>();
        for (var i = 0; i < 256; i++)
        {
            if (idHistogram[i] > 0)
            {
                observedIds.Add((byte)i);
            }
        }

        Assert.True(
            observedIds.IsSubsetOf(declaredIds),
            $"livery_id.png contains undeclared/anti-aliased IDs: [{string.Join(", ", observedIds.Except(declaredIds))}]");
        Assert.True(
            observedIds.SetEquals(declaredIds),
            $"livery_id.png missing declared zone IDs: [{string.Join(", ", declaredIds.Except(observedIds))}]");

        // Every livery zone must occupy a real non-trivial UV footprint.
        foreach (var zid in declaredIds)
        {
            Assert.True(idHistogram[zid] > 50_000, $"Zone {zid} has too few pixels ({idHistogram[zid]}).");
        }

        // 2. curvature.png — 2048x2048 8-bit grayscale (colorType=0), non-blank with concave (<0.5) & convex (>0.5).
        var curvPath = Path.Combine(patinaDir, "curvature.png");
        AssertPngHeader(curvPath, ExpectedMapSize, ExpectedMapSize, expectedBitDepth: 8, expectedColorType: 0);
        var curvImg = DecodePng(curvPath, ColorComponents.Grey);
        var (curvMin, curvMax, curvMean, curvStd) = ComputeGrayStats(curvImg.Data);
        Assert.True(curvMin < 40, $"curvature.png missing concave crevices (min={curvMin}).");
        Assert.True(curvMax > 215, $"curvature.png missing convex edges (max={curvMax}).");
        Assert.True(curvStd > 20.0, $"curvature.png appears low-contrast/blank (std={curvStd:F2}).");
        Assert.InRange(curvMean, 90.0, 190.0);

        // 3. ao.png — 2048x2048 8-bit grayscale (colorType=0), non-blank with deep crevices (0) & open surfaces (1).
        var aoPath = Path.Combine(patinaDir, "ao.png");
        AssertPngHeader(aoPath, ExpectedMapSize, ExpectedMapSize, expectedBitDepth: 8, expectedColorType: 0);
        var aoImg = DecodePng(aoPath, ColorComponents.Grey);
        var (aoMin, aoMax, aoMean, aoStd) = ComputeGrayStats(aoImg.Data);
        Assert.True(aoMin < 20, $"ao.png missing occluded crevices (min={aoMin}).");
        Assert.True(aoMax > 240, $"ao.png missing open surfaces (max={aoMax}).");
        Assert.True(aoStd > 30.0, $"ao.png appears blank (std={aoStd:F2}).");
        Assert.InRange(aoMean, 60.0, 220.0);

        // 4. normal_os.png — 2048x2048 8-bit RGB (colorType=2), Encoded01 unit normals in ship.glb glTF Y-up frame.
        var nrmPath = Path.Combine(patinaDir, "normal_os.png");
        AssertPngHeader(nrmPath, ExpectedMapSize, ExpectedMapSize, expectedBitDepth: 8, expectedColorType: 2);
        var nrmImg = DecodePng(nrmPath, ColorComponents.RedGreenBlue);
        Assert.Equal(ExpectedMapSize * ExpectedMapSize * 3, nrmImg.Data.Length);

        byte minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
        var minLen = float.PositiveInfinity;
        var maxLen = 0.0f;
        var dorsalUpPixels = 0;
        var ventralDownPixels = 0;

        var data = nrmImg.Data;
        for (var i = 0; i < data.Length; i += 3)
        {
            var r = data[i];
            var g = data[i + 1];
            var b = data[i + 2];
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
            if (g < minG) minG = g;
            if (g > maxG) maxG = g;
            if (b < minB) minB = b;
            if (b > maxB) maxB = b;

            var nx = r / 255.0f * 2.0f - 1.0f;
            var ny = g / 255.0f * 2.0f - 1.0f;
            var nz = b / 255.0f * 2.0f - 1.0f;
            var len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len < minLen) minLen = len;
            if (len > maxLen) maxLen = len;
            if (ny > 0.80f) dorsalUpPixels++;
            if (ny < -0.80f) ventralDownPixels++;
        }

        Assert.True(minR < 40 && maxR > 215, $"normal_os.png X channel range too narrow: [{minR}, {maxR}].");
        Assert.True(minG < 40 && maxG > 215, $"normal_os.png Y channel range too narrow: [{minG}, {maxG}].");
        Assert.True(minB < 40 && maxB > 215, $"normal_os.png Z channel range too narrow: [{minB}, {maxB}].");
        Assert.InRange(minLen, 0.95f, 1.05f);
        Assert.InRange(maxLen, 0.95f, 1.05f);
        Assert.True(dorsalUpPixels > 200_000, $"Expected large dorsal +Y hull footprint, got {dorsalUpPixels} px.");
        Assert.True(ventralDownPixels > 200_000, $"Expected large ventral -Y belly footprint, got {ventralDownPixels} px.");
    }

    private static void AssertPngHeader(
        string path,
        int expectedWidth,
        int expectedHeight,
        byte expectedBitDepth,
        byte expectedColorType)
    {
        Assert.True(File.Exists(path), $"Missing baked PNG: {path}");
        using var fs = File.OpenRead(path);
        Span<byte> hdr = stackalloc byte[26];
        fs.ReadExactly(hdr);

        // PNG signature + IHDR chunk header
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Assert.True(hdr[..8].SequenceEqual(sig), $"Invalid PNG signature in '{path}'.");
        Assert.Equal((byte)'I', hdr[12]);
        Assert.Equal((byte)'H', hdr[13]);
        Assert.Equal((byte)'D', hdr[14]);
        Assert.Equal((byte)'R', hdr[15]);

        var width = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(hdr.Slice(20, 4));
        var bitDepth = hdr[24];
        var colorType = hdr[25];

        Assert.Equal(expectedWidth, width);
        Assert.Equal(expectedHeight, height);
        Assert.Equal(expectedBitDepth, bitDepth);
        Assert.Equal(expectedColorType, colorType);
    }

    private static ImageResult DecodePng(string path, ColorComponents components)
    {
        using var fs = File.OpenRead(path);
        return ImageResult.FromStream(fs, components);
    }

    private static (byte Min, byte Max, double Mean, double Std) ComputeGrayStats(byte[] data)
    {
        byte min = 255, max = 0;
        double sum = 0.0;
        for (var i = 0; i < data.Length; i++)
        {
            var v = data[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }

        var mean = sum / data.Length;
        double varSum = 0.0;
        for (var i = 0; i < data.Length; i++)
        {
            var d = data[i] - mean;
            varSum += d * d;
        }

        return (min, max, mean, Math.Sqrt(varSum / data.Length));
    }
}
