using System.IO;
using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Publishing;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.UnitTests.Services.Publishing.OwnSteps;

/// <summary>The process and the marker a released Squid left when it published an app, as recorded from its database (<c>tests/Fixtures/PublishedSteps</c>).</summary>
internal sealed record PublishedStepsSample(string ProjectJson, List<PublishedStepsSample.Step> Steps)
{
    public const int FeedId = 1;

    public static readonly string[] Names = ["static-site", "dockerfile", "dockerfile-three-roles", "kubernetes-containers"];

    public static PublishedStepsSample Read(string name) => JsonSerializer.Deserialize<PublishedStepsSample>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PublishedSteps", $"1.9.17-{name}.json")));

    public PublishedProjectMarker Marker => PublishedProjectMarker.TryParse(ProjectJson);

    public DeploymentProcessSnapshotDataDto Process() => new() { StepSnapshots = Steps.Select(ToSnapshot).ToList() };

    private static DeploymentStepSnapshotDataDto ToSnapshot(Step s) => new()
    {
        Name = s.Name, StepType = s.StepType, StepOrder = s.StepOrder, Condition = s.Condition, StartTrigger = s.StartTrigger, PackageRequirement = s.PackageRequirement, IsDisabled = s.IsDisabled, IsRequired = s.IsRequired,
        Properties = new(s.Properties),
        ActionSnapshots = s.Actions.Select(a => new DeploymentActionSnapshotDataDto { Name = a.Name, ActionType = a.ActionType, ActionOrder = a.ActionOrder, IsDisabled = a.IsDisabled, IsRequired = a.IsRequired, WorkerPoolId = a.WorkerPoolId, CanBeUsedForProjectVersioning = a.CanBeUsedForProjectVersioning, Properties = new(a.Properties) }).ToList()
    };

    internal sealed record Step(string Name, int StepOrder, string StepType, string Condition, string StartTrigger, string PackageRequirement, bool IsDisabled, bool IsRequired, Dictionary<string, string> Properties, List<Action> Actions);

    internal sealed record Action(string Name, string ActionType, int ActionOrder, bool IsDisabled, bool IsRequired, int? WorkerPoolId, bool CanBeUsedForProjectVersioning, Dictionary<string, string> Properties);
}
