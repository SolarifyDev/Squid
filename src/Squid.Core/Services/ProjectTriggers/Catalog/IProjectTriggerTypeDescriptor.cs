using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public interface IProjectTriggerTypeDescriptor : IScopedDependency
{
    string TriggerType { get; }

    IReadOnlyList<ProjectTriggerTypeSpec> DescribeAll();
}
