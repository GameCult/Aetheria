"""Overlap census (M1) of the text probe, plus the results merge.

Runs inside the probe's build image (fonttools and skia-pathops are the pins in requirements.txt):
    python -I tools/text-probe/overlaps.py selftest
    python -I tools/text-probe/overlaps.py census --monaspace-dir DIR --twemoji FILE --out FILE
    python -I tools/text-probe/overlaps.py merge --parts DIR --lock probe.lock --out probe-results.json

Overlap criterion: a glyph overlaps when the area where the winding number is even and nonzero (|w| >= 2 in
practice) exceeds 1 unit squared. It is computed exactly as the area of the nonzero-fill simplification minus the
area of the even-odd-fill simplification of the same contours (skia-pathops), so it does not depend on contour
orientation: a composite whose accent is wound opposite to its base still flags the base's own overlap. A counter
(opposite winding inside an outer contour) has w = 0 and is not an overlap. Counts are also given at 64 units
squared, the threshold of Soul's independent raster census, for comparison.
"""
import argparse, itertools, json, os, statistics, sys, time
import pathops
from fontTools.pens.areaPen import AreaPen
from fontTools.ttLib import TTFont

FAMILIES = ["Krypton", "Neon", "Argon", "Xenon", "Radon"]  # Krypton leads (ruling monaspace-krypton-everywhere)
THRESHOLD = 1.0
THRESHOLD_COARSE = 64.0
NAME_LIMIT = 20


def glyph_path(glyphset, name):
    path = pathops.Path()
    glyphset[name].draw(pathops.PathPen(path, glyphSet=glyphset))
    return path


def simplified(path, fill):
    p = pathops.Path(path)
    p.fillType = fill
    p.simplify(fix_winding=True, keep_starting_points=False)
    return p


def path_area(path):
    pen = AreaPen(None)
    path.draw(pen)
    return pen.value


def overlap_excess(glyphset, name):
    """Area of the even, nonzero winding region: nonzero-fill area minus even-odd-fill area."""
    path = glyph_path(glyphset, name)
    nz = abs(path_area(simplified(path, pathops.FillType.WINDING)))
    odd = abs(path_area(simplified(path, pathops.FillType.EVEN_ODD)))
    return nz - odd, path


def has_overlap(glyphset, name, threshold=THRESHOLD):
    return overlap_excess(glyphset, name)[0] > threshold


class _Glyph:
    def __init__(self, rects):
        self.rects = rects

    def draw(self, pen):
        for (x0, y0, x1, y1, clockwise) in self.rects:
            pts = [(x0, y0), (x0, y1), (x1, y1), (x1, y0)] if clockwise else [(x0, y0), (x1, y0), (x1, y1), (x0, y1)]
            pen.moveTo(pts[0])
            for p in pts[1:]:
                pen.lineTo(p)
            pen.closePath()


def selftest():
    cases = {
        "two overlapping squares": ([(0, 0, 60, 60, True), (40, 40, 100, 100, True)], True),
        "o: outer contour and an opposite-wound counter": ([(0, 0, 100, 100, True), (30, 30, 70, 70, False)], False),
        "two disjoint squares": ([(0, 0, 40, 40, True), (60, 60, 100, 100, True)], False),
        # Aacute-like: a base that overlaps itself plus an opposite-wound accent. The signed-area sum of the whole
        # glyph is -6300 against a union of 6800, so a criterion built on signed sums misses it.
        "Aacute-like: overlapping base plus an opposite-wound accent": ([(0, 0, 60, 60, True), (40, 40, 100, 100, True), (200, 0, 230, 30, False)], True),
        "Eacute-like: clean base plus an opposite-wound accent": ([(0, 0, 100, 100, True), (200, 0, 230, 30, False)], False),
    }
    failed = 0
    for label, (rects, want) in cases.items():
        gs = {"g": _Glyph(rects)}
        got = has_overlap(gs, "g")
        ok = got == want
        failed += not ok
        print(f"  {'PASS' if ok else 'FAIL'}  {label}: flagged={got} want={want}")
    return failed


def locations(font):
    axes = [(a.axisTag, a.minValue, a.defaultValue, a.maxValue) for a in font["fvar"].axes]
    default = {t: d for t, _, d, _ in axes}
    seen, out = {}, []

    def add(label, loc):
        key = tuple(sorted(loc.items()))
        if key in seen:
            seen[key]["labels"].append(label)
        else:
            seen[key] = {"labels": [label], "location": dict(loc)}
            out.append(seen[key])

    add("default", default)
    names = font["name"]
    for inst in font["fvar"].instances:
        add("named:" + str(names.getDebugName(inst.subfamilyNameID)), dict(inst.coordinates))
    for combo in itertools.product(*[(mn, mx) for _, mn, _, mx in axes]):
        add("corner:" + "/".join(f"{t}={v:g}" for (t, _, _, _), v in zip(axes, combo)), {t: v for (t, _, _, _), v in zip(axes, combo)})
    return out


def overlap_simple_count(font):
    glyf = font["glyf"]
    n = 0
    for name in font.getGlyphOrder():
        g = glyf[name]
        if not g.isComposite() and g.numberOfContours > 0 and len(g.flags) and g.flags[0] & 0x40:
            n += 1
    return n


