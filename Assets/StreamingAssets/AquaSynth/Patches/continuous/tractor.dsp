// tractor: sustained magnetic tractor beam resonant hum with intensity control (0..1).
// Compile as Faust source (AquaSynthPatchCompiler.CompileSource).
declare name "tractor";
import("stdfaust.lib");

intensity = hslider("intensity", 0.5, 0, 1, 0.01) : si.smooth(ba.tau2pole(0.12));
beat = 0.7 + 0.3 * os.osc(2.4 + intensity * 2.6);
f0 = 110 + intensity * 55;
beam = (os.osc(f0) + 0.55 * os.osc(f0 * 1.5) + 0.25 * os.osc(f0 * 2.004)) * beat;
air = no.noise : fi.resonbp(480 + intensity * 520, 6.0, 1) : *(0.18);

process = (beam * 0.5 + air) * (0.45 + 0.55 * intensity) : ma.tanh : *(0.4);
