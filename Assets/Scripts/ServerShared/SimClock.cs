/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;

// The one relation between simulation time and real time. Real seconds go in; whole fixed steps come out, each
// handed to the caller's step action with the same Step. Nothing else in the game converts frame time to sim time,
// and nothing integrates a sim quantity on this clock: presenters read Lead to draw ahead of the latest step
// (DrawAhead) and decide no sim fact.
public sealed class SimClock
{
    // The longest real time one frame may feed. A hitch (a load, a breakpoint) is a slow frame, not a burst of
    // catch-up steps.
    public const float MaxFrameSeconds = .1f;

    // Game steps per real second at design speed 1, and the sim seconds one step carries. The one owner of the game's
    // tick: RegionClock.Step is the one driver of a run's history and steps Zone.Update by GameStep. Design speed (ruling sim-speed-surface) will
    // set Step = DesignSpeed / TickRate in ForGame and nowhere else.
    public const int TickRate = 30;
    public const float GameStep = 1f / TickRate;

    public static SimClock ForGame() => new SimClock(GameStep, TickRate);

    private readonly double _period;
    private double _accumulator;
    private bool _advancing;

    public SimClock(float step, float stepsPerRealSecond)
    {
        if (!(step > 0) || !float.IsFinite(step)) throw new ArgumentOutOfRangeException(nameof(step));
        if (!(stepsPerRealSecond > 0) || !float.IsFinite(stepsPerRealSecond)) throw new ArgumentOutOfRangeException(nameof(stepsPerRealSecond));
        Step = step;
        StepsPerRealSecond = stepsPerRealSecond;
        _period = 1.0 / stepsPerRealSecond;
    }

    // Sim seconds per step, fixed for the clock's life.
    public float Step { get; }

    public float StepsPerRealSecond { get; }

    public long Steps { get; private set; }

    // Sim seconds since the last step, 0 <= Lead < Step.
    public float Lead => (float) (_accumulator * StepsPerRealSecond * Step);

    // Forgets the real time paid toward the next step (a new zone starts between steps). A step cannot do this to the
    // clock that is running it.
    public void Reset()
    {
        if (_advancing) throw new InvalidOperationException("A step cannot reset the clock that is running it.");
        _accumulator = 0;
    }

    private float _rate = 1f;

    // Real-time dilation: how much sim time a real second buys, in (0, 1]. It scales the real seconds fed and never
    // changes Step, so every step and trajectory is the same and only the wall-clock pace differs. Its one writer is
    // ActionGameManager, from TacticalView.TimeRate.
    public float Rate
    {
        get => _rate;
        set
        {
            // NaN is no rate: it would poison the accumulator for good (only Reset clears it), so it is refused and the
            // last rate stands. Anything else is clamped into (0, 1]: the sim never runs faster than real time or backward.
            if (float.IsNaN(value)) return;
            _rate = Math.Min(Math.Max(value, float.Epsilon), 1f);
        }
    }

    // Feeds real seconds (NaN or negative counts as none, one frame counts at most MaxFrameSeconds) and runs the whole
    // steps they pay for. Returns how many ran.
    public int Advance(float realSeconds, Action<float> step)
    {
        if (float.IsNaN(realSeconds)) return 0;
        _accumulator += Math.Min(Math.Max(realSeconds, 0f), MaxFrameSeconds) * (double) Rate;
        var ran = 0;
        _advancing = true;
        try
        {
            while (_accumulator >= _period)
            {
                _accumulator -= _period;
                step(Step);
                Steps++;
                ran++;
            }
        }
        finally { _advancing = false; }
        return ran;
    }
}
