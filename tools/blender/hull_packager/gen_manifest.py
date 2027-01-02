"""gen_manifest.py <ship.cc> <hull.scad> <out.json> --like <hull name> --extent X Y Z --maker <faction name> [--length N]

A packager manifest (see ../package_hull.md) from an existing package's ship.cc, read through AetherDb's 'ship-authoring
open': rows, stats, price and product come from the .cc; the arguments are what a .cc does not record (the hull to copy, the
model extent in metres, the maker, the schematic length in cells). The id is the package folder's name. The hull.scad is
copied beside the manifest. Needs GAME_FOLDER, whose ModTools holds AetherDb.
"""
import argparse
import json
import shutil
import sys
from pathlib import Path

from compare import opened


def _row_from_open(row, anchor_joints):
    out = {
        "id": row["mount"], "kind": row["kind"], "cell": row["cell"], "footprint": row["footprint"],
        "rotation": row["rotation"], "armor": row["armor"], "arc": row["arc"],
    }
    if row.get("face") is not None:
        out["face"] = row["face"]
    if row["mount"] in anchor_joints:
        out["joint"] = anchor_joints[row["mount"]]
    return out


def manifest_from_open(o, ship_id, hull_scad_name, like, extent, maker, length):
    hull = o["hull"]
    if o["hullType"] == "Station":
        raise ValueError("gen_manifest reads a ship: a station has no top speed and its kind is not in the hull record. "
                         "Station manifests are written by hand (see manifests/arsenal-depot, package_hull.md).")
    if hull["topSpeed"] is None:
        raise ValueError("the hull has no single fixed top speed; the manifest holds one")
    if len(o["products"]) != 1:
        raise ValueError(f"the package holds {len(o['products'])} products; the manifest holds one")
    product = o["products"][0]
    anchor_joints = {
        anchor["id"]: anchor["joint"]
        for anchor in o.get("visual", {}).get("anchors", [])
        if anchor.get("joint")
    }
    manifest = {
        "id": ship_id,
        "name": hull["name"], "like": like, "length": length, "extent": list(extent),
        "hull": hull_scad_name, "maker": maker, "description": product["description"],
        "offered": product["offered"], "price": hull["price"],
        "stats": {"mass": hull["mass"], "durability": hull["durability"], "armor": hull["armor"],
                  "drag": round(hull["drag"], 6), "top_speed": hull["topSpeed"]},
        "rows": [_row_from_open(row, anchor_joints) for row in o["layout"]["hardpoints"]],
    }
    if o.get("coreTwoSided"):
        manifest["core_two_sided"] = True
    if o.get("coreBasis") is not None:
        manifest["core_basis"] = o["coreBasis"]
    if o.get("joints"):
        manifest["joints"] = [{
            "id": j["id"],
            **({"parent": j["parent"]} if j.get("parent") is not None else {}),
            "axes": list(j["axes"]),
            "min": list(j["min"]),
            "max": list(j["max"]),
        } for j in o["joints"]]
    if o.get("parts"):
        manifest["parts"] = [{
            "id": p["id"],
            "grid": p["grid"],
            "armor": p["armor"],
            "is_two_sided": p["isTwoSided"],
            "slew": p["slew"],
            **({"joint": anchor_joints[p["id"]]} if p["id"] in anchor_joints else {}),
            **({"basis": p["basis"]} if p.get("basis") is not None else {}),
            "rows": [_row_from_open(r, anchor_joints) for r in p["hardpoints"]],
        } for p in o["parts"]]
    return manifest


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("ship_cc")
    parser.add_argument("hull_scad")
    parser.add_argument("out")
    parser.add_argument("--like", required=True)
    parser.add_argument("--extent", required=True, nargs=3, type=float)
    parser.add_argument("--maker", required=True)
    parser.add_argument("--length", type=int, default=30)
    args = parser.parse_args()
    o = opened(args.ship_cc)
    try:
        manifest = manifest_from_open(
            o, Path(args.ship_cc).resolve().parent.name, Path(args.hull_scad).name,
            args.like, args.extent, args.maker, args.length)
    except ValueError as exc:
        sys.exit(str(exc))
    out = Path(args.out)
    out.write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    shutil.copy(args.hull_scad, out.parent / Path(args.hull_scad).name)
    print("manifest", out, len(manifest["rows"]), "rows")


if __name__ == "__main__":
    main()