def census_instance(font, loc, names, cmap_names):
    gs = font.getGlyphSet(location=loc)
    over, over_cmap, coarse, coarse_cmap, listed, gids = 0, 0, 0, 0, [], []
    for gid, name in enumerate(names):
        ex = overlap_excess(gs, name)[0]
        if ex > THRESHOLD:
            over += 1
            gids.append(gid)
            cm = name in cmap_names
            over_cmap += cm
            if ex > THRESHOLD_COARSE:
                coarse += 1
                coarse_cmap += cm
            if len(listed) < NAME_LIMIT:
                listed.append(name)
    return {"overlapping_total": over, "overlapping_cmap_reachable": over_cmap,
            "overlapping_over_64u2_total": coarse, "overlapping_over_64u2_cmap_reachable": coarse_cmap,
            "overlapping_names_first20": listed}, gids


def fresh_location(font, seed):
    import random
    rng = random.Random(seed)
    return {a.axisTag: round(a.minValue + rng.random() * (a.maxValue - a.minValue), 2) for a in font["fvar"].axes}


def census(args):
    res = {"criterion": "area of the even, nonzero winding region (nonzero-fill simplify area minus even-odd-fill simplify area) > 1 unit^2",
           "threshold": THRESHOLD, "coarse_threshold": THRESHOLD_COARSE, "fonttools": __import__("fontTools").version,
           "skia_pathops": "0.9.2", "families": {}}
    os.makedirs(os.path.join(os.path.dirname(args.out), "overlap-gids"), exist_ok=True)
    for fi, fam in enumerate(FAMILIES):
        path = os.path.join(args.monaspace_dir, "Variable Fonts", f"Monaspace {fam}", f"Monaspace {fam} Var.ttf")
        font = TTFont(path)
        names = font.getGlyphOrder()
        cmap_names = set(font.getBestCmap().values())
        entry = {"glyphs_total": len(names), "cmap_reachable_glyphs": len(cmap_names & set(names)),
                 "glyf_overlap_simple_flags": overlap_simple_count(font), "instances": []}
        insts = locations(font)
        wmax = {a.axisTag: (a.maxValue if a.axisTag == "wght" else a.defaultValue) for a in font["fvar"].axes}
        key = tuple(sorted(wmax.items()))
        for inst in insts:
            if tuple(sorted(inst["location"].items())) == key:
                inst["labels"].append("wght-max")
                key = None
        if key is not None:
            insts.append({"labels": ["wght-max"], "location": wmax})
        insts.append({"labels": ["fresh"], "location": fresh_location(font, 0x7e57 + fi)})
        for inst in insts:
            t0 = time.time()
            r, gids = census_instance(font, inst["location"], names, cmap_names)
            r.update(inst)
            r["seconds"] = round(time.time() - t0, 1)
            entry["instances"].append(r)
            if inst["labels"][0] == "default":
                with open(os.path.join(os.path.dirname(args.out), "overlap-gids", f"{fam}.txt"), "w") as f:
                    f.write("\n".join(str(g) for g in gids) + "\n")
            print(f"  {fam} {inst['labels'][0]}: {r['overlapping_total']} overlapping ({r['overlapping_cmap_reachable']} cmap-reachable; {r['overlapping_over_64u2_total']} over 64 u2)", flush=True)
        res["families"][fam] = entry
    font = TTFont(args.twemoji)
    names = font.getGlyphOrder()
    layers = set()
    for recs in font["COLR"].ColorLayers.values():
        layers.update(r.name for r in recs)
    layer_names = [n for n in names if n in layers]
    gs = font.getGlyphSet()
    exc = {n: overlap_excess(gs, n)[0] for n in layer_names}
    over = [n for n in layer_names if exc[n] > THRESHOLD]
    res["families"]["Twemoji"] = {"glyphs_total": len(names), "colr_v0_layer_glyphs": len(layer_names), "base_glyphs_with_layers": len(font["COLR"].ColorLayers),
                                  "glyf_overlap_simple_flags": overlap_simple_count(font), "overlapping_layer_glyphs": len(over),
                                  "overlapping_over_64u2_layer_glyphs": sum(1 for n in layer_names if exc[n] > THRESHOLD_COARSE),
                                  "overlapping_names_first20": over[:NAME_LIMIT], "note": "static font, one instance"}
    print(f"  Twemoji: {len(over)} of {len(layer_names)} layer glyphs overlap", flush=True)
    with open(args.out, "w") as f:
        json.dump({"m1_overlaps": res}, f, indent=1)


def merge(args):
    lock = {}
    for line in open(args.lock):
        line = line.strip()
        if line and not line.startswith("#"):
            k, _, v = line.partition("=")
            lock[k] = v
    out = {"lock": lock}
    for part in sorted(os.listdir(args.parts)):
        if part == "removal.json":  # removal_bench's own output, kept whole under one key
            out["m5_removal_native"] = json.load(open(os.path.join(args.parts, part)))
        elif part.endswith(".json"):
            out.update(json.load(open(os.path.join(args.parts, part))))
    with open(args.out, "w") as f:
        json.dump(out, f, indent=1)
    print("merged", sorted(out), "->", args.out)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("selftest")
    c = sub.add_parser("census"); c.add_argument("--monaspace-dir", required=True); c.add_argument("--twemoji", required=True); c.add_argument("--out", required=True)
    m = sub.add_parser("merge"); m.add_argument("--parts", required=True); m.add_argument("--lock", required=True); m.add_argument("--out", required=True)
    a = ap.parse_args()
    if a.cmd == "selftest":
        sys.exit(1 if selftest() else 0)
    elif a.cmd == "census":
        census(a)
    else:
        merge(a)
