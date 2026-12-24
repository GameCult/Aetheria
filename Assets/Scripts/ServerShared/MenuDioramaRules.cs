/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using static CultMath.math;

public enum MenuDioramaMode
{
    Terminus = 0,
    ProfitsRising = 1,
}

public readonly struct WipeSlice
{
    public float AnchorMinX { get; }
    public float AnchorMaxX { get; }
    public float UvX { get; }
    public float UvWidth { get; }
    public float AnchorSpan => AnchorMaxX - AnchorMinX;

    public WipeSlice(float anchorMinX, float anchorMaxX, float uvX, float uvWidth)
    {
        AnchorMinX = anchorMinX;
        AnchorMaxX = anchorMaxX;
        UvX = uvX;
        UvWidth = uvWidth;
    }
}

public static class MenuDioramaRules
{
    public static MenuDioramaMode ModeForScenarioId(string scenarioId) =>
        string.Equals(scenarioId, "profits-rising", StringComparison.OrdinalIgnoreCase)
            ? MenuDioramaMode.ProfitsRising
            : MenuDioramaMode.Terminus;

    public static WipeSlice EvaluateWipe(float lerp, float exponent, bool fromRight)
    {
        float t = clamp(lerp, 0f, 1f);
        float exp = max(exponent, 0.001f);
        float edgeX = t <= 0f ? 1f : t >= 1f ? 0f : pow(1f - t, exp);
        return fromRight
            ? new WipeSlice(0f, edgeX, 0f, edgeX)
            : new WipeSlice(1f - edgeX, 1f, 1f - edgeX, edgeX);
    }
}
