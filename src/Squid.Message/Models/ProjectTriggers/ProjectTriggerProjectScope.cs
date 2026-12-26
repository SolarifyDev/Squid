using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.ProjectTriggers;

public interface IProjectTriggerProjectScope : ISpaceScoped
{
    int ProjectId { get; }
}

/// <summary>ProjectId determines ownership. SpaceId, when supplied or injected from the header, must match the project.</summary>
public abstract class ProjectTriggerProjectScope : IProjectTriggerProjectScope
{
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }
}
