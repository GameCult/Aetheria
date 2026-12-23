// Every way to set up a new run, in the order New Game lists them. Modes is what a release build uses (New Game
// launches Terminus directly with no scenario picker, ruling cut-t5-demo-terminus-in-modes); Development (including
// Simulation/IFL) and Tests (arenas built to check one system each) are listed only in editor and development builds.
public static class Scenarios
{
    // Editor/development simulation; release New Game launches Terminus directly.
    public static readonly Scenario Simulation = new InfiniteFunLand();

    public static readonly Scenario Terminus = new DemoTerminus();

    public static readonly Scenario ProfitsRising = new ProfitsRising();

    public static readonly Scenario[] Modes = { Terminus };

    public static readonly Scenario[] Development = { new MainGalaxy(), Simulation, ProfitsRising };

    public static readonly Scenario[] Tests =
    {
        new DjinniShakedown(), new StarvedReactor(), new Arcs(), new Duel(), new LauncherAngles(), new WeaponFeel(), new FusedRounds(), new RefusedRounds(), new AiFusedDiscipline(), new LongHaul(), new Pursuit(), new Crossing(), new Belt(), new LockOn()
    };
}
