#!/usr/bin/env python3
"""Mutation tests for flow-shader-parity, flow-slope-gradient-parity, triNoise3d phase folding, and brush clocks.

Assets/Scripts/Editor/FlowFieldSceneVerify.cs boots Main Menu -> duel in PlayMode and drives VolumeSampling, Stardust,
SimplexBrush, CellBrush, and both displacement RTs as the game does; each mutant below names the check that must catch it.
Assets/Scripts/Editor/FlowFieldParityVerify.cs evaluates the HLSL globalFlow, slopeFlow, rendered GravityField ->
gravGradient, and folded triNoise3d (Assets/Shaders/Volumetric.cginc, through FlowParity.compute) against FlowField
(ServerShared). Tests.asmdef cannot see Assembly-CSharp and the checks need a GPU, so they run in Unity batchmode
WITHOUT -nographics.

A control run proves the unmutated tree passes. Then each mutant edits the real source in one way a rule of the cut
forbids, runs the check, asserts it goes red naming the check that owns the rule, and restores the file byte for byte.

Run from the repo root: py -3 tests/mutation_tests_flow_parity.py [--only <label>[,<label>]]
Exit code 0 only if the control passed and every mutant was caught for its reason. Run one Unity at a time.
"""
from __future__ import annotations

import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]
UNITY_EXE = r"C:\Program Files\Unity\Hub\Editor\6000.3.24f1\Editor\Unity.exe"

PARITY = "Aetheria.EditorTools.FlowFieldParityVerify.Run"
SCENE = "Aetheria.EditorTools.FlowFieldSceneVerify.Run"
STARDUST_COMPUTE = "Assets/Shaders/Compute/Stardust/Stardust.compute"
STARDUST_CS = "Assets/Shaders/Compute/Stardust/Stardust.cs"
PARITY_COMPUTE = "Assets/Shaders/Compute/FlowParity.compute"
CLOUD_SHADER = "Assets/Shaders/Raymarching/CloudShader.shader"
SIMPLEX_BRUSH = "Assets/Shaders/Brushes/SimplexBrush.shader"
CELL_BRUSH = "Assets/Shaders/Brushes/CellBrush.shader"
CGINC = "Assets/Shaders/Volumetric.cginc"
VOLUME_SAMPLING = "Assets/Scripts/Zone Display/VolumeSampling.cs"
FLOW_FIELD = "Assets/Scripts/ServerShared/FlowField.cs"
SETTINGS_ASSET = "Assets/Resources/Settings.asset"

