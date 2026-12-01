/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System;
using Unity.Mathematics;

namespace Aetheria.FaunaDisplay
{
    // Body swim as a closed form of drawn time (ruling presenter-phase-from-zone-time): a wave travelling down the spine
    // chain, one phase step per spine bone. Pure: no state, no clock; the same drawn time gives the same pose however it
    // was reached, and a paused zone holds it.
    [Serializable]
    public struct SwimSettings
    {
        public float AmplitudeDegrees;   // peak bend of each spine bone
        public float PeriodSeconds;      // one full wave cycle
        public float PhasePerBone;       // cycles of lag per spine bone (0.1 = ten bones per wavelength)
        public float3 Axis;              // bend axis in the bone's local frame (X: pitch for a body along Z)

        public static SwimSettings Default => new SwimSettings { AmplitudeDegrees = 6f, PeriodSeconds = 4f, PhasePerBone = 0.08f, Axis = new float3(1, 0, 0) };
    }

    public static class SwimPose
    {
        // Extra local rotation (applied after the rest rotation) of the spine bone at spineIndex at drawn time t.
        public static quaternion Rotation(double t, int spineIndex, in SwimSettings s)
        {
            double cycles = t / math.max(s.PeriodSeconds, 1e-4f) - spineIndex * (double)s.PhasePerBone;
            float phase = (float)(cycles - math.floor(cycles));
            return quaternion.AxisAngle(math.normalizesafe(s.Axis, new float3(1, 0, 0)), math.radians(s.AmplitudeDegrees) * math.sin(phase * (2f * math.PI)));
        }
    }
}
