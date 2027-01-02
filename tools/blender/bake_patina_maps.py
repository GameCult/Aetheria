"""
Reusable headless Blender 5.3.1 baker for Fensalir GPU Patina mesh maps.

Bakes 4 UV-aligned 2048x2048 linear data maps + livery_zones.json aligned 1:1
with a target ship.glb hero hull mesh, deriving discrete livery zone IDs from
the authoritative multi-object/material source .blend (read-only):

  - livery_id.png : 8-bit grayscale (L) discrete zone IDs (0..N), zero AA/bleed,
                    nearest-neighbor dilated into UV gutters
  - curvature.png : 8-bit grayscale (L) signed geometric curvature
                    (0.5 = flat, >0.5 = convex edges, <0.5 = concave crevices)
  - ao.png        : 8-bit grayscale (L) Cycles Ambient Occlusion
                    (0 = deep crevice, 1 = open)
  - normal_os.png : 8-bit RGB object-space normals (n * 0.5 + 0.5,
                    PatinaNormalEncoding.Encoded01) in ship.glb's glTF Y-up frame
  - livery_zones.json : exact zone ID table, object/material/SDF mapping, and bake stats

Example usage:
  blender --background --factory-startup --python tools/blender/bake_patina_maps.py -- \
    --blend F:\\Temp\\art-megaswarm\\run8-naga-juice\\naga_vayu_juiced.blend \
    --glb GameData/Mods/aetheria.naga-vayu/ship.glb \
    --out-dir GameData/Mods/aetheria.naga-vayu/patina \
    --res 2048 --samples 16 --margin 8 --device CUDA
"""

import argparse
import json
import math
import os
import struct
import sys
import time
import zlib

import bmesh
import bpy
import numpy as np
from mathutils import Vector
from mathutils.bvhtree import BVHTree


# ---------------------------------------------------------------------------
# Livery Zone Specification (Naga Vayu canonical mapping; reusable defaults)
# ---------------------------------------------------------------------------

ZONE_SPECS = [
    {
        "id": 0,
        "key": "background",
        "name": "Background / Unpainted",
        "description": "Unmapped UV gutter beyond dilation margin.",
        "patina_params": [],
    },
    {
        "id": 1,
        "key": "primary_hull",
        "name": "Primary Hull Armor",
        "description": "Main ceramic hull plating (Mat_IvoryCeramic excluding racing stripe and dorsal fin gold pinstripe).",
        "patina_params": ["hull_color", "hull_metallic", "hull_roughness"],
    },
    {
        "id": 2,
        "key": "racing_stripe",
        "name": "Racing Stripe / Livery Accent Band",
        "description": "Analytical SDF dorsal sweep, outer wingtip bevel wrap, parallel pinstripe, and dorsal fin trailing-edge/tip accent.",
        "patina_params": ["stripe_color", "stripe_metallic", "stripe_roughness"],
    },
    {
        "id": 3,
        "key": "gold_trim",
        "name": "Gold Filigree / Trim",
        "description": "Nose gold caps & outer rails, breech gold U-collar & baroque filigree plates, gold fin roots, and dorsal fin gold pinstripe.",
        "patina_params": ["trim_color", "trim_metallic", "trim_roughness"],
    },
    {
        "id": 4,
        "key": "gunmetal_mechanical",
        "name": "Gunmetal / Mechanical Undercarriage & Cannon",
        "description": "Carved mechanical bay cavities, main cannon, cannon trough liners, dorsal machinery, landing skids, intakes, aft pods, verniers, and thruster nozzle.",
        "patina_params": ["gunmetal_color", "gunmetal_metallic", "gunmetal_roughness"],
    },
    {
        "id": 5,
        "key": "radiator_thermal",
        "name": "Radiator / Thermal Vents",
        "description": "Fin radiator assemblies (L/R) and thermal vent emitters (Mat_RadiatorAmberGold, Mat_ThrusterAmberCore, Mat_IntakeWarmRim).",
        "patina_params": ["radiator_color", "radiator_metallic", "radiator_roughness"],
    },
    {
        "id": 6,
        "key": "canopy_cockpit",
        "name": "Canopy Frame / Cockpit",
        "description": "Canopy coaming frame, canopy arch bow, and cockpit interior.",
        "patina_params": ["canopy_color", "canopy_metallic", "canopy_roughness"],
    },
]

# Objects excluded from the opaque hero hull atlas in ship.glb (preserved as separate GLB meshes)
SKIP_OVERLAY_OBJECTS = {
    "NagaVayu_Canopy_Glazing",
    "NagaVayu_ALK09_L",
    "NagaVayu_ALK09_R",
}

CANOPY_COCKPIT_OBJECTS = {
    "NagaVayu_Canopy_Coaming",
    "NagaVayu_CanopyArchBow",
    "NagaVayu_CockpitInterior",
}

RADIATOR_OBJECTS = {
    "NagaVayu_FinRadiator_L",
    "NagaVayu_FinRadiator_R",
}

THERMAL_MATERIALS = {
    "Mat_RadiatorAmberGold",
    "Mat_ThrusterAmberCore",
    "Mat_IntakeWarmRim",
}

GOLD_MATERIALS = {
    "Mat_BrushedGold",
    "Mat_BaroqueGoldFiligree",
}

GUNMETAL_MATERIALS = {
    "Mat_DarkCavity",
    "Mat_Gunmetal",
    "Mat_MachinedBronze",
    "Mat_HeatBluedBronze",
}


# ---------------------------------------------------------------------------
# Pure-stdlib lossless PNG writer (exact 8-bit L and 8-bit RGB, zero color-mgmt)
# ---------------------------------------------------------------------------

def _png_chunk(chunk_type: bytes, data: bytes) -> bytes:
    crc = zlib.crc32(chunk_type)
    crc = zlib.crc32(data, crc) & 0xFFFFFFFF
    return struct.pack(">I", len(data)) + chunk_type + data + struct.pack(">I", crc)


def write_png_u8(path: str, array_top_down: np.ndarray) -> None:
    """
    Write an exact lossless 8-bit PNG directly from a top-down uint8 NumPy array:
      - shape (H, W)    -> color_type=0 (8-bit single-channel Grayscale 'L')
      - shape (H, W, 3) -> color_type=2 (8-bit RGB)
    """
    if array_top_down.dtype != np.uint8:
        raise TypeError(f"write_png_u8 expects uint8 array, got {array_top_down.dtype}")

    if array_top_down.ndim == 2:
        h, w = array_top_down.shape
        color_type = 0
        raw_rows = array_top_down
    elif array_top_down.ndim == 3 and array_top_down.shape[2] == 3:
        h, w, _ = array_top_down.shape
        color_type = 2
        raw_rows = array_top_down.reshape(h, w * 3)
    else:
        raise ValueError(f"Unsupported PNG array shape: {array_top_down.shape}")

    # Prepend filter byte 0 (None) to each scanline
    filter_col = np.zeros((h, 1), dtype=np.uint8)
    scanlines = np.concatenate([filter_col, np.ascontiguousarray(raw_rows)], axis=1)
    compressed = zlib.compress(scanlines.tobytes(), level=6)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, color_type, 0, 0, 0)
    png_bytes = (
        b"\x89PNG\r\n\x1a\n"
        + _png_chunk(b"IHDR", ihdr)
        + _png_chunk(b"IDAT", compressed)
        + _png_chunk(b"IEND", b"")
    )

    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "wb") as fp:
        fp.write(png_bytes)
    os.replace(tmp, path)


