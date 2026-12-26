using FluentValidation;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests;
using Squid.Message.Requests.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public interface IProjectTriggerTypeCatalogService : IScopedDependency
{
    PagedResult<ProjectTriggerTypeSummaryDto> List(ListProjectTriggerTypesRequest request);

    ProjectTriggerTypeSpec Get(string triggerType, string actionType);
}

public sealed class ProjectTriggerTypeCatalogService : IProjectTriggerTypeCatalogService
{
    private readonly IReadOnlyDictionary<ProjectTriggerCapability, ProjectTriggerTypeSpec> _specs;
    private readonly IReadOnlyList<ProjectTriggerTypeSpec> _ordered;

    public ProjectTriggerTypeCatalogService(
        IProjectTriggerRegistry registry,
        IEnumerable<IProjectTriggerTypeDescriptor> descriptors)
    {
        var byCapability = new Dictionary<ProjectTriggerCapability, ProjectTriggerTypeSpec>(CapabilityComparer.Instance);

        foreach (var spec in descriptors.SelectMany(d => d.DescribeAll()))
        {
            var capability = new ProjectTriggerCapability(spec.TriggerType, spec.ActionType);

            if (!registry.Capabilities.Contains(capability)) continue;

            if (!byCapability.TryAdd(capability, spec))
                throw new InvalidOperationException($"Duplicate project trigger type descriptor registration: {capability}.");
        }

        _specs = byCapability;
        _ordered = registry.Capabilities
            .Where(byCapability.ContainsKey)
            .Select(c => byCapability[c])
            .ToList();
    }

    public PagedResult<ProjectTriggerTypeSummaryDto> List(ListProjectTriggerTypesRequest request)
    {
        if (request.Skip < 0 || request.Take is < 1 or > PagedRequest.MaxTake)
            throw new ValidationException($"Skip must be non-negative and Take must be between 1 and {PagedRequest.MaxTake}.");

        var matching = _ordered
            .Where(s => string.IsNullOrWhiteSpace(request.TriggerType)
                || string.Equals(s.TriggerType, request.TriggerType.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(Summarize)
            .ToList();

        return new PagedResult<ProjectTriggerTypeSummaryDto>
        {
            TotalCount = matching.Count,
            Items = matching.Skip(request.Skip).Take(request.Take).ToList()
        };
    }

    public ProjectTriggerTypeSpec Get(string triggerType, string actionType)
    {
        if (string.IsNullOrWhiteSpace(triggerType) || string.IsNullOrWhiteSpace(actionType))
            return null;

        return _specs.GetValueOrDefault(new ProjectTriggerCapability(triggerType.Trim(), actionType.Trim()));
    }

    private static ProjectTriggerTypeSummaryDto Summarize(ProjectTriggerTypeSpec spec) => new()
    {
        TriggerType = spec.TriggerType,
        ActionType = spec.ActionType,
        DisplayName = spec.DisplayName,
        Summary = spec.Summary
    };

    private sealed class CapabilityComparer : IEqualityComparer<ProjectTriggerCapability>
    {
        public static readonly CapabilityComparer Instance = new();

        public bool Equals(ProjectTriggerCapability x, ProjectTriggerCapability y) =>
            x != null && y != null
            && string.Equals(x.TriggerType, y.TriggerType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.ActionType, y.ActionType, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ProjectTriggerCapability obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.TriggerType ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ActionType ?? string.Empty));
    }
}
