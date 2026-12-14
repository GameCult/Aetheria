using GameCult.Caching;
using System;
using System.Collections.Generic;
using System.Globalization;
using CultMath;
using MessagePack;
using static CultMath.math;

// CompatibleSchemaIds accepts pre-cut-t9b player.cc stores written before Key(7) (AudioSettings) was added.
[CultDocument("aetheria.playersettings", "1", CompatibleSchemaIds = new[] { "sha256:f1526b24086c50a8e692146eb094be8ccc1802bd02285491e5648bb79ab42a4c" }), CultGlobal, MessagePackObject]
public class PlayerSettings
{
    [Key(0)] public string Name = "Anonymous";
    // Keys 1 and 2 are retired; an older player.cc that still carries them loads, and they are dropped.
    [Key(3)] public Dictionary<string, string> HashedStoryFiles = new Dictionary<string, string>();
    [Key(4)] public PlayerGameplaySettings GameplaySettings = new PlayerGameplaySettings();
    [Key(5)] public PlayerInputSettings InputSettings = new PlayerInputSettings();
    [Key(6)] public PlayerGraphicsSettings GraphicsSettings = new PlayerGraphicsSettings();
    [Key(7)] public PlayerAudioSettings AudioSettings = new PlayerAudioSettings();

    public string FormatTemperature(float t)
    {
        return GameplaySettings.TemperatureUnit switch
        {
            TemperatureUnit.Kelvin => $"{Format(t)}°K",
            TemperatureUnit.Celsius => $"{Format(t - 273.15f)}°C",
            TemperatureUnit.Fahrenheit => $"{Format(t * (9f / 5) - 459.67f)}°F",
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    public float ParseTemperature(string s)
    {
        var t = float.Parse(s);
        return GameplaySettings.TemperatureUnit switch
        {
            TemperatureUnit.Kelvin => t,
            TemperatureUnit.Celsius => t + 273.15f,
            TemperatureUnit.Fahrenheit => (t - 32) * (5f / 9) + 273.15f,
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    public string Format(float d)
    {
        var magnitude = d == 0.0f ? 0 : (int)Math.Floor(Math.Log10(Math.Abs(d))) + 1;
        var digits = GameplaySettings.SignificantDigits;
        digits -= magnitude;
        if (digits < 0)
            digits = 0;
        var strdec = d.ToString($"N{digits}");
        var dec = Convert.ToChar(CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);
        return strdec.Contains(CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator) ? strdec.TrimEnd('0').TrimEnd(dec) : strdec;
    }
}

[MessagePackObject]
public class PlayerGameplaySettings
{
    [Key(0)] public TemperatureUnit TemperatureUnit = TemperatureUnit.Celsius;
    [Key(1)] public int SignificantDigits = 3;
}

[MessagePackObject]
public class PlayerGraphicsSettings
{
    [Key(0)] public Quality NebulaQuality = Quality.Normal;
    // Key 1, retired: ShowAsteroidsInMinimap (minimap belts always draw)
    // How hard the camera shakes when the player's ship takes an impact: 0 off, 1 full (Feedback.Cue).
    [Key(2)] public float ScreenShake = 1f;
}

[MessagePackObject]
public class PlayerInputSettings
{
    // Binding override paths by action name, then binding index. A tuple key has no hash-resistant comparer, so
    // MessagePack's untrusted-data security refuses to read it back.
    [Key(0)] public Dictionary<string, Dictionary<int, string>> InputActionMap = new Dictionary<string, Dictionary<int, string>>();
    [Key(1)] public List<string> ActionBarInputs = new List<string>();
    [Key(2)] public float2 Sensitivity = float2(-0.001f, 0.001f);
}

[MessagePackObject]
public class PlayerAudioSettings
{
    [Key(0)] public float MasterVolume = 1f;
    [Key(1)] public float EffectsVolume = 1f;
    [Key(2)] public float UiVolume = 1f;
    [Key(3)] public float AlertsVolume = 1f;
    [Key(4)] public float AmbienceVolume = 1f;
    [Key(5)] public float MusicVolume = 1f;
    [Key(6)] public bool Muted = false;

    public float GainFor(SfxChannel channel)
    {
        if (Muted) return 0f;
        float channelGain;
        switch (channel)
        {
            case SfxChannel.Effects: channelGain = EffectsVolume; break;
            case SfxChannel.Ui: channelGain = UiVolume; break;
            case SfxChannel.Alerts: channelGain = AlertsVolume; break;
            case SfxChannel.Ambience: channelGain = AmbienceVolume; break;
            default: channelGain = 1f; break;
        }
        return clamp(MasterVolume, 0f, 1f) * clamp(channelGain, 0f, 1f);
    }
}

public enum Quality
{
    Low,
    Normal,
    High,
    Ultra
}