# ---------------------------------------------------------------------------
# Fast exact discrete & continuous UV-gutter dilation (NumPy, 8-neighbor rings)
# ---------------------------------------------------------------------------

def dilate_discrete_u8(values: np.ndarray, covered: np.ndarray, margin: int) -> np.ndarray:
    """
    Nearest-neighbor discrete dilation for `margin` rings into uncovered UV gutters.
    Interior covered pixels are NEVER modified (zero bleed across zone borders).
    Orthogonal 4-neighbors take priority over diagonal 4-neighbors at each ring.
    """
    out = values.copy()
    mask = covered.copy()
    h, w = out.shape

    # Neighbor shifts: 4-connected orthogonal first, then 4 diagonals
    ortho_shifts = [(-1, 0), (1, 0), (0, -1), (0, 1)]
    diag_shifts = [(-1, -1), (-1, 1), (1, -1), (1, 1)]

    for _ in range(max(0, int(margin))):
        unfilled = ~mask
        if not np.any(unfilled):
            break

        ring_val = np.zeros_like(out)
        ring_hit = np.zeros_like(mask)

        for shifts in (ortho_shifts, diag_shifts):
            need = unfilled & (~ring_hit)
            if not np.any(need):
                break
            for dy, dx in shifts:
                src_y0 = max(0, -dy)
                src_y1 = min(h, h - dy)
                src_x0 = max(0, -dx)
                src_x1 = min(w, w - dx)

                dst_y0 = max(0, dy)
                dst_y1 = min(h, h + dy)
                dst_x0 = max(0, dx)
                dst_x1 = min(w, w + dx)

                src_mask = mask[src_y0:src_y1, src_x0:src_x1]
                dst_need = need[dst_y0:dst_y1, dst_x0:dst_x1]
                take = dst_need & src_mask
                if np.any(take):
                    dst_v = ring_val[dst_y0:dst_y1, dst_x0:dst_x1]
                    src_v = out[src_y0:src_y1, src_x0:src_x1]
                    dst_v[take] = src_v[take]
                    ring_hit[dst_y0:dst_y1, dst_x0:dst_x1] |= take
                    need[dst_y0:dst_y1, dst_x0:dst_x1] &= ~take

        if not np.any(ring_hit):
            break
        out[ring_hit] = ring_val[ring_hit]
        mask |= ring_hit

    return out


def dilate_float(values: np.ndarray, covered: np.ndarray, margin: int, bg_fill) -> np.ndarray:
    """
    Smooth multi-neighbor dilation for continuous float maps (curvature, AO, normals).
    Averages available 8-neighbors at each ring into uncovered gutters; fills remaining
    uncovered background beyond `margin` with `bg_fill`.
    """
    out = values.astype(np.float32, copy=True)
    mask = covered.copy()
    h, w = out.shape[:2]
    is_vec = out.ndim == 3

    shifts = [
        (-1, 0, 1.0), (1, 0, 1.0), (0, -1, 1.0), (0, 1, 1.0),
        (-1, -1, 0.7071), (-1, 1, 0.7071), (1, -1, 0.7071), (1, 1, 0.7071),
    ]

    for _ in range(max(0, int(margin))):
        unfilled = ~mask
        if not np.any(unfilled):
            break

        acc = np.zeros_like(out, dtype=np.float32)
        wsum = np.zeros((h, w), dtype=np.float32)

        for dy, dx, wt in shifts:
            src_y0 = max(0, -dy)
            src_y1 = min(h, h - dy)
            src_x0 = max(0, -dx)
            src_x1 = min(w, w - dx)

            dst_y0 = max(0, dy)
            dst_y1 = min(h, h + dy)
            dst_x0 = max(0, dx)
            dst_x1 = min(w, w + dx)

            src_m = mask[src_y0:src_y1, src_x0:src_x1]
            dst_u = unfilled[dst_y0:dst_y1, dst_x0:dst_x1]
            take = dst_u & src_m
            if np.any(take):
                if is_vec:
                    acc[dst_y0:dst_y1, dst_x0:dst_x1][take] += out[src_y0:src_y1, src_x0:src_x1][take] * wt
                else:
                    acc[dst_y0:dst_y1, dst_x0:dst_x1][take] += out[src_y0:src_y1, src_x0:src_x1][take] * wt
                wsum[dst_y0:dst_y1, dst_x0:dst_x1][take] += wt

        hit = wsum > 0.0
        if not np.any(hit):
            break
        if is_vec:
            out[hit] = acc[hit] / wsum[hit, None]
        else:
            out[hit] = acc[hit] / wsum[hit]
        mask |= hit

    # Fill uncovered background beyond margin with neutral value
    still_uncovered = ~mask
    if np.any(still_uncovered):
        out[still_uncovered] = bg_fill
    return out


# ---------------------------------------------------------------------------
# Cycles Device & Scene Helpers
# ---------------------------------------------------------------------------

def configure_cycles(scene, device_pref: str, samples: int, box_filter: bool = False) -> str:
    scene.render.engine = "CYCLES"
    scene.cycles.samples = int(samples)
    scene.cycles.use_adaptive_sampling = False
    scene.cycles.use_denoising = False
    scene.cycles.max_bounces = 2
    scene.cycles.diffuse_bounces = 1
    scene.cycles.glossy_bounces = 0
    scene.cycles.transmission_bounces = 0
    scene.cycles.volume_bounces = 0
    scene.cycles.transparent_max_bounces = 0

    if box_filter:
        scene.cycles.pixel_filter_type = "BOX"
        scene.cycles.filter_width = 0.01
    else:
        scene.cycles.pixel_filter_type = "BLACKMAN_HARRIS"
        scene.cycles.filter_width = 1.5

    scene.render.bake.use_pass_direct = False
    scene.render.bake.use_pass_indirect = False
    scene.render.bake.use_pass_color = True
    scene.render.bake.use_clear = True
    scene.render.bake.margin = 0
    scene.render.bake.use_selected_to_active = False

    pref = (device_pref or "CUDA").upper()
    resolved = "CPU"
    if pref != "CPU":
        prefs = bpy.context.preferences.addons["cycles"].preferences
        try_order = [pref] if pref in ("CUDA", "OPTIX") else ["CUDA", "OPTIX"]
        for dev_type in try_order:
            try:
                prefs.compute_device_type = dev_type
                prefs.get_devices()
                gpu_devs = [d for d in prefs.devices if d.type == dev_type]
                if gpu_devs:
                    for d in prefs.devices:
                        d.use = (d.type == dev_type)
                    scene.cycles.device = "GPU"
                    resolved = f"GPU:{dev_type}({gpu_devs[0].name})"
                    break
            except Exception:
                continue

    if resolved == "CPU":
        scene.cycles.device = "CPU"
    return resolved


def create_bake_image(name: str, res: int):
    if name in bpy.data.images:
        bpy.data.images.remove(bpy.data.images[name])
    img = bpy.data.images.new(
        name=name,
        width=res,
        height=res,
        alpha=True,
        float_buffer=True,
    )
    img.colorspace_settings.name = "Non-Color"
    # Initialize to exact zeros so uncovered pixels have G=0 (and A=0)
    zeros = np.zeros(res * res * 4, dtype=np.float32)
    img.pixels.foreach_set(zeros)
    return img


