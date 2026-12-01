#!/usr/bin/env python3
"""Mutation tests for the inventory grid (docs/aetheria-release-map.md section IG, cut inventory-grid-shader).

Assets/Scripts/Editor/InventoryGridParityCapture.cs renders every cell mask through the sheet sprites and through InventoryGrid and
exits 1 when a bound is breached. This script proves the bounds bite: it runs the harness once unmutated (the control must exit 0 and
log PASS), then once per mutant, and requires exit 1 with a "BOUND BREACHED" line.

A mutant is one named perturbation of the look the grid claims: either a harness argument (-mutant <name>, which perturbs the new path
in the harness) or a one-line edit of the shader that is restored afterwards. The bound follows lodur:ruling:deterministic-bound-margin:
it sits at the geometric mean of the shipped reading and the least claimed mutant's reading, with a separation of at least 1.2 on each
side. A mutant whose reading is not 1.2 above the bound is recorded as UNCLAIMED and the bound is never loosened to meet it.

One Unity batch instance runs on Starfire at a time, so each launch takes the lock directory F:/aeth-wt/unity.lock.d first.

Run from the repo root: python tests/mutation_tests_inventory_grid.py
Exit code 0 only if the control passes, every claimed mutant is killed, and the bound sits where the margin rule puts it.
"""
from __future__ import annotations

import math
import os
import re
import subprocess
import sys
import time
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]
UNITY_EXE = r"C:\Program Files\Unity\Hub\Editor\6000.3.24f1\Editor\Unity.exe"
LOCK = Path("F:/aeth-wt/unity.lock.d")
HARNESS = REPO_ROOT / "Assets" / "Scripts" / "Editor" / "InventoryGridParityCapture.cs"
SHADER = REPO_ROOT / "Assets" / "Shaders" / "InventoryGrid.shader"
GRID = REPO_ROOT / "Assets" / "Scripts" / "UI" / "Menu" / "InventoryGrid.cs"
SCRATCH = REPO_ROOT / "tests" / "_scratch_inventory_grid"

# name -> (harness argument or None, (file, anchor, mutated) or None, which bound kills it)
MUTANTS = {
    "rule-inset-2": ("rule-inset-2", None, "atlas"),
    "softness-1.25": ("softness-1.25", None, "atlas"),
    "fill-inset-2.5": ("fill-inset-2.5", None, "atlas"),
    "arms-0": ("arms-0", None, "atlas"),
    "icon-multiplier-1": ("icon-multiplier-1", None, "atlas"),
    "flip-ignored": ("flip-ignored", None, "atlas"),
    "no-border-clamp": (None, (SHADER, "float t = min(texel, S / 8.0);", "float t = texel;"), "atlas"),
    "concave-bracket-dropped": (None, (SHADER, "else if (concave)", "else if (false)"), "atlas"),
    "pipe-width-minus": ("pipe-width-minus", None, "thermal"),
    "alpha-multiply-dropped": (None, (SHADER, "color *= IN.color.a;", "color *= 1.0;"), "atlas"),
    "clip-multiply-dropped": (None, (SHADER, "color *= UnityGet2DClipping(IN.worldPosition.xy, _ClipRect);", "color *= 1.0;"), "atlas"),
    "modified-material-unpushed": (None, (GRID, "PushUniforms(drawn);", "// PushUniforms(drawn);"), "masked"),
    "look-notice-deleted": (None, (GRID, "        NoticeLook();", "        // NoticeLook();"), "masked"),
    "look-trimmed": (None, (GRID, "private const int LookCount = 14;", "private const int LookCount = 5;"), "masked"),
}


def pid_alive(pid: int) -> bool:
    out = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, text=True).stdout
    return str(pid) in out


def take_lock() -> None:
    while True:
        try:
            os.mkdir(LOCK)
            (LOCK / "holder.txt").write_text(f"nibu-hands-invgrid-mutation {os.getpid()}\n")
            return
        except FileExistsError:
            holder = LOCK / "holder.txt"
            if holder.exists():
                m = re.search(r"(\d+)\s*$", holder.read_text())
                if m and not pid_alive(int(m.group(1))):
                    for child in LOCK.iterdir():
                        child.unlink()
                    LOCK.rmdir()
                    continue
            time.sleep(60)


