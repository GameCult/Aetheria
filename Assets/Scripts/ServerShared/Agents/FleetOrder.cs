using CultMath;

public enum FleetOrderKind
{
    None,
    MoveTo,
    FocusFire,
    Retreat
}

public readonly struct FleetOrder
{
    public readonly FleetOrderKind Kind;
    public readonly float2 Point;
    public readonly float ArrivalRadius;
    public readonly PilotView.ContactId Target;

    private FleetOrder(FleetOrderKind kind, float2 point, float arrivalRadius, PilotView.ContactId target)
    {
        Kind = kind;
        Point = point;
        ArrivalRadius = arrivalRadius;
        Target = target;
    }

    public static FleetOrder MoveTo(float2 point, float arrivalRadius = 10f) =>
        new FleetOrder(FleetOrderKind.MoveTo, point, arrivalRadius, default);

    public static FleetOrder FocusFire(PilotView.ContactId target) =>
        new FleetOrder(FleetOrderKind.FocusFire, float2.zero, 0f, target);

    public static FleetOrder Retreat(float2 point, float arrivalRadius = 10f) =>
        new FleetOrder(FleetOrderKind.Retreat, point, arrivalRadius, default);
}