def read_image_rgba_f32(img) -> np.ndarray:
    w, h = img.size[0], img.size[1]
    buf = np.empty(w * h * 4, dtype=np.float32)
    img.pixels.foreach_get(buf)
    return buf.reshape((h, w, 4))


def select_only(obj):
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj


def set_active_bake_image_node(mat, img):
    nt = mat.node_tree
    tex = nt.nodes.get("__PATINA_BAKE_TARGET")
    if tex is None:
        tex = nt.nodes.new("ShaderNodeTexImage")
        tex.name = "__PATINA_BAKE_TARGET"
        tex.location = (-400, -400)
    tex.image = img
    for n in nt.nodes:
        n.select = False
    tex.select = True
    nt.nodes.active = tex


# ---------------------------------------------------------------------------
# Shader Builders
# ---------------------------------------------------------------------------

def _make_const_zone_shader(name: str, zone_id: int, bake_img):
    """Emits exact (zone_id / 255.0, 1.0, 0.0) with G=1.0 coverage flag."""
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    emit = nt.nodes.new("ShaderNodeEmission")
    emit.inputs["Strength"].default_value = 1.0
    emit.inputs["Color"].default_value = (float(zone_id) / 255.0, 1.0, 0.0, 1.0)
    nt.links.new(emit.outputs["Emission"], out.inputs["Surface"])
    set_active_bake_image_node(mat, bake_img)
    return mat


def _make_ivory_livery_id_shader(name: str, scale_s: float, offset_vec: Vector, bake_img):
    """
    Reproduces the EXACT analytical SDF racing-stripe (`mask_crimson`) and dorsal fin
    gold pinstripe (`mask_gold`) from build_naga_vayu_juiced.py in blend object-space
    `P_blend = (Geometry.Position - offset) / s`, hard-thresholded at 0.5 to emit
    exact discrete zone IDs:
      - Zone 3 (gold_trim)     if mask_gold >= 0.5
      - Zone 2 (racing_stripe) if mask_crimson >= 0.5
      - Zone 1 (primary_hull)  otherwise
    G channel is always 1.0 to record exact UV coverage.
    """
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    emit = nt.nodes.new("ShaderNodeEmission")
    emit.inputs["Strength"].default_value = 1.0
    nt.links.new(emit.outputs["Emission"], out.inputs["Surface"])

    def _m(op, a=0.0, b=0.0, clamp=False):
        n = nt.nodes.new("ShaderNodeMath")
        n.operation = op
        n.use_clamp = clamp
        if isinstance(a, (int, float)):
            n.inputs[0].default_value = float(a)
        else:
            nt.links.new(a, n.inputs[0])
        if len(n.inputs) > 1:
            if isinstance(b, (int, float)):
                n.inputs[1].default_value = float(b)
            else:
                nt.links.new(b, n.inputs[1])
        return n.outputs[0]

    def _smin(a, b, k=0.25):
        diff = _m("ABSOLUTE", _m("SUBTRACT", a, b))
        h = _m("MAXIMUM", _m("SUBTRACT", k, diff), 0.0)
        h_norm = _m("DIVIDE", h, k)
        corr = _m("MULTIPLY", _m("MULTIPLY", h_norm, h_norm), k * 0.25)
        return _m("SUBTRACT", _m("MINIMUM", a, b), corr)

    def _step_lt(val_sock, thresh, feather=0.0080):
        mr = nt.nodes.new("ShaderNodeMapRange")
        mr.clamp = True
        mr.inputs["From Min"].default_value = thresh - feather * 0.5
        mr.inputs["From Max"].default_value = thresh + feather * 0.5
        mr.inputs["To Min"].default_value = 1.0
        mr.inputs["To Max"].default_value = 0.0
        nt.links.new(val_sock, mr.inputs["Value"])
        return mr.outputs[0]

    def _step_gt(val_sock, thresh, feather=0.0080):
        mr = nt.nodes.new("ShaderNodeMapRange")
        mr.clamp = True
        mr.inputs["From Min"].default_value = thresh - feather * 0.5
        mr.inputs["From Max"].default_value = thresh + feather * 0.5
        mr.inputs["To Min"].default_value = 0.0
        mr.inputs["To Max"].default_value = 1.0
        nt.links.new(val_sock, mr.inputs["Value"])
        return mr.outputs[0]

    def _band(val_sock, lo, hi, feather=0.0085):
        return _m("MULTIPLY", _step_gt(val_sock, lo, feather), _step_lt(val_sock, hi, feather), clamp=True)

    # Convert GLB world/object position (Blender Z-up) -> exact naga_vayu_juiced.blend object position
    geom = nt.nodes.new("ShaderNodeNewGeometry")
    v_sub = nt.nodes.new("ShaderNodeVectorMath")
    v_sub.operation = "SUBTRACT"
    v_sub.inputs[1].default_value = (float(offset_vec.x), float(offset_vec.y), float(offset_vec.z))
    nt.links.new(geom.outputs["Position"], v_sub.inputs[0])

    v_scale = nt.nodes.new("ShaderNodeVectorMath")
    v_scale.operation = "SCALE"
    v_scale.inputs["Scale"].default_value = 1.0 / float(scale_s)
    nt.links.new(v_sub.outputs["Vector"], v_scale.inputs[0])

    sep = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(v_scale.outputs["Vector"], sep.inputs["Vector"])
    ax = _m("ABSOLUTE", sep.outputs["X"])
    sy = sep.outputs["Y"]
    sz = sep.outputs["Z"]

    sep_n = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(geom.outputs["Normal"], sep_n.inputs["Vector"])
    nz = sep_n.outputs["Z"]
    m_upper_deck = _step_gt(nz, 0.28, feather=0.09)

    # Exact master curve x_shared(y) & SDF from build_naga_vayu_juiced.py
    s_shared = _m("MAXIMUM", _m("ADD", sy, 1.50), 0.0)
    x_shared = _m("ADD", 0.308, _m("MULTIPLY", _m("MULTIPLY", s_shared, s_shared), 0.088))

    mr_wmain = nt.nodes.new("ShaderNodeMapRange")
    mr_wmain.clamp = True
    mr_wmain.inputs["From Min"].default_value = -1.46
    mr_wmain.inputs["From Max"].default_value = 0.55
    mr_wmain.inputs["To Min"].default_value = 0.052
    mr_wmain.inputs["To Max"].default_value = 0.142
    nt.links.new(sy, mr_wmain.inputs["Value"])
    w_main = mr_wmain.outputs["Result"]

    x_main_in = _m("SUBTRACT", x_shared, 0.004)
    hw_main = _m("MULTIPLY", w_main, 0.5)
    xc = _m("ADD", x_main_in, hw_main)

    sdf_main = _m("SUBTRACT", _m("ABSOLUTE", _m("SUBTRACT", ax, xc)), hw_main)
    sdf_tip_x = _m("SUBTRACT", 1.04, ax)
    sdf_tip_y = _m("SUBTRACT", _m("ABSOLUTE", _m("SUBTRACT", sy, 1.44)), 0.28)
    sdf_tip = _m("MAXIMUM", sdf_tip_x, sdf_tip_y)

    y_te = _m("SUBTRACT", 2.40, _m("MULTIPLY", ax, 0.62))
    sdf_te_d = _m("SUBTRACT", _m("ABSOLUTE", _m("SUBTRACT", sy, y_te)), 0.055)
    sdf_te_x = _m("SUBTRACT", 0.74, ax)
    sdf_te = _m("MAXIMUM", sdf_te_d, sdf_te_x)

    sdf_ab = _smin(sdf_main, sdf_tip, k=0.14)
    sdf_abc = _smin(sdf_ab, sdf_te, k=0.10)

    y_start_main = _m("ADD", -1.48, _m("MULTIPLY", _m("SUBTRACT", ax, x_shared), 1.05))
    m_after_start = _step_gt(_m("SUBTRACT", sy, y_start_main), 0.0, feather=0.0080)

    m_dorsal_sweep = _m(
        "MULTIPLY",
        _step_lt(sdf_abc, 0.0, feather=0.0080),
        _m(
            "MULTIPLY",
            m_upper_deck,
            _m(
                "MULTIPLY",
                _m("MULTIPLY", m_after_start, _step_lt(sy, 1.88, feather=0.009)),
                _band(sz, 0.56, 0.86, feather=0.009),
            ),
        ),
        clamp=True,
    )

    m_wingtip_bevel = _m(
        "MULTIPLY",
        _step_lt(sdf_abc, 0.0, feather=0.0080),
        _m(
            "MULTIPLY",
            _step_gt(ax, 1.17, feather=0.008),
            _m("MULTIPLY", _band(sy, 1.18, 1.56, feather=0.009), _step_gt(sz, 0.625, feather=0.008)),
        ),
        clamp=True,
    )

    x_main_out = _m("ADD", x_shared, w_main)
    xc_pin = _m("ADD", x_main_out, 0.036)
    d_pin = _m("ABSOLUTE", _m("SUBTRACT", ax, xc_pin))
    m_pin_w = _step_lt(d_pin, 0.011, feather=0.0070)
    y_start_pin = _m("ADD", -1.36, _m("MULTIPLY", _m("SUBTRACT", ax, x_main_out), 1.05))
    m_pin_bounds = _m(
        "MULTIPLY",
        m_upper_deck,
        _m(
            "MULTIPLY",
            _m("MULTIPLY", _step_gt(_m("SUBTRACT", sy, y_start_pin), 0.0, feather=0.0080), _step_lt(sy, 1.38, feather=0.009)),
            _band(sz, 0.57, 0.80, feather=0.009),
        ),
    )
    mask_pin = _m("MULTIPLY", m_pin_w, m_pin_bounds, clamp=True)

    m_fin_zone = _m(
        "MULTIPLY",
        _step_gt(sz, 0.79, feather=0.007),
        _band(ax, 0.39, 0.57, feather=0.007),
        clamp=True,
    )
    m_fin_te = _m("MULTIPLY", m_fin_zone, _step_gt(sy, 1.67, feather=0.007), clamp=True)
    m_fin_cap = _m(
        "MULTIPLY",
        m_fin_zone,
        _m("MULTIPLY", _step_gt(sz, 1.218, feather=0.007), _step_gt(sy, 1.31, feather=0.007)),
        clamp=True,
    )
    mask_fin_crimson = _m("MAXIMUM", m_fin_te, m_fin_cap, clamp=True)

    mask_crimson = _m(
        "MAXIMUM",
        _m("MAXIMUM", _m("MAXIMUM", m_dorsal_sweep, m_wingtip_bevel), mask_pin),
        mask_fin_crimson,
        clamp=True,
    )

    d_fin_gold = _m("ABSOLUTE", _m("SUBTRACT", sy, 1.656))
    mask_gold = _m(
        "MULTIPLY",
        m_fin_zone,
        _m("MULTIPLY", _step_lt(d_fin_gold, 0.009, feather=0.0065), _step_lt(sz, 1.218, feather=0.006)),
        clamp=True,
    )

    # Hard-threshold to exact 0.0 or 1.0 discrete selectors (ZERO intermediate bleed)
    is_crimson = _m("GREATER_THAN", mask_crimson, 0.5)
    is_gold = _m("GREATER_THAN", mask_gold, 0.5)

    # zone = 1; if is_crimson -> 2; if is_gold -> 3
    z_1_or_2 = _m("ADD", 1.0, is_crimson)
    # mix(z_1_or_2, 3.0, is_gold)
    mix_z = nt.nodes.new("ShaderNodeMix")
    mix_z.data_type = "FLOAT"
    nt.links.new(is_gold, mix_z.inputs["Factor"])
    nt.links.new(z_1_or_2, mix_z.inputs["A"])
    mix_z.inputs["B"].default_value = 3.0

    z_norm = _m("DIVIDE", mix_z.outputs["Result"], 255.0)
    comb = nt.nodes.new("ShaderNodeCombineColor")
    nt.links.new(z_norm, comb.inputs["Red"])
    comb.inputs["Green"].default_value = 1.0  # coverage marker
    comb.inputs["Blue"].default_value = 0.0

    nt.links.new(comb.outputs["Color"], emit.inputs["Color"])
    set_active_bake_image_node(mat, bake_img)
    return mat