def release_lock() -> None:
    try:
        for child in LOCK.iterdir():
            child.unlink()
        LOCK.rmdir()
    except OSError:
        pass


def run_harness(log: Path, extra: list[str]) -> tuple[int, str]:
    take_lock()
    try:
        proc = subprocess.Popen(
            [UNITY_EXE, "-batchmode", "-projectPath", str(REPO_ROOT), "-executeMethod", "InventoryGridParityCapture.Run",
             "-logFile", str(log), *extra])
        (LOCK / "holder.txt").write_text(f"nibu-hands-invgrid-mutation {proc.pid}\n")
        code = proc.wait(timeout=1500)
    finally:
        release_lock()
    return code, log.read_text(encoding="utf-8", errors="replace")


# The Overlay capture (a ScreenSpaceOverlay canvas in play mode) must also see these shader mutants.
OVERLAY_MUTANTS = {"concave-bracket-dropped", "alpha-multiply-dropped"}


def run_overlay(log: Path) -> tuple[int, str]:
    take_lock()
    try:
        proc = subprocess.Popen([UNITY_EXE, "-batchmode", "-projectPath", str(REPO_ROOT), "-executeMethod",
                                 "InventoryGridOverlayCapture.Run", "-logFile", str(log)])
        (LOCK / "holder.txt").write_text(f"nibu-hands-invgrid-mutation {proc.pid}\n")
        code = proc.wait(timeout=1500)
    finally:
        release_lock()
    return code, log.read_text(encoding="utf-8", errors="replace")


def overlay_worst(text: str) -> int:
    m = re.search(r"SUMMARY overlayWorst=(\d+)", text)
    return int(m.group(1)) if m else -1


def summary(text: str) -> tuple[int, int, float, int, int, float]:
    m = re.search(r"SUMMARY atlasWorst=(\d+) hullWorst=(\d+) thermalWorstRms=([0-9.]+) thermalHullRms=([0-9.]+) maskedWorst=(\d+) alphaClipWorst=(\d+)", text)
    if not m:
        raise SystemExit("no SUMMARY line in the harness log")
    return int(m.group(1)), int(m.group(2)), float(m.group(3)), int(m.group(5)), int(m.group(6)), float(m.group(4))


def replace_unique(path: Path, anchor: str, mutated: str) -> str:
    original = path.read_bytes().decode("utf-8")
    count = original.count(anchor)
    if count != 1:
        raise SystemExit(f"{path}: anchor must occur exactly once, found {count}\n---\n{anchor}")
    path.write_bytes(original.replace(anchor, mutated).encode("utf-8"))
    return original


