"""Salty Wave 2 Rook regression tests for tools/blender (P1 #7 & #9)."""

import ast
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

BLENDER_DIR = Path(__file__).resolve().parents[1]


def _load(name, rel_path):
    spec = importlib.util.spec_from_file_location(name, BLENDER_DIR / rel_path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


ph = _load("package_hull", "package_hull.py")
hs = _load("hull_source", "aetheria_ships/hull_source.py")
# Ensure compare is importable by gen_manifest.py
sys.path.insert(0, str(BLENDER_DIR / "hull_packager"))
cmp_mod = _load("compare", "hull_packager/compare.py")
gm_mod = _load("gen_manifest", "hull_packager/gen_manifest.py")

FIXTURE = Path(__file__).resolve().parent / "fixtures" / "hulls" / "zh-ammo-tender" / "package.json"
INIT_PY = BLENDER_DIR / "aetheria_ships" / "__init__.py"


class _FakeObj:
    def __init__(self, name, props=None, parent=None):
        self.name = name
        self._props = dict(props or {})
        self.parent = parent

    def get(self, key, default=None):
        return self._props.get(key, default)


class _FakeCollection:
    def __init__(self, objects):
        self.all_objects = list(objects)


def _extract_addon_helpers():
    """Compile the pure-Python anchor/joint helpers from aetheria_ships/__init__.py without importing bpy."""
    source = INIT_PY.read_text(encoding="utf-8")
    tree = ast.parse(source, filename=str(INIT_PY))
    wanted_names = {"_ACTUATING_ROLES", "_nearest_joint_id", "_anchors", "_joints"}
    selected = []
    for node in tree.body:
        if isinstance(node, ast.Assign) and any(
            isinstance(t, ast.Name) and t.id in wanted_names for t in node.targets
        ):
            selected.append(node)
        elif isinstance(node, ast.FunctionDef) and node.name in wanted_names:
            selected.append(node)
    mod_ast = ast.Module(body=selected, type_ignores=[])
    ns = {}
    exec(compile(mod_ast, str(INIT_PY), "exec"), ns)
    return ns


def _sample_articulated_open():
    return {
        "ship": "mod.wing",
        "hullType": "Ship",
        "versions": {"mod-hull:mod.wing": "v1", "mod-ship:mod.wing": "v1"},
        "hull": {
            "name": "Winged Skiff",
            "price": 5000,
            "mass": 1200.0,
            "durability": 800.0,
            "armor": 40.0,
            "drag": 0.25,
            "topSpeed": 55.0,
            "kind": None,
        },
        "products": [{
            "maker": "faction:zhestokost",
            "name": "Winged Skiff",
            "description": "Articulated hull.",
            "offered": True,
        }],
        "layout": {
            "grid": "##/##",
            "hardpoints": [{
                "element": "e1",
                "mount": "gun.core",
                "kind": "Energy",
                "cell": [0, 0],
                "footprint": "#",
                "rotation": 0,
                "armor": 10.0,
                "arc": 90.0,
                "face": "Inner",
            }],
        },
        "visual": {
            "model": "ship.glb",
            "anchors": [
                {"id": "wing.port", "role": "hull-part", "node": "wing.port", "parent": None, "order": 0, "joint": "joint.wing"},
                {"id": "wing.rad", "role": "radiator-mesh", "node": "wing.rad", "parent": None, "order": 0, "joint": "joint.wing"},
                {"id": "gun.core", "role": "weapon-mount", "node": "gun.core", "parent": None, "order": 0, "joint": "joint.turret"},
            ],
        },
        "coreTwoSided": True,
        "coreBasis": {
            "origin": [0.0, 0.0, 0.0],
            "axisU": [1.0, 0.0, 0.0],
            "axisV": [0.0, 0.0, 1.0],
            "normal": [0.0, 1.0, 0.0],
            "cellSize": 1.0,
        },
        "joints": [
            {"id": "joint.wing", "parent": None, "axes": [0.0, 0.0, 1.0], "min": [-45.0], "max": [45.0]},
            {"id": "joint.turret", "parent": None, "axes": [0.0, 1.0, 0.0], "min": [-90.0], "max": [90.0]},
        ],
        "parts": [{
            "id": "wing.port",
            "grid": "##/##",
            "armor": 60.0,
            "isTwoSided": True,
            "slew": 35.0,
            "basis": {
                "origin": [0.0, 0.0, 0.0],
                "axisU": [1.0, 0.0, 0.0],
                "axisV": [0.0, 0.0, 1.0],
                "normal": [0.0, 1.0, 0.0],
                "cellSize": 1.0,
            },
            "hardpoints": [{
                "element": "p1",
                "mount": "wing.rad",
                "kind": "Radiator",
                "cell": [0, 0],
                "footprint": "#",
                "rotation": 0,
                "armor": 15.0,
                "arc": 0.0,
                "face": "Inner",
            }],
        }],
    }


class PackageHullCrossPlatformAndT6Tests(unittest.TestCase):
    def test_aetherdb_path_uses_platform_executable_name(self):
        game = Path("/opt/aetheria")
        self.assertEqual(ph.aetherdb_path(game, "win32"), game / "ModTools" / "AetherDb.exe")
        self.assertEqual(ph.aetherdb_path(game, "linux"), game / "ModTools" / "AetherDb")
        self.assertEqual(ph.aetherdb_path(game, "darwin"), game / "ModTools" / "AetherDb")

    def test_load_manifest_refuses_row_joint_without_joints_section_and_validates_core_basis(self):
        base = json.loads(FIXTURE.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "hull.scad").write_text("// hull\n", encoding="utf-8")
            path = Path(folder) / "package.json"

            # Naming a joint on a row when no "joints" section exists must be refused.
            bad_joint = json.loads(json.dumps(base))
            bad_joint["rows"][0]["joint"] = "joint.missing"
            path.write_text(json.dumps(bad_joint), encoding="utf-8")
            with self.assertRaises(ph.Refused) as caught:
                ph.load_manifest(path)
            self.assertIn("joint.missing", str(caught.exception))

            # core_basis is accepted when well-formed and refused when cellSize <= 0.
            good_basis = json.loads(json.dumps(base))
            good_basis["core_basis"] = {
                "origin": [0, 0, 0], "axisU": [1, 0, 0], "axisV": [0, 0, 1], "normal": [0, 1, 0], "cellSize": 1.0
            }
            path.write_text(json.dumps(good_basis), encoding="utf-8")
            loaded = ph.load_manifest(path)
            self.assertEqual(loaded["core_basis"]["cellSize"], 1.0)

            bad_basis = json.loads(json.dumps(good_basis))
            bad_basis["core_basis"]["cellSize"] = 0
            path.write_text(json.dumps(bad_basis), encoding="utf-8")
            with self.assertRaises(ph.Refused):
                ph.load_manifest(path)

    def test_package_hull_source_requires_part_and_collider_objects(self):
        src = (BLENDER_DIR / "package_hull.py").read_text(encoding="utf-8")
        self.assertNotIn('ModTools" / "AetherDb.exe"\n', src)
        self.assertIn("require(pobj is not None", src)
        self.assertIn("require(collider is not None", src)


class GenManifestAndCompareT6Tests(unittest.TestCase):
    def test_gen_manifest_preserves_all_t6_fields_and_passes_load_manifest(self):
        opened = _sample_articulated_open()
        manifest = gm_mod.manifest_from_open(
            opened, "mod.wing", "hull.scad", "Djinni", [8.0, 12.0, 3.0], "Zhestokost", 12)
        self.assertTrue(manifest["core_two_sided"])
        self.assertEqual(manifest["core_basis"]["cellSize"], 1.0)
        self.assertEqual(len(manifest["joints"]), 2)
        self.assertEqual(manifest["rows"][0]["face"], "Inner")
        self.assertEqual(manifest["rows"][0]["joint"], "joint.turret")
        self.assertEqual(len(manifest["parts"]), 1)
        part = manifest["parts"][0]
        self.assertEqual(part["id"], "wing.port")
        self.assertEqual(part["joint"], "joint.wing")
        self.assertEqual(part["basis"]["cellSize"], 1.0)
        self.assertEqual(part["rows"][0]["face"], "Inner")
        self.assertEqual(part["rows"][0]["joint"], "joint.wing")

        # Generated manifest must pass package_hull.load_manifest cleanly.
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / "hull.scad").write_text("// hull\n", encoding="utf-8")
            path = Path(folder) / "package.json"
            path.write_text(json.dumps(manifest), encoding="utf-8")
            loaded = ph.load_manifest(path)
            self.assertEqual(loaded["parts"][0]["id"], "wing.port")

    def test_compare_detects_t6_differences(self):
        a = _sample_articulated_open()
        b = json.loads(json.dumps(a))
        self.assertEqual(cmp_mod.view_from_open(a), cmp_mod.view_from_open(b))

        # Flat copy (no parts/joints/coreTwoSided) must NOT compare equal to articulated copy.
        flat = json.loads(json.dumps(a))
        flat.pop("parts")
        flat.pop("joints")
        flat.pop("coreTwoSided")
        flat.pop("coreBasis")
        self.assertNotEqual(cmp_mod.view_from_open(a), cmp_mod.view_from_open(flat))

        # Changing any individual T6 field must break equality.
        for mutate in (
            lambda d: d.update(coreTwoSided=False),
            lambda d: d["coreBasis"].update(cellSize=2.0),
            lambda d: d["joints"][0].update(max=[60.0]),
            lambda d: d["parts"][0].update(slew=90.0),
            lambda d: d["parts"][0]["hardpoints"][0].update(face="Outer"),
            lambda d: d["layout"]["hardpoints"][0].update(face="Outer"),
            lambda d: d["visual"]["anchors"][0].pop("joint"),
            lambda d: d["visual"]["anchors"][2].update(joint="joint.wing"),
        ):
            mutated = json.loads(json.dumps(a))
            mutate(mutated)
            self.assertNotEqual(cmp_mod.view_from_open(a), cmp_mod.view_from_open(mutated))

        # Reordering visual.anchors does not break deterministic anchorJoints equality.
        reordered = json.loads(json.dumps(a))
        reordered["visual"]["anchors"].reverse()
        self.assertEqual(cmp_mod.view_from_open(a), cmp_mod.view_from_open(reordered))


