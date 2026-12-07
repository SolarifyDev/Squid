using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.Environment;

/// <summary>An environment and the kinds of its enabled targets: what a step could run on there.</summary>
public class EnvironmentTargetKindsDto
{
    public int EnvironmentId { get; set; }

    public string EnvironmentName { get; set; }

    /// <summary>Each kind once, in the enum's order; empty when the environment has no enabled target.</summary>
    public List<ActionTargetKind> TargetKinds { get; set; } = new();
}
