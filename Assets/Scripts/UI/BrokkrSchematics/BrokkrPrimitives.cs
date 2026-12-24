using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;

namespace Aetheria.BrokkrSchematics
{
    public enum BrokkrChassisTopology
    {
        None = 0,
        YFrame,
        HFrame,
        LFrame,
        HorseshoeCollar,
        ChevronProw,
        Hourglass,
        BoomGantry,
        TwinSpineLadder,
        DiamondStealth,
        CircularRing,
        OpenTruss,
        ChamferedArmor,
    }

    public enum BrokkrEra
    {
        EarlyIndustrial = 0,
        CorporateModular = 1,
        LateExotic = 2,
    }

    public enum BrokkrFinContour
    {
        Flat = 0,
        Taper = 1,
        Wing = 2,
        Stepped = 3,
    }

    public enum BrokkrMuzzleStyle
    {
        Plain = 0,
        Brake = 1,
        Rail = 2,
        Flared = 3,
        Lance = 4,
    }

    public enum BrokkrSpokeProfile
    {
        Bar = 0,
        Pylon = 1,
        Blade = 2,
        Horn = 3,
        Coil = 4,
    }

    public struct BrokkrChassisSockets
    {
        public float Cx;
        public float Cy;
        public float CoreCx;
        public float CoreCy;
        public float CoreR;
        public float TopY;
        public float BotY;
        public float LeftX;
        public float RightX;
        public float MountY;
        public float BodyW;
        public float BodyH;
    }

    /// <summary>
    /// Six unified parametric Brokkr 2D primitives ported from <c>brokkr_primitives.py</c>:
    /// <see cref="FinArray"/>, <see cref="BarrelCluster"/>, <see cref="NozzleCluster"/>,
    /// <see cref="RadialArray"/>, <see cref="ConduitRun"/>, and <see cref="ChassisFrame"/>.
    /// </summary>
    public static class BrokkrPrimitives
    {
        public static void FinArray(
            BrokkrDrawing d,
            float cx,
            float cy,
            int? count = null,
            float? span = null,
            float pitch = 0.06f,
            float length = 0.25f,
            float angleDeg = 0f,
            BrokkrFinContour contour = BrokkrFinContour.Flat,
            float thickness = 0.025f,
            bool bilateral = true,
            float spineGap = 0.10f,
            BrokkrThermalGroup finGroup = BrokkrThermalGroup.RadiatorFin)
        {
            if (count.HasValue == span.HasValue)
                throw new ArgumentException("FinArray requires exactly one of count or span.");

            float pitchUse = MathF.Max(1e-4f, pitch);
            int n;
            float actualSpan;
            if (count.HasValue)
            {
                n = Math.Max(1, count.Value);
                actualSpan = (n - 1) * pitchUse;
            }
            else
            {
                actualSpan = MathF.Max(0f, span.Value);
                n = actualSpan > pitchUse * 0.5f ? Math.Max(1, (int)MathF.Round(actualSpan / pitchUse) + 1) : 1;
                if (n > 1) pitchUse = actualSpan / (n - 1);
            }

            float ch = MathF.Min(0.006f, thickness * 0.30f);

            // Central manifold rail is Internal even on radiators; only the fins themselves carry finGroup.
            if (bilateral && spineGap > 1e-4f)
            {
                float railH = actualSpan + thickness * 1.4f;
                float railW = MathF.Max(0.024f, spineGap * 0.72f);
                d.AddChamferedRect(cx, cy, railW, railH, MathF.Min(0.012f, railW * 0.3f), angleDeg, BrokkrFillKind.Foreground, BrokkrThermalGroup.Internal);
            }
            else if (!bilateral && spineGap > 1e-4f)
            {
                float railH = actualSpan + thickness * 1.4f;
                float railW = MathF.Max(0.028f, MathF.Min(0.055f, spineGap * 0.65f));
                float railCx = cx + spineGap * 0.5f - railW * 0.35f;
                var railPts = BrokkrPathBuilder.RotatePoints(
                    BrokkrPathBuilder.ChamferedRectPts(railCx, cy, railW, railH, 0.008f),
                    cx, cy, angleDeg);
                d.AddPoly(railPts, closed: true, BrokkrFillKind.Foreground, BrokkrThermalGroup.Internal);
            }

            for (int i = 0; i < n; i++)
            {
                float t = n == 1 ? 0.5f : (float)i / (n - 1);
                float fy = cy - actualSpan * 0.5f + i * pitchUse;
                float scale = contour switch
                {
                    BrokkrFinContour.Flat => 1f,
                    BrokkrFinContour.Taper => 0.45f + 0.55f * t,
                    BrokkrFinContour.Wing => 1f - 0.46f * MathF.Pow(MathF.Abs(t - 0.5f) * 2f, 1.35f),
                    _ => (i % (n >= 5 ? 3 : 2)) switch { 0 => 1.0f, 1 => 0.78f, _ => 0.58f },
                };
                float finLen = MathF.Max(0.03f, length * scale);

                if (bilateral && spineGap <= 1e-4f)
                {
                    var pts = BrokkrPathBuilder.RotatePoints(
                        BrokkrPathBuilder.ChamferedRectPts(cx, fy, finLen, thickness, ch),
                        cx, cy, angleDeg);
                    d.AddPoly(pts, closed: true, BrokkrFillKind.Foreground, finGroup);
                }
                else
                {
                    int sideCount = bilateral ? 2 : 1;
                    for (int si = 0; si < sideCount; si++)
                    {
                        float s = (bilateral && si == 0) ? -1f : 1f;
                        float fx = cx + s * (spineGap * 0.5f + finLen * 0.5f);
                        IReadOnlyList<BrokkrPoint> pts;
                        if (contour == BrokkrFinContour.Wing)
                        {
                            float hw = finLen * 0.5f;
                            float ht = thickness * 0.5f;
                            float xIn = fx - s * hw;
                            float xOut = fx + s * hw;
                            float u = MathF.Abs(t - 0.5f) * 2f;
                            float slant = s * MathF.Min(finLen * 0.22f, 0.035f * u);
                            pts = BrokkrPathBuilder.EnsureWinding(new[]
                            {
                                new BrokkrPoint(xIn, fy - ht),
                                new BrokkrPoint(xOut - slant - s * ch, fy - ht),
                                new BrokkrPoint(xOut - slant, fy - ht + ch),
                                new BrokkrPoint(xOut, fy + ht - ch),
                                new BrokkrPoint(xOut - s * ch, fy + ht),
                                new BrokkrPoint(xIn, fy + ht),
                            }, ccw: false);
                        }
                        else
                        {
                            pts = BrokkrPathBuilder.ChamferedRectPts(fx, fy, finLen, thickness, ch);
                        }
                        d.AddPoly(BrokkrPathBuilder.RotatePoints(pts, cx, cy, angleDeg), closed: true, BrokkrFillKind.Foreground, finGroup);
                    }
                }
            }
        }

