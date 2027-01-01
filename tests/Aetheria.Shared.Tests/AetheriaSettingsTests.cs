/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.IO;
using System.Reflection;
using CultMath;
using GameCult.Caching;
using Xunit;

public sealed class AetheriaSettingsTests
{
    [Fact]
    public void ShippedCatalogMatchesAuthoredSettingsAssetFieldForField()
    {
        var repoRoot = TestCatalog.FindRepoRoot();
        var catalogPath = Path.Combine(repoRoot, "GameData", "Aetheria.cc");

        using var cache = AetheriaStores.Open(catalogPath);
        var fromStore = AetheriaSettingsData.Load(cache);
        var fromAsset = SettingsImportCommand.ReadFromAuthoredAsset(repoRoot, out var unplaced);
        Assert.Empty(unplaced);

        Assert.Equal("Longinus", fromStore.StartingHullName);
        Assert.NotNull(fromStore.GameplaySettings);
        Assert.NotNull(fromStore.GameplaySettings.Tiers);
        Assert.Equal(5, fromStore.GameplaySettings.Tiers.Length);
        Assert.NotNull(fromStore.ZoneSettings);
        Assert.True(fromStore.ZoneSettings.ZoneRadius.Maximum > 0);
        Assert.NotNull(fromStore.PlanetSettings);
        Assert.NotNull(fromStore.SectorGenerationSettings);
        Assert.NotNull(fromStore.SectorBackgroundSettings);
        Assert.NotNull(fromStore.CastBackgroundSettings);
        Assert.NotNull(fromStore.DefaultEnvironment);
        Assert.NotNull(fromStore.DefaultEnvironment.Nebula);
        Assert.NotNull(fromStore.DefaultEnvironment.Noise);
        Assert.NotNull(fromStore.DefaultEnvironment.Lighting);
        Assert.NotNull(fromStore.DefaultEnvironment.Grid);

        AssertEqualDeep("AetheriaSettingsData", fromAsset, fromStore);
    }

    [Fact]
    public void LoadThrowsClearlyWhenSingletonIsMissing()
    {
        using var temp = new TempDirectory("aetheria-settings-missing-");
        var catalogPath = Path.Combine(temp.Path, "Aetheria.cc");
        using (var seed = AetheriaStores.Open(catalogPath, catalogWritable: true))
        {
            seed.Upsert(new VerseGrammar { Revision = 1 });
            seed.FlushAsync().Wait();
        }

        using var cache = AetheriaStores.Open(catalogPath);
        var error = Assert.Throws<InvalidOperationException>(() => AetheriaSettingsData.Load(cache));
        Assert.Contains(AetheriaSettingsData.SingletonKey.Value, error.Message);
    }

    private static void AssertEqualDeep(string path, object expected, object actual)
    {
        if (expected == null || actual == null)
        {
            Assert.True(expected == null && actual == null,
                $"{path}: expected {(expected == null ? "null" : expected.GetType().Name)}, got {(actual == null ? "null" : actual.GetType().Name)}");
            return;
        }

        var type = expected.GetType();
        Assert.Equal(type, actual.GetType());

        if (type == typeof(float))
        {
            var e = (float)expected;
            var a = (float)actual;
            if (float.IsNaN(e)) Assert.True(float.IsNaN(a), $"{path}: expected NaN, got {a}");
            else Assert.True(BitConverter.SingleToInt32Bits(e) == BitConverter.SingleToInt32Bits(a), $"{path}: expected {e:R}, got {a:R}");
            return;
        }

        if (type == typeof(float3))
        {
            var e = (float3)expected;
            var a = (float3)actual;
            AssertEqualDeep($"{path}.x", e.x, a.x);
            AssertEqualDeep($"{path}.y", e.y, a.y);
            AssertEqualDeep($"{path}.z", e.z, a.z);
            return;
        }

        if (type.IsPrimitive || type.IsEnum || type == typeof(string))
        {
            Assert.True(Equals(expected, actual), $"{path}: expected '{expected}', got '{actual}'");
            return;
        }

        if (type.IsArray)
        {
            var eArr = (Array)expected;
            var aArr = (Array)actual;
            Assert.True(eArr.Length == aArr.Length, $"{path}.Length: expected {eArr.Length}, got {aArr.Length}");
            for (var i = 0; i < eArr.Length; i++)
                AssertEqualDeep($"{path}[{i}]", eArr.GetValue(i), aArr.GetValue(i));
            return;
        }

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            AssertEqualDeep($"{path}.{field.Name}", field.GetValue(expected), field.GetValue(actual));
    }
}
