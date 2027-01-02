using GameCult.Caching;

// A hauler's pilot: it flies to HaulRun.Waypoint, derived from the hold and the order on every update. With no hop it flies to the leg's
// orbit and, within docking distance of a station where the call would move a unit, commands the call (HaulRun.Call docks, moves the
// goods and undocks it, which gives it a fresh pilot on the same task). With a hop the leg lies in another zone: it flies to this zone's
// wormhole toward it and, within the wormhole's reach, commands the jump (HaulRun.Jump). No field but its children: a hand-emptied hold
// changes the waypoint at once.
public class HaulState : BaseState
{
    public HaulState(Agent agent) : base(agent)
    {
        var move = new MoveToOrbitState(agent);
        var leave = new MoveToPointState(agent);
        HaulOrderData Order() => _agent.Task is HaulingTask task ? HaulRun.OrderOf(_agent.ItemManager, task.Order) : null;
        (CultRecordKey Orbit, GalaxyZone Hop)? Way() => Order() is HaulOrderData order ? HaulRun.Waypoint(_agent.Ship, order) : null;
        bool Callable()
        {
            var order = Order();
            return order != null && move.Distance < _agent.Settings.DockingDistance && HaulRun.CanCall(_agent.Ship, move.Orbit, order);
        }
        bool Leaving() =>
            !_agent.Ship.WormholeAnimationInProgress
            && leave.Distance < _agent.Settings.WormholeExitRadius
            && Way() is { Hop: { Contents: not null } };

        Transitions.Add(new StateTransition(move, () => Way() is { Hop: null }, () => move.Orbit = Way().Value.Orbit));
        Transitions.Add(new StateTransition(leave, () => Way() is { Hop: not null }, () => leave.Point = _agent.Ship.Zone.WormholeTo(Way().Value.Hop)));
        // A changed waypoint re-enters this state, which points the child at it; a callable station commands the call, a reached wormhole the jump.
        move.Transitions.Add(new StateTransition(this, () => !(Way() is { Hop: null } way && way.Orbit.Equals(move.Orbit)), null));
        move.Transitions.Add(new StateTransition(this, Callable, () => _agent.Ship.Command.Call(move.Orbit)));
        leave.Transitions.Add(new StateTransition(this, () => !(Way() is { Hop: not null } way && _agent.Ship.Zone.WormholeTo(way.Hop).Equals(leave.Point)), null));
        leave.Transitions.Add(new StateTransition(this, Leaving, () =>
        {
            if (Way() is { Hop: { Contents: not null } hop })
                _agent.Ship.Command.Jump(hop);
        }));
    }
}
