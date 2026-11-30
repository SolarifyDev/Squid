using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Project;

public class CreateOrUpdateProjectModel
{
    public string Name { get; set; }
    public string Slug { get; set; }
    public bool IsDisabled { get; set; }
    [ResourceScope(ResourceKind.ProjectGroup)]
    public int ProjectGroupId { get; set; }
    public int LifecycleId { get; set; }
    public bool AutoCreateRelease { get; set; }
    public string Json { get; set; }
    [ResourceScopeExempt("library variable sets belong to the space, not to a project or environment")]
    public List<int> IncludedLibraryVariableSetIds { get; set; } = new();
    public bool DiscreteChannelRelease { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ClonedFromProjectId { get; set; }
    public int SpaceId { get; set; }
    public bool AllowIgnoreChannelRules { get; set; }
}
