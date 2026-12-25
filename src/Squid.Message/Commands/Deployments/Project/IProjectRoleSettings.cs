namespace Squid.Message.Commands.Deployments.Project;

/// <summary>What a role on a project gives: which role, and where. Every environment is asked for by name, so that a list left out or emptied never means all of them.</summary>
public interface IProjectRoleSettings
{
    int UserRoleId { get; }

    bool AllEnvironments { get; }

    /// <summary>The only environments the role counts in; left out with <see cref="AllEnvironments"/>.</summary>
    List<int> EnvironmentIds { get; }
}