def _make_curvature_shader(name: str, gain: float, bake_img):
    """
    Emits signed geometric curvature in R (`0.5` flat, `>0.5` convex, `<0.5` concave)
    and coverage=1.0 in G. Evaluated on the position-welded copy of the hull so Cycles
    Geometry.Pointiness sees true topological dihedral angles across UV seams and hard edges.
    """
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    emit = nt.nodes.new("ShaderNodeEmission")
    emit.inputs["Strength"].default_value = 1.0
    nt.links.new(emit.outputs["Emission"], out.inputs["Surface"])

    geom = nt.nodes.new("ShaderNodeNewGeometry")

    # centered = (Pointiness - 0.5) * gain + 0.5, clamped to [0, 1]
    sub = nt.nodes.new("ShaderNodeMath")
    sub.operation = "SUBTRACT"
    sub.inputs[1].default_value = 0.5
    nt.links.new(geom.outputs["Pointiness"], sub.inputs[0])

    mul = nt.nodes.new("ShaderNodeMath")
    mul.operation = "MULTIPLY"
    mul.inputs[1].default_value = float(gain)
    nt.links.new(sub.outputs[0], mul.inputs[0])

    add = nt.nodes.new("ShaderNodeMath")
    add.operation = "ADD"
    add.use_clamp = True
    add.inputs[1].default_value = 0.5
    nt.links.new(mul.outputs[0], add.inputs[0])

    comb = nt.nodes.new("ShaderNodeCombineColor")
    nt.links.new(add.outputs[0], comb.inputs["Red"])
    comb.inputs["Green"].default_value = 1.0  # coverage marker
    comb.inputs["Blue"].default_value = 0.0

    nt.links.new(comb.outputs["Color"], emit.inputs["Color"])
    set_active_bake_image_node(mat, bake_img)
    return mat


def _make_ao_shader(name: str, ao_distance: float, ao_samples: int, bake_img):
    """
    Emits Cycles Ambient Occlusion in R (0 = deep crevice, 1 = open) and coverage=1.0 in G.
    """
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    emit = nt.nodes.new("ShaderNodeEmission")
    emit.inputs["Strength"].default_value = 1.0
    nt.links.new(emit.outputs["Emission"], out.inputs["Surface"])

    ao = nt.nodes.new("ShaderNodeAmbientOcclusion")
    ao.samples = int(ao_samples)
    ao.only_local = False
    ao.inputs["Distance"].default_value = float(ao_distance)

    comb = nt.nodes.new("ShaderNodeCombineColor")
    nt.links.new(ao.outputs["AO"], comb.inputs["Red"])
    comb.inputs["Green"].default_value = 1.0  # coverage marker
    comb.inputs["Blue"].default_value = 0.0

    nt.links.new(comb.outputs["Color"], emit.inputs["Color"])
    set_active_bake_image_node(mat, bake_img)
    return mat


