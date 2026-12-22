/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Collections.Generic;
using CultMath;
using UnityEngine;

// Single Unity client/UI hook funnel onto ISfxSink.
// Defaults to CountingNullSfxSink so pre-t9b builds silently record per-cue counts
// with zero console warnings or audio glitches until SfxRouter attaches in cut-t9b.
public static class SfxHooks
{
    private static readonly CountingNullSfxSink _defaultSink = new CountingNullSfxSink();
    private static ISfxSink _sink = _defaultSink;
    private static readonly DelegatingSfxSink _liveSink = new DelegatingSfxSink(() => _sink);

    public static ISfxSink Sink => _sink;
    public static ISfxSink LiveSink => _liveSink;

    public static IReadOnlyDictionary<SfxCue, int> UnauthoredCounts => _defaultSink.Counts;

    public static FlightSfxState LastFlightState => _defaultSink.LastFlightState;

    public static void SetSink(ISfxSink sink)
    {
        _sink = sink ?? _defaultSink;
    }

    public static void ResetCounts()
    {
        _defaultSink.Reset();
    }

    public static void Emit(in SfxEvent sfx)
    {
        _sink.Emit(in sfx);
    }

    public static void UpdateFlight(in FlightSfxState state)
    {
        _sink.UpdateFlight(in state);
    }

    public static void EmitUi(SfxCue cue, float intensity = 1f)
    {
        var sfx = new SfxEvent(cue, SfxChannel.Ui, default, intensity);
        _sink.Emit(in sfx);
    }

    public static void EmitAlert(SfxCue cue, float3 position = default, float intensity = 1f)
    {
        var sfx = new SfxEvent(cue, SfxChannel.Alerts, position, intensity);
        _sink.Emit(in sfx);
    }

    public static void EmitClient(SfxCue cue, float3 position = default, float intensity = 1f, SfxChannel channel = SfxChannel.Effects)
    {
        var sfx = new SfxEvent(cue, channel, position, intensity);
        _sink.Emit(in sfx);
    }

    public static void EmitClient(SfxCue cue, Vector3 position, float intensity = 1f, SfxChannel channel = SfxChannel.Effects)
    {
        EmitClient(cue, new float3(position.x, position.y, position.z), intensity, channel);
    }
}
