using GameCult.Caching;
using System;

public class PatrolOrbitsTask : AgentTask
{
    public override TaskType Type => TaskType.Defend;
    public CultRecordKey[] Circuit;
}

public class PatrolOrbitsState : BaseState
{
    private PatrolOrbitsTask _task;
    public PatrolOrbitsTask Task
    {
        get => _task;
        set
        {
            if (!ReferenceEquals(_task, value))
            {
                _task = value;
                _currentTargetIndex = 0;
            }
        }
    }

    private bool HasTargets => _task?.Circuit != null && _task.Circuit.Length > 0;

    public CultRecordKey CurrentTarget
    {
        get
        {
            if (!HasTargets) return default;
            if ((uint)_currentTargetIndex >= (uint)_task.Circuit.Length)
                _currentTargetIndex = 0;
            return _task.Circuit[_currentTargetIndex];
        }
    }

    private int _currentTargetIndex;

    public void NextTarget()
    {
        if (!HasTargets)
        {
            _currentTargetIndex = 0;
            return;
        }
        _currentTargetIndex = (_currentTargetIndex + 1) % _task.Circuit.Length;
    }

    public PatrolOrbitsState(Agent agent) : base(agent)
    {
        var patrolMoveState = new MoveToOrbitState(agent);
        Transitions.Add(new StateTransition(patrolMoveState,
            () => HasTargets,
            () => patrolMoveState.Orbit = CurrentTarget));
        // Re-enter patrol if the baseline patrol task was replaced (e.g. via Flight.SetBaseline) with a new circuit.
        patrolMoveState.Transitions.Add(new StateTransition(this,
            () => _agent.Task is PatrolOrbitsTask next && !ReferenceEquals(next, _task),
            () => Task = _agent.Task as PatrolOrbitsTask));
        // Arrival advances the circuit only while the pilot is still on this task: a task change leaves the patrol first.
        patrolMoveState.Transitions.Add(new StateTransition(this, () => patrolMoveState.Distance < 10 && ReferenceEquals(agent.Task, _task), NextTarget));
    }

    public override void Update(float delta)
    {
        if (_agent.Task is PatrolOrbitsTask next && !ReferenceEquals(next, _task))
            Task = next;
        if (!HasTargets)
            _agent.Ship.Command.Movement = CultMath.float2.zero;
    }
}