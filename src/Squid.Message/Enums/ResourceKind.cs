namespace Squid.Message.Enums;

/// <summary>
/// A kind of resource a message can act on, as named by <see cref="Attributes.ResourceScopeAttribute"/>. Each kind resolves to the projects,
/// project groups and environments it belongs to, which is what a role's scope restricts.
/// </summary>
public enum ResourceKind
{
    Project = 1,
    ProjectGroup = 2,
    Environment = 3,
    Release = 4,
    Deployment = 5,
    DeploymentProcess = 6,
    DeploymentStep = 7,
    Channel = 8,
    ServerTask = 9,
    VariableSet = 10,
    Machine = 11,
    Interruption = 12
}
