using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Project;

public class ProjectAccessDto
{
    public int ProjectId { get; set; }

    public ProjectAccess Access { get; set; }
}