class HullSourceAndAddonTests(unittest.TestCase):
    def test_hull_source_reads_optional_anchor_scale_and_rejects_bad_scale(self):
        text = (
            'ECHO: anchor = ["schematic:core", "schematic-box", [0, 0, 0], 0, "core"]\n'
            'ECHO: anchor = ["schematic:wing.port", "schematic-box", [2, 0, 0], 0, "wing.port", [1.5, 2.5, 0.4]]\n'
        )
        anchors = hs.read_anchors(text)
        self.assertIsNone(anchors[0].scale)
        self.assertEqual(anchors[1].scale, (1.5, 2.5, 0.4))

        for bad in ([0, 1, 1], [-1, 1, 1], [1, 2]):
            bad_text = f'ECHO: anchor = ["schematic:core", "schematic-box", [0, 0, 0], 0, "core", {json.dumps(bad)}]\n'
            with self.assertRaises(hs.HullSourceError):
                hs.read_anchors(bad_text)

    def test_addon_joints_refuses_missing_dof_properties_and_anchors_capture_radiator_joint(self):
        ns = _extract_addon_helpers()
        incomplete_joint = _FakeObj("WingJoint", {"aetheria.role": "joint", "aetheria.id": "joint.wing"})
        with self.assertRaises(ValueError) as caught:
            ns["_joints"](_FakeCollection([incomplete_joint]))
        self.assertIn("aetheria.joint_axes", str(caught.exception))

        complete_joint = _FakeObj("WingJoint", {
            "aetheria.joint": True,
            "aetheria.id": "joint.wing",
            "aetheria.joint_axes": [0.0, 0.0, 1.0],
            "aetheria.joint_min": [-45.0],
            "aetheria.joint_max": [45.0],
        })
        wing = _FakeObj("Wing", {"aetheria.role": "hull-part", "aetheria.id": "wing.port"}, parent=complete_joint)
        rad = _FakeObj("WingRad", {"aetheria.role": "radiator-mesh", "aetheria.id": "wing.rad"}, parent=wing)
        rows = ns["_anchors"](_FakeCollection([complete_joint, wing, rad]))
        by_id = {row[0]: row for row in rows}
        self.assertEqual(by_id["wing.port"][5], "joint.wing")
        self.assertEqual(by_id["wing.rad"][5], "joint.wing")

    def test_addon_ui_does_not_lock_weapon_mount_xy_and_package_clears_stale_joints(self):
        source = INIT_PY.read_text(encoding="utf-8")
        # P1 #7: UI must not disable (x, y) editing for weapon mounts.
        self.assertNotIn("position.enabled = hp.mount_id not in mounts", source)
        self.assertNotIn("Mount object: Position follows it", source)
        # P1 #7: Package Ship must explicitly send "joint" (including "") and "joints" (including [])
        # so unparented anchors and deleted joints clear stale ship.cc state.
        self.assertIn('"joint": a[5] if a[5] is not None else ""', source)
        self.assertIn('"joints": joints', source)
        # P1 #9: _build_hull_source applies anchor.scale when present on schematic-box.
        self.assertIn("if anchor.scale is not None:", source)
        self.assertIn("obj.scale = tuple(anchor.scale)", source)


if __name__ == "__main__":
    unittest.main()
