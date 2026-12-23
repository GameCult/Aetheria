using CultMath;
using MessagePack;

public class MoveToPointTask : AgentTask
{
    [IgnoreMember] public float2 Point;
    [IgnoreMember] public float ArrivalRadius;
    [IgnoreMember] public override TaskType Type => TaskType.Explore;
}
