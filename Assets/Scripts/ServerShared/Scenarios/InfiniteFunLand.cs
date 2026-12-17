using static CultMath.math;

// Nibu's private simulation, kept in Scenarios.Development for editor and development builds (ruling
// cut-t5-demo-terminus-in-modes; no longer booted by release New Game): nothing in it is saved, and its wormhole asks
// to leave and starts a Terminus run (ruling ifl-wormhole-exit-standin). It stages the Longinus until the Nibu
// stand-in hull exists (ruling nibu-demo-hull-agent-standin); swapping the hull is the one line below.
public sealed class InfiniteFunLand : Scenario
{
    public override string Name => "Infinite Fun Land";
    public override string Id => "infinite-fun-land";
    public override string Brief => "Nibu's private simulation. Nothing in it is saved; leaving it starts a Terminus run.";
    public override uint Seed => 7;
    public override bool Ambient => false;
    public override bool Saved => false;

    public override Galaxy Generate(GalaxyStage stage) => stage.Cast(DemoTerminus.Cast);

    public override void Stage(ScenarioStage stage) => stage.Player(stage.Generated("Longinus"), float2(0, 0));
}
