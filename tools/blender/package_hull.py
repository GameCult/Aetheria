"""Headless hull packager: a bench hull and its manifest become one ship package accepted by the validator.

    blender --background --factory-startup --python-use-system-env --python tools/blender/package_hull.py -- <manifest.json> [--replace]

Environment: GAME_FOLDER (holds GameData/Aetheria.cc and ModTools/AetherDb.exe) and OPENSCAD. The repo (and so the
add-on) is found from this file. The manifest is creation input only: once GameData/Mods/<id> exists, ship.cc owns rows, stats and
product, and a manifest is never read again; --replace re-derives the package and discards edits made since. Without --replace an
existing package is refused untouched. A run is all or nothing: --replace moves the existing package aside, builds, and deletes the old one
only when the new one is complete; any failure removes what the run built and puts the old package back as it was.

Order, one owner per step: New Ship --like, the first Push and Apply create ship.cc, AetherDb stats/kind/price/product (the one writer of
each; kind only for a station manifest), hull.scad copied in, Open, Build From Hull Source, Rasterise Hull, the rows through place(), Push then Apply, Package Ship.
The last line is PACKAGE_OK (exit 0) or PACKAGE_FAILED (exit 1); a row that does not fit its cell is a failure, never a move.
Manifest schema and the reproducers: package_hull.md. Everything outside package() is pure Python (test_package_hull.py).
"""

import importlib.util
import json
import os
import shutil
import subprocess
import sys
import traceback
from contextlib import contextmanager
from pathlib import Path

HERE = Path(__file__).resolve().parent

MANIFEST_KEYS = ("id", "name", "like", "length", "extent", "hull", "maker", "description", "offered", "price", "stats", "rows")
MANIFEST_OPTIONAL = ("kind", "core_two_sided", "core_box", "core_basis", "parts", "joints")
STATS_KEYS = ("mass", "durability", "armor", "drag")
STATS_OPTIONAL = ("top_speed",)
ROW_KEYS = ("id", "kind", "cell", "footprint", "rotation", "armor", "arc")
ROW_OPTIONAL = ("face", "joint")
PART_KEYS = ("id", "grid", "armor", "is_two_sided", "slew", "rows")
PART_OPTIONAL = ("joint", "box", "basis")
JOINT_KEYS = ("id", "axes", "min", "max")
JOINT_OPTIONAL = ("parent", "position")
BOX_KEYS = ("scale",)
BOX_OPTIONAL = ("position", "rotation")
BASIS_KEYS = ("origin", "axisU", "axisV", "normal", "cellSize")
FACES = ("Outer", "Inner")


class Refused(Exception):
    pass