        public static void BarrelCluster(
            BrokkrDrawing d,
            float cx,
            float cy,
            int count = 2,
            float length = 0.45f,
            float bore = 0.06f,
            float spacing = 0.10f,
            BrokkrMuzzleStyle muzzleStyle = BrokkrMuzzleStyle.Plain,
            int recoilRibs = 0)
        {
            int n = Math.Max(1, count);
            float yBase = cy + length * 0.5f;
            float yTip = cy - length * 0.5f;
            float bw = MathF.Max(0.018f, bore);

            var xs = new float[n];
            for (int i = 0; i < n; i++)
                xs[i] = cx + (i - 0.5f * (n - 1)) * spacing;

            if (n > 1)
            {
                float clusterSpan = (n - 1) * spacing + bw * 1.9f;
                d.AddChamferedRect(cx, yBase - length * 0.10f, clusterSpan, MathF.Min(0.075f, length * 0.22f), 0.012f);
                if (muzzleStyle == BrokkrMuzzleStyle.Plain || muzzleStyle == BrokkrMuzzleStyle.Brake)
                {
                    float clampY = yTip + length * 0.24f;
                    float clampW = (n - 1) * spacing + bw * 1.55f;
                    d.AddChamferedRect(cx, clampY, clampW, MathF.Min(0.042f, length * 0.12f), 0.008f);
                    d.AddLine(cx - clampW * 0.44f, clampY, cx + clampW * 0.44f, clampY);
                }
            }

            for (int bi = 0; bi < n; bi++)
            {
                float bx = xs[bi];
                if (muzzleStyle == BrokkrMuzzleStyle.Plain)
                {
                    float s1H = length * 0.26f, s2H = length * 0.56f, s3H = length * 0.18f;
                    d.AddChamferedRect(bx, yBase - s1H * 0.5f, bw * 1.35f, s1H, 0.009f);
                    d.AddChamferedRect(bx, yBase - s1H - s2H * 0.5f, bw * 0.96f, s2H, 0.005f);
                    d.AddChamferedRect(bx, yTip + s3H * 0.5f, bw * 1.24f, s3H, 0.008f);
                    d.AddLine(bx, yTip + 0.015f, bx, yBase - 0.02f);
                }
                else if (muzzleStyle == BrokkrMuzzleStyle.Brake)
                {
                    float s1H = length * 0.28f, s2H = length * 0.48f, s3H = length * 0.24f;
                    float brakeW = bw * 1.58f;
                    d.AddChamferedRect(bx, yBase - s1H * 0.5f, bw * 1.32f, s1H, 0.010f);
                    d.AddChamferedRect(bx, yBase - s1H - s2H * 0.5f, bw * 0.92f, s2H, 0.005f);
                    float brakeCy = yTip + s3H * 0.5f;
                    d.AddChamferedRect(bx, brakeCy, brakeW, s3H, 0.010f);
                    float portH = MathF.Min(0.018f, s3H * 0.22f);
                    for (int vi = -1; vi <= 1; vi += 2)
                    {
                        float vyOff = vi < 0 ? -s3H * 0.20f : s3H * 0.16f;
                        for (int s = -1; s <= 1; s += 2)
                            d.AddChamferedRect(bx + s * (brakeW * 0.34f), brakeCy + vyOff, brakeW * 0.24f, portH, 0.003f, 0f, BrokkrFillKind.Cutout);
                    }
                }
                else if (muzzleStyle == BrokkrMuzzleStyle.Rail)
                {
                    float railW = MathF.Max(0.018f, bw * 0.56f);
                    float gap = MathF.Max(0.020f, bw * 0.68f);
                    float nd = MathF.Min(0.014f, railW * 0.38f);
                    int nNotches = Math.Max(2, Math.Min(5, (int)MathF.Round(length / 0.12f)));
                    float notchLen = MathF.Min(0.028f, length * 0.08f);
                    float tipCh = MathF.Min(0.018f, railW * 0.55f);
                    float collarH = MathF.Min(0.11f, length * 0.24f);
                    for (int sIdx = -1; sIdx <= 1; sIdx += 2)
                    {
                        float s = sIdx;
                        float xIn = bx + s * (gap * 0.5f);
                        float xOut = bx + s * (gap * 0.5f + railW);
                        var pts = new List<BrokkrPoint>(16)
                        {
                            new BrokkrPoint(xOut, yBase),
                            new BrokkrPoint(xOut, yTip + tipCh),
                            new BrokkrPoint(xOut - s * tipCh, yTip),
                            new BrokkrPoint(xIn + s * tipCh * 0.45f, yTip),
                            new BrokkrPoint(xIn, yTip + tipCh * 0.45f),
                        };
                        float notchSpan = length * 0.58f;
                        if (notchSpan > nNotches * notchLen)
                        {
                            float step = notchSpan / (nNotches + 0.5f);
                            float yStart = yTip + tipCh + step * 0.4f;
                            for (int k = 0; k < nNotches; k++)
                            {
                                float ny0 = yStart + k * step;
                                float ny1 = ny0 + notchLen;
                                if (ny1 < yBase - collarH - 0.015f)
                                {
                                    pts.Add(new BrokkrPoint(xIn, ny0));
                                    pts.Add(new BrokkrPoint(xIn + s * nd, ny0 + 0.004f));
                                    pts.Add(new BrokkrPoint(xIn + s * nd, ny1 - 0.004f));
                                    pts.Add(new BrokkrPoint(xIn, ny1));
                                }
                            }
                        }
                        pts.Add(new BrokkrPoint(xIn, yBase));
                        d.AddPoly(pts, closed: true);
                        float midX = 0.5f * (xIn + xOut) + s * (railW * 0.08f);
                        d.AddLine(midX, yTip + tipCh * 1.4f, midX, yBase - 0.015f);
                    }
                    d.AddChamferedRect(bx, yBase - collarH * 0.5f, gap + railW * 2.25f, collarH, 0.010f);
                    d.AddChamferedRect(bx, yTip + length * 0.46f, gap + railW * 2.1f, MathF.Min(0.038f, length * 0.10f), 0.007f);
                }
                else if (muzzleStyle == BrokkrMuzzleStyle.Flared)
                {
                    float neckH = length * 0.34f, lipH = length * 0.18f;
                    float neckW = bw * 1.25f, muzzleW = bw * 2.55f;
                    d.AddChamferedRect(bx, yBase - neckH * 0.5f, neckW, neckH, 0.010f);
                    d.AddTrapezoid(bx, yTip + lipH, yBase - neckH + 0.01f, muzzleW * 0.94f, neckW * 1.05f, chamferTop: 0.008f);
                    for (int ti = -1; ti <= 1; ti++)
                    {
                        float t = ti * 0.30f;
                        d.AddLine(bx + t * neckW * 0.72f, yBase - neckH + 0.01f, bx + t * muzzleW * 0.80f, yTip + lipH);
                    }
                    d.AddChamferedRect(bx, yTip + lipH * 0.5f, muzzleW, lipH, 0.008f);
                }
                else
                {
                    float spineW = bw * 1.18f;
                    float finH = length * 0.46f;
                    d.AddChamferedRect(bx, cy + length * 0.08f, spineW, length * 0.80f, 0.009f);
                    int nF = Math.Max(3, (int)MathF.Round(finH / 0.048f));
                    FinArray(
                        d, bx, yBase - finH * 0.52f,
                        count: nF, pitch: finH / Math.Max(1, nF),
                        length: bw * 2.5f, contour: BrokkrFinContour.Taper,
                        thickness: MathF.Min(0.022f, finH / (nF * 1.9f)),
                        bilateral: true, spineGap: 0f, finGroup: BrokkrThermalGroup.Internal);
                    float yNeck = yBase - finH;
                    d.AddChamferedRect(bx, yNeck - 0.02f, bw * 1.75f, 0.044f, 0.008f);
                    float yMid = 0.5f * (yTip + yNeck - 0.04f);
                    d.AddTrapezoid(bx, yMid, yNeck - 0.04f, bw * 1.15f, bw * 1.55f, chamferTop: 0.006f);
                    d.AddTrapezoid(bx, yTip, yMid - 0.006f, bw * 0.72f, bw * 1.12f, chamferTop: 0.005f);
                }

                if (recoilRibs > 0)
                {
                    float ribSpan = length * 0.34f;
                    float yRib0 = yBase - length * 0.20f;
                    float ribW = bw * (muzzleStyle != BrokkrMuzzleStyle.Rail ? 1.75f : 2.45f);
                    float ribH = MathF.Min(0.024f, ribSpan / (recoilRibs * 1.8f));
                    for (int ri = 0; ri < recoilRibs; ri++)
                    {
                        float t = recoilRibs == 1 ? 0.5f : (float)ri / (recoilRibs - 1);
                        d.AddChamferedRect(bx, yRib0 - t * ribSpan, ribW, ribH, 0.005f);
                    }
                }
            }
        }

