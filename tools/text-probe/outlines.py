"""Outline export for the GPU overlap probe (native/text-probe/gpu).

Runs inside the probe's build image (fonttools and skia-pathops are the pins in requirements.txt):
    python -I tools/text-probe/outlines.py --font "Monaspace Krypton Var.ttf" --out DIR

For Krypton at two instances (default, and wght at its maximum with the other axes at their defaults), writes for
every glyph (the index marks the cmap-reachable ones) the original outline (fontTools, contours as drawn, composites decomposed) and the
overlap-removed outline (overlaps.simplified, nonzero fill) as verbs and points in font units. One binary file per
instance (outlines-<label>.bin) and one index (outlines-<label>.json) go to DIR. overlaps.py stays the owner of the
overlap criterion, of pathops.simplify and of instance naming; this file imports them.

Binary layout, little endian: "ATPO", u32 version (1), u32 glyph count; per glyph: u32 gid, then the original and the
removed outline, each u32 verb count, u32 point count, the verbs as bytes padded to a multiple of 4, the points as
float32 x, y pairs. Verbs: 0 move (1 point), 1 line (1), 2 quad (2), 3 cubic (3), 4 close (0). A conic or an open
contour is refused.
"""
import argparse, json, os, struct, sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import pathops
from fontTools.pens.areaPen import AreaPen
from fontTools.pens.basePen import BasePen
from fontTools.ttLib import TTFont

import overlaps


class VerbPen(BasePen):
    def __init__(self, glyphset=None):
        super().__init__(glyphset)
        self.verbs, self.pts = [], []

    def _moveTo(self, p):
        self.verbs.append(0); self.pts.extend(p)

    def _lineTo(self, p):
        self.verbs.append(1); self.pts.extend(p)

    def _qCurveToOne(self, p1, p2):
        self.verbs.append(2); self.pts.extend(p1); self.pts.extend(p2)

    def _curveToOne(self, p1, p2, p3):
        self.verbs.append(3); self.pts.extend(p1); self.pts.extend(p2); self.pts.extend(p3)

    def _closePath(self):
        self.verbs.append(4)

    def _endPath(self):
        raise ValueError("open contour")

    def conicTo(self, *a):
        raise ValueError("conic verb")


