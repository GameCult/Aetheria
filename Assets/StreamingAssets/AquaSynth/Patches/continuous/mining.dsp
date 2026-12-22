// mining: sustained plasma mining beam hum & rock crackle with intensity control (0..1).
// Compile as Faust source (AquaSynthPatchCompiler.CompileSource).
declare name "mining";
import("stdfaust.lib");

intensity = hslider("intensity", 0.5, 0, 1, 0.01) : si.smooth(ba.tau2pole(0.1));
pulse = 0.65 + 0.35 * os.osc(11 + intensity * 14);
hum = (os.sawtooth(138 + intensity * 42) + 0.5 * os.square(69 + intensity * 21)) : fi.lowpass(2, 420 + intensity * 780);
crackle = no.noise : fi.resonbp(1400 + intensity * 1600, 2.5, 1) : *(pulse) : *(0.45);

process = (hum * 0.45 * pulse + crackle) * (0.5 + 0.5 * intensity) : ma.tanh : *(0.4);