        public static void NozzleCluster(
            BrokkrDrawing d,
            float cx,
            float cy,
            int count = 1,
            float bellFlare = 0.16f,
            float bellHeight = 0.20f,
            float throatRatio = 0.45f,
            int collarRibs = 2,
            float spacing = 0.24f,
            bool flip180 = false)
        {
            int n = Math.Max(1, count);
            var localD = new BrokkrDrawing(d.WCells, d.HCells, d.StrokeCells);
            float wExit = MathF.Max(0.06f, bellFlare);
            float wThroat = MathF.Max(0.03f, wExit * throatRatio);
            float h = MathF.Max(0.08f, bellHeight);
            float collarH = MathF.Min(0.036f, h * 0.16f);
            float lipH = MathF.Min(0.028f, h * 0.13f);
            float yTop = cy - h * 0.5f;
            float yBot = cy + h * 0.5f;

            if (n > 1)
            {
                float barW = (n - 1) * spacing + wThroat * 1.45f;
                localD.AddChamferedRect(cx, yTop + collarH * 0.35f, barW, collarH * 1.25f, 0.008f);
            }

            for (int ni = 0; ni < n; ni++)
            {
                float nx = cx + (ni - 0.5f * (n - 1)) * spacing;
                localD.AddChamferedRect(nx, yTop + collarH * 0.5f, wThroat * 1.15f, collarH, 0.006f);
                float yb0 = yTop + collarH;
                float yb1 = yBot - lipH;
                float ht = wThroat * 0.5f;
                float he = wExit * 0.5f;
                float ctrlY = yb0 + (yb1 - yb0) * 0.45f;
                var ops = new List<PathOp>(6)
                {
                    BrokkrPathBuilder.MoveTo(nx - ht, yb0),
                    BrokkrPathBuilder.LineTo(nx + ht, yb0),
                    BrokkrPathBuilder.CubicTo(nx + he * 0.85f, ctrlY, nx + he * 0.98f, yb1 - 0.015f, nx + he, yb1),
                    BrokkrPathBuilder.LineTo(nx - he, yb1),
                    BrokkrPathBuilder.CubicTo(nx - he * 0.98f, yb1 - 0.015f, nx - he * 0.85f, ctrlY, nx - ht, yb0),
                    BrokkrPathBuilder.CloseOp(),
                };
                localD.AddShape(ops, BrokkrFillKind.Foreground, BrokkrThermalGroup.Internal, hasStroke: true);

                for (int ri = 1; ri <= collarRibs; ri++)
                {
                    float frac = (float)ri / (collarRibs + 1);
                    float ry = yb0 + frac * (yb1 - yb0);
                    float rw = ht + (he - ht) * MathF.Pow(frac, 0.72f);
                    localD.AddLine(nx - rw * 0.95f, ry, nx + rw * 0.95f, ry);
                }
                localD.AddChamferedRect(nx, yb1 + lipH * 0.5f, wExit * 1.04f, lipH, 0.004f);
            }

            for (int i = 0; i < localD.Shapes.Count; i++)
            {
                var sh = localD.Shapes[i];
                var opsUse = flip180 ? BrokkrPathBuilder.FlipOps180(sh.Ops, d.WCells, d.HCells, cx, cy) : sh.Ops;
                d.AddShape(opsUse, sh.FillKind, sh.Group, sh.HasStroke, sh.StrokeWidthCells);
            }
        }

        public static void RadialArray(
            BrokkrDrawing d,
            float cx,
            float cy,
            int count = 6,
            float innerR = 0.12f,
            float outerR = 0.38f,
            BrokkrSpokeProfile spokeProfile = BrokkrSpokeProfile.Bar,
            float phaseDeg = 0f,
            int ringCount = 2)
        {
            int n = Math.Max(1, count);
            float rIn = MathF.Max(0.03f, innerR);
            float rOut = MathF.Max(rIn + 0.04f, outerR);
            float span = rOut - rIn;

            if (ringCount >= 2)
            {
                float bandW = MathF.Min(0.048f, span * 0.24f);
                d.AddRing(cx, cy, rOut * 0.96f, MathF.Max(rIn + 0.02f, rOut * 0.96f - bandW));
            }
            if (ringCount >= 3)
            {
                float rMid = rIn + span * 0.55f;
                d.AddRing(cx, cy, rMid, MathF.Max(rIn + 0.01f, rMid - 0.022f));
            }

            for (int i = 0; i < n; i++)
            {
                float deg = phaseDeg - 90f + i * (360f / n);
                float rad = deg * (MathF.PI / 180f);
                float ca = MathF.Cos(rad), sa = MathF.Sin(rad);

                if (spokeProfile == BrokkrSpokeProfile.Bar)
                {
                    float wBar = MathF.Min(0.052f, MathF.Max(0.024f, span * 0.20f));
                    d.AddAngledStrut(cx + ca * (rIn * 0.92f), cy + sa * (rIn * 0.92f), cx + ca * rOut, cy + sa * rOut, wBar, 0.007f);
                    d.AddLine(cx + ca * (rIn + 0.02f), cy + sa * (rIn + 0.02f), cx + ca * (rOut - 0.02f), cy + sa * (rOut - 0.02f));
                }
                else if (spokeProfile == BrokkrSpokeProfile.Pylon)
                {
                    float wi = MathF.Min(0.095f, MathF.Max(0.042f, span * 0.34f));
                    float wo = wi * 0.72f;
                    float ch = MathF.Min(0.014f, MathF.Min(wo * 0.45f, span * 0.25f));
                    AddRadialPoly(d, cx, cy, ca, sa, new[]
                    {
                        new BrokkrPoint(rIn * 0.92f, -wi * 0.5f),
                        new BrokkrPoint(rOut - ch, -wo * 0.5f),
                        new BrokkrPoint(rOut, -wo * 0.5f + ch),
                        new BrokkrPoint(rOut, wo * 0.5f - ch),
                        new BrokkrPoint(rOut - ch, wo * 0.5f),
                        new BrokkrPoint(rIn * 0.92f, wi * 0.5f),
                    });
                    d.AddLine(cx + ca * (rIn + 0.015f), cy + sa * (rIn + 0.015f), cx + ca * (rOut - ch), cy + sa * (rOut - ch));
                }
                else if (spokeProfile == BrokkrSpokeProfile.Blade)
                {
                    float wi = MathF.Min(0.055f, MathF.Max(0.028f, span * 0.20f));
                    float wo = MathF.Min(0.115f, wi * 1.95f);
                    float ch = MathF.Min(0.012f, MathF.Min(wo * 0.35f, span * 0.25f));
                    AddRadialPoly(d, cx, cy, ca, sa, new[]
                    {
                        new BrokkrPoint(rIn * 0.94f, -wi * 0.5f),
                        new BrokkrPoint(rOut - ch, -wo * 0.5f),
                        new BrokkrPoint(rOut, -wo * 0.5f + ch),
                        new BrokkrPoint(rOut, wo * 0.5f - ch),
                        new BrokkrPoint(rOut - ch, wo * 0.5f),
                        new BrokkrPoint(rIn * 0.94f, wi * 0.5f),
                    });
                    float rmid = (deg + 180f / n) * (MathF.PI / 180f);
                    AddRadialPoly(d, cx, cy, MathF.Cos(rmid), MathF.Sin(rmid), new[]
                    {
                        new BrokkrPoint(rIn * 1.02f, -0.013f),
                        new BrokkrPoint(rOut * 0.90f, -0.011f),
                        new BrokkrPoint(rOut * 0.90f, 0.011f),
                        new BrokkrPoint(rIn * 1.02f, 0.013f),
                    });
                }
                else if (spokeProfile == BrokkrSpokeProfile.Horn)
                {
                    float r0 = rIn + span * 0.20f;
                    float wi = MathF.Min(0.070f, MathF.Max(0.036f, span * 0.26f));
                    float wo = wi * 1.65f;
                    d.AddAngledStrut(cx + ca * (rIn * 0.90f), cy + sa * (rIn * 0.90f), cx + ca * r0, cy + sa * r0, wi * 0.65f, 0.005f);
                    AddRadialPoly(d, cx, cy, ca, sa, new[]
                    {
                        new BrokkrPoint(r0, -wi * 0.5f),
                        new BrokkrPoint(rOut - 0.016f, -wo * 0.5f),
                        new BrokkrPoint(rOut, -wo * 0.5f + 0.008f),
                        new BrokkrPoint(rOut, wo * 0.5f - 0.008f),
                        new BrokkrPoint(rOut - 0.016f, wo * 0.5f),
                        new BrokkrPoint(r0, wi * 0.5f),
                    });
                    d.AddLine(
                        cx + (rOut - 0.025f) * ca - (wo * 0.36f) * sa,
                        cy + (rOut - 0.025f) * sa + (wo * 0.36f) * ca,
                        cx + (rOut - 0.025f) * ca + (wo * 0.36f) * sa,
                        cy + (rOut - 0.025f) * sa - (wo * 0.36f) * ca);
                }
                else
                {
                    float rMid = 0.5f * (rIn + rOut);
                    float coilLen = span * 0.86f;
                    float coilW = MathF.Min(0.105f, MathF.Max(0.052f, span * 0.42f));
                    float mcx = cx + ca * rMid;
                    float mcy = cy + sa * rMid;
                    d.AddChamferedRect(mcx, mcy, coilLen, coilW, MathF.Min(0.014f, coilW * 0.25f), deg);
                    float nx = -sa, ny = ca;
                    for (int k = -1; k <= 1; k++)
                    {
                        float f = k * 0.28f;
                        float tx = mcx + ca * (f * coilLen);
                        float ty = mcy + sa * (f * coilLen);
                        d.AddLine(tx - nx * coilW * 0.44f, ty - ny * coilW * 0.44f, tx + nx * coilW * 0.44f, ty + ny * coilW * 0.44f);
                    }
                }
            }

            if (ringCount >= 1)
            {
                d.AddRing(cx, cy, rIn);
                d.AddRing(cx, cy, rIn * 0.54f, null, BrokkrFillKind.Cutout);
            }
        }