def pack_outline(verbs, pts):
    v = bytes(verbs)
    return struct.pack("<II", len(verbs), len(pts) // 2) + v + b"\0" * (-len(v) % 4) + struct.pack(f"<{len(pts)}f", *pts)


def bbox(pts):
    if not pts:
        return None
    xs, ys = pts[0::2], pts[1::2]
    return [min(xs), min(ys), max(xs), max(ys)]


def contour_areas(path):
    out = []
    for c in path.contours:
        pen = AreaPen(None)
        c.draw(pen)
        out.append(pen.value)
    return out


def opposite_partial(path, areas):
    """True when two opposite-wound contours overlap without one containing the other (a counter is containment)."""
    if len(areas) < 2 or len(areas) > 32:
        return False
    cs = list(path.contours)
    for i in range(len(cs)):
        for j in range(i + 1, len(cs)):
            if areas[i] * areas[j] >= 0:
                continue
            inter = pathops.op(cs[i], cs[j], pathops.PathOp.INTERSECTION)
            pen = AreaPen(None)
            inter.draw(pen)
            a = abs(pen.value)
            if a > overlaps.THRESHOLD and a < min(abs(areas[i]), abs(areas[j])) - overlaps.THRESHOLD:
                return True
    return False


def instances(font):
    default = next(i for i in overlaps.locations(font) if i["labels"][0] == "default")
    wmax = {a.axisTag: (a.maxValue if a.axisTag == "wght" else a.defaultValue) for a in font["fvar"].axes}
    return [("default", default["location"]), ("wght-max", wmax)]


def export(font, label, loc, outdir):
    gs = font.getGlyphSet(location=loc)
    names = font.getGlyphOrder()
    in_cmap = set(font.getBestCmap().values())
    gids = list(range(len(names)))  # every glyph: the paragraph shapes to calt alternates the cmap does not reach
    blob, index = [struct.pack("<4sII", b"ATPO", 1, len(gids))], []
    for gid in gids:
        name = names[gid]
        excess, path = overlaps.overlap_excess(gs, name)
        op = VerbPen(gs)
        gs[name].draw(op)
        sp = VerbPen()
        overlaps.simplified(path, pathops.FillType.WINDING).draw(sp)
        areas = contour_areas(path)
        blob.append(struct.pack("<I", gid) + pack_outline(op.verbs, op.pts) + pack_outline(sp.verbs, sp.pts))
        index.append({"gid": gid, "name": name, "cmap": name in in_cmap, "empty": not op.verbs, "contour_areas": [round(a, 1) for a in areas],
                      "census_excess_u2": round(excess, 2), "flagged": excess > overlaps.THRESHOLD,
                      "opposite_partial": opposite_partial(path, areas),
                      "bbox_original": bbox(op.pts), "bbox_removed": bbox(sp.pts),
                      "verbs_original": len(op.verbs), "verbs_removed": len(sp.verbs)})
    with open(os.path.join(outdir, f"outlines-{label}.bin"), "wb") as f:
        f.write(b"".join(blob))
    with open(os.path.join(outdir, f"outlines-{label}.json"), "w") as f:
        json.dump({"label": label, "location": loc, "fonttools": __import__("fontTools").version, "glyphs": index}, f)
    print(f"  {label}: {len(gids)} glyphs ({sum(g['cmap'] for g in index)} cmap-reachable), {sum(g['flagged'] for g in index)} flagged, "
          f"{sum(g['opposite_partial'] for g in index)} opposite-partial", flush=True)


K = 2.5  # Krypton's em is 2000 units; the controls are drawn at 2.5x the sketch below (about one em wide)
CONTROLS = [  # (name, rects as overlaps._Glyph takes them: x0, y0, x1, y1, clockwise), in units of the sketch
    ("ctrl-a-seam-same-wound", [(100, 100, 800, 500, False), (200, 100, 900, 500, False)]),  # shared collinear edges, x 200..800
    ("ctrl-b-cancel-opposite-wound", [(100, 100, 500, 500, False), (300, 300, 700, 700, True)]),  # overlap 300..500 is w = 0
    ("ctrl-c-single-square", [(100, 100, 500, 500, False)]),
]
CONTROLS = [(n, [(round(K * a), round(K * b), round(K * c), round(K * d), w) for (a, b, c, d, w) in r]) for n, r in CONTROLS]


def export_controls(outdir):
    blob, index = [struct.pack("<4sII", b"ATPO", 1, len(CONTROLS))], []
    for gid, (name, rects) in enumerate(CONTROLS):
        g = overlaps._Glyph(rects)
        op = VerbPen()
        g.draw(op)
        path = pathops.Path()
        g.draw(pathops.PathPen(path))
        sp = VerbPen()
        overlaps.simplified(path, pathops.FillType.WINDING).draw(sp)
        blob.append(struct.pack("<I", gid) + pack_outline(op.verbs, op.pts) + pack_outline(sp.verbs, sp.pts))
        excess = overlaps.overlap_excess({"g": g}, "g")[0]
        index.append({"gid": gid, "name": name, "cmap": False, "empty": False, "census_excess_u2": round(excess, 2),
                      "flagged": excess > overlaps.THRESHOLD, "opposite_partial": name.startswith("ctrl-b"),
                      "verbs_original": len(op.verbs), "verbs_removed": len(sp.verbs)})
    with open(os.path.join(outdir, "outlines-controls.bin"), "wb") as f:
        f.write(b"".join(blob))
    with open(os.path.join(outdir, "outlines-controls.json"), "w") as f:
        json.dump({"label": "controls", "glyphs": index}, f)
    print("  controls:", [(g["name"], g["flagged"], g["verbs_removed"]) for g in index], flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--font", required=True)
    ap.add_argument("--out", required=True)
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    font = TTFont(args.font)
    for label, loc in instances(font):
        export(font, label, loc, args.out)
    export_controls(args.out)


if __name__ == "__main__":
    main()
