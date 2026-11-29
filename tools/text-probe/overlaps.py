"""Overlap census (M1) and PathOps removal timing (M5) of the text probe, plus the results merge.

Runs inside the probe's build image (fonttools and skia-pathops are the pins in requirements.txt):
    python -I tools/text-probe/overlaps.py selftest
    python -I tools/text-probe/overlaps.py census --monaspace-dir DIR --twemoji FILE --out FILE
    python -I tools/text-probe/overlaps.py merge --parts DIR --lock probe.lock --out probe-results.json

Overlap criterion (the cut_spec's): the sum of signed contour areas minus the area of pathops.simplify
(nonzero winding) exceeds 1 unit squared. Both areas are taken as absolute values, so the glyf convention
(outer contours clockwise) does not matter. A counter (opposite winding inside an outer contour) lowers the
signed sum and the simplified area alike, so it is not an overlap.
"""
import argparse, itertools, json, os, statistics, sys, time
import pathops
from fontTools.pens.areaPen import AreaPen
from fontTools.ttLib import TTFont

FAMILIES = ["Krypton", "Neon", "Argon", "Xenon", "Radon"]  # Krypton leads (ruling monaspace-krypton-everywhere)
THRESHOLD = 1.0
NAME_LIMIT = 20


def glyph_path(glyphset, name):
    path = pathops.Path()
    glyphset[name].draw(pathops.PathPen(path, glyphSet=glyphset))
    return path


def signed_area(glyphset, name):
    pen = AreaPen(glyphset)
    glyphset[name].draw(pen)
    return pen.value


def simplified(path):
    p = pathops.Path(path)
    p.simplify(fix_winding=True, keep_starting_points=False)
    return p


def path_area(path):
    pen = AreaPen(None)
    path.draw(pen)
    return pen.value


def overlap_excess(glyphset, name):
    """Absolute signed contour-area sum minus absolute area of the simplified outline."""
    path = glyph_path(glyphset, name)
    return abs(signed_area(glyphset, name)) - abs(path_area(simplified(path))), path


def has_overlap(glyphset, name):
    return overlap_excess(glyphset, name)[0] > THRESHOLD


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
    over, over_cmap, listed = 0, 0, []
    for name in names:
        if has_overlap(gs, name):
            over += 1
            if name in cmap_names:
                over_cmap += 1
            if len(listed) < NAME_LIMIT:
                listed.append(name)
    return {"overlapping_total": over, "overlapping_cmap_reachable": over_cmap, "overlapping_names_first20": listed}


def noop_baseline(reps=2001):
    sq = pathops.Path()
    _Glyph([(0, 0, 100, 100, True)]).draw(pathops.PathPen(sq))
    copies = [pathops.Path(sq) for _ in range(reps)]
    t = []
    for c in copies:
        a = time.perf_counter_ns()
        c.simplify(fix_winding=True, keep_starting_points=False)
        t.append(time.perf_counter_ns() - a)
    return statistics.median(t) / 1000.0


def removal_timing(font, names, baseline_us, reps=11):
    gs = font.getGlyphSet()
    per = []
    for name in names:
        path = glyph_path(gs, name)
        copies = [pathops.Path(path) for _ in range(reps)]
        t = []
        for c in copies:
            a = time.perf_counter_ns()
            c.simplify(fix_winding=True, keep_starting_points=False)
            t.append(time.perf_counter_ns() - a)
        per.append(max(0.0, statistics.median(t) / 1000.0 - baseline_us))
    if not per:
        return {"glyphs": 0}
    per_sorted = sorted(per)
    return {"glyphs": len(per), "median_us": statistics.median(per), "mean_us": statistics.fmean(per),
            "p95_us": per_sorted[min(len(per) - 1, int(0.95 * len(per)))], "max_us": per_sorted[-1], "total_us": sum(per),
            "reps_per_glyph": reps}


def census(args):
    base = noop_baseline()
    res = {"criterion": "abs(sum of signed contour areas) - abs(area of pathops.simplify nonzero) > 1 unit^2",
           "threshold": THRESHOLD, "fonttools": __import__("fontTools").version, "skia_pathops": pathops.__version__ if hasattr(pathops, "__version__") else "0.9.2",
           "families": {}}
    m5 = {"method": "pathops simplify time per overlapping glyph at the default instance, median of N calls on fresh copies, minus the median of a no-op simplify of one square; an upper bound that includes Python call overhead and runs inside the build container on Starfire (Docker Desktop VM)",
          "noop_call_us": base, "families": {}}
    for fam in FAMILIES:
        path = os.path.join(args.monaspace_dir, "Variable Fonts", f"Monaspace {fam}", f"Monaspace {fam} Var.ttf")
        font = TTFont(path)
        names = font.getGlyphOrder()
        cmap_names = set(font.getBestCmap().values())
        entry = {"glyphs_total": len(names), "cmap_reachable_glyphs": len(cmap_names & set(names)),
                 "glyf_overlap_simple_flags": overlap_simple_count(font), "instances": []}
        for inst in locations(font):
            t0 = time.time()
            r = census_instance(font, inst["location"], names, cmap_names)
            r.update(inst)
            r["seconds"] = round(time.time() - t0, 1)
            entry["instances"].append(r)
            print(f"  {fam} {inst['labels'][0]}: {r['overlapping_total']} overlapping ({r['overlapping_cmap_reachable']} cmap-reachable)", flush=True)
        res["families"][fam] = entry
        gs = font.getGlyphSet()
        default_over = [n for n in names if has_overlap(gs, n)]
        m5["families"][fam] = removal_timing(font, default_over, base)
    font = TTFont(args.twemoji)
    names = font.getGlyphOrder()
    layers = set()
    for recs in font["COLR"].ColorLayers.values():
        layers.update(r.name for r in recs)
    layer_names = [n for n in names if n in layers]
    gs = font.getGlyphSet()
    over = [n for n in layer_names if has_overlap(gs, n)]
    res["families"]["Twemoji"] = {"glyphs_total": len(names), "colr_v0_layer_glyphs": len(layer_names), "base_glyphs_with_layers": len(font["COLR"].ColorLayers),
                                  "glyf_overlap_simple_flags": overlap_simple_count(font), "overlapping_layer_glyphs": len(over),
                                  "overlapping_names_first20": over[:NAME_LIMIT]}
    print(f"  Twemoji: {len(over)} of {len(layer_names)} layer glyphs overlap", flush=True)
    m5["families"]["Twemoji"] = removal_timing(font, over, base)
    out = {"m1_overlaps": res, "m5_removal": m5}
    with open(args.out, "w") as f:
        json.dump(out, f, indent=1)


def merge(args):
    lock = {}
    for line in open(args.lock):
        line = line.strip()
        if line and not line.startswith("#"):
            k, _, v = line.partition("=")
            lock[k] = v
    out = {"lock": lock}
    for part in sorted(os.listdir(args.parts)):
        if part.endswith(".json"):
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
