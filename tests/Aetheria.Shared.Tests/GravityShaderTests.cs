using System;
using System.IO;
using System.Linq;
using Xunit;

// potential-owns-gravity (aetheria-gravity, cut grid-lowering): Assets/Shaders/Gravity.cginc is the output of
// GravityShader.Source(), which reads GravityField's constants and writes the one lowering of the potential, the
// band term's closed form and series, each term's reference and gravityHeight's sum. The committed file must equal it, character for
// character (line ends aside): any added statement, respelling, flipped sign, swapped argument or macro fails here.
// To change the shader, change GravityShader and run once with AETHERIA_REGENERATE_GRAVITY_CGINC=1.
public sealed class GravityShaderTests
{
    [Fact]
    public void TheCommittedShaderIsTheGeneratedOne()
    {
        var path = Path.Combine(RunStartTests.FindRepoRoot(), GravityShader.Path);
        if (Environment.GetEnvironmentVariable("AETHERIA_REGENERATE_GRAVITY_CGINC") == "1")
            File.WriteAllText(path, GravityShader.Source());
        var generated = GravityShader.Source();
        // The law was generated, not an empty template agreeing with an empty file.
        Assert.Contains("static const float GravityS[8] = { 0, 0, 0, 0, 35, -84, 70, -20 };", generated);
        Assert.Equal(generated, File.ReadAllText(path).Replace("\r\n", "\n"));
    }

    // PullSlope is dPull/dr: against a central difference of Pull (float, step 0.05 u) over radii that cross the softened core,
    // the band's inner edge, its interior and its outer edge, for a banded term and the global one. Errors are normalised by the
    // largest |dPull/dr| of the sweep. Margin rule (lodur:ruling:deterministic-bound-margin): shipped worst BOUND_SHIPPED,
    // the least claimed mutant (PullSlope = 0) reads 1 by construction; bound 1.0.
    [Theory]
    [InlineData(5f, 20f, 100f)]
    [InlineData(2f, 0f, 60f)]
    [InlineData(8f, 30f, float.PositiveInfinity)]
    public void PullSlopeIsThePullsDerivative(float softening, float inner, float outer)
    {
        var radii = new System.Collections.Generic.List<float>();
        for (var r = 0.5f; r < (float.IsPositiveInfinity(outer) ? 150f : outer + 10f); r += 0.37f) radii.Add(r);
        const float h = 0.05f;
        var truth = radii.Select(r => (GravityField.Pull(softening, inner, outer, r + h) - GravityField.Pull(softening, inner, outer, r - h)) / (2f * h)).ToArray();
        var scale = truth.Max(Math.Abs);
        var worst = 0.0;
        for (var i = 0; i < radii.Count; i++)
            worst = Math.Max(worst, Math.Abs(GravityField.PullSlope(softening, inner, outer, radii[i]) - truth[i]) / scale);
        Assert.True(worst < 0.0193, $"worst normalised error {worst:G4}");
    }
}