# (label, file, before, after, the failing check the probe must name)
MUTANTS = [
    ("hlsl-y-halving", CGINC, "flowSample.y *= .5;", "flowSample.y *= .6;", "global"),
    ("hlsl-y-factor-501", CGINC, "flowSample.y *= .5;", "flowSample.y *= .501;", "global"),
    ("hlsl-amplitude-1.0005", CGINC, "- float3(0,_FlowScroll.y,0) ) * _FlowAmplitude;", "- float3(0,_FlowScroll.y,0) ) * _FlowAmplitude * 1.0005;", "global"),
    ("hlsl-scroll-sign", CGINC, "field - float3(0,_FlowScroll.x,0)", "field + float3(0,_FlowScroll.x,0)", "global"),
    ("hlsl-scroll2-dropped", CGINC, "field * 1.61803398875 - float3(0,_FlowScroll.y,0)", "field * 1.61803398875", "global"),
    ("hlsl-swirl-flipped", CGINC, "float3(ngrad.y, 0, -ngrad.x)", "float3(-ngrad.y, 0, ngrad.x)", "slope"),
    ("hlsl-swirl-1.0005", CGINC, "float3(ngrad.y, 0, -ngrad.x) * _FlowSwirlAmplitude", "float3(ngrad.y, 0, -ngrad.x) * _FlowSwirlAmplitude * 1.0005", "slope"),
    ("hlsl-zero-gradient-guard", CGINC, "    if (dot(grad, grad) == 0) return 0;\n", "", "slope"),
    (
        "hlsl-grav-gradient-sign",
        CGINC,
        "tex2Dlod(_NebulaSurfaceHeight, float4(uv.x - _NebulaSurfaceHeight_TexelSize.x, uv.y, 0, 0)).r -\n"
        "        tex2Dlod(_NebulaSurfaceHeight, float4(uv.x + _NebulaSurfaceHeight_TexelSize.x, uv.y, 0, 0)).r",
        "tex2Dlod(_NebulaSurfaceHeight, float4(uv.x + _NebulaSurfaceHeight_TexelSize.x, uv.y, 0, 0)).r -\n"
        "        tex2Dlod(_NebulaSurfaceHeight, float4(uv.x - _NebulaSurfaceHeight_TexelSize.x, uv.y, 0, 0)).r",
        "flow-keywords",
    ),
    ("hlsl-noise-frame-clock", CGINC, "p += dg + _NebulaNoisePhase;", "p += dg + _Time.y;", "nebula-noise-clock"),
    ("hlsl-noise-rate-2x", CGINC, "p += dg + _NebulaNoisePhase;", "p += dg + _NebulaNoisePhase * 2.0;", "nebula-noise-parity"),
    ("lower-scroll-doubled", VOLUME_SAMPLING, "new Vector4(scroll.x, scroll.y)", "new Vector4(scroll.x * 2f, scroll.y)", "lowered-scroll"),
    ("lower-scale-halved", VOLUME_SAMPLING, 'Shader.SetGlobalFloat("_FlowScale", flow.GlobalScale);', 'Shader.SetGlobalFloat("_FlowScale", flow.GlobalScale * .5f);', "lowered-settings"),
    ("lower-frame-clock", VOLUME_SAMPLING, "FlowField.Scroll(flow, flowClock)", "FlowField.Scroll(flow, flowClock + Time.realtimeSinceStartup)", "lowered-scroll"),
    ("lower-cycle-frame-clock", VOLUME_SAMPLING, "FlowField.Cycle(flowClock, flow.Period)", "FlowField.Cycle(Time.realtimeSinceStartup, flow.Period)", "lowered-cycle"),
    ("lower-keywords-lookup-only", VOLUME_SAMPLING, 'GlobalKeyword.Create("FLOW_GLOBAL")', 'new GlobalKeyword("FLOW_GLOBAL")', "flow-keywords"),
    ("lower-slope-keyword-misses-swirl", VOLUME_SAMPLING, "flow.SlopeAmplitude != 0 || flow.SwirlAmplitude != 0", "flow.SlopeAmplitude != 0", "swirl-only-flow-keywords"),
    ("lower-noise-frame-clock", VOLUME_SAMPLING, "FlowField.NoisePhase(flowClock, noise.Speed)", "FlowField.NoisePhase(Time.realtimeSinceStartup, noise.Speed)", "nebula-noise-clock"),
    ("lower-noise-float-clock", VOLUME_SAMPLING, "FlowField.NoisePhase(flowClock, noise.Speed)", "FlowField.NoisePhase((float) flowClock, noise.Speed)", "nebula-noise-clock"),
    ("csharp-scale-doubled", FLOW_FIELD, "var field = position / settings.GlobalScale;", "var field = position / (settings.GlobalScale * 2f);", "global"),
    ("asset-amplitude", SETTINGS_ASSET, "      GlobalAmplitude: 15\n", "      GlobalAmplitude: 14\n", "authored-flow"),
    ("parity-slope-pragma-removed", PARITY_COMPUTE, "#pragma multi_compile __ FLOW_SLOPE", "", "flow-keywords"),
    ("scene-stardust-pragma-removed", STARDUST_COMPUTE, "#pragma multi_compile __ FLOW_GLOBAL", "", "scene-stardust", SCENE),
    ("scene-stardust-slope-pragma-removed", STARDUST_COMPUTE, "#pragma multi_compile __ FLOW_SLOPE", "", "scene-stardust-slope", SCENE),
    ("scene-stardust-2x-rate", STARDUST_CS, "FlowField.Cycle(VolumeSampling.FlowClock, Period)", "FlowField.Cycle(VolumeSampling.FlowClock * 2.0, Period)", "scene-stardust-rate", SCENE),
    ("scene-cloud-include-without-pragmas", CLOUD_SHADER, '#include_with_pragmas "Assets/Shaders/Volumetric.cginc"', '#include "Assets/Shaders/Volumetric.cginc"', "scene-cloud-keywords", SCENE),
    ("scene-keyword-in-field-initializer", VOLUME_SAMPLING, "static GlobalKeyword? _keywordFlowGlobal;", 'static GlobalKeyword? _keywordFlowGlobal = GlobalKeyword.Create("FLOW_GLOBAL");', "scene-presenter-exception", SCENE),
    ("scene-flow-clock-level-time", VOLUME_SAMPLING, "? DrawAhead.Time(zone, ActionGameManager.Clock.Lead)", "? Time.timeSinceLevelLoad", "scene-pause-clock", SCENE),
    ("scene-noise-phase-frame-clock", VOLUME_SAMPLING, "LowerNoise(environment.Noise, clock);", "LowerNoise(environment.Noise, Time.realtimeSinceStartup);", "scene-noise-clock", SCENE),
    ("scene-brush-time-frame-clock", VOLUME_SAMPLING, "LowerBrushTime(clock);", "LowerBrushTime(Time.realtimeSinceStartup);", "scene-brush-clock", SCENE),
    ("scene-simplex-brush-time-leak", SIMPLEX_BRUSH, "cultmath_snoise(float3(i.texcoord1.xy*_Frequency,i.phase))", "cultmath_snoise(float3(i.texcoord1.xy*_Frequency,_Time.y*_Speed))", "scene-simplex-brush-pause", SCENE),
    ("scene-cell-brush-time-leak", CELL_BRUSH, "float2 o = sin(float2(1.93, 0) + phase)*.166;", "float2 o = sin(float2(1.93, 0) + _Time.y*_Speed)*.166;", "scene-cell-brush-pause", SCENE),
]