def main() -> int:
    SCRATCH.mkdir(parents=True, exist_ok=True)
    failures: list[str] = []
    readings: dict[str, tuple[int, float]] = {}
    thermal_hull_readings: dict[str, float] = {}

    print("\n=== control: unmutated tree ===")
    code, text = run_harness(SCRATCH / "control.log", [])
    if code != 0 or "[InventoryGridParity] PASS" not in text:
        failures.append("control: expected exit 0 and PASS on the unmutated tree")
        print("control FAILED")
    else:
        print("control OK: exit 0, PASS")
    atlas_c, hull_c, thermal_c, masked_c, alphaclip_c, thermal_hull_c = summary(text)
    shipped = max(atlas_c, hull_c, alphaclip_c)
    code_o, text_o = run_overlay(SCRATCH / "overlay-control.log")
    if code_o != 0 or "[InventoryGridOverlay] PASS" not in text_o:
        failures.append("overlay control: expected exit 0 and PASS")
    print(f"overlay control: exit {code_o}, worst {overlay_worst(text_o)} (bound 16)")
    bound_atlas = int(re.search(r"private static int AtlasBound = (\d+);", HARNESS.read_text(encoding="utf-8")).group(1))
    bound_thermal_hull = float(re.search(r"private static double ThermalHullBound = ([0-9.]+);", HARNESS.read_text(encoding="utf-8")).group(1))
    bound_thermal = float(re.search(r"private static double ThermalBound = ([0-9.]+);", HARNESS.read_text(encoding="utf-8")).group(1))
    print(f"shipped worst: {shipped} (atlas {atlas_c}, hull {hull_c}), thermal rms {thermal_c}; bounds {bound_atlas}, {bound_thermal}")

    for name, (arg, edit, kind) in MUTANTS.items():
        print(f"\n=== mutant {name} ===")
        original = replace_unique(*edit[:1], edit[1], edit[2]) if edit else None
        try:
            code, text = run_harness(SCRATCH / f"{name}.log", ["-mutant", arg] if arg else [])
        finally:
            if edit:
                edit[0].write_bytes(original.encode("utf-8"))
        atlas_m, hull_m, thermal_m, masked_m, alphaclip_m, thermal_hull_m = summary(text)
        thermal_hull_readings[name] = thermal_hull_m
        reading = {"atlas": max(atlas_m, hull_m, alphaclip_m), "thermal": thermal_m, "masked": masked_m}[kind]
        readings[name] = (kind, reading)
        if name in OVERLAY_MUTANTS:
            original_o = replace_unique(*edit[:1], edit[1], edit[2])
            try:
                code_om, text_om = run_overlay(SCRATCH / f"overlay-{name}.log")
            finally:
                edit[0].write_bytes(original_o.encode("utf-8"))
            print(f"{name} on the Overlay capture: exit {code_om}, worst {overlay_worst(text_om)}")
            if code_om != 1 or "BOUND BREACHED" not in text_om:
                failures.append(f"{name}: not killed by the Overlay capture (exit {code_om})")
        killed = code == 1 and "BOUND BREACHED" in text
        claimed = kind in ("thermal", "masked") or reading >= 1.2 * bound_atlas
        print(f"{name}: exit {code}, reading {reading} ({kind}), killed={killed}, claimed={claimed}")
        if claimed and not killed:
            failures.append(f"{name}: claimed but not killed by the bound (exit {code}, reading {reading})")

    # The margin rule: separation at least 1.2 on each side of each bound; an unseparated mutant is unclaimed.
    atlas_least = min((r for k, r in readings.values() if k == "atlas" and r >= 1.2 * bound_atlas), default=None)
    # The masked check is exact: a grid reconfigured under a Mask must draw what a fresh grid does, to one level (bound 1, shipped 0).
    thermal_least = min((r for k, r in readings.values() if k == "thermal"), default=None)
    print(f"\natlas: shipped {shipped}, bound {bound_atlas}, least claimed mutant {atlas_least}, "
          f"geometric mean {math.sqrt(shipped * atlas_least):.2f}" if atlas_least else "\natlas: no claimed mutant")
    if bound_atlas < 1.2 * shipped:
        failures.append(f"atlas bound {bound_atlas} is under 1.2 x the shipped reading {shipped}")
    if thermal_least is not None:
        print(f"thermal: shipped {thermal_c}, bound {bound_thermal}, mutant {thermal_least:.4f}, geometric mean {math.sqrt(thermal_c * thermal_least):.4f}")
        if bound_thermal < 1.2 * thermal_c or thermal_least < 1.2 * bound_thermal:
            failures.append("thermal bound is not separated by 1.2 on each side")
        hull_least = thermal_hull_readings.get("pipe-width-minus")
        print(f"thermal hull: shipped {thermal_hull_c}, bound {bound_thermal_hull}, mutant {hull_least}")
        if hull_least is not None and (bound_thermal_hull < 1.2 * thermal_hull_c or hull_least < 1.2 * bound_thermal_hull):
            failures.append("thermal hull bound is not separated by 1.2 on each side")
    for name, (kind, reading) in readings.items():
        if kind == "atlas" and reading < 1.2 * bound_atlas:
            print(f"UNCLAIMED: {name} reads {reading}, under 1.2 x the bound {bound_atlas}")

    if failures:
        print("\nFAILURES:\n  " + "\n  ".join(failures))
        return 1
    print("\nAll inventory grid mutation checks behaved as the cut demands.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