        public static void ConduitRun(
            BrokkrDrawing d,
            IReadOnlyList<BrokkrPoint> points,
            float gauge = 0.032f,
            float cornerRadius = 0.04f,
            int clamps = 0)
        {
            if (points == null || points.Count < 2)
                throw new ArgumentException("ConduitRun requires at least 2 points.", nameof(points));

            var smooth = RoundPolyline(points, MathF.Max(0f, cornerRadius));
            float hw = MathF.Max(0.006f, gauge) * 0.5f;
            int n = smooth.Count;
            var leftPts = new List<BrokkrPoint>(n);
            var rightPts = new List<BrokkrPoint>(n);

            for (int i = 0; i < n; i++)
            {
                var p = smooth[i];
                float dx, dy, scale = 1f;
                if (i == 0)
                {
                    dx = smooth[1].X - p.X;
                    dy = smooth[1].Y - p.Y;
                }
                else if (i == n - 1)
                {
                    dx = p.X - smooth[i - 1].X;
                    dy = p.Y - smooth[i - 1].Y;
                }
                else
                {
                    float dx1 = p.X - smooth[i - 1].X, dy1 = p.Y - smooth[i - 1].Y;
                    float dx2 = smooth[i + 1].X - p.X, dy2 = smooth[i + 1].Y - p.Y;
                    float l1 = MathF.Sqrt(dx1 * dx1 + dy1 * dy1); if (l1 < 1e-6f) l1 = 1f;
                    float l2 = MathF.Sqrt(dx2 * dx2 + dy2 * dy2); if (l2 < 1e-6f) l2 = 1f;
                    dx = dx1 / l1 + dx2 / l2;
                    dy = dy1 / l1 + dy2 / l2;
                    float n1x = -dy1 / l1, n1y = dx1 / l1;
                    float cLn = MathF.Sqrt(dx * dx + dy * dy); if (cLn < 1e-6f) cLn = 1f;
                    float dot = MathF.Max(0.55f, (-dy / cLn) * n1x + (dx / cLn) * n1y);
                    scale = MathF.Min(1.35f, 1f / dot);
                }
                float ln = MathF.Sqrt(dx * dx + dy * dy); if (ln < 1e-6f) ln = 1f;
                float nx = -dy / ln, ny = dx / ln;
                leftPts.Add(new BrokkrPoint(p.X + nx * hw * scale, p.Y + ny * hw * scale));
                rightPts.Add(new BrokkrPoint(p.X - nx * hw * scale, p.Y - ny * hw * scale));
            }

            var poly = new List<BrokkrPoint>(leftPts.Count + rightPts.Count);
            poly.AddRange(leftPts);
            for (int i = rightPts.Count - 1; i >= 0; i--)
                poly.Add(rightPts[i]);
            d.AddPoly(poly, closed: true);

            if (clamps > 0 && n >= 2)
            {
                var cum = new float[n];
                for (int i = 1; i < n; i++)
                {
                    float sdx = smooth[i].X - smooth[i - 1].X;
                    float sdy = smooth[i].Y - smooth[i - 1].Y;
                    cum[i] = cum[i - 1] + MathF.Sqrt(sdx * sdx + sdy * sdy);
                }
                float totalLen = cum[n - 1];
                if (totalLen > 1e-4f)
                {
                    float clampW = MathF.Max(0.020f, gauge * 0.72f);
                    float clampH = gauge * 1.55f;
                    for (int ci = 0; ci < clamps; ci++)
                    {
                        float targetS = totalLen * ((ci + 1f) / (clamps + 1f));
                        for (int si = 0; si < n - 1; si++)
                        {
                            if (cum[si] <= targetS && targetS <= cum[si + 1])
                            {
                                float segLen = MathF.Max(1e-6f, cum[si + 1] - cum[si]);
                                float t = (targetS - cum[si]) / segLen;
                                float px = smooth[si].X + t * (smooth[si + 1].X - smooth[si].X);
                                float py = smooth[si].Y + t * (smooth[si + 1].Y - smooth[si].Y);
                                float ang = MathF.Atan2(smooth[si + 1].Y - smooth[si].Y, smooth[si + 1].X - smooth[si].X) * (180f / MathF.PI);
                                d.AddChamferedRect(px, py, clampW, clampH, MathF.Min(0.006f, clampW * 0.25f), ang);
                                break;
                            }
                        }
                    }
                }
            }
        }

