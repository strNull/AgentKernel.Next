namespace AgentKernel.Next.Abstractions;

/// <summary>Fixed, versioned advisory projection. Requires a finite execution budget and grants no authority or additional iterations.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(GoalContinuityObservationProjectionPolicyConverter))]
public sealed record GoalContinuityObservationProjectionPolicy(string Schema)
{
    public static GoalContinuityObservationProjectionPolicy BoundedV1 { get; } = new("goal-continuity-observation-projection-v1");
}
