using System;
using CultMath;
using static CultMath.math;

// The one law that turns a wanted heading into a facing command. Ship.Update reads only Ship.Turn; whoever
// wants the hull to face somewhere (the player's face-the-aim state, an agent state) asks here and writes Turn.
public static class Steering
{
    const float Deadband = .01f;
    // Horizons (s) used to clamp proportional turn demand against the hull's live yaw rate
    // (Envelope.Clockwise / CounterClockwise). Outside NearAlignmentAngle, clamp to one SimClock.GameStep
    // (30 Hz) so a single step cannot jump past the target while preserving the sqrt(|d|) curve at large
    // bearings (e.g. 45 deg). Inside NearAlignmentAngle (~28.6 deg), clamp to 2 * SimClock.GameStep so a
    // settling tick closes half the remaining angle per step with zero overshoot even when thruster output
    // rebounds as power brownout eases.
    const float ClampHorizon = SimClock.GameStep;
    const float SettleHorizon = SimClock.GameStep * 2f;
    const float NearAlignmentAngle = 0.5f;

    // Positive is clockwise. Lateral component of the heading with sqrt shaping, a deadband, and a step-rate
    // clamp against the hull's live turn authority near alignment; a heading behind the hull turns at full
    // demand (its lateral component alone would vanish at exactly astern). A zero or non-finite heading holds course.
    public static float Toward(Ship ship, float2 heading)
    {
        if (!float.IsFinite(heading.x) || !float.IsFinite(heading.y) || lengthsq(heading) < 1e-12f) return 0f;
        var dir = normalize(ship.Direction);
        var wanted = normalize(heading);
        var d = dot(wanted, dir.Rotate(ItemRotation.Clockwise));
        var f = dot(wanted, dir);
        if (f < 0f) return d < 0f ? -1f : 1f;
        if (abs(d) < Deadband) return 0f;
        var demand = sqrt(abs(d));
        var maxRate = d > 0f ? ship.Envelope.Clockwise : ship.Envelope.CounterClockwise;
        if (maxRate > 0f)
        {
            var angle = atan2(abs(d), f);
            var horizon = angle < NearAlignmentAngle ? SettleHorizon : ClampHorizon;
            var maxDemand = angle / (maxRate * horizon);
            if (maxDemand < demand) demand = maxDemand;
        }
        return demand * sign(d);
    }
}
