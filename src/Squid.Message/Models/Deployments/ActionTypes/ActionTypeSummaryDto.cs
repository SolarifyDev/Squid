using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>One line of the step-type list: an <see cref="ActionTypeSpec"/> without its properties and example.</summary>
public record ActionTypeSummaryDto
{
    public string Type { get; init; }

    public string DisplayName { get; init; }

    public string Summary { get; init; }

    public ActionTypeCategory Category { get; init; }

    public ActionTypeScope Scope { get; init; }

    public IReadOnlyList<ActionTargetKind> TargetKinds { get; init; } = [];

    public ActionRunsOn RunsOn { get; init; }

    public ActionPackageModel Package { get; init; }
}
