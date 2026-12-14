// warp: sustained wormhole/warp harmonic shimmer with intensity control (0..1).
// Compile as Faust source (AquaSynthPatchCompiler.CompileSource).
declare name "warp";
import("stdfaust.lib");

intensity = hslider("intensity", 0.5, 0, 1, 0.01) : si.smooth(ba.tau2pole(0.15));
base = 92 + intensity * 140;
lfo = 0.5 + 0.5 * os.osc(0.7 + intensity * 3.5);

drone = (os.osc(base) + 0.6 * os.osc(base * 1.498) + 0.35 * os.triangle(base * 2.01 + lfo * 6)) * 0.5;
shimmer = no.noise : fi.resonbp(600 + intensity * 1800 + lfo * 300, 4.5, 1) : *(0.28 + 0.32 * intensity);

process = (drone + shimmer) * (0.45 + 0.55 * intensity) : ma.tanh : *(0.42);