def _make_normal_os_shader(name: str, bake_img):
    """
    Emits Object-Space normals matching ship.glb's glTF 2.0 Y-up coordinate frame:
      Blender Z-up normal (nx_b, ny_b, nz_b) -> glTF Y-up normal (nx_b, nz_b, -ny_b).
    Encoded on disk as n * 0.5 + 0.5 (PatinaNormalEncoding.Encoded01); the graph feed
    mesh:normal_os expects signed-unit [-1, 1] normals decoded on upload.
    """
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()

    out = nt.nodes.new("ShaderNodeOutputMaterial")
    emit = nt.nodes.new("ShaderNodeEmission")
    emit.inputs["Strength"].default_value = 1.0
    nt.links.new(emit.outputs["Emission"], out.inputs["Surface"])

    geom = nt.nodes.new("ShaderNodeNewGeometry")
    sep = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(geom.outputs["Normal"], sep.inputs["Vector"])

    neg_y = nt.nodes.new("ShaderNodeMath")
    neg_y.operation = "MULTIPLY"
    neg_y.inputs[1].default_value = -1.0
    nt.links.new(sep.outputs["Y"], neg_y.inputs[0])

    # glTF Y-up object space: (+X port, -X starboard, +Y dorsal up, +Z forward)
    comb_gltf = nt.nodes.new("ShaderNodeCombineXYZ")
    nt.links.new(sep.outputs["X"], comb_gltf.inputs["X"])
    nt.links.new(sep.outputs["Z"], comb_gltf.inputs["Y"])
    nt.links.new(neg_y.outputs[0], comb_gltf.inputs["Z"])

    v_norm = nt.nodes.new("ShaderNodeVectorMath")
    v_norm.operation = "NORMALIZE"
    nt.links.new(comb_gltf.outputs["Vector"], v_norm.inputs[0])

    v_half = nt.nodes.new("ShaderNodeVectorMath")
    v_half.operation = "SCALE"
    v_half.inputs["Scale"].default_value = 0.5
    nt.links.new(v_norm.outputs["Vector"], v_half.inputs[0])

    v_enc = nt.nodes.new("ShaderNodeVectorMath")
    v_enc.operation = "ADD"
    v_enc.inputs[1].default_value = (0.5, 0.5, 0.5)
    nt.links.new(v_half.outputs["Vector"], v_enc.inputs[0])

    nt.links.new(v_enc.outputs["Vector"], emit.inputs["Color"])
    set_active_bake_image_node(mat, bake_img)
    return mat


# ---------------------------------------------------------------------------
# Classification & Triangle-to-Source-Blend Correspondence
# ---------------------------------------------------------------------------

def classify_zone_for_face(obj_name: str, mat_name: str) -> int:
    """
    Deterministic zone classification for a (blend_object, blend_material) pair.
    Returns:
      -1 for Mat_IvoryCeramic on hull (evaluated analytically per-pixel in Cycles for zones 1/2/3)
       3 for gold trim/filigree
       4 for gunmetal/mechanical
       5 for radiator/thermal
       6 for canopy frame/cockpit
    """
    if obj_name in CANOPY_COCKPIT_OBJECTS or mat_name == "Mat_CockpitLeather":
        return 6
    if obj_name in RADIATOR_OBJECTS or mat_name in THERMAL_MATERIALS:
        return 5
    if mat_name == "Mat_IvoryCeramic":
        return -1  # Analytical SDF shader splits into Zone 1 (hull), Zone 2 (stripe), Zone 3 (fin gold pinstripe)
    if mat_name in GOLD_MATERIALS:
        return 3
    if mat_name in GUNMETAL_MATERIALS:
        return 4
    # Fallback for any future ship mesh using standard naming
    low_m = mat_name.lower()
    low_o = obj_name.lower()
    if "canopy" in low_o or "cockpit" in low_o:
        return 6
    if "radiator" in low_o or "glow" in low_m or "amber" in low_m or "thruster" in low_m:
        return 5
    if "gold" in low_m or "filigree" in low_m or "trim" in low_m:
        return 3
    if "ivory" in low_m or "hull" in low_m or "ceramic" in low_m:
        return 1
    return 4


def find_hero_hull_object(preferred_name: str = None):
    if preferred_name and preferred_name in bpy.data.objects:
        obj = bpy.data.objects[preferred_name]
        if obj.type == "MESH":
            return obj
    candidates = [
        o for o in bpy.data.objects
        if o.type == "MESH" and o.data.uv_layers and len(o.data.polygons) > 0
    ]
    if not candidates:
        raise RuntimeError("No UV-mapped mesh found in GLB.")
    return max(candidates, key=lambda o: len(o.data.polygons))


def extract_embedded_albedo_top_down() -> np.ndarray | None:
    """Read ship.glb's embedded __PBR_ALBEDO image (top-down uint8 RGB) for alignment verification."""
    for img in bpy.data.images:
        if "ALBEDO" in img.name.upper() and img.size[0] > 0 and img.size[1] > 0:
            w, h = img.size[0], img.size[1]
            buf = np.empty(w * h * 4, dtype=np.float32)
            img.pixels.foreach_get(buf)
            rgba = buf.reshape((h, w, 4))
            rgb_td = np.clip(np.rint(rgba[::-1, :, :3] * 255.0), 0, 255).astype(np.uint8)
            return rgb_td
    return None


