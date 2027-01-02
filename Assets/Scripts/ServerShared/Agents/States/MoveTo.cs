
using GameCult.Caching;
using System;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;

public abstract class MoveToState : BaseState
{
    protected abstract float2 TargetPosition { get; }
    protected virtual float2 TargetVelocity => float2.zero;
    protected virtual bool MatchTargetVelocity => false;
    public float Distance { get; private set; }

    protected MoveToState(Agent agent) : base(agent)
    {
    }

    public override void Update(float delta)
    {
        var diff = TargetPosition - _agent.Ship.Position.xz;
        Distance = length(diff);
        var dir = Distance > 1e-4f
            ? diff / Distance
            : (lengthsq(_agent.Ship.Direction) > 1e-8f ? normalize(_agent.Ship.Direction) : float2(0f, 1f));

        var desiredVelocity = OrbitalNavigation.DesiredVelocity(
            _agent.Ship, TargetPosition, TargetVelocity, _agent.TopSpeed, MatchTargetVelocity);
        var turnHeading = lengthsq(desiredVelocity) > 1e-4f ? normalize(desiredVelocity) : dir;
        _agent.Ship.Command.Aim = float3(dir.x, 0, dir.y);
        _agent.Ship.Command.Turn = TurnCommand.Toward(turnHeading);
        _agent.Accelerate(desiredVelocity);
    }
}

public class MoveToOrbitState : MoveToState
{
    public CultRecordKey Orbit { get; set; }
    public MoveToOrbitState(Agent agent) : base(agent) { }

    protected override float2 TargetPosition =>
        _agent.Ship.Zone != null && _agent.Ship.Zone.Orbits.ContainsKey(Orbit)
            ? _agent.Ship.Zone.GetOrbitPosition(Orbit)
            : _agent.Ship.Position.xz;
    protected override float2 TargetVelocity =>
        _agent.Ship.Zone != null && _agent.Ship.Zone.Orbits.TryGetValue(Orbit, out var orbit)
            ? orbit.Velocity
            : float2.zero;
    protected override bool MatchTargetVelocity => true;
}

public class MoveToPointState : MoveToState
{
    public float2 Point { get; set; }
    public MoveToPointState(Agent agent) : base(agent) { }

    public override void Update(float delta)
    {
        if (_agent.Task is MoveToPointTask mt)
            Point = mt.Point;
        base.Update(delta);
    }

    protected override float2 TargetPosition => Point;
}
