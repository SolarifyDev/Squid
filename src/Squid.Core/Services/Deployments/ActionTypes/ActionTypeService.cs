using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Requests.Deployments.ActionTypes;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.ActionTypes;

public sealed class ActionTypeService(IActionTypeDescriptorRegistry registry) : IActionTypeService
{
    public PagedResult<ActionTypeSummaryDto> List(ListActionTypesRequest request)
    {
        var matching = registry.All.Where(s => IsSupported(s) && IsOf(s, request.Category) && RunsOnKind(s, request.TargetKind)).Select(Summarize).ToList();

        return new PagedResult<ActionTypeSummaryDto> { Items = matching.Skip(request.Skip).Take(request.Take).ToList(), TotalCount = matching.Count };
    }

    public ActionTypeSpec Get(string actionType) => registry.Find(actionType) is { } spec && IsSupported(spec) ? spec with { CommonProperties = StepCommonPropertySpecs.All } : null;

    private static bool IsSupported(ActionTypeSpec spec) => spec.Status == ActionTypeStatus.Supported;

    private static bool IsOf(ActionTypeSpec spec, ActionTypeCategory? category) => category == null || spec.Category == category;

    private static bool RunsOnKind(ActionTypeSpec spec, ActionTargetKind? targetKind) => targetKind == null || spec.TargetKinds.Contains(targetKind.Value);

    private static ActionTypeSummaryDto Summarize(ActionTypeSpec spec) => new()
    {
        Type = spec.Type,
        DisplayName = spec.DisplayName,
        Summary = spec.Summary,
        Category = spec.Category,
        Scope = spec.Scope,
        TargetKinds = spec.TargetKinds,
        RunsOn = spec.RunsOn,
        Package = spec.Package
    };
}