def match_glb_triangles_to_blend(glb_path: str, blend_path: str, hull_mesh_name: str = None):
    """
    Loads GLB (read-only) and source .blend (read-only), derives exact uniform affine
    transform P_glb = s * P_blend + offset, and maps every triangle of the GLB hero hull
    to its exact (blend_object, blend_material) via 4-point BVH polygon lookup.
    """
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=glb_path)
    glb_hull = find_hero_hull_object(hull_mesh_name)
    resolved_hull_name = glb_hull.name
    albedo_ref = extract_embedded_albedo_top_down()

    me_g = glb_hull.data
    mw_g = glb_hull.matrix_world
    rot_g = mw_g.to_3x3()

    gv = [mw_g @ v.co for v in me_g.vertices]
    gmin = Vector((min(v.x for v in gv), min(v.y for v in gv), min(v.z for v in gv)))
    gmax = Vector((max(v.x for v in gv), max(v.y for v in gv), max(v.z for v in gv)))

    glb_tris = []
    for p in me_g.polygons:
        vs = [mw_g @ me_g.vertices[vi].co for vi in p.vertices]
        c = mw_g @ p.center
        n = (rot_g @ p.normal).normalized()
        glb_tris.append((vs, c, n))

    # Open source .blend READ-ONLY
    bpy.ops.wm.open_mainfile(filepath=blend_path)
    bv = []
    bvhs = []
    for o in sorted(bpy.data.objects, key=lambda x: x.name):
        if o.type != "MESH" or o.name in SKIP_OVERLAY_OBJECTS:
            continue
        if o.hide_viewport or o.hide_render:
            continue
        me = o.data
        mw = o.matrix_world
        rot = mw.to_3x3()
        verts = [mw @ v.co for v in me.vertices]
        if not verts:
            continue
        bv.extend(verts)
        polys = [tuple(p.vertices) for p in me.polygons]
        mats = [m.name if m else "None" for m in me.materials]
        p_mats = [mats[p.material_index] if p.material_index < len(mats) else "None" for p in me.polygons]
        p_nrms = [(rot @ p.normal).normalized() for p in me.polygons]
        bvh = BVHTree.FromPolygons(verts, polys)
        bvhs.append((o.name, bvh, p_mats, p_nrms))

    bmin = Vector((min(v.x for v in bv), min(v.y for v in bv), min(v.z for v in bv)))
    bmax = Vector((max(v.x for v in bv), max(v.y for v in bv), max(v.z for v in bv)))
    gsize = gmax - gmin
    bsize = bmax - bmin
    sx, sy, sz = gsize.x / bsize.x, gsize.y / bsize.y, gsize.z / bsize.z
    if max(sx, sy, sz) - min(sx, sy, sz) > 5e-3:
        raise RuntimeError(f"Non-uniform scale between blend and GLB: ({sx:.5f}, {sy:.5f}, {sz:.5f})")
    s = (sx + sy + sz) / 3.0
    offset = gmin - bmin * s

    tri_assignments = []
    obj_tri_counts = {}
    mat_tri_counts = {}
    match_dists = []

    for vs, cg, ng in glb_tris:
        cb = (cg - offset) / s
        vbs = [(v - offset) / s for v in vs]
        best_score = 1e9
        best_dist = 1e9
        best_om = ("Unknown", "None")
        for oname, bvh, p_mats, p_nrms in bvhs:
            loc, nrm, idx, dc = bvh.find_nearest(cb)
            if idx is None or dc > 0.05:
                continue
            nd = ng.dot(p_nrms[idx])
            dv = sum(bvh.find_nearest(vb)[3] for vb in vbs)
            score = dc + 0.5 * dv + 0.005 * (1.0 - max(-1.0, nd))
            if score < best_score:
                best_score = score
                best_dist = dc
                best_om = (oname, p_mats[idx])
        tri_assignments.append(best_om)
        match_dists.append(best_dist)
        obj_tri_counts[best_om[0]] = obj_tri_counts.get(best_om[0], 0) + 1
        mat_tri_counts[best_om[1]] = mat_tri_counts.get(best_om[1], 0) + 1

    match_stats = {
        "hero_hull_mesh": resolved_hull_name,
        "triangle_count": len(glb_tris),
        "uniform_scale_blend_to_glb": round(s, 8),
        "offset_blend_to_glb_zup": [round(offset.x, 6), round(offset.y, 6), round(offset.z, 6)],
        "mean_bvh_dist_m": round(float(np.mean(match_dists)), 6),
        "max_bvh_dist_m": round(float(np.max(match_dists)), 6),
        "object_triangle_counts": dict(sorted(obj_tri_counts.items())),
        "material_triangle_counts": dict(sorted(mat_tri_counts.items())),
    }
    return resolved_hull_name, s, offset, tri_assignments, match_stats, albedo_ref


# ---------------------------------------------------------------------------
# Main Bake Pipeline
# ---------------------------------------------------------------------------

