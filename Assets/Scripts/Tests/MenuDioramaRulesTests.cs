/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using NUnit.Framework;
using static CultMath.math;

public class MenuDioramaRulesTests
{
    [Test]
    public void EvaluateWipe_FromRightAndFromLeft_MatchesPanelExponentAndClamps()
    {
        const float exp = 2f;
        foreach (float t in new[] { 0.1f, 0.25f, 0.5f, 0.75f, 0.9f })
        {
            float expectedEdge = pow(1f - t, exp);
            var right = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: true);
            Assert.AreEqual(0f, right.AnchorMinX, 1e-5f);
            Assert.AreEqual(expectedEdge, right.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, right.UvX, 1e-5f);
            Assert.AreEqual(expectedEdge, right.UvWidth, 1e-5f);
            Assert.AreEqual(right.AnchorSpan, right.UvWidth, 1e-5f);

            var left = MenuDioramaRules.EvaluateWipe(t, exp, fromRight: false);
            Assert.AreEqual(1f - expectedEdge, left.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, left.AnchorMaxX, 1e-5f);
            Assert.AreEqual(1f - expectedEdge, left.UvX, 1e-5f);
            Assert.AreEqual(expectedEdge, left.UvWidth, 1e-5f);
            Assert.AreEqual(left.AnchorSpan, left.UvWidth, 1e-5f);
        }

        foreach (float t in new[] { -0.5f, 0f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.AreEqual(0f, r.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, r.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, r.UvX, 1e-5f);
            Assert.AreEqual(1f, r.UvWidth, 1e-5f);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.AreEqual(0f, l.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, l.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, l.UvX, 1e-5f);
            Assert.AreEqual(1f, l.UvWidth, 1e-5f);
        }

        foreach (float t in new[] { 1f, 1.5f })
        {
            var r = MenuDioramaRules.EvaluateWipe(t, exp, true);
            Assert.AreEqual(0f, r.AnchorMinX, 1e-5f);
            Assert.AreEqual(0f, r.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, r.UvWidth, 1e-5f);

            var l = MenuDioramaRules.EvaluateWipe(t, exp, false);
            Assert.AreEqual(1f, l.AnchorMinX, 1e-5f);
            Assert.AreEqual(1f, l.AnchorMaxX, 1e-5f);
            Assert.AreEqual(0f, l.UvWidth, 1e-5f);
        }
    }

    [Test]
    public void ModeForScenarioId_MapsProfitsRisingAndDefaultsTerminus()
    {
        Assert.AreEqual(MenuDioramaMode.ProfitsRising, MenuDioramaRules.ModeForScenarioId("profits-rising"));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("demo-terminus"));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(null));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId(string.Empty));
        Assert.AreEqual(MenuDioramaMode.Terminus, MenuDioramaRules.ModeForScenarioId("unknown"));
    }
}
