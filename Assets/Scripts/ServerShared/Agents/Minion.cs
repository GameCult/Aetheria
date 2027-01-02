using System.Linq;
using UniRx;

// The agent graph for a piloted ship. It executes the Task and Target its flight writes (Flight.cs) and decides
// neither: patrol and follow follow the Task kind, combat follows the Target.
public class Minion : Agent
{
    private readonly CombatState _combatState;

    public Minion(Ship ship, RoleDoctrine doctrine) : base(ship, doctrine)
    {
        var patrolState = new PatrolOrbitsState(this);
        var followState = new FollowState(this);
        var moveToPointState = new MoveToPointState(this);
        void Patrol() => patrolState.Task = Task as PatrolOrbitsTask;
        void MoveToPoint() { if (Task is MoveToPointTask mt) moveToPointState.Point = mt.Point; }
        _rootState.AddTransition(patrolState, () => Task is PatrolOrbitsTask, Patrol);
        _rootState.AddTransition(followState, () => Task is FollowTask);

        // A Task change switches the substate in one update, from wherever the pilot is in the old task. includeChildren
        // reaches the patrol sub-states (MoveToOrbit) that Update actually sits in; the walk never enters the other task's state.
        patrolState.AddTransition(followState, () => Task is FollowTask, null, true, _rootState, moveToPointState);
        patrolState.AddTransition(_rootState, () => !(Task is PatrolOrbitsTask), null, true, _rootState, followState, moveToPointState);
        followState.AddTransition(patrolState, () => Task is PatrolOrbitsTask, Patrol);
        followState.AddTransition(_rootState, () => !(Task is FollowTask));

        // The hauler's task (HaulRun.TaskOf): the same switch as patrol's, ignoring the other task states each walk could reach.
        var haulState = new HaulState(this);
        _rootState.AddTransition(haulState, () => Task is HaulingTask);
        haulState.AddTransition(followState, () => Task is FollowTask, null, true, _rootState, moveToPointState);
        haulState.AddTransition(_rootState, () => !(Task is HaulingTask), null, true, _rootState, followState, moveToPointState);
        followState.AddTransition(haulState, () => Task is HaulingTask);
        patrolState.AddTransition(haulState, () => Task is HaulingTask, null, true, _rootState, followState, moveToPointState);

        _rootState.AddTransition(moveToPointState, () => Task is MoveToPointTask, MoveToPoint);
        patrolState.AddTransition(moveToPointState, () => Task is MoveToPointTask, MoveToPoint, true, _rootState, followState, haulState);
        followState.AddTransition(moveToPointState, () => Task is MoveToPointTask, MoveToPoint);
        haulState.AddTransition(moveToPointState, () => Task is MoveToPointTask, MoveToPoint, true, _rootState, followState);
        moveToPointState.AddTransition(_rootState, () => !(Task is MoveToPointTask));

        _combatState = new CombatState(this);
        // Priority transition: engaging a designated hostile target must never be starved by Haul/Patrol substate transitions.
        _rootState.AddPriorityTransition(_combatState,
            () => View.TargetOf(Ship) != null, null, true, _rootState);

        _combatState.AddTransition(_rootState,
            () => View.TargetOf(Ship) == null, null, true, _rootState);
    }

    public override void Dispose()
    {
        _combatState.Dispose();
        base.Dispose();
    }
}
