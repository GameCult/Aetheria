#ifndef BRUSH_TIME_CGINC
#define BRUSH_TIME_CGINC

// Double-float flow clock lowered by VolumeSampling.LowerBrushTime: _BrushTime.x + _BrushTime.y == FlowClock.
float4 _BrushTime;

void brushTwoProd(float a, float b, out precise float p, out precise float err)
{
    p = a * b;
    precise float ah = asfloat(asuint(a) & 0xFFFFF000u);
    precise float al = a - ah;
    precise float bh = asfloat(asuint(b) & 0xFFFFF000u);
    precise float bl = b - bh;
    err = ((ah * bh - p) + ah * bl + al * bh) + al * bl;
}

void brushTwoSum(float a, float b, out precise float s, out precise float err)
{
    s = a + b;
    precise float v = s - a;
    err = (a - (s - v)) + (b - v);
}

// Exact modular phase ((_BrushTime.x + _BrushTime.y) * speed) mod (period.x + period.y) in [0, period.x).
// Period is passed as a float2(hi, lo) pair so irrational periods like 2*PI keep double-precision range reduction.
float BrushPhase(float speed, float2 period)
{
    if (speed == 0.0 || period.x <= 0.0) return 0.0;
    precise float prodHi, prodErr;
    brushTwoProd(_BrushTime.x, speed, prodHi, prodErr);
    precise float rHi, rLo;
    brushTwoSum(prodHi, prodErr + _BrushTime.y * speed, rHi, rLo);

    [unroll]
    for (int i = 0; i < 2; i++)
    {
        float k = floor(rHi / period.x + 0.5);
        precise float kpHi, kpErr;
        brushTwoProd(k, period.x, kpHi, kpErr);
        precise float dHi, dLo;
        brushTwoSum(rHi, -kpHi, dHi, dLo);
        brushTwoSum(dHi, (dLo + rLo) - (kpErr + k * period.y), rHi, rLo);
    }

    precise float phase = rHi + rLo;
    phase -= period.x * floor(phase / period.x);
    if (phase < 0.0) phase += period.x;
    if (phase >= period.x) phase -= period.x;
    return phase;
}

#endif