        public static BrokkrChassisSockets ChassisFrame(
            BrokkrDrawing d,
            float cx,
            float cy,
            float wCells,
            float hCells,
            BrokkrChassisTopology topology = BrokkrChassisTopology.YFrame,
            BrokkrEra era = BrokkrEra.CorporateModular,
            float chamfer = 0.10f)
        {
            float eraMult = era == BrokkrEra.EarlyIndustrial ? 0.55f : (era == BrokkrEra.LateExotic ? 1.45f : 1.0f);
            float ch = MathF.Max(0.012f, chamfer * eraMult);
            float wSpan = MathF.Max(0.68f, wCells - 0.22f);
            float hSpan = MathF.Max(0.68f, hCells - 0.22f);
            float minSpan = MathF.Min(wSpan, hSpan);

            var sockets = new BrokkrChassisSockets
            {
                Cx = cx,
                Cy = cy,
                CoreCx = cx,
                CoreCy = cy,
                CoreR = minSpan * 0.24f,
                TopY = cy - hSpan * 0.45f,
                BotY = cy + hSpan * 0.45f,
                LeftX = cx - wSpan * 0.46f,
                RightX = cx + wSpan * 0.46f,
                MountY = cy,
                BodyW = wSpan,
                BodyH = hSpan,
            };

            if (topology == BrokkrChassisTopology.None)
            {
                sockets.CoreR = 0.22f;
                sockets.TopY = cy - 0.22f;
                sockets.BotY = cy + 0.22f;
                sockets.LeftX = cx - 0.20f;
                sockets.RightX = cx + 0.20f;
                sockets.BodyW = 0.44f;
                sockets.BodyH = 0.44f;
                return sockets;
            }

            switch (topology)
            {
                case BrokkrChassisTopology.YFrame:
                {
                    float rArm = minSpan * 0.36f;
                    float rHub = minSpan * 0.19f;
                    float armW = era == BrokkrEra.EarlyIndustrial ? 0.068f : 0.056f;
                    float cyY = cy + 0.05f;
                    float[] angles = { -90f, 30f, 150f };
                    var anchors = new BrokkrPoint[3];
                    for (int i = 0; i < 3; i++)
                    {
                        float rad = angles[i] * (MathF.PI / 180f);
                        anchors[i] = new BrokkrPoint(cx + MathF.Cos(rad) * rArm, cyY + MathF.Sin(rad) * rArm);
                    }
                    d.AddAngledStrut(anchors[1].X, anchors[1].Y, anchors[2].X, anchors[2].Y, 0.048f, 0.008f);
                    for (int i = 0; i < 3; i++)
                    {
                        float rad = angles[i] * (MathF.PI / 180f);
                        float sx = cx + MathF.Cos(rad) * (rHub * 0.5f), sy = cyY + MathF.Sin(rad) * (rHub * 0.5f);
                        d.AddAngledStrut(sx, sy, anchors[i].X, anchors[i].Y, armW, 0.008f);
                        if (era != BrokkrEra.LateExotic)
                            d.AddLine(sx, sy, anchors[i].X, anchors[i].Y);
                    }
                    d.AddOctagon(cx, cyY, rHub, cutRatio: era == BrokkrEra.LateExotic ? 0.5f : 0.414f);
                    for (int i = 0; i < 3; i++)
                    {
                        d.AddArcBand(anchors[i].X, anchors[i].Y, 0.11f, 0.145f, angles[i] - 105f, angles[i] + 105f, 18);
                        d.AddRing(anchors[i].X, anchors[i].Y, 0.115f);
                        d.AddRing(anchors[i].X, anchors[i].Y, 0.052f, null, BrokkrFillKind.Cutout);
                    }
                    sockets.CoreCy = cyY;
                    sockets.CoreR = rHub * 0.85f;
                    sockets.TopY = anchors[0].Y - 0.08f;
                    sockets.BotY = anchors[1].Y + 0.08f;
                    break;
                }
                case BrokkrChassisTopology.HFrame:
                {
                    float colX = wSpan * 0.34f;
                    float colW = era == BrokkrEra.EarlyIndustrial ? 0.145f : 0.125f;
                    float colH = hSpan * 0.96f;
                    int bays = Math.Max(3, (int)MathF.Round(colH / 0.18f));
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float px = cx + s * colX;
                        if (era == BrokkrEra.EarlyIndustrial)
                        {
                            d.AddTrussBeam(px, cy - colH * 0.44f, px, cy + colH * 0.44f, colW, bays, railW: 0.022f);
                            for (int sy = -1; sy <= 1; sy += 2)
                                d.AddChamferedRect(px, cy + sy * (colH * 0.46f), colW * 1.24f, 0.048f, 0.010f);
                        }
                        else
                        {
                            d.AddChamferedRect(px, cy, colW, colH, MathF.Min(0.032f, ch * 0.25f));
                            d.AddChamferedRect(px, cy, colW * 0.46f, colH * 0.84f, 0.008f, 0f, BrokkrFillKind.None);
                        }
                    }
                    d.AddChamferedRect(cx, cy, colX * 2f + colW * 1.15f, 0.14f, MathF.Min(0.032f, ch * 0.25f));
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(cx, cy, 0.105f);
                    sockets.LeftX = cx - colX - colW * 0.5f;
                    sockets.RightX = cx + colX + colW * 0.5f;
                    sockets.CoreR = colX * 0.55f;
                    break;
                }
                case BrokkrChassisTopology.LFrame:
                {
                    float sx = cx - wSpan * 0.25f, sw = 0.14f, sh = hSpan * 0.96f;
                    float armY = cy + hSpan * 0.24f, armLen = wSpan * 0.68f, armH = 0.115f;
                    float xl = sx - sw * 0.5f, xr = sx + sw * 0.5f;
                    float yt = cy - sh * 0.5f, yb = cy + sh * 0.5f;
                    float yat = armY - armH * 0.5f, yab = armY + armH * 0.5f;
                    float xt = sx + armLen;
                    float c0 = MathF.Min(0.026f, ch * 0.24f);
                    float ec = MathF.Min(0.075f, MathF.Min(armLen * 0.3f, (yat - yt) * 0.35f));
                    d.AddPoly(new[]
                    {
                        new BrokkrPoint(xl + c0, yt), new BrokkrPoint(xr - c0, yt), new BrokkrPoint(xr, yt + c0),
                        new BrokkrPoint(xr, yat - ec), new BrokkrPoint(xr + ec, yat), new BrokkrPoint(xt - c0, yat),
                        new BrokkrPoint(xt, yat + c0), new BrokkrPoint(xt, yab - c0), new BrokkrPoint(xt - c0, yab),
                        new BrokkrPoint(xr + ec * 0.55f, yab), new BrokkrPoint(xr, yab + ec * 0.45f), new BrokkrPoint(xr, yb - c0),
                        new BrokkrPoint(xr - c0, yb), new BrokkrPoint(xl + c0, yb), new BrokkrPoint(xl, yb - c0),
                        new BrokkrPoint(xl, yt + c0),
                    }, closed: true);
                    d.AddChamferedRect(sx, cy - 0.04f, sw * 0.44f, sh * 0.52f, 0.008f, 0f, BrokkrFillKind.None);
                    if (era == BrokkrEra.EarlyIndustrial)
                        d.AddChamferedRect(xl - 0.045f, cy, 0.022f, sh * 0.66f, 0.005f);
                    sockets.CoreCx = sx + armLen * 0.46f;
                    sockets.CoreCy = armY - 0.12f;
                    sockets.CoreR = 0.15f;
                    sockets.LeftX = xl;
                    sockets.RightX = xt;
                    break;
                }
                case BrokkrChassisTopology.HorseshoeCollar:
                {
                    float rOut = minSpan * 0.46f, rIn = minSpan * 0.27f, armExt = hSpan * 0.42f, cyU = cy + 0.02f;
                    d.AddPoly(HorseshoePts(cx, cyU, rOut, rIn, armExt, 0.06f, MathF.Min(0.026f, ch * 0.24f)), closed: true);
                    float midR = 0.5f * (rOut + rIn);
                    d.AddArcBand(cx, cyU, midR - 0.022f, midR + 0.022f, 8f, 172f, 20, BrokkrFillKind.None);
                    d.AddRing(cx, cyU + 0.5f * (rOut + rIn), 0.105f, 0.055f);
                    if (era == BrokkrEra.EarlyIndustrial)
                    {
                        for (int s = -1; s <= 1; s += 2)
                            d.AddMountingLug(cx + s * rOut, cyU, s > 0 ? 0f : 180f, 0.06f, 0.06f, 0.012f);
                    }
                    sockets.CoreCy = cyU - 0.04f;
                    sockets.CoreR = rIn * 0.85f;
                    sockets.LeftX = cx - rOut;
                    sockets.RightX = cx + rOut;
                    break;
                }
                case BrokkrChassisTopology.ChevronProw:
                {
                    float topY = cy - hSpan * 0.50f, botY = cy + hSpan * 0.50f, midY = cy;
                    float sm = wSpan * 0.42f, sb = wSpan * 0.54f;
                    float gap = era == BrokkrEra.EarlyIndustrial ? 0.048f : (era == BrokkrEra.LateExotic ? 0.035f : 0.042f);
                    float strutW = era == BrokkrEra.EarlyIndustrial ? 0.048f : (era == BrokkrEra.LateExotic ? 0.034f : 0.040f);
                    for (int sIdx = -1; sIdx <= 1; sIdx += 2)
                    {
                        float s = sIdx;
                        d.AddAngledStrut(cx + s * 0.01f, midY + 0.08f, cx + s * sm * 0.85f, botY - 0.12f, strutW, 0.006f);
                        float x0 = cx + s * (gap * 0.5f), xSh = cx + s * (sm * 0.88f);
                        float wu = era == BrokkrEra.EarlyIndustrial ? 0.12f : 0.11f;
                        const float wl = 0.125f;
                        d.AddPoly(new[]
                        {
                            new BrokkrPoint(x0, topY), new BrokkrPoint(x0 + s * 0.032f, topY + 0.012f),
                            new BrokkrPoint(xSh, midY - 0.05f), new BrokkrPoint(xSh - s * wu, midY + 0.025f),
                            new BrokkrPoint(x0 + s * 0.005f, topY + 0.18f), new BrokkrPoint(x0, topY + 0.13f),
                        }, closed: true);
                        d.AddChamferedRect(xSh - s * (wu * 0.44f), midY + 0.015f, wu * 1.12f, 0.068f, 0.010f, s * 36f);
                        float xb = cx + s * sb;
                        d.AddPoly(new[]
                        {
                            new BrokkrPoint(xSh - s * 0.01f, midY + 0.025f), new BrokkrPoint(xb, midY + 0.14f),
                            new BrokkrPoint(xb, botY), new BrokkrPoint(xb - s * (wl * 1.15f), botY - 0.09f),
                            new BrokkrPoint(xSh - s * (wu * 0.90f), midY + 0.09f),
                        }, closed: true);
                    }
                    sockets.CoreCy = cy + 0.08f;
                    sockets.CoreR = 0.14f;
                    sockets.LeftX = cx - sb;
                    sockets.RightX = cx + sb;
                    sockets.TopY = topY;
                    sockets.BotY = botY;
                    break;
                }
                case BrokkrChassisTopology.Hourglass:
                {
                    float capSep = hSpan * 0.78f, capW = wSpan * 0.68f, capH = 0.175f;
                    float waistW = era != BrokkrEra.EarlyIndustrial ? 0.15f : 0.19f;
                    float tieX = capW * 0.43f;
                    for (int s = -1; s <= 1; s += 2)
                        d.AddChamferedRect(cx + s * tieX, cy, 0.034f, capSep - capH * 0.35f, 0.006f);
                    d.AddShape(HourglassOps(cx, cy, capSep * 0.5f - capH * 0.25f, capW * 0.70f, waistW), BrokkrFillKind.Foreground, BrokkrThermalGroup.Internal);
                    d.AddShape(HourglassOps(cx, cy, capSep * 0.5f - capH * 0.35f, capW * 0.40f, waistW * 0.45f), BrokkrFillKind.None, BrokkrThermalGroup.Internal);
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        float yc = cy + sy * (capSep * 0.5f);
                        d.AddChamferedRect(cx, yc, capW, capH, MathF.Min(0.065f, ch * 0.55f));
                        d.AddChamferedRect(cx, yc + sy * (capH * 0.54f), capW * 0.56f, 0.040f, 0.010f);
                    }
                    sockets.CoreR = waistW * 0.72f;
                    sockets.LeftX = cx - capW * 0.5f;
                    sockets.RightX = cx + capW * 0.5f;
                    sockets.TopY = cy - capSep * 0.5f - capH * 0.5f;
                    sockets.BotY = cy + capSep * 0.5f + capH * 0.5f;
                    break;
                }
                case BrokkrChassisTopology.BoomGantry:
                {
                    float bx = cx - wSpan * 0.28f, by = cy + 0.05f;
                    float bw = era == BrokkrEra.EarlyIndustrial ? 0.28f : (era == BrokkrEra.LateExotic ? 0.22f : 0.25f);
                    float bh = hSpan * 0.68f;
                    float ex = cx + wSpan * 0.05f, ey = cy - hSpan * 0.32f;
                    float tx = cx + wSpan * 0.44f, ty = cy - hSpan * 0.10f;
                    float boomW = era == BrokkrEra.EarlyIndustrial ? 0.090f : (era == BrokkrEra.LateExotic ? 0.068f : 0.082f);
                    float foreW = era == BrokkrEra.EarlyIndustrial ? 0.078f : (era == BrokkrEra.LateExotic ? 0.060f : 0.072f);
                    d.AddChamferedRect(bx, by, bw, bh, MathF.Min(0.048f, ch * 0.45f));
                    for (int sy = -1; sy <= 1; sy += 2)
                        d.AddChamferedRect(bx - 0.02f, by + sy * (bh * 0.5f + 0.02f), bw * 0.70f, 0.048f, 0.010f);
                    d.AddAngledStrut(bx + bw * 0.12f, by - bh * 0.26f, ex, ey, boomW, 0.012f);
                    d.AddAngledStrut(bx + bw * 0.22f, by - bh * 0.10f, ex - 0.03f, ey + 0.05f, 0.036f, 0.006f);
                    if (era == BrokkrEra.EarlyIndustrial)
                        d.AddAngledStrut(bx + bw * 0.18f, by + bh * 0.12f, 0.5f * (bx + ex), 0.5f * (by + ey), 0.038f, 0.006f);
                    d.AddAngledStrut(ex, ey, tx, ty, foreW, 0.012f);
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(ex, ey, 0.056f);
                    else
                        d.AddRing(ex, ey, 0.054f);
                    d.AddRing(ex, ey, 0.024f, null, BrokkrFillKind.Cutout);
                    float angF = MathF.Atan2(ty - ey, tx - ex) * (180f / MathF.PI);
                    d.AddChamferedRect(tx, ty + 0.014f, 0.090f, 0.064f, 0.012f, angF);
                    d.AddAngledStrut(tx - 0.022f, ty + 0.025f, tx - 0.036f, ty + 0.082f, 0.026f, 0.004f);
                    d.AddAngledStrut(tx + 0.022f, ty + 0.025f, tx + 0.018f, ty + 0.082f, 0.026f, 0.004f);
                    sockets.CoreCx = bx;
                    sockets.CoreCy = by + 0.02f;
                    sockets.CoreR = bw * 0.42f;
                    sockets.LeftX = bx - bw * 0.5f;
                    sockets.RightX = tx;
                    sockets.TopY = ey - 0.04f;
                    break;
                }
                case BrokkrChassisTopology.TwinSpineLadder:
                {
                    float rxOff = wSpan * 0.24f;
                    float rw = era == BrokkrEra.EarlyIndustrial ? 0.135f : (era == BrokkrEra.LateExotic ? 0.108f : 0.125f);
                    float rh = hSpan * 0.98f;
                    int nRungs = Math.Max(3, (int)MathF.Round(3f * hCells));
                    for (int s = -1; s <= 1; s += 2)
                    {
                        float px = cx + s * rxOff;
                        d.AddChamferedRect(px, cy, rw, rh, MathF.Min(0.022f, ch * 0.22f));
                        d.AddChamferedRect(px, cy, rw * 0.52f, rh - 0.06f, 0.008f, 0f, BrokkrFillKind.Cutout);
                        if (era == BrokkrEra.EarlyIndustrial)
                        {
                            for (int sy = -1; sy <= 1; sy += 2)
                                d.AddChamferedRect(px, cy + sy * (rh * 0.47f), rw * 1.32f, 0.052f, 0.008f);
                        }
                    }
                    float rungW = rxOff * 2f + rw * 1.15f;
                    for (int i = 0; i < nRungs; i++)
                    {
                        float frac = nRungs == 1 ? 0f : (float)i / (nRungs - 1) - 0.5f;
                        float ry = cy + frac * (rh * 0.64f);
                        d.AddChamferedRect(cx, ry, rungW, 0.082f, 0.014f);
                        d.AddChamferedRect(cx, ry, rxOff * 1.38f, 0.034f, 0.006f, 0f, BrokkrFillKind.Cutout);
                        if (era == BrokkrEra.LateExotic)
                            d.AddOctagon(cx, ry, 0.044f);
                    }
                    sockets.CoreR = rxOff * 0.55f;
                    sockets.LeftX = cx - rxOff - rw * 0.5f;
                    sockets.RightX = cx + rxOff + rw * 0.5f;
                    break;
                }
                case BrokkrChassisTopology.DiamondStealth:
                {
                    float topY = cy - hSpan * 0.52f, botY = cy + hSpan * 0.52f;
                    float hw = era == BrokkrEra.EarlyIndustrial ? wSpan * 0.39f : (era == BrokkrEra.LateExotic ? wSpan * 0.31f : wSpan * 0.34f);
                    float nw = era == BrokkrEra.EarlyIndustrial ? 0.084f : (era == BrokkrEra.LateExotic ? 0.048f : 0.068f);
                    float sw = wSpan * 0.26f;
                    for (int s = -1; s <= 1; s += 2)
                    {
                        d.AddPoly(new[]
                        {
                            new BrokkrPoint(cx + s * (hw * 0.60f), cy + 0.14f),
                            new BrokkrPoint(cx + s * (hw * 1.12f), botY - 0.05f),
                            new BrokkrPoint(cx + s * hw, botY),
                            new BrokkrPoint(cx + s * (hw * 0.28f), botY - 0.08f),
                        }, closed: true);
                        if (era == BrokkrEra.EarlyIndustrial)
                            d.AddMountingLug(cx + s * (hw * 0.94f), cy + 0.02f, s > 0 ? 0f : 180f, 0.062f, 0.066f, 0.012f);
                        else if (era == BrokkrEra.LateExotic)
                            d.AddAngledStrut(cx + s * (nw * 0.85f), topY + 0.12f, cx + s * (hw * 1.06f), cy - 0.08f, 0.026f, 0.005f);
                    }
                    var outerPts = new[]
                    {
                        new BrokkrPoint(cx - nw * 0.5f, topY), new BrokkrPoint(cx + nw * 0.5f, topY),
                        new BrokkrPoint(cx + hw, cy - 0.04f), new BrokkrPoint(cx + hw, cy + 0.05f),
                        new BrokkrPoint(cx + nw * 0.45f, botY), new BrokkrPoint(cx - nw * 0.45f, botY),
                        new BrokkrPoint(cx - hw, cy + 0.05f), new BrokkrPoint(cx - hw, cy - 0.04f),
                    };
                    float shw = sw * 0.5f;
                    var holePts = new[]
                    {
                        new BrokkrPoint(cx - shw * 0.45f, topY + 0.10f), new BrokkrPoint(cx + shw * 0.45f, topY + 0.10f),
                        new BrokkrPoint(cx + shw, cy), new BrokkrPoint(cx + shw * 0.45f, botY - 0.10f),
                        new BrokkrPoint(cx - shw * 0.45f, botY - 0.10f), new BrokkrPoint(cx - shw, cy),
                    };
                    d.AddHollowPolys(outerPts, new[] { holePts });
                    sockets.CoreR = shw * 0.85f;
                    sockets.LeftX = cx - hw;
                    sockets.RightX = cx + hw;
                    sockets.TopY = topY;
                    sockets.BotY = botY;
                    break;
                }
                case BrokkrChassisTopology.CircularRing:
                {
                    float rOut = minSpan * 0.46f, rIn = minSpan * 0.28f;
                    int nLugs = era == BrokkrEra.LateExotic ? 6 : 4;
                    float phase = nLugs == 6 ? 30f : 45f;
                    for (int i = 0; i < nLugs; i++)
                    {
                        float deg = phase + i * (360f / nLugs);
                        float rad = deg * (MathF.PI / 180f);
                        d.AddMountingLug(
                            cx + MathF.Cos(rad) * (rOut - 0.025f),
                            cy + MathF.Sin(rad) * (rOut - 0.025f),
                            deg,
                            era == BrokkrEra.EarlyIndustrial ? 0.068f : 0.055f,
                            era == BrokkrEra.EarlyIndustrial ? 0.078f : 0.062f,
                            0.013f);
                    }
                    if (era == BrokkrEra.LateExotic)
                    {
                        d.AddHollowPolys(
                            BrokkrPathBuilder.OctagonPts(cx, cy, rOut, rOut),
                            new[] { BrokkrPathBuilder.OctagonPts(cx, cy, rIn, rIn) });
                    }
                    else
                    {
                        d.AddRing(cx, cy, rOut, rIn);
                        if (era == BrokkrEra.CorporateModular)
                            d.AddRing(cx, cy, 0.5f * (rOut + rIn), null, BrokkrFillKind.None);
                    }
                    sockets.CoreR = rIn * 0.88f;
                    sockets.LeftX = cx - rOut;
                    sockets.RightX = cx + rOut;
                    sockets.TopY = cy - rOut;
                    sockets.BotY = cy + rOut;
                    break;
                }
                case BrokkrChassisTopology.OpenTruss:
                {
                    float rw = era == BrokkrEra.LateExotic ? 0.056f : 0.068f;
                    float railW = era == BrokkrEra.LateExotic ? 0.012f : 0.016f;
                    bool crossX = era == BrokkrEra.EarlyIndustrial;
                    int bays = Math.Max(3, (int)MathF.Round(wSpan / 0.16f));
                    float hw = wSpan * 0.5f - rw * 0.5f, hh = hSpan * 0.5f - rw * 0.5f;
                    d.AddTrussBeam(cx - hw, cy - hh, cx + hw, cy - hh, rw, bays, crossX: crossX, railW: railW);
                    d.AddTrussBeam(cx - hw, cy + hh, cx + hw, cy + hh, rw, bays, crossX: crossX, railW: railW);
                    d.AddTrussBeam(cx - hw, cy - hh, cx - hw, cy + hh, rw, bays, crossX: crossX, railW: railW);
                    d.AddTrussBeam(cx + hw, cy - hh, cx + hw, cy + hh, rw, bays, crossX: crossX, railW: railW);
                    float gusset = era == BrokkrEra.EarlyIndustrial ? 0.135f : 0.115f;
                    float rivetR = era == BrokkrEra.EarlyIndustrial ? 0.011f : 0.008f;
                    for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        float gx = cx + sx * (wSpan * 0.5f - gusset * 0.44f);
                        float gy = cy + sy * (hSpan * 0.5f - gusset * 0.44f);
                        if (era == BrokkrEra.LateExotic)
                            d.AddOctagon(gx, gy, gusset * 0.46f);
                        else
                            d.AddRivetedHatchPanel(gx, gy, gusset, gusset, MathF.Min(0.036f, ch * 0.35f), rivetR);
                    }
                    sockets.CoreR = minSpan * 0.28f;
                    break;
                }
                default: // ChamferedArmor
                {
                    if (era == BrokkrEra.EarlyIndustrial)
                    {
                        for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                        {
                            float deg = MathF.Atan2(sy, sx) * (180f / MathF.PI);
                            d.AddMountingLug(cx + sx * (wSpan * 0.43f), cy + sy * (hSpan * 0.43f), deg, 0.075f, 0.078f, 0.014f);
                        }
                    }
                    d.AddChamferedRect(cx, cy, wSpan, hSpan, ch);
                    d.AddChamferedRect(cx, cy, wSpan * 0.80f, hSpan * 0.80f, ch * 0.72f, 0f, BrokkrFillKind.None);
                    if (era == BrokkrEra.LateExotic)
                        d.AddOctagon(cx, cy, minSpan * 0.28f, fillKind: BrokkrFillKind.None);
                    else if (era == BrokkrEra.CorporateModular)
                    {
                        for (int sy = -1; sy <= 1; sy += 2)
                            d.AddLouverVentBank(cx, cy + sy * (hSpan * 0.38f), wSpan * 0.28f, 0.055f, 2, 0.012f);
                    }
                    sockets.CoreR = minSpan * 0.24f;
                    break;
                }
            }

            return sockets;
        }

        private static void AddRadialPoly(BrokkrDrawing d, float cx, float cy, float ca, float sa, BrokkrPoint[] local)
        {
            var pts = new BrokkrPoint[local.Length];
            for (int i = 0; i < local.Length; i++)
                pts[i] = new BrokkrPoint(cx + local[i].X * ca - local[i].Y * sa, cy + local[i].X * sa + local[i].Y * ca);
            d.AddPoly(pts, closed: true);
        }

        private static List<BrokkrPoint> RoundPolyline(IReadOnlyList<BrokkrPoint> pts, float cornerRadius)
        {
            if (pts.Count < 3 || cornerRadius <= 1e-5f)
                return new List<BrokkrPoint>(pts);

            var outPts = new List<BrokkrPoint>(pts.Count * 6) { pts[0] };
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var p0 = pts[i - 1];
                var p1 = pts[i];
                var p2 = pts[i + 1];
                float dx1 = p1.X - p0.X, dy1 = p1.Y - p0.Y;
                float dx2 = p2.X - p1.X, dy2 = p2.Y - p1.Y;
                float l1 = MathF.Sqrt(dx1 * dx1 + dy1 * dy1);
                float l2 = MathF.Sqrt(dx2 * dx2 + dy2 * dy2);
                if (l1 < 1e-6f || l2 < 1e-6f) continue;
                float u1x = dx1 / l1, u1y = dy1 / l1;
                float u2x = dx2 / l2, u2y = dy2 / l2;
                float dot = MathF.Max(-0.999f, MathF.Min(0.999f, u1x * u2x + u1y * u2y));
                if (dot > 0.995f)
                {
                    outPts.Add(p1);
                    continue;
                }
                float trim = MathF.Min(cornerRadius, MathF.Min(l1 * 0.44f, l2 * 0.44f));
                float pax = p1.X - u1x * trim, pay = p1.Y - u1y * trim;
                float pbx = p1.X + u2x * trim, pby = p1.Y + u2y * trim;
                const int steps = 6;
                for (int k = 0; k <= steps; k++)
                {
                    float t = (float)k / steps;
                    float mt = 1f - t;
                    outPts.Add(new BrokkrPoint(
                        mt * mt * pax + 2f * mt * t * p1.X + t * t * pbx,
                        mt * mt * pay + 2f * mt * t * p1.Y + t * t * pby));
                }
            }
            outPts.Add(pts[pts.Count - 1]);
            return outPts;
        }

        private static List<BrokkrPoint> HorseshoePts(
            float cx, float cy, float rOut, float rIn, float armExt, float armInward, float tipCh, int steps = 28)
        {
            var outer = new List<BrokkrPoint>();
            var inner = new List<BrokkrPoint>();
            float yTip = cy - armExt;
            float thick = MathF.Max(0.04f, rOut - rIn);
            float ch = MathF.Min(tipCh, MathF.Min(thick * 0.42f, armExt * 0.5f));
            float rxOutTop = rOut - armInward;
            float rxInTop = rxOutTop - thick * 0.85f;

            outer.Add(new BrokkrPoint(cx + rxInTop + ch * 0.6f, yTip));
            outer.Add(new BrokkrPoint(cx + rxOutTop - ch, yTip));
            outer.Add(new BrokkrPoint(cx + rxOutTop, yTip + ch));
            outer.Add(new BrokkrPoint(cx + rOut * 1.02f, cy - armExt * 0.25f));
            for (int i = 0; i <= steps; i++)
            {
                float ang = (float)i / steps * MathF.PI;
                float ca = MathF.Cos(ang), sa = MathF.Sin(ang);
                outer.Add(new BrokkrPoint(cx + ca * rOut, cy + sa * rOut));
                inner.Add(new BrokkrPoint(cx + ca * rIn, cy + sa * rIn));
            }
            outer.Add(new BrokkrPoint(cx - rOut * 1.02f, cy - armExt * 0.25f));
            outer.Add(new BrokkrPoint(cx - rxOutTop, yTip + ch));
            outer.Add(new BrokkrPoint(cx - rxOutTop + ch, yTip));
            outer.Add(new BrokkrPoint(cx - rxInTop - ch * 0.6f, yTip));

            outer.Add(new BrokkrPoint(cx - rxInTop, yTip + ch * 0.5f));
            for (int i = inner.Count - 1; i >= 0; i--)
                outer.Add(inner[i]);
            outer.Add(new BrokkrPoint(cx + rxInTop, yTip + ch * 0.5f));
            return BrokkrPathBuilder.EnsureWinding(outer, ccw: false);
        }

        private static List<PathOp> HourglassOps(float cx, float cy, float halfH, float wEnd, float wWaist)
        {
            float he = wEnd * 0.5f;
            float hw = wWaist * 0.5f;
            float yt = cy - halfH;
            float yb = cy + halfH;
            float dyC = halfH * 0.55f;
            return new List<PathOp>(8)
            {
                BrokkrPathBuilder.MoveTo(cx - he, yt),
                BrokkrPathBuilder.LineTo(cx + he, yt),
                BrokkrPathBuilder.CubicTo(cx + he, yt + dyC, cx + hw, cy - dyC * 0.45f, cx + hw, cy),
                BrokkrPathBuilder.CubicTo(cx + hw, cy + dyC * 0.45f, cx + he, yb - dyC, cx + he, yb),
                BrokkrPathBuilder.LineTo(cx - he, yb),
                BrokkrPathBuilder.CubicTo(cx - he, yb - dyC, cx - hw, cy + dyC * 0.45f, cx - hw, cy),
                BrokkrPathBuilder.CubicTo(cx - hw, cy - dyC * 0.45f, cx - he, yt + dyC, cx - he, yt),
                BrokkrPathBuilder.CloseOp(),
            };
        }
    }
}