def _ship_cc():
    """ship_cc.py by path: the add-on's package __init__ imports bpy, and the hardpoint kind names live in ship_cc."""
    spec = importlib.util.spec_from_file_location("ship_cc", HERE / "aetheria_ships" / "ship_cc.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _keys(where, mapping, required, optional=()):
    if not isinstance(mapping, dict):
        raise Refused(f"{where} is not an object")
    unknown = sorted(set(mapping) - set(required) - set(optional))
    missing = [key for key in required if key not in mapping]
    if unknown:
        raise Refused(f"{where} has unknown key(s): {', '.join(unknown)}")
    if missing:
        raise Refused(f"{where} is missing key(s): {', '.join(missing)}")


def _number(where, value, minimum=None):
    if isinstance(value, bool) or not isinstance(value, (int, float)) or (minimum is not None and value < minimum):
        raise Refused(f"{where} must be a number" + ("" if minimum is None else f" of at least {minimum}"))
    return value


def _text(where, value):
    if not isinstance(value, str) or not value:
        raise Refused(f"{where} must be a non-empty string")
    return value


def valid_footprint(footprint):
    """Top-to-bottom rows of # and . separated by /, all one width, at least one #."""
    rows = footprint.split("/") if isinstance(footprint, str) else []
    return (bool(rows) and len(rows[0]) > 0 and all(len(row) == len(rows[0]) and set(row) <= {"#", "."} for row in rows)
            and any("#" in row for row in rows))


def _vec3(where, value, minimum=None):
    if not isinstance(value, list) or len(value) != 3:
        raise Refused(f"{where} must be a list of 3 numbers")
    for axis, v in zip("xyz", value):
        _number(f"{where} {axis}", v, minimum)
    return value


def _validate_box(where, box):
    _keys(where, box, BOX_KEYS, BOX_OPTIONAL)
    _vec3(f"{where} scale", box["scale"], 1e-6)
    if "position" in box:
        _vec3(f"{where} position", box["position"])
    if "rotation" in box:
        _vec3(f"{where} rotation", box["rotation"])


def _validate_basis(where, basis):
    _keys(where, basis, BASIS_KEYS)
    for k in ("origin", "axisU", "axisV", "normal"):
        _vec3(f"{where} {k}", basis[k])
    _number(f"{where} cellSize", basis["cellSize"], 1e-6)


def _validate_rows(where_prefix, rows, ship_cc, seen, joint_ids):
    for index, row in enumerate(rows):
        _keys(f"{where_prefix}row {index}", row, ROW_KEYS, ROW_OPTIONAL)
        _text(f"{where_prefix}row {index} id", row["id"])
        where = f"{where_prefix}row {row['id']!r}"
        if row["id"] in seen:
            raise Refused(f"{where} is a duplicate row id")
        seen.add(row["id"])
        if row["kind"] not in ship_cc.HARDPOINT_TYPE_NAMES:
            raise Refused(f"{where} has unknown kind {row['kind']!r}")
        cell = row["cell"]
        if (not isinstance(cell, list) or len(cell) != 2
                or any(isinstance(v, bool) or not isinstance(v, int) or v < 0 for v in cell)):
            raise Refused(f"{where} cell must be [x, y] whole numbers of at least 0")
        if not valid_footprint(row["footprint"]):
            raise Refused(f"{where} has a malformed footprint {row['footprint']!r}")
        if isinstance(row["rotation"], bool) or row["rotation"] not in range(len(ship_cc.ROTATION_NAMES)):
            raise Refused(f"{where} rotation must be 0 to {len(ship_cc.ROTATION_NAMES) - 1}")
        _number(f"{where} armor", row["armor"], 0)
        if _number(f"{where} arc", row["arc"], 0) > 360:
            raise Refused(f"{where} arc is over 360")
        if "face" in row and row["face"] not in FACES:
            raise Refused(f"{where} face must be one of {', '.join(FACES)}")
        if "joint" in row:
            _text(f"{where} joint", row["joint"])
            if joint_ids is not None and row["joint"] not in joint_ids:
                raise Refused(f"{where} names unknown joint {row['joint']!r}")


def load_manifest(path):
    """The manifest as a dict, or Refused naming the first fault. Nothing here touches Blender or the game folder."""
    path = Path(path)
    try:
        manifest = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise Refused(f"The manifest cannot be read: {error}") from None
    _keys("The manifest", manifest, MANIFEST_KEYS, MANIFEST_OPTIONAL)
    ship_cc = _ship_cc()
    if not isinstance(manifest["id"], str) or not ship_cc.valid_ship_id(manifest["id"]):
        raise Refused(f"id {manifest['id']!r} is not a valid ship id")
    for key in ("name", "like", "maker", "description", "hull"):
        _text(key, manifest[key])
    if "kind" in manifest:
        _text("kind", manifest["kind"])
    if "core_two_sided" in manifest and not isinstance(manifest["core_two_sided"], bool):
        raise Refused("core_two_sided must be true or false")
    if "core_box" in manifest:
        _validate_box("core_box", manifest["core_box"])
    if "core_basis" in manifest:
        _validate_basis("core_basis", manifest["core_basis"])
    if isinstance(manifest["length"], bool) or not isinstance(manifest["length"], int) or manifest["length"] < 1:
        raise Refused("length must be a whole number of cells of at least 1")
    extent = manifest["extent"]
    if not isinstance(extent, list) or len(extent) != 3:
        raise Refused("extent must be [x, y, z] in metres")
    for axis, value in zip("xyz", extent):
        _number(f"extent {axis}", value, 1e-6)
    if not isinstance(manifest["offered"], bool):
        raise Refused("offered must be true or false")
    _number("price", manifest["price"], 0)
    stats = manifest["stats"]
    _keys("stats", stats, STATS_KEYS, STATS_OPTIONAL)
    for key, value in stats.items():
        _number(f"stats {key}", value, 0)
    if not (path.parent / manifest["hull"]).is_file():
        raise Refused(f"hull {manifest['hull']!r} is not a file beside the manifest")
    joint_ids = set()
    if "joints" in manifest:
        joints = manifest["joints"]
        if not isinstance(joints, list):
            raise Refused("joints must be a list")
        for index, joint in enumerate(joints):
            _keys(f"joint {index}", joint, JOINT_KEYS, JOINT_OPTIONAL)
            jid = _text(f"joint {index} id", joint["id"])
            if jid in joint_ids:
                raise Refused(f"joint {jid!r} is a duplicate joint id")
            joint_ids.add(jid)
            if "parent" in joint and joint["parent"] is not None:
                _text(f"joint {jid!r} parent", joint["parent"])
            if "position" in joint:
                _vec3(f"joint {jid!r} position", joint["position"])
            lo, hi, axes = joint["min"], joint["max"], joint["axes"]
            if not (isinstance(lo, list) and isinstance(hi, list) and isinstance(axes, list)):
                raise Refused(f"joint {jid!r} axes, min, and max must be lists")
            if len(lo) < 1 or len(hi) != len(lo) or len(axes) != 3 * len(lo):
                raise Refused(f"joint {jid!r} needs matching non-empty axes (3*dofs), min (dofs), and max (dofs)")
            for v in axes:
                _number(f"joint {jid!r} axis", v)
            for d, (a, b) in enumerate(zip(lo, hi)):
                _number(f"joint {jid!r} min[{d}]", a, -180)
                _number(f"joint {jid!r} max[{d}]", b, -180)
                if a > b or b > 180:
                    raise Refused(f"joint {jid!r} limits[{d}] must satisfy -180 <= min <= max <= 180")
        for joint in joints:
            parent = joint.get("parent")
            if parent is not None and parent not in joint_ids:
                raise Refused(f"joint {joint['id']!r} names unknown parent joint {parent!r}")
    if not isinstance(manifest["rows"], list) or not manifest["rows"]:
        raise Refused("rows must be a non-empty list")
    seen = set()
    _validate_rows("", manifest["rows"], ship_cc, seen, joint_ids)
    if "parts" in manifest:
        parts = manifest["parts"]
        if not isinstance(parts, list):
            raise Refused("parts must be a list")
        part_ids = set()
        for index, part in enumerate(parts):
            _keys(f"part {index}", part, PART_KEYS, PART_OPTIONAL)
            pid = _text(f"part {index} id", part["id"])
            if pid.lower() == "core":
                raise Refused(f"part {pid!r} collides with core")
            if pid in part_ids:
                raise Refused(f"part {pid!r} is a duplicate part id")
            part_ids.add(pid)
            if not valid_footprint(part["grid"]):
                raise Refused(f"part {pid!r} has a malformed grid {part['grid']!r}")
            _number(f"part {pid!r} armor", part["armor"], 0)
            if not isinstance(part["is_two_sided"], bool):
                raise Refused(f"part {pid!r} is_two_sided must be true or false")
            _number(f"part {pid!r} slew", part["slew"], 1e-6)
            if "joint" in part:
                _text(f"part {pid!r} joint", part["joint"])
                if joint_ids is not None and part["joint"] not in joint_ids:
                    raise Refused(f"part {pid!r} names unknown joint {part['joint']!r}")
            if "box" in part:
                _validate_box(f"part {pid!r} box", part["box"])
            if "basis" in part:
                _validate_basis(f"part {pid!r} basis", part["basis"])
            if not isinstance(part["rows"], list):
                raise Refused(f"part {pid!r} rows must be a list")
            _validate_rows(f"part {pid!r} ", part["rows"], ship_cc, seen, joint_ids)
    return manifest


def cells_of(x, y, footprint):
    rows = footprint.split("/")
    height = len(rows)
    return [(x + fx, y + fy) for fy in range(height) for fx in range(len(rows[0])) if rows[height - 1 - fy][fx] == "#"]


def place(rows, width, height, occupied):
    """Each row at its cell, or Refused naming the row: the manifest's cells are authored against the raster, so a cell off the
    raster, outside the shape or overlapping an earlier row is a fault in the manifest, not something to move."""
    taken, placed = set(), []
    for mount_id, kind, (x, y), footprint, rotation, armor, arc in rows:
        for cx, cy in cells_of(x, y, footprint):
            if not (0 <= cx < width and 0 <= cy < height):
                raise Refused(f"row {mount_id or kind} cell ({cx}, {cy}) is off the {width}x{height} raster")
            if not occupied(cx, cy):
                raise Refused(f"row {mount_id or kind} cell ({cx}, {cy}) is outside the hull shape")
            if (cx, cy) in taken:
                raise Refused(f"row {mount_id or kind} cell ({cx}, {cy}) overlaps an earlier row")
        taken.update(cells_of(x, y, footprint))
        placed.append((mount_id, kind, (x, y), footprint, rotation, armor, arc))
    return placed


@contextmanager
def swap(package_dir, backup, replace):
    """The all-or-nothing run. An existing package is refused untouched, or with replace moved to backup (same volume, a rename)
    before the build. On any failure what the run built is removed and the old package moved back; on success the backup goes."""
    existed = package_dir.exists()
    if existed and not replace:
        raise Refused(f"{package_dir} exists; pass --replace to re-derive it (this discards edits made since)")
    if backup.exists():
        raise Refused(f"{backup} is left from an interrupted run; restore or delete it first")
    if existed:
        backup.parent.mkdir(parents=True, exist_ok=True)
        shutil.move(str(package_dir), str(backup))
    try:
        yield
    except BaseException:
        shutil.rmtree(package_dir, ignore_errors=True)
        if existed:
            shutil.move(str(backup), str(package_dir))
        raise
    if existed:
        shutil.rmtree(backup)


def grid_occupied(footprint):
    """Returns (width, height, occupied_fn) for a footprint string."""
    rows = footprint.split("/")
    height = len(rows)
    width = len(rows[0])
    return width, height, (lambda cx, cy: rows[height - 1 - cy][cx] == "#")


def rows_of(manifest, rows=None):
    source = manifest["rows"] if rows is None else rows
    return [(row["id"], row["kind"], tuple(row["cell"]), row["footprint"], row["rotation"], row["armor"], row["arc"])
            for row in source]


def aetherdb_path(game, platform=None):
    """Cross-platform path to ModTools/AetherDb(.exe) inside the game folder."""
    plat = sys.platform if platform is None else platform
    return Path(game) / "ModTools" / ("AetherDb.exe" if plat == "win32" else "AetherDb")


def package(manifest, manifest_dir, game, openscad):
    """The Blender half, run inside swap(). Builds GameData/Mods/<id>; raises Refused with a message on any failure."""
    import addon_utils
    import bmesh
    import bpy

    ship_id, name = manifest["id"], manifest["name"]
    package_dir = game / "GameData" / "Mods" / ship_id
    ship_cc_path = package_dir / "ship.cc"
    aetherdb = aetherdb_path(game)
    print(f"STEP Blender {bpy.app.version_string}", flush=True)

    def require(condition, message):
        if not condition:
            raise Refused(message)

    def select(obj):
        bpy.context.view_layer.objects.active = obj
        obj.select_set(True)

    def run(operator):
        try:
            return operator(), ""
        except RuntimeError as exc:
            return {"CANCELLED"}, str(exc)

    def land(what):
        """Push (dry run), then Apply: her two buttons, in order, outside any agent turn."""
        result, message = run(bpy.ops.aetheria.push_ship)
        require(result == {"FINISHED"}, f"{what}: Push was refused: {message}")
        result, message = run(bpy.ops.aetheria.apply_ship)
        require(result == {"FINISHED"}, f"{what}: Apply was refused: {message}")

    def db(*args):
        result = subprocess.run([str(aetherdb), "ship-authoring", *map(str, args)], cwd=game, capture_output=True, text=True, timeout=120)
        print(f"AetherDb {args[0]}: exit {result.returncode} {result.stdout.strip()} {result.stderr.strip()}", flush=True)
        return result.returncode

    if bpy.data.objects.get("Cube") is not None:
        bpy.data.objects.remove(bpy.data.objects["Cube"], do_unlink=True)
    sys.path.insert(0, str(HERE))
    addon_utils.enable("aetheria_ships", default_set=True, handle_error=None)
    import aetheria_ships
    preferences = bpy.context.preferences.addons["aetheria_ships"].preferences
    preferences.game_folder = str(game)
    preferences.openscad = openscad
    scene = bpy.context.scene
    kind_value = {kind: value for value, kind, _ in aetheria_ships.HARDPOINT_TYPES}

    collection = bpy.data.collections.new(name)
    scene.collection.children.link(collection)
    mesh = bpy.data.meshes.new("stand-in")
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    bm.to_mesh(mesh)
    bm.free()
    box = bpy.data.objects.new("stand-in", mesh)
    box.scale = tuple(manifest["extent"])
    collection.objects.link(box)
    select(box)
    scene.aetheria_new_ship_id, scene.aetheria_new_ship_name = ship_id, name
    scene.aetheria_new_ship_like, scene.aetheria_new_ship_length = manifest["like"], manifest["length"]
    result, message = run(bpy.ops.aetheria.new_ship)
    require(result == {"FINISHED"}, f"New Ship was refused: {message}")
    land("The first Apply")
    require(ship_cc_path.is_file(), "The first Apply did not create ship.cc")
    print(f"STEP new ship and first apply: {ship_cc_path}", flush=True)

    stats = manifest["stats"]
    args = ["stats", ship_cc_path, "--mass", stats["mass"], "--durability", stats["durability"], "--armor", stats["armor"],
            "--drag", stats["drag"]]
    if "top_speed" in stats:
        args += ["--top-speed", stats["top_speed"]]
    require(db(*args) == 0, "stats was refused")
    if "top_speed" in stats:
        require(aetheria_ships._open(bpy.context, str(ship_cc_path))["hull"]["topSpeed"] == stats["top_speed"],
                "stats did not set the top speed")
    if "kind" in manifest:
        # A station's kind is ship.cc's own fact and AetherDb its one writer; the packager holds no kind table.
        require(db("kind", ship_cc_path, manifest["kind"]) == 0, "kind was refused")
    require(db("price", ship_cc_path, manifest["price"]) == 0, "price was refused")
    product = ["product", ship_cc_path, manifest["maker"], "--name", name, "--description", manifest["description"]]
    require(db(*product, *([] if manifest["offered"] else ["--not-offered"])) == 0, "product was refused")
    print("STEP stats, price and product written", flush=True)

    shutil.copy(manifest_dir / manifest["hull"], package_dir / "hull.scad")
    select(box)
    result, message = run(bpy.ops.aetheria.open_ship)
    require(result == {"FINISHED"}, f"Open was refused: {message}")
    select(box)
    result, message = run(bpy.ops.aetheria.build_hull_source)
    require(result == {"FINISHED"}, f"Build was refused: {message}")
    built = collection.get("aetheria.hull_built")
    objects = [obj for obj in collection.all_objects if built is not None and obj.name in built]
    zones = sorted(obj.name for obj in objects if obj.type == "MESH" and not obj.get("aetheria.role"))
    anchors = sorted(obj.get("aetheria.id") for obj in objects if obj.get("aetheria.role") in
                     ("weapon-mount", "weapon-muzzle", "thruster-emitter", "radiator-mesh"))
    print(f"STEP Build: {len(zones)} zones {zones}; {len(anchors)} anchors {anchors}", flush=True)

    select(box)
    result, message = run(bpy.ops.aetheria.rasterise_hull)
    require(result == {"FINISHED"}, f"Rasterise was refused: {message}")
    state = scene.aetheria_layout
    width, height = state.width, state.height
    print(f"STEP Rasterise: {width}x{height}", flush=True)
    for y in range(height - 1, -1, -1):
        print("GRID " + "".join("#" if state.cells[x * height + y].occupied else "." for x in range(width)), flush=True)

    occupied = lambda x, y: state.cells[x * height + y].occupied
    for mount_id, kind, (x, y), footprint, rotation, armor, arc in place(rows_of(manifest), width, height, occupied):
        bpy.ops.aetheria.add_ship_hardpoint()
        hp = state.hardpoints[len(state.hardpoints) - 1]
        hp.mount_id, hp.kind, hp.x, hp.y, hp.footprint = mount_id, kind_value[kind], x, y, footprint
        hp.rotation, hp.armor, hp.firing_arc = str(rotation), armor, arc
    select(box)
    land("The layout")
    print(f"STEP layout applied: {len(state.hardpoints)} rows", flush=True)
    for hp in state.hardpoints:
        print(f"ROW {hp.mount_id or '-'} kind {hp.kind} at ({hp.x},{hp.y}) {hp.footprint} rot {hp.rotation} armor {hp.armor:g} arc {hp.firing_arc:g}", flush=True)

    has_t6 = (any(k in manifest for k in ("core_two_sided", "core_box", "core_basis", "parts", "joints"))
              or any("face" in r or "joint" in r for r in manifest["rows"]))
    if has_t6:
        ship_root = aetheria_ships._ship_root(collection)
        require(ship_root is not None, "Ship Root is missing after Build")
        joint_objs = {}
        for j in manifest.get("joints", []):
            jobj = bpy.data.objects.new(j["id"], None)
            jobj["aetheria.id"] = j["id"]
            jobj["aetheria.joint"] = True
            jobj["aetheria.joint_axes"] = list(j["axes"])
            jobj["aetheria.joint_min"] = list(j["min"])
            jobj["aetheria.joint_max"] = list(j["max"])
            if "position" in j:
                jobj.location = tuple(j["position"])
            collection.objects.link(jobj)
            jobj.parent = ship_root
            joint_objs[j["id"]] = jobj
        for j in manifest.get("joints", []):
            if j.get("parent"):
                joint_objs[j["id"]].parent = joint_objs[j["parent"]]
        bpy.context.view_layer.update()

        def attach_to_joint(target_obj, jobj):
            world = target_obj.matrix_world.copy()
            target_obj.parent = jobj
            target_obj.matrix_parent_inverse = jobj.matrix_world.inverted()
            target_obj.matrix_world = world

        def attach_box(target_obj, box_id, box_spec):
            bobj = bpy.data.objects.new(box_id, None)
            bobj["aetheria.id"] = box_id
            bobj["aetheria.role"] = "schematic-box"
            bobj.scale = tuple(box_spec["scale"])
            if "position" in box_spec:
                bobj.location = tuple(box_spec["position"])
            if "rotation" in box_spec:
                bobj.rotation_euler = tuple(box_spec["rotation"])
            collection.objects.link(bobj)
            bobj.parent = target_obj

        for row in manifest["rows"]:
            if row.get("joint") in joint_objs:
                aobj = next((o for o in collection.all_objects if o.get("aetheria.id") == row["id"]), None)
                require(aobj is not None, f"Row {row['id']!r} names joint {row['joint']!r} but no anchor object was built for it")
                attach_to_joint(aobj, joint_objs[row["joint"]])

        if "core_box" in manifest:
            collider = next((o for o in collection.all_objects if o.get("aetheria.role") == "hull-collider"), None)
            require(collider is not None, "Manifest specifies core_box but no hull-collider object was built")
            attach_box(collider, "schematic:core", manifest["core_box"])

        for part in manifest.get("parts", []):
            pw, ph, pocc = grid_occupied(part["grid"])
            place(rows_of(manifest, part["rows"]), pw, ph, pocc)
            pobj = next((o for o in collection.all_objects if o.get("aetheria.id") == part["id"]), None)
            require(pobj is not None, f"Part {part['id']!r} has no hull-part object in the built collection")
            if part.get("joint") in joint_objs:
                attach_to_joint(pobj, joint_objs[part["joint"]])
            if "box" in part:
                attach_box(pobj, f"schematic:{part['id']}", part["box"])
            for row in part["rows"]:
                if row.get("joint") in joint_objs:
                    aobj = next((o for o in collection.all_objects if o.get("aetheria.id") == row["id"]), None)
                    require(aobj is not None, f"Part {part['id']!r} row {row['id']!r} names joint {row['joint']!r} but no anchor object was built for it")
                    attach_to_joint(aobj, joint_objs[row["joint"]])

        opened = aetheria_ships._open(bpy.context, str(ship_cc_path))
        t6_req = {"ship": opened["ship"], "versions": opened["versions"]}
        if "core_two_sided" in manifest:
            t6_req["coreTwoSided"] = manifest["core_two_sided"]
        if "core_basis" in manifest:
            t6_req["coreBasis"] = manifest["core_basis"]
        if any("face" in r for r in manifest["rows"]):
            face_by_id = {r["id"]: r["face"] for r in manifest["rows"] if "face" in r}
            for row in opened["layout"]["hardpoints"]:
                if row["mount"] in face_by_id:
                    row["face"] = face_by_id[row["mount"]]
            t6_req["layout"] = opened["layout"]
        if "parts" in manifest:
            t6_req["parts"] = [{
                "id": p["id"], "grid": p["grid"], "armor": p["armor"],
                "isTwoSided": p["is_two_sided"], "slew": p["slew"],
                **({"basis": p["basis"]} if "basis" in p else {}),
                "hardpoints": [{
                    "element": "", "mount": r["id"], "kind": r["kind"], "cell": list(r["cell"]),
                    "footprint": r["footprint"], "rotation": r["rotation"], "armor": r["armor"], "arc": r["arc"],
                    **({"face": r["face"]} if "face" in r else {}),
                } for r in p["rows"]],
            } for p in manifest["parts"]]
        if "joints" in manifest:
            t6_req["joints"] = [{
                "id": j["id"], "parent": j.get("parent"), "axes": list(j["axes"]),
                "min": list(j["min"]), "max": list(j["max"]),
            } for j in manifest["joints"]]
        aetheria_ships._landed(aetheria_ships._push(bpy.context, str(ship_cc_path), t6_req, apply=True))

    select(box)
    result, message = run(bpy.ops.aetheria.package_ship)
    report = scene.aetheria_package_report
    require(result == {"FINISHED"} and "validator accepted" in report, f"Package refused the ship: {report!r} {message!r}")
    require((package_dir / "ship.glb").is_file() and (package_dir / "hull.scad").is_file(), "Package did not leave ship.glb and hull.scad")
    print(f"STEP Package: {report}", flush=True)


def main(argv):
    replace = "--replace" in argv
    paths = [a for a in argv if a != "--replace"]
    if len(paths) != 1:
        raise Refused("usage: package_hull.py -- <manifest.json> [--replace]")
    env = {}
    for key in ("GAME_FOLDER", "OPENSCAD"):
        if not os.environ.get(key):
            raise Refused(f"Set {key}")
        env[key] = os.environ[key]
    manifest_path = Path(paths[0]).resolve()
    manifest = load_manifest(manifest_path)
    game = Path(env["GAME_FOLDER"])
    with swap(game / "GameData" / "Mods" / manifest["id"], game / f".hull-packager-backup-{manifest['id']}", replace):
        package(manifest, manifest_path.parent, game, env["OPENSCAD"])


def entry(argv):
    """The exit status: 0 and PACKAGE_OK, or 1 and PACKAGE_FAILED. swap() has already put the game folder back."""
    try:
        main(argv)
    except Refused as stop:
        print(f"PACKAGE_FAILED: {stop}", flush=True)
        return 1
    except Exception:
        traceback.print_exc()
        print("PACKAGE_FAILED", flush=True)
        return 1
    print("PACKAGE_OK", flush=True)
    return 0


if __name__ == "__main__":
    code = entry(sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else [])
    sys.stdout.flush()
    os._exit(code)
