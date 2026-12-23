using System;
using System.Collections.Generic;
using GameCult.Thing.Contract;

namespace Aetheria.BrokkrSchematics
{
    public enum BrokkrThermalGroup
    {
        Internal = 0,
        RadiatorFin = 1,
        Stroke = 2,
    }

    public enum BrokkrFillKind
    {
        None = 0,
        Foreground = 1,
        Cutout = 2,
    }

    public readonly struct BrokkrPoint
    {
        public readonly float X;
        public readonly float Y;

        public BrokkrPoint(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    public sealed class BrokkrShape
    {
        public List<PathOp> Ops { get; }
        public BrokkrFillKind FillKind { get; }
        public BrokkrThermalGroup Group { get; }
        public bool HasStroke { get; }
        public float StrokeWidthCells { get; }

        public BrokkrShape(
            List<PathOp> ops,
            BrokkrFillKind fillKind,
            BrokkrThermalGroup group,
            bool hasStroke,
            float strokeWidthCells)
        {
            Ops = ops ?? throw new ArgumentNullException(nameof(ops));
            FillKind = fillKind;
            Group = group;
            HasStroke = hasStroke;
            StrokeWidthCells = strokeWidthCells;
        }
    }

    public readonly struct BrokkrPathLayer
    {
        public readonly PathOp[] Ops;
        public readonly long CacheKey;
        public readonly BrokkrThermalGroup Group;
        public readonly BrokkrThermalGroup SourceGroup;
        public readonly bool IsCutout;

        public BrokkrPathLayer(
            PathOp[] ops,
            long cacheKey,
            BrokkrThermalGroup group,
            BrokkrThermalGroup sourceGroup,
            bool isCutout)
        {
            Ops = ops;
            CacheKey = cacheKey;
            Group = group;
            SourceGroup = sourceGroup;
            IsCutout = isCutout;
        }
    }

    public sealed class BrokkrDrawing
    {
        public int WCells { get; }
        public int HCells { get; }
        public float StrokeCells { get; }
        public List<BrokkrShape> Shapes { get; } = new List<BrokkrShape>();

        public BrokkrDrawing(int wCells = 1, int hCells = 1, float strokeCells = BrokkrPathBuilder.StrokeCells)
        {
            WCells = Math.Max(1, wCells);
            HCells = Math.Max(1, hCells);
            StrokeCells = strokeCells;
        }

        public BrokkrShape AddShape(
            List<PathOp> ops,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal,
            bool hasStroke = true,
            float? strokeWidthCells = null)
        {
            var shape = new BrokkrShape(
                ops,
                fillKind,
                group,
                hasStroke,
                strokeWidthCells ?? StrokeCells);
            Shapes.Add(shape);
            return shape;
        }

        public BrokkrShape AddPoly(
            IReadOnlyList<BrokkrPoint> pts,
            bool closed = true,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal,
            bool hasStroke = true,
            bool? ccw = false)
        {
            var ops = BrokkrPathBuilder.PolyOps(pts, closed, closed ? ccw : null);
            return AddShape(ops, closed ? fillKind : BrokkrFillKind.None, group, hasStroke);
        }

        public BrokkrShape AddHollowPolys(
            IReadOnlyList<BrokkrPoint> outerPts,
            IReadOnlyList<IReadOnlyList<BrokkrPoint>> holePolys,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal,
            bool hasStroke = true)
        {
            var ops = BrokkrPathBuilder.PolyOps(outerPts, closed: true, ccw: false);
            for (int i = 0; i < holePolys.Count; i++)
            {
                var hole = holePolys[i];
                if (hole.Count >= 3)
                    ops.AddRange(BrokkrPathBuilder.PolyOps(hole, closed: true, ccw: true));
            }
            return AddShape(ops, fillKind, group, hasStroke);
        }

        public BrokkrShape AddLine(
            float x0, float y0, float x1, float y1,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            var ops = new List<PathOp>(2)
            {
                BrokkrPathBuilder.MoveTo(x0, y0),
                BrokkrPathBuilder.LineTo(x1, y1),
            };
            return AddShape(ops, BrokkrFillKind.None, group, hasStroke: true);
        }

        public BrokkrDrawing Flip180()
        {
            var flipped = new BrokkrDrawing(WCells, HCells, StrokeCells);
            for (int i = 0; i < Shapes.Count; i++)
            {
                var sh = Shapes[i];
                flipped.Shapes.Add(new BrokkrShape(
                    BrokkrPathBuilder.FlipOps180(sh.Ops, WCells, HCells),
                    sh.FillKind,
                    sh.Group,
                    sh.HasStroke,
                    sh.StrokeWidthCells));
            }
            return flipped;
        }

        public BrokkrDrawing Rotate90CW()
        {
            var rotated = new BrokkrDrawing(HCells, WCells, StrokeCells);
            for (int i = 0; i < Shapes.Count; i++)
            {
                var sh = Shapes[i];
                rotated.Shapes.Add(new BrokkrShape(
                    BrokkrPathBuilder.RotateOps90CW(sh.Ops, HCells),
                    sh.FillKind,
                    sh.Group,
                    sh.HasStroke,
                    sh.StrokeWidthCells));
            }
            return rotated;
        }

        public BrokkrDrawing Rotate90CCW()
        {
            var rotated = new BrokkrDrawing(HCells, WCells, StrokeCells);
            for (int i = 0; i < Shapes.Count; i++)
            {
                var sh = Shapes[i];
                rotated.Shapes.Add(new BrokkrShape(
                    BrokkrPathBuilder.RotateOps90CCW(sh.Ops, WCells),
                    sh.FillKind,
                    sh.Group,
                    sh.HasStroke,
                    sh.StrokeWidthCells));
            }
            return rotated;
        }

        public BrokkrShape AddChamferedRect(
            float cx, float cy, float w, float h,
            float chamfer = 0.03f,
            float angleDeg = 0f,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal,
            bool hasStroke = true)
        {
            var pts = BrokkrPathBuilder.ChamferedRectPts(cx, cy, w, h, chamfer);
            if (MathF.Abs(angleDeg) > 1e-6f)
                pts = BrokkrPathBuilder.RotatePoints(pts, cx, cy, angleDeg);
            return AddPoly(pts, closed: true, fillKind, group, hasStroke);
        }

        public BrokkrShape AddTrapezoid(
            float cx, float yTop, float yBot, float wTop, float wBot,
            float chamferTop = 0f, float chamferBot = 0f,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float ht = wTop * 0.5f;
            float hb = wBot * 0.5f;
            float dy = MathF.Abs(yBot - yTop);
            float ct = MathF.Min(chamferTop, MathF.Min(ht * 0.7f, dy * 0.35f));
            float cb = MathF.Min(chamferBot, MathF.Min(hb * 0.7f, dy * 0.35f));
            var pts = new List<BrokkrPoint>(8);
            if (ct > 1e-5f)
            {
                pts.Add(new BrokkrPoint(cx - ht, yTop + ct));
                pts.Add(new BrokkrPoint(cx - ht + ct, yTop));
                pts.Add(new BrokkrPoint(cx + ht - ct, yTop));
                pts.Add(new BrokkrPoint(cx + ht, yTop + ct));
            }
            else
            {
                pts.Add(new BrokkrPoint(cx - ht, yTop));
                pts.Add(new BrokkrPoint(cx + ht, yTop));
            }
            if (cb > 1e-5f)
            {
                pts.Add(new BrokkrPoint(cx + hb, yBot - cb));
                pts.Add(new BrokkrPoint(cx + hb - cb, yBot));
                pts.Add(new BrokkrPoint(cx - hb + cb, yBot));
                pts.Add(new BrokkrPoint(cx - hb, yBot - cb));
            }
            else
            {
                pts.Add(new BrokkrPoint(cx + hb, yBot));
                pts.Add(new BrokkrPoint(cx - hb, yBot));
            }
            return AddPoly(pts, closed: true, fillKind, group);
        }

        public BrokkrShape AddAngledStrut(
            float x0, float y0, float x1, float y1, float width,
            float chamfer = 0.008f,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float dx = x1 - x0;
            float dy = y1 - y0;
            float ln = MathF.Sqrt(dx * dx + dy * dy);
            if (ln < 1e-5f) return null;
            float ang = MathF.Atan2(dy, dx) * (180f / MathF.PI);
            return AddChamferedRect(
                0.5f * (x0 + x1), 0.5f * (y0 + y1), ln, width,
                MathF.Min(chamfer, width * 0.35f), ang, fillKind, group);
        }

        public BrokkrShape AddOctagon(
            float cx, float cy, float rx, float? ry = null, float cutRatio = 0.41421356f,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            return AddPoly(BrokkrPathBuilder.OctagonPts(cx, cy, rx, ry ?? rx, cutRatio), closed: true, fillKind, group);
        }

        public BrokkrShape AddArcBand(
            float cx, float cy, float rIn, float rOut, float startDeg, float endDeg, int steps = 24,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            return AddPoly(BrokkrPathBuilder.ArcBandPts(cx, cy, rIn, rOut, startDeg, endDeg, steps), closed: true, fillKind, group);
        }

        public BrokkrShape AddRing(
            float cx, float cy, float rOuter, float? rInner = null,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            var ops = BrokkrPathBuilder.CircleOps(cx, cy, rOuter, ccw: false);
            if (rInner.HasValue && rInner.Value > 1e-5f)
                ops.AddRange(BrokkrPathBuilder.CircleOps(cx, cy, rInner.Value, ccw: true));
            return AddShape(ops, fillKind, group, hasStroke: true);
        }

        public BrokkrShape AddMountingLug(
            float cx, float cy, float angleDeg,
            float length = 0.08f, float width = 0.07f, float boltR = 0.015f, float chamfer = 0.018f,
            BrokkrFillKind fillKind = BrokkrFillKind.Foreground,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float rad = angleDeg * (MathF.PI / 180f);
            float ca = MathF.Cos(rad);
            float sa = MathF.Sin(rad);
            float hw = width * 0.5f;
            float ch = MathF.Min(chamfer, MathF.Min(hw * 0.8f, length * 0.5f));
            var local = new BrokkrPoint[]
            {
                new BrokkrPoint(-0.01f, -hw),
                new BrokkrPoint(length - ch, -hw),
                new BrokkrPoint(length, -hw + ch),
                new BrokkrPoint(length, hw - ch),
                new BrokkrPoint(length - ch, hw),
                new BrokkrPoint(-0.01f, hw),
            };
            var pts = new List<BrokkrPoint>(local.Length);
            for (int i = 0; i < local.Length; i++)
                pts.Add(new BrokkrPoint(cx + local[i].X * ca - local[i].Y * sa, cy + local[i].X * sa + local[i].Y * ca));

            if (boltR > 1e-5f)
            {
                float bx = cx + (length * 0.58f) * ca;
                float by = cy + (length * 0.58f) * sa;
                var ops = BrokkrPathBuilder.PolyOps(pts, closed: true, ccw: false);
                ops.AddRange(BrokkrPathBuilder.CircleOps(bx, by, boltR, ccw: true));
                return AddShape(ops, fillKind, group, hasStroke: true);
            }
            return AddPoly(pts, closed: true, fillKind, group);
        }

        public void AddTrussBeam(
            float x0, float y0, float x1, float y1,
            float width = 0.08f, int bays = 3, bool crossX = true, float railW = 0.018f,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float dx = x1 - x0;
            float dy = y1 - y0;
            float ln = MathF.Sqrt(dx * dx + dy * dy);
            if (ln < 1e-4f) return;
            float ux = dx / ln;
            float uy = dy / ln;
            float nx = -uy;
            float ny = ux;
            float hw = width * 0.5f;
            float hr = railW * 0.5f;
            float rc = hw - hr;

            for (int sIdx = -1; sIdx <= 1; sIdx += 2)
            {
                float s = sIdx;
                var p0 = new BrokkrPoint(x0 + nx * s * rc, y0 + ny * s * rc);
                var p1 = new BrokkrPoint(x1 + nx * s * rc, y1 + ny * s * rc);
                AddPoly(new[]
                {
                    new BrokkrPoint(p0.X - nx * hr, p0.Y - ny * hr),
                    new BrokkrPoint(p1.X - nx * hr, p1.Y - ny * hr),
                    new BrokkrPoint(p1.X + nx * hr, p1.Y + ny * hr),
                    new BrokkrPoint(p0.X + nx * hr, p0.Y + ny * hr),
                }, closed: true, BrokkrFillKind.Foreground, group);
            }

            int nBays = Math.Max(1, bays);
            float inHw = MathF.Max(0.008f, hw - railW);
            for (int i = 0; i < nBays; i++)
            {
                float t0 = (float)i / nBays;
                float t1 = (float)(i + 1) / nBays;
                float ax = x0 + ux * ln * t0, ay = y0 + uy * ln * t0;
                float bx = x0 + ux * ln * t1, by = y0 + uy * ln * t1;
                var aL = new BrokkrPoint(ax + nx * inHw, ay + ny * inHw);
                var aR = new BrokkrPoint(ax - nx * inHw, ay - ny * inHw);
                var bL = new BrokkrPoint(bx + nx * inHw, by + ny * inHw);
                var bR = new BrokkrPoint(bx - nx * inHw, by - ny * inHw);
                if (crossX)
                {
                    AddLine(aL.X, aL.Y, bR.X, bR.Y, group);
                    AddLine(aR.X, aR.Y, bL.X, bL.Y, group);
                }
                else if (i % 2 == 0)
                {
                    AddLine(aL.X, aL.Y, bR.X, bR.Y, group);
                }
                else
                {
                    AddLine(aR.X, aR.Y, bL.X, bL.Y, group);
                }
                if (i > 0) AddLine(aL.X, aL.Y, aR.X, aR.Y, group);
            }
        }

        public void AddLouverVentBank(
            float cx, float cy, float w, float h, int numSlots = 3, float slotH = 0.018f, float chamfer = 0.006f,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            int n = Math.Max(1, numSlots);
            for (int i = 0; i < n; i++)
            {
                float frac = (i + 0.5f) / n - 0.5f;
                float yy = cy + frac * h;
                AddChamferedRect(cx, yy, w, slotH, MathF.Min(chamfer, slotH * 0.45f), 0f, BrokkrFillKind.Cutout, group);
            }
        }

        public void AddRivetedHatchPanel(
            float cx, float cy, float w, float h, float chamfer = 0.02f, float rivetR = 0.008f, float rivetInset = 0.025f,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            AddChamferedRect(cx, cy, w, h, chamfer, 0f, BrokkrFillKind.Foreground, group);
            float ix = MathF.Max(0f, w * 0.5f - rivetInset);
            float iy = MathF.Max(0f, h * 0.5f - rivetInset);
            for (int sx = -1; sx <= 1; sx += 2)
            for (int sy = -1; sy <= 1; sy += 2)
                AddRing(cx + sx * ix, cy + sy * iy, rivetR, null, BrokkrFillKind.Cutout, group);
        }

        public void AddPropellantDrum(
            float cx, float cy, float w, float h, float capH = 0.032f, int bands = 1,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float ch = MathF.Min(w * 0.38f, capH);
            AddChamferedRect(cx, cy, w, h, ch, 0f, BrokkrFillKind.Foreground, group);
            if (h > capH * 2.5f)
            {
                AddLine(cx - w * 0.48f, cy - h * 0.5f + capH, cx + w * 0.48f, cy - h * 0.5f + capH, group);
                AddLine(cx - w * 0.48f, cy + h * 0.5f - capH, cx + w * 0.48f, cy + h * 0.5f - capH, group);
            }
            for (int i = 0; i < bands; i++)
            {
                float frac = (i + 1f) / (bands + 1f);
                float by = (cy - h * 0.5f + capH) + frac * MathF.Max(0.01f, h - 2f * capH);
                AddChamferedRect(cx, by, w * 1.08f, 0.018f, 0.004f, 0f, BrokkrFillKind.Foreground, group);
            }
        }

        public void AddCoilPack(
            float cx, float cy, float w, float h, int numTurns = 5, bool vertical = true, float chamfer = 0.012f,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            AddChamferedRect(cx, cy, w, h, chamfer, 0f, BrokkrFillKind.Foreground, group);
            int n = Math.Max(2, numTurns);
            if (vertical)
            {
                float pad = MathF.Min(0.018f, h * 0.12f);
                float usable = h - 2f * pad;
                for (int i = 0; i < n; i++)
                {
                    float t = (float)i / Math.Max(1, n - 1);
                    float yy = cy - usable * 0.5f + t * usable;
                    AddLine(cx - w * 0.46f, yy, cx + w * 0.46f, yy, group);
                }
            }
            else
            {
                float pad = MathF.Min(0.018f, w * 0.12f);
                float usable = w - 2f * pad;
                for (int i = 0; i < n; i++)
                {
                    float t = (float)i / Math.Max(1, n - 1);
                    float xx = cx - usable * 0.5f + t * usable;
                    AddLine(xx, cy - h * 0.46f, xx, cy + h * 0.46f, group);
                }
            }
        }

        public void AddParabolicArcDish(
            float cx, float cy, float spanW, float depthH, float thickness = 0.036f,
            BrokkrThermalGroup group = BrokkrThermalGroup.Internal)
        {
            float hw = spanW * 0.5f;
            float yTips = cy - depthH * 0.52f;
            float yMidIn = cy + depthH * 0.25f;
            float yMidOut = yMidIn + thickness;
            float yTipsOut = yTips + thickness * 0.38f;
            float ctrlInY = 2f * yMidIn - yTips;
            float ctrlOutY = 2f * yMidOut - yTipsOut;
            var ops = new List<PathOp>(5)
            {
                BrokkrPathBuilder.MoveTo(cx - hw, yTips),
                BrokkrPathBuilder.CubicTo(cx - hw * 0.45f, ctrlInY, cx + hw * 0.45f, ctrlInY, cx + hw, yTips),
                BrokkrPathBuilder.LineTo(cx + hw * 0.96f, yTipsOut),
                BrokkrPathBuilder.CubicTo(cx + hw * 0.45f, ctrlOutY, cx - hw * 0.45f, ctrlOutY, cx - hw * 0.96f, yTipsOut),
                BrokkrPathBuilder.CloseOp(),
            };
            AddShape(ops, BrokkrFillKind.Foreground, group, hasStroke: true);
        }
    }

    public static class BrokkrPathBuilder
    {
        public const float StrokeCells = 0.0115f;
        public const float CircleKappa = 0.5522847498307936f;

        private const ulong FnvOffsetBasis = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        public static double Round5(float v) => Math.Round(v, 5);

        public static PathMoveTo MoveTo(float x, float y) => new PathMoveTo(Round5(x), Round5(y));
        public static PathLineTo LineTo(float x, float y) => new PathLineTo(Round5(x), Round5(y));
        public static PathCubicTo CubicTo(float cx1, float cy1, float cx2, float cy2, float x, float y) =>
            new PathCubicTo(Round5(cx1), Round5(cy1), Round5(cx2), Round5(cy2), Round5(x), Round5(y));
        public static PathOpClose CloseOp() => new PathOpClose();

        public static float SignedArea(IReadOnlyList<BrokkrPoint> pts)
        {
            int n = pts.Count;
            if (n < 3) return 0f;
            double area = 0.0;
            for (int i = 0; i < n; i++)
            {
                var p0 = pts[i];
                var p1 = pts[(i + 1) % n];
                area += (double)p0.X * p1.Y - (double)p1.X * p0.Y;
            }
            return (float)(0.5 * area);
        }

        public static List<BrokkrPoint> EnsureWinding(IReadOnlyList<BrokkrPoint> pts, bool ccw = false)
        {
            var list = new List<BrokkrPoint>(pts);
            if (list.Count < 3) return list;
            float area = SignedArea(list);
            if ((ccw && area > 0f) || (!ccw && area < 0f))
                list.Reverse();
            return list;
        }

        public static List<BrokkrPoint> RotatePoints(IReadOnlyList<BrokkrPoint> pts, float cx, float cy, float angleDeg)
        {
            var list = new List<BrokkrPoint>(pts.Count);
            if (MathF.Abs(angleDeg) < 1e-7f)
            {
                list.AddRange(pts);
                return list;
            }
            float rad = angleDeg * (MathF.PI / 180f);
            float ca = MathF.Cos(rad);
            float sa = MathF.Sin(rad);
            for (int i = 0; i < pts.Count; i++)
            {
                float dx = pts[i].X - cx;
                float dy = pts[i].Y - cy;
                list.Add(new BrokkrPoint(cx + dx * ca - dy * sa, cy + dx * sa + dy * ca));
            }
            return list;
        }

        public static List<PathOp> FlipOps180(IReadOnlyList<PathOp> ops, float wCells, float hCells, float? cx = null, float? cy = null)
        {
            float px = cx.HasValue ? 2f * cx.Value : wCells;
            float py = cy.HasValue ? 2f * cy.Value : hCells;
            var outOps = new List<PathOp>(ops.Count);
            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m:
                        outOps.Add(MoveTo(px - (float)m.X, py - (float)m.Y));
                        break;
                    case PathLineTo l:
                        outOps.Add(LineTo(px - (float)l.X, py - (float)l.Y));
                        break;
                    case PathCubicTo c:
                        outOps.Add(CubicTo(
                            px - (float)c.C1x, py - (float)c.C1y,
                            px - (float)c.C2x, py - (float)c.C2y,
                            px - (float)c.X, py - (float)c.Y));
                        break;
                    case PathOpClose:
                        outOps.Add(CloseOp());
                        break;
                }
            }
            return outOps;
        }

        public static List<PathOp> RotateOps90CW(IReadOnlyList<PathOp> ops, float srcH)
        {
            var outOps = new List<PathOp>(ops.Count);
            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m:
                        outOps.Add(MoveTo(srcH - (float)m.Y, (float)m.X));
                        break;
                    case PathLineTo l:
                        outOps.Add(LineTo(srcH - (float)l.Y, (float)l.X));
                        break;
                    case PathCubicTo c:
                        outOps.Add(CubicTo(
                            srcH - (float)c.C1y, (float)c.C1x,
                            srcH - (float)c.C2y, (float)c.C2x,
                            srcH - (float)c.Y, (float)c.X));
                        break;
                    case PathOpClose:
                        outOps.Add(CloseOp());
                        break;
                }
            }
            return outOps;
        }

        public static List<PathOp> RotateOps90CCW(IReadOnlyList<PathOp> ops, float srcW)
        {
            var outOps = new List<PathOp>(ops.Count);
            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m:
                        outOps.Add(MoveTo((float)m.Y, srcW - (float)m.X));
                        break;
                    case PathLineTo l:
                        outOps.Add(LineTo((float)l.Y, srcW - (float)l.X));
                        break;
                    case PathCubicTo c:
                        outOps.Add(CubicTo(
                            (float)c.C1y, srcW - (float)c.C1x,
                            (float)c.C2y, srcW - (float)c.C2x,
                            (float)c.Y, srcW - (float)c.X));
                        break;
                    case PathOpClose:
                        outOps.Add(CloseOp());
                        break;
                }
            }
            return outOps;
        }

        public static PathOp[] ScaleOps(IReadOnlyList<PathOp> ops, float scale)
        {
            var outOps = new PathOp[ops.Count];
            for (int i = 0; i < ops.Count; i++)
            {
                outOps[i] = ops[i] switch
                {
                    PathMoveTo m => new PathMoveTo(Math.Round(m.X * scale, 5), Math.Round(m.Y * scale, 5)),
                    PathLineTo l => new PathLineTo(Math.Round(l.X * scale, 5), Math.Round(l.Y * scale, 5)),
                    PathCubicTo c => new PathCubicTo(
                        Math.Round(c.C1x * scale, 5), Math.Round(c.C1y * scale, 5),
                        Math.Round(c.C2x * scale, 5), Math.Round(c.C2y * scale, 5),
                        Math.Round(c.X * scale, 5), Math.Round(c.Y * scale, 5)),
                    _ => new PathOpClose(),
                };
            }
            return outOps;
        }

        public static List<PathOp> CircleOps(float cx, float cy, float r, bool ccw = false)
        {
            float k = r * CircleKappa;
            if (!ccw)
            {
                return new List<PathOp>(6)
                {
                    MoveTo(cx, cy - r),
                    CubicTo(cx + k, cy - r, cx + r, cy - k, cx + r, cy),
                    CubicTo(cx + r, cy + k, cx + k, cy + r, cx, cy + r),
                    CubicTo(cx - k, cy + r, cx - r, cy + k, cx - r, cy),
                    CubicTo(cx - r, cy - k, cx - k, cy - r, cx, cy - r),
                    CloseOp(),
                };
            }
            return new List<PathOp>(6)
            {
                MoveTo(cx, cy - r),
                CubicTo(cx - k, cy - r, cx - r, cy - k, cx - r, cy),
                CubicTo(cx - r, cy + k, cx - k, cy + r, cx, cy + r),
                CubicTo(cx + k, cy + r, cx + r, cy + k, cx + r, cy),
                CubicTo(cx + r, cy - k, cx + k, cy - r, cx, cy - r),
                CloseOp(),
            };
        }

        public static List<PathOp> PolyOps(IReadOnlyList<BrokkrPoint> pts, bool closed = true, bool? ccw = null)
        {
            if (pts.Count == 0) return new List<PathOp>();
            IReadOnlyList<BrokkrPoint> usePts = (closed && ccw.HasValue) ? EnsureWinding(pts, ccw.Value) : pts;
            var ops = new List<PathOp>(usePts.Count + (closed ? 1 : 0))
            {
                MoveTo(usePts[0].X, usePts[0].Y)
            };
            for (int i = 1; i < usePts.Count; i++)
                ops.Add(LineTo(usePts[i].X, usePts[i].Y));
            if (closed) ops.Add(CloseOp());
            return ops;
        }

        public static List<BrokkrPoint> ChamferedRectPts(float cx, float cy, float w, float h, float chamfer = 0.03f)
        {
            float hw = w * 0.5f;
            float hh = h * 0.5f;
            float maxC = MathF.Min(hw, hh) * 0.95f;
            float c = MathF.Max(0f, MathF.Min(chamfer, maxC));
            float x0 = cx - hw, x1 = cx + hw;
            float y0 = cy - hh, y1 = cy + hh;
            var pts = new List<BrokkrPoint>(8);
            if (c > 1e-6f)
            {
                pts.Add(new BrokkrPoint(x0, y0 + c));
                pts.Add(new BrokkrPoint(x0 + c, y0));
                pts.Add(new BrokkrPoint(x1 - c, y0));
                pts.Add(new BrokkrPoint(x1, y0 + c));
                pts.Add(new BrokkrPoint(x1, y1 - c));
                pts.Add(new BrokkrPoint(x1 - c, y1));
                pts.Add(new BrokkrPoint(x0 + c, y1));
                pts.Add(new BrokkrPoint(x0, y1 - c));
            }
            else
            {
                pts.Add(new BrokkrPoint(x0, y0));
                pts.Add(new BrokkrPoint(x1, y0));
                pts.Add(new BrokkrPoint(x1, y1));
                pts.Add(new BrokkrPoint(x0, y1));
            }
            return EnsureWinding(pts, ccw: false);
        }

        public static List<BrokkrPoint> OctagonPts(float cx, float cy, float rx, float ry, float cutRatio = 0.41421356f)
        {
            float dx = rx * cutRatio;
            float dy = ry * cutRatio;
            return EnsureWinding(new[]
            {
                new BrokkrPoint(cx - dx, cy - ry),
                new BrokkrPoint(cx + dx, cy - ry),
                new BrokkrPoint(cx + rx, cy - dy),
                new BrokkrPoint(cx + rx, cy + dy),
                new BrokkrPoint(cx + dx, cy + ry),
                new BrokkrPoint(cx - dx, cy + ry),
                new BrokkrPoint(cx - rx, cy + dy),
                new BrokkrPoint(cx - rx, cy - dy),
            }, ccw: false);
        }

        public static List<BrokkrPoint> HexagonPts(float cx, float cy, float rx, float ry, bool pointyTop = true)
        {
            float startDeg = pointyTop ? -90f : 0f;
            var pts = new BrokkrPoint[6];
            for (int i = 0; i < 6; i++)
            {
                float rad = (startDeg + i * 60f) * (MathF.PI / 180f);
                pts[i] = new BrokkrPoint(cx + MathF.Cos(rad) * rx, cy + MathF.Sin(rad) * ry);
            }
            return EnsureWinding(pts, ccw: false);
        }

        public static List<BrokkrPoint> ArcBandPts(float cx, float cy, float rIn, float rOut, float startDeg, float endDeg, int steps = 24)
        {
            var pts = new List<BrokkrPoint>((steps + 1) * 2);
            var inner = new BrokkrPoint[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                float t = (float)i / steps;
                float ang = (startDeg + t * (endDeg - startDeg)) * (MathF.PI / 180f);
                float ca = MathF.Cos(ang);
                float sa = MathF.Sin(ang);
                pts.Add(new BrokkrPoint(cx + ca * rOut, cy + sa * rOut));
                inner[i] = new BrokkrPoint(cx + ca * rIn, cy + sa * rIn);
            }
            for (int i = steps; i >= 0; i--)
                pts.Add(inner[i]);
            return EnsureWinding(pts, ccw: false);
        }

        public static List<(List<BrokkrPoint> pts, bool closed)> FlattenSubpaths(IReadOnlyList<PathOp> ops, int cubicSteps = 12)
        {
            var subpaths = new List<(List<BrokkrPoint>, bool)>();
            var curPts = new List<BrokkrPoint>();
            var cur = new BrokkrPoint(0f, 0f);
            var start = cur;

            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m:
                        if (curPts.Count > 0) subpaths.Add((curPts, false));
                        cur = new BrokkrPoint((float)m.X, (float)m.Y);
                        start = cur;
                        curPts = new List<BrokkrPoint> { cur };
                        break;
                    case PathLineTo l:
                    {
                        var nxt = new BrokkrPoint((float)l.X, (float)l.Y);
                        if (curPts.Count == 0 || DistSq(curPts[curPts.Count - 1], nxt) > 1e-10f)
                            curPts.Add(nxt);
                        cur = nxt;
                        break;
                    }
                    case PathCubicTo c:
                    {
                        var p1 = new BrokkrPoint((float)c.C1x, (float)c.C1y);
                        var p2 = new BrokkrPoint((float)c.C2x, (float)c.C2y);
                        var p3 = new BrokkrPoint((float)c.X, (float)c.Y);
                        for (int s = 1; s <= cubicSteps; s++)
                        {
                            float t = (float)s / cubicSteps;
                            float mt = 1f - t;
                            float a = mt * mt * mt;
                            float b = 3f * mt * mt * t;
                            float d = 3f * mt * t * t;
                            float e = t * t * t;
                            var pt = new BrokkrPoint(
                                a * cur.X + b * p1.X + d * p2.X + e * p3.X,
                                a * cur.Y + b * p1.Y + d * p2.Y + e * p3.Y);
                            if (curPts.Count == 0 || DistSq(curPts[curPts.Count - 1], pt) > 1e-10f)
                                curPts.Add(pt);
                        }
                        cur = p3;
                        break;
                    }
                    case PathOpClose:
                        if (curPts.Count > 0)
                        {
                            if (curPts.Count > 1 && DistSq(curPts[0], curPts[curPts.Count - 1]) <= 1e-10f)
                                curPts.RemoveAt(curPts.Count - 1);
                            subpaths.Add((curPts, true));
                            curPts = new List<BrokkrPoint>();
                        }
                        cur = start;
                        break;
                }
            }
            if (curPts.Count > 0)
                subpaths.Add((curPts, false));
            return subpaths;
        }

        /// <summary>
        /// Converts stroked contours into fill-only pure nonzero-winding geometry (CW outer, CCW inner hole)
        /// because thing-hbgpu v2b rejects StrokedPath (<c>stroke: null</c> on every PathNode).
        /// </summary>
        public static List<PathOp> ExpandStrokeToFilledOps(IReadOnlyList<PathOp> sourceOps, float strokeWidth, int cubicSteps = 12)
        {
            var outOps = new List<PathOp>();
            float hw = MathF.Max(1e-5f, strokeWidth * 0.5f);
            var subpaths = FlattenSubpaths(sourceOps, cubicSteps);

            for (int si = 0; si < subpaths.Count; si++)
            {
                var (rawPts, closed) = subpaths[si];
                if (closed && rawPts.Count >= 3)
                {
                    var cwPts = EnsureWinding(rawPts, ccw: false);
                    int n = cwPts.Count;
                    var outer = new List<BrokkrPoint>(n);
                    var inner = new List<BrokkrPoint>(n);

                    for (int i = 0; i < n; i++)
                    {
                        var pPrev = cwPts[(i - 1 + n) % n];
                        var pCurr = cwPts[i];
                        var pNext = cwPts[(i + 1) % n];
                        GetOutwardNormal(pPrev, pCurr, out float nx0, out float ny0);
                        GetOutwardNormal(pCurr, pNext, out float nx1, out float ny1);
                        float mx = nx0 + nx1;
                        float my = ny0 + ny1;
                        float mLen = MathF.Sqrt(mx * mx + my * my);
                        float ux, uy, scale;
                        if (mLen < 1e-5f)
                        {
                            ux = nx0;
                            uy = ny0;
                            scale = 1f;
                        }
                        else
                        {
                            ux = mx / mLen;
                            uy = my / mLen;
                            float dot = MathF.Max(0.35f, ux * nx0 + uy * ny0);
                            scale = 1f / dot;
                        }
                        outer.Add(new BrokkrPoint(pCurr.X + ux * hw * scale, pCurr.Y + uy * hw * scale));
                        inner.Add(new BrokkrPoint(pCurr.X - ux * hw * scale, pCurr.Y - uy * hw * scale));
                    }

                    outOps.AddRange(PolyOps(outer, closed: true, ccw: false));
                    if (SignedArea(inner) > 1e-8f)
                        outOps.AddRange(PolyOps(inner, closed: true, ccw: true));
                }
                else if (rawPts.Count >= 2)
                {
                    int n = rawPts.Count;
                    var left = new List<BrokkrPoint>(n);
                    var right = new List<BrokkrPoint>(n);
                    for (int i = 0; i < n; i++)
                    {
                        float dx, dy, scale = 1f;
                        if (i == 0)
                        {
                            dx = rawPts[1].X - rawPts[0].X;
                            dy = rawPts[1].Y - rawPts[0].Y;
                        }
                        else if (i == n - 1)
                        {
                            dx = rawPts[n - 1].X - rawPts[n - 2].X;
                            dy = rawPts[n - 1].Y - rawPts[n - 2].Y;
                        }
                        else
                        {
                            GetSegmentDir(rawPts[i - 1], rawPts[i], out float u1x, out float u1y);
                            GetSegmentDir(rawPts[i], rawPts[i + 1], out float u2x, out float u2y);
                            dx = u1x + u2x;
                            dy = u1y + u2y;
                            float dLen = MathF.Sqrt(dx * dx + dy * dy);
                            if (dLen > 1e-5f)
                            {
                                float ux = dx / dLen, uy = dy / dLen;
                                float dot = MathF.Max(0.45f, ux * u1x + uy * u1y);
                                scale = MathF.Min(2.0f, 1f / dot);
                            }
                            else
                            {
                                dx = u1x;
                                dy = u1y;
                            }
                        }
                        float ln = MathF.Sqrt(dx * dx + dy * dy);
                        if (ln < 1e-6f) { dx = 1f; dy = 0f; ln = 1f; }
                        float nx = -dy / ln;
                        float ny = dx / ln;
                        left.Add(new BrokkrPoint(rawPts[i].X + nx * hw * scale, rawPts[i].Y + ny * hw * scale));
                        right.Add(new BrokkrPoint(rawPts[i].X - nx * hw * scale, rawPts[i].Y - ny * hw * scale));
                    }
                    var poly = new List<BrokkrPoint>(left.Count + right.Count);
                    poly.AddRange(left);
                    for (int i = right.Count - 1; i >= 0; i--)
                        poly.Add(right[i]);
                    outOps.AddRange(PolyOps(poly, closed: true, ccw: false));
                }
            }
            return outOps;
        }

        public static long ComputeOpsFnv1a64(IReadOnlyList<PathOp> ops)
        {
            ulong hash = FnvOffsetBasis;
            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m:
                        HashByte(ref hash, 1);
                        HashDouble(ref hash, m.X);
                        HashDouble(ref hash, m.Y);
                        break;
                    case PathLineTo l:
                        HashByte(ref hash, 2);
                        HashDouble(ref hash, l.X);
                        HashDouble(ref hash, l.Y);
                        break;
                    case PathCubicTo c:
                        HashByte(ref hash, 3);
                        HashDouble(ref hash, c.C1x);
                        HashDouble(ref hash, c.C1y);
                        HashDouble(ref hash, c.C2x);
                        HashDouble(ref hash, c.C2y);
                        HashDouble(ref hash, c.X);
                        HashDouble(ref hash, c.Y);
                        break;
                    case PathOpClose:
                        HashByte(ref hash, 4);
                        break;
                }
            }
            return unchecked((long)hash);
        }

        public static List<BrokkrPathLayer> EmitFillOnlyLayers(BrokkrDrawing drawing, float pxPerCell = 1f)
        {
            var layers = new List<BrokkrPathLayer>(drawing.Shapes.Count * 2);
            for (int i = 0; i < drawing.Shapes.Count; i++)
            {
                var sh = drawing.Shapes[i];
                if (sh.FillKind != BrokkrFillKind.None && sh.Ops.Count > 0)
                {
                    var scaledFill = ScaleOps(sh.Ops, pxPerCell);
                    layers.Add(new BrokkrPathLayer(
                        scaledFill,
                        ComputeOpsFnv1a64(scaledFill),
                        sh.Group,
                        sh.Group,
                        sh.FillKind == BrokkrFillKind.Cutout));
                }

                if (sh.HasStroke && sh.Ops.Count > 0)
                {
                    var strokeOps = ExpandStrokeToFilledOps(sh.Ops, sh.StrokeWidthCells);
                    if (strokeOps.Count > 0)
                    {
                        var scaledStroke = ScaleOps(strokeOps, pxPerCell);
                        layers.Add(new BrokkrPathLayer(
                            scaledStroke,
                            ComputeOpsFnv1a64(scaledStroke),
                            BrokkrThermalGroup.Stroke,
                            sh.Group,
                            isCutout: false));
                    }
                }
            }
            return layers;
        }

        public static bool ValidatePureNonZero(
            IReadOnlyList<PathOp> ops,
            out int subpathCount,
            out int cwOuterCount,
            out int ccwHoleCount,
            out string error)
        {
            subpathCount = 0;
            cwOuterCount = 0;
            ccwHoleCount = 0;
            error = null;
            if (ops == null || ops.Count == 0)
            {
                error = "PathOp list is empty.";
                return false;
            }

            for (int i = 0; i < ops.Count; i++)
            {
                switch (ops[i])
                {
                    case PathMoveTo m when IsInvalid(m.X) || IsInvalid(m.Y):
                    case PathLineTo l when IsInvalid(l.X) || IsInvalid(l.Y):
                        error = $"Invalid coordinate at op {i}.";
                        return false;
                    case PathCubicTo c when IsInvalid(c.C1x) || IsInvalid(c.C1y) || IsInvalid(c.C2x) || IsInvalid(c.C2y) || IsInvalid(c.X) || IsInvalid(c.Y):
                        error = $"Invalid cubic coordinate at op {i}.";
                        return false;
                }
            }

            var subs = FlattenSubpaths(ops, cubicSteps: 10);
            for (int i = 0; i < subs.Count; i++)
            {
                var (pts, closed) = subs[i];
                if (!closed || pts.Count < 3)
                {
                    error = $"Subpath {i} is open or has <3 vertices.";
                    return false;
                }
                float area = SignedArea(pts);
                if (MathF.Abs(area) < 1e-10f)
                {
                    error = $"Subpath {i} is degenerate (area={area}).";
                    return false;
                }
                subpathCount++;
                if (area > 0f) cwOuterCount++;
                else ccwHoleCount++;
            }

            if (cwOuterCount < 1)
            {
                error = "Expected at least one CW outer subpath.";
                return false;
            }
            return true;
        }

        private static bool IsInvalid(double v) => double.IsNaN(v) || double.IsInfinity(v);

        private static float DistSq(BrokkrPoint a, BrokkrPoint b)
        {
            float dx = a.X - b.X;
            float dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        private static void GetSegmentDir(BrokkrPoint a, BrokkrPoint b, out float ux, out float uy)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float ln = MathF.Sqrt(dx * dx + dy * dy);
            if (ln < 1e-6f) { ux = 1f; uy = 0f; return; }
            ux = dx / ln;
            uy = dy / ln;
        }

        private static void GetOutwardNormal(BrokkrPoint a, BrokkrPoint b, out float nx, out float ny)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float ln = MathF.Sqrt(dx * dx + dy * dy);
            if (ln < 1e-6f) { nx = 0f; ny = -1f; return; }
            // CW in screen space (+X right, +Y down): outward normal is (dy, -dx)/len.
            nx = dy / ln;
            ny = -dx / ln;
        }

        private static void HashByte(ref ulong hash, byte b)
        {
            hash ^= b;
            hash *= FnvPrime;
        }

        private static void HashDouble(ref ulong hash, double value)
        {
            long quantized = (long)Math.Round(value * 100000.0);
            unchecked
            {
                for (int i = 0; i < 8; i++)
                {
                    hash ^= (byte)(quantized >> (i * 8));
                    hash *= FnvPrime;
                }
            }
        }
    }
}