def bake_patina_maps(
    blend_path: str,
    glb_path: str,
    out_dir: str,
    res: int = 2048,
    ao_samples: int = 16,
    ao_distance: float = 0.65,
    curvature_gain: float = 4.5,
    margin: int = 8,
    device: str = "CUDA",
    hull_mesh_name: str = None,
) -> dict:
    t0 = time.perf_counter()
    os.makedirs(out_dir, exist_ok=True)

    print(f"[PatinaBake] Matching GLB '{glb_path}' <-> Blend '{blend_path}'...")
    hull_name, scale_s, offset_vec, tri_assignments, match_stats, albedo_ref = match_glb_triangles_to_blend(
        glb_path, blend_path, hull_mesh_name
    )
    print(
        f"[PatinaBake] Matched {match_stats['triangle_count']} tris on '{hull_name}' "
        f"(mean_dist={match_stats['mean_bvh_dist_m']}m, scale={scale_s:.6f})"
    )

    # Fresh clean scene containing ONLY the target GLB hero hull mesh
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=glb_path)
    hull = bpy.data.objects[hull_name]

    # Remove all other objects so only the hero hull participates in bakes (keeps cockpit open, zero helper interference)
    for o in list(bpy.data.objects):
        if o != hull:
            bpy.data.objects.remove(o, do_unlink=True)

    scene = bpy.context.scene
    hull.hide_viewport = False
    hull.hide_render = False

    # Verify active UVMap
    me = hull.data
    if not me.uv_layers:
        raise RuntimeError(f"Hero hull '{hull_name}' has no UV layers.")
    uv_name = me.uv_layers.active.name
    print(f"[PatinaBake] Baking on '{hull_name}' UV='{uv_name}' at {res}x{res}, margin={margin}px...")

    # ------------------------------------------------------------------
    # 1. Bake livery_id.png (discrete, zero AA, nearest-neighbor dilated)
    # ------------------------------------------------------------------
    t_id = time.perf_counter()
    used_device = configure_cycles(scene, device, samples=1, box_filter=True)
    img_id = create_bake_image("__PATINA_LIVERY_ID", res)

    me.materials.clear()
    slot_map = {}
    slot_map[-1] = 0
    me.materials.append(_make_ivory_livery_id_shader("__Mat_LiveryID_IvorySDF", scale_s, offset_vec, img_id))
    for zid in (3, 4, 5, 6):
        slot_map[zid] = len(me.materials)
        me.materials.append(_make_const_zone_shader(f"__Mat_LiveryID_Zone{zid}", zid, img_id))

    zone_poly_counts = {}
    for p, (oname, mname) in zip(me.polygons, tri_assignments):
        code = classify_zone_for_face(oname, mname)
        p.material_index = slot_map[code]
        label = "ivory_sdf" if code == -1 else f"zone_{code}"
        zone_poly_counts[label] = zone_poly_counts.get(label, 0) + 1

    select_only(hull)
    bpy.ops.object.bake(type="EMIT")

    id_rgba = read_image_rgba_f32(img_id)
    covered_mask = id_rgba[:, :, 1] > 0.5
    raw_ids = np.where(covered_mask, np.rint(id_rgba[:, :, 0] * 255.0).astype(np.uint8), np.uint8(0))

    # Strict discrete integrity check before dilation
    covered_unique = sorted(int(x) for x in np.unique(raw_ids[covered_mask]))
    valid_covered = {1, 2, 3, 4, 5, 6}
    if not set(covered_unique).issubset(valid_covered):
        raise RuntimeError(f"Non-discrete livery ID bleed detected on covered pixels: {covered_unique}")

    dilated_ids = dilate_discrete_u8(raw_ids, covered_mask, margin=margin)
    livery_id_td = np.ascontiguousarray(dilated_ids[::-1, :])
    livery_id_path = os.path.join(out_dir, "livery_id.png")
    write_png_u8(livery_id_path, livery_id_td)
    print(f"[PatinaBake] livery_id.png baked in {time.perf_counter() - t_id:.2f}s ({used_device})")

    # ------------------------------------------------------------------
    # 2. Bake normal_os.png (ship.glb glTF Y-up object space, Encoded01)
    #    Uses original split custom normals of ship.glb!
    # ------------------------------------------------------------------
    t_nrm = time.perf_counter()
    configure_cycles(scene, device, samples=4, box_filter=False)
    img_nrm = create_bake_image("__PATINA_NORMAL_OS", res)
    me.materials.clear()
    me.materials.append(_make_normal_os_shader("__Mat_Patina_NormalOS", img_nrm))
    for p in me.polygons:
        p.material_index = 0

    select_only(hull)
    bpy.ops.object.bake(type="EMIT")

    nrm_rgba = read_image_rgba_f32(img_nrm)
    # Use the exact coverage mask from pass 1 (same mesh/UV) combined with non-zero baked alpha/norm
    nrm_vec = nrm_rgba[:, :, :3] * 2.0 - 1.0
    nrm_len = np.linalg.norm(nrm_vec, axis=2, keepdims=True)
    nrm_cov = covered_mask & (nrm_len[:, :, 0] > 0.1)
    safe_len = np.where(nrm_len > 1e-6, nrm_len, 1.0)
    nrm_unit = np.where(nrm_cov[:, :, None], nrm_vec / safe_len, np.array([0.0, 1.0, 0.0], dtype=np.float32))

    # Dilate unit normals cleanly into gutters and renormalize every texel
    nrm_dil = dilate_float(nrm_unit, nrm_cov, margin=margin, bg_fill=np.array([0.0, 1.0, 0.0], dtype=np.float32))
    dil_len = np.linalg.norm(nrm_dil, axis=2, keepdims=True)
    nrm_dil = np.where(dil_len > 1e-6, nrm_dil / np.where(dil_len > 1e-6, dil_len, 1.0), np.array([0.0, 1.0, 0.0], dtype=np.float32))
    nrm_u8 = np.clip(np.rint((nrm_dil * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    normal_os_td = np.ascontiguousarray(nrm_u8[::-1, :, :])
    normal_os_path = os.path.join(out_dir, "normal_os.png")
    write_png_u8(normal_os_path, normal_os_td)
    print(f"[PatinaBake] normal_os.png baked in {time.perf_counter() - t_nrm:.2f}s")

    # ------------------------------------------------------------------
    # 3. Bake ao.png (Cycles Ambient Occlusion on original hero hull)
    # ------------------------------------------------------------------
    t_ao = time.perf_counter()
    # Cycles samples * ShaderNodeAmbientOcclusion.samples rays/texel -> clean smooth AO
    ao_cycles_samples = max(4, int(ao_samples))
    configure_cycles(scene, device, samples=ao_cycles_samples, box_filter=False)
    img_ao = create_bake_image("__PATINA_AO", res)
    me.materials.clear()
    me.materials.append(_make_ao_shader("__Mat_Patina_AO", ao_distance=ao_distance, ao_samples=16, bake_img=img_ao))
    for p in me.polygons:
        p.material_index = 0

    select_only(hull)
    bpy.ops.object.bake(type="EMIT")

    ao_rgba = read_image_rgba_f32(img_ao)
    ao_cov = ao_rgba[:, :, 1] > 0.5
    ao_val = np.clip(ao_rgba[:, :, 0], 0.0, 1.0)
    ao_dil = dilate_float(ao_val, ao_cov, margin=margin, bg_fill=1.0)
    ao_u8 = np.clip(np.rint(ao_dil * 255.0), 0, 255).astype(np.uint8)
    ao_td = np.ascontiguousarray(ao_u8[::-1, :])
    ao_path = os.path.join(out_dir, "ao.png")
    write_png_u8(ao_path, ao_td)
    print(f"[PatinaBake] ao.png baked in {time.perf_counter() - t_ao:.2f}s")

    # ------------------------------------------------------------------
    # 4. Bake curvature.png on position-welded hull copy (preserves per-loop UVs!)
    #    Welding reconnects split UV-seam/sharp-edge vertices so Geometry.Pointiness
    #    computes true signed convexity (>0.5) & concavity (<0.5) on every bevel/edge!
    # ------------------------------------------------------------------
    t_curv = time.perf_counter()
    hull_welded = hull.copy()
    hull_welded.data = hull.data.copy()
    hull_welded.name = f"{hull_name}_WeldedCurvature"
    bpy.context.collection.objects.link(hull_welded)

    bm = bmesh.new()
    bm.from_mesh(hull_welded.data)
    verts_before = len(bm.verts)
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-4)
    verts_after = len(bm.verts)
    bm.normal_update()
    bm.to_mesh(hull_welded.data)
    bm.free()
    hull_welded.data.update()
    print(f"[PatinaBake] Welded curvature copy: verts {verts_before} -> {verts_after}, faces={len(hull_welded.data.polygons)}")

    hull.hide_render = True
    hull.hide_viewport = True

    configure_cycles(scene, device, samples=4, box_filter=False)
    img_curv = create_bake_image("__PATINA_CURVATURE", res)
    hull_welded.data.materials.clear()
    hull_welded.data.materials.append(_make_curvature_shader("__Mat_Patina_Curvature", gain=curvature_gain, bake_img=img_curv))
    for p in hull_welded.data.polygons:
        p.material_index = 0

    select_only(hull_welded)
    bpy.ops.object.bake(type="EMIT")

    curv_rgba = read_image_rgba_f32(img_curv)
    curv_cov = curv_rgba[:, :, 1] > 0.5
    curv_val = np.clip(curv_rgba[:, :, 0], 0.0, 1.0)
    curv_dil = dilate_float(curv_val, curv_cov, margin=margin, bg_fill=0.5)
    curv_u8 = np.clip(np.rint(curv_dil * 255.0), 0, 255).astype(np.uint8)
    curv_td = np.ascontiguousarray(curv_u8[::-1, :])
    curv_path = os.path.join(out_dir, "curvature.png")
    write_png_u8(curv_path, curv_td)
    print(f"[PatinaBake] curvature.png baked in {time.perf_counter() - t_curv:.2f}s")

    # ------------------------------------------------------------------
    # 5. Compute stats, verify UV alignment vs ship.glb __PBR_ALBEDO, write livery_zones.json
    # ------------------------------------------------------------------
    total_px = int(res * res)
    cov_td = covered_mask[::-1, :]
    unique_ids, counts = np.unique(livery_id_td, return_counts=True)
    id_count_map = {int(k): int(v) for k, v in zip(unique_ids, counts)}

    # Cross-check mean embedded __PBR_ALBEDO RGB per zone (empirical 1:1 UV proof!)
    albedo_check = {}
    if albedo_ref is not None and albedo_ref.shape[:2] == (res, res):
        for z in ZONE_SPECS:
            zid = z["id"]
            if zid == 0:
                continue
            zmask = (livery_id_td == zid) & cov_td
            if np.any(zmask):
                mean_rgb = (albedo_ref[zmask].mean(axis=0) / 255.0).tolist()
                albedo_check[str(zid)] = [round(c, 4) for c in mean_rgb]

    ao_cov_vals = ao_td[cov_td].astype(np.float32) / 255.0
    curv_cov_vals = curv_td[cov_td].astype(np.float32) / 255.0
    nrm_cov_dec = (normal_os_td[cov_td].astype(np.float32) / 255.0) * 2.0 - 1.0
    nrm_cov_lens = np.linalg.norm(nrm_cov_dec, axis=1)

    zones_out = []
    for z in ZONE_SPECS:
        zid = z["id"]
        px_cnt = id_count_map.get(zid, 0)
        cov_cnt = int(np.sum((livery_id_td == zid) & cov_td)) if zid > 0 else int(np.sum(livery_id_td == 0))
        entry = dict(z)
        entry["pixel_count_with_margin"] = px_cnt
        entry["pixel_count_covered"] = cov_cnt
        entry["area_fraction_total"] = round(px_cnt / total_px, 6)
        if str(zid) in albedo_check:
            entry["ship_glb_albedo_mean_srgb"] = albedo_check[str(zid)]
        zones_out.append(entry)

    # Map every source blend object to its zone(s) for full provenance
    obj_zone_map = {}
    for oname in sorted(match_stats["object_triangle_counts"].keys()):
        if oname == "NagaVayu_Hull":
            obj_zone_map[oname] = [1, 2, 3, 4]
        elif oname in CANOPY_COCKPIT_OBJECTS:
            obj_zone_map[oname] = [6]
        elif oname in RADIATOR_OBJECTS:
            obj_zone_map[oname] = [5]
        elif "Gold" in oname:
            obj_zone_map[oname] = [3]
        elif oname in ("NagaVayu_FlankIntake_L", "NagaVayu_FlankIntake_R", "NagaVayu_AftPodInlay_L", "NagaVayu_AftPodInlay_R", "NagaVayu_AftVernier_L", "NagaVayu_AftVernier_R", "NagaVayu_ThrusterNozzle"):
            obj_zone_map[oname] = [4, 5]
        else:
            obj_zone_map[oname] = [4]

    zones_doc = {
        "schema_version": 1,
        "asset_id": "aetheria.naga-vayu",
        "source_blend": os.path.basename(blend_path),
        "target_glb": "ship.glb",
        "target_mesh": hull_name,
        "uv_layer": uv_name,
        "resolution": [res, res],
        "margin_px": margin,
        "coordinate_frame": {
            "space": "gltf_2_0_object_space_y_up",
            "axes": "+X=port, -X=starboard, +Y=dorsal_up, +Z=forward",
            "normal_encoding": "Encoded01",
            "normal_formula": "n * 0.5 + 0.5",
            "graph_feed_contract": "mesh:normal_os expects decoded signed-unit [-1, 1] normals (PatinaNormalEncoding.Encoded01 decoded via n * 2.0 - 1.0 on upload)",
        },
        "maps": {
            "livery_id": {
                "file": "livery_id.png",
                "format": "PNG_GRAY8_L",
                "atlas_feed": "mesh:id",
                "unique_ids": [int(x) for x in unique_ids],
                "covered_fraction": round(float(np.mean(cov_td)), 6),
            },
            "curvature": {
                "file": "curvature.png",
                "format": "PNG_GRAY8_L",
                "atlas_feed": "mesh:curvature",
                "neutral_flat": 0.5,
                "pointiness_gain": curvature_gain,
                "covered_min": round(float(curv_cov_vals.min()), 4),
                "covered_p05": round(float(np.percentile(curv_cov_vals, 5)), 4),
                "covered_median": round(float(np.median(curv_cov_vals)), 4),
                "covered_p95": round(float(np.percentile(curv_cov_vals, 95)), 4),
                "covered_max": round(float(curv_cov_vals.max()), 4),
                "covered_std": round(float(curv_cov_vals.std()), 4),
            },
            "ao": {
                "file": "ao.png",
                "format": "PNG_GRAY8_L",
                "atlas_feed": "mesh:ao",
                "distance_m": ao_distance,
                "cycles_samples": ao_cycles_samples,
                "covered_min": round(float(ao_cov_vals.min()), 4),
                "covered_p05": round(float(np.percentile(ao_cov_vals, 5)), 4),
                "covered_mean": round(float(ao_cov_vals.mean()), 4),
                "covered_p95": round(float(np.percentile(ao_cov_vals, 95)), 4),
                "covered_max": round(float(ao_cov_vals.max()), 4),
                "covered_std": round(float(ao_cov_vals.std()), 4),
            },
            "normal_os": {
                "file": "normal_os.png",
                "format": "PNG_RGB8",
                "atlas_feed": "mesh:normal_os",
                "disk_encoding": "Encoded01",
                "graph_feed_range": "signed_unit_[-1,1]_decoded_on_upload",
                "covered_min_xyz": [round(float(nrm_cov_dec[:, i].min()), 4) for i in range(3)],
                "covered_max_xyz": [round(float(nrm_cov_dec[:, i].max()), 4) for i in range(3)],
                "covered_mean_xyz": [round(float(nrm_cov_dec[:, i].mean()), 4) for i in range(3)],
                "covered_unit_len_min": round(float(nrm_cov_lens.min()), 4),
                "covered_unit_len_max": round(float(nrm_cov_lens.max()), 4),
            },
        },
        "zones": zones_out,
        "source_object_zones": obj_zone_map,
        "correspondence": match_stats,
        "bake_device": used_device,
    }

    zones_json_path = os.path.join(out_dir, "livery_zones.json")
    with open(zones_json_path, "w", encoding="utf-8", newline="\n") as fp:
        json.dump(zones_doc, fp, indent=2)
        fp.write("\n")

    elapsed = time.perf_counter() - t0
    print(f"[PatinaBake] DONE in {elapsed:.2f}s -> {out_dir}")
    print(f"[PatinaBake] Unique livery IDs: {zones_doc['maps']['livery_id']['unique_ids']}")
    for z in zones_out:
        alb_str = f" glb_albedo_srgb={z['ship_glb_albedo_mean_srgb']}" if "ship_glb_albedo_mean_srgb" in z else ""
        print(f"  Zone {z['id']} ({z['key']:20s}): px={z['pixel_count_with_margin']:7d} ({100.0*z['area_fraction_total']:5.2f}%){alb_str}")
    print(f"[PatinaBake] Curvature: {zones_doc['maps']['curvature']}")
    print(f"[PatinaBake] AO       : {zones_doc['maps']['ao']}")
    print(f"[PatinaBake] NormalOS : {zones_doc['maps']['normal_os']}")
    return zones_doc


def _parse_args(argv):
    parser = argparse.ArgumentParser(description="Bake Fensalir GPU Patina mesh maps from Blender 5.3.1.")
    parser.add_argument("--blend", required=True, help="Source multi-object .blend (read-only)")
    parser.add_argument("--glb", required=True, help="Target ship.glb owning canonical UV atlas & frame (read-only)")
    parser.add_argument("--out-dir", required=True, help="Output directory for baked PNGs and livery_zones.json")
    parser.add_argument("--res", type=int, default=2048, help="Output texture resolution (default: 2048)")
    parser.add_argument("--samples", type=int, default=16, help="Cycles AO bake samples (default: 16)")
    parser.add_argument("--ao-distance", type=float, default=0.65, help="AO ray distance in target GLB meters (default: 0.65)")
    parser.add_argument("--curvature-gain", type=float, default=4.5, help="Pointiness contrast gain around 0.5 (default: 4.5)")
    parser.add_argument("--margin", type=int, default=8, help="UV gutter dilation margin in pixels (default: 8)")
    parser.add_argument("--device", default="CUDA", help="Cycles device: CUDA, OPTIX, AUTO, or CPU (default: CUDA)")
    parser.add_argument("--hull-mesh", default=None, help="Optional target mesh name inside GLB")
    return parser.parse_args(argv)


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    args = _parse_args(argv)
    bake_patina_maps(
        blend_path=args.blend,
        glb_path=args.glb,
        out_dir=args.out_dir,
        res=args.res,
        ao_samples=args.samples,
        ao_distance=args.ao_distance,
        curvature_gain=args.curvature_gain,
        margin=args.margin,
        device=args.device,
        hull_mesh_name=args.hull_mesh,
    )


if __name__ == "__main__":
    main()