def run_probe(log: Path, entry: str = PARITY) -> tuple[int, str]:
    log.unlink(missing_ok=True)
    proc = subprocess.run(
        [UNITY_EXE, "-batchmode", "-projectPath", str(REPO_ROOT),
         "-executeMethod", entry, "-logFile", str(log)],
        timeout=1800,
    )
    return proc.returncode, log.read_text(encoding="utf-8", errors="replace")


def main() -> int:
    only = set()
    if "--only" in sys.argv:
        only = set(sys.argv[sys.argv.index("--only") + 1].split(","))
    scratch = REPO_ROOT / "tests" / "_scratch_flow_parity"
    scratch.mkdir(parents=True, exist_ok=True)
    failures: list[str] = []

    for entry, name in ((PARITY, "FlowFieldParityVerify"), (SCENE, "FlowFieldSceneVerify")):
        print(f"\n=== control: unmutated tree, {name} ===")
        code, text = run_probe(scratch / f"control-{name}.log", entry)
        if code != 0 or f"[{name}] PASS" not in text:
            print("control FAILED: expected exit 0 and PASS on the unmutated tree")
            return 1
        print("control OK: exit 0, PASS")

    for label, rel, before, after, check, *rest in MUTANTS:
        entry = rest[0] if rest else PARITY
        if only and label not in only:
            continue
        path = REPO_ROOT / rel
        original = path.read_bytes()
        text_in = original.decode("utf-8")
        newline = "\r\n" if "\r\n" in text_in else "\n"
        b, a = before.replace("\n", newline), after.replace("\n", newline)
        if text_in.count(b) != 1:
            failures.append(f"{label}: anchor occurs {text_in.count(b)} times in {rel}, expected exactly once")
            continue
        print(f"\n=== mutant {label} ({rel}) ===")
        try:
            path.write_bytes(text_in.replace(b, a).encode("utf-8"))
            code, text = run_probe(scratch / f"{label}.log", entry)
        finally:
            path.write_bytes(original)
        named = f"FAIL {check}" in text or f"-{check}:" in text
        if code != 0 and named:
            print(f"OK: caught, the probe named {check}")
        elif code != 0:
            failures.append(f"{label}: red, but not for {check} (compile error or another check)")
        else:
            failures.append(f"{label}: SURVIVED")

    for f in failures:
        print("FAIL:", f)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
