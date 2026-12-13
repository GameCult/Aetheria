/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using System.Collections.Generic;
using System.Linq;
using CultMath;
using GameCult.Caching;
using UniRx;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

public sealed class WeaponAndPilotControlTests : CombatFixture
{
    [Fact]
    public void TheShieldSwitchIsAPressAtTheStep()
    {
        var e = Build(TestSettings(), SolidShape(21, 3), equipShield: true);
        var shield = e.Target.Shield;
        Assert.NotNull(shield);
        Assert.True(shield.Item.Enabled.Value);

        e.Target.Command.ToggleShield();
        Assert.True(shield.Item.Enabled.Value, "nothing lands before the step");
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value);
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value, "the press is not replayed");

        e.Target.Command.ToggleShield();
        e.Target.Command.ToggleShield();
        e.Zone.Update(.1f);
        Assert.False(shield.Item.Enabled.Value, "two presses in a step cancel");
        e.Target.Command.ToggleShield();
        e.Zone.Update(.1f);
        Assert.True(shield.Item.Enabled.Value);
    }
}
