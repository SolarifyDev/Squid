namespace Squid.Message.Commands.Authorization;

/// <summary>What a role assignment is limited to. A list that is empty limits nothing.</summary>
public interface IRoleScope
{
    List<int> ProjectIds { get; }
    List<int> EnvironmentIds { get; }
    List<int> ProjectGroupIds { get; }
}
