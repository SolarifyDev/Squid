namespace Squid.Message.Enums;

/// <summary>
/// A kind of resource a message can act on, as named by <see cref="Attributes.ResourceScopeAttribute"/>. Each kind resolves to the space it
/// belongs to and, for kinds a role's scope restricts, to the projects, project groups and environments it sits in.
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
    Interruption = 12,
    Lifecycle = 13,
    DeploymentAccount = 14,
    Certificate = 15,
    ExternalFeed = 16,
    TargetTag = 18,
    Team = 19,
    ScopedUserRole = 20,
    LibraryVariableSet = 21,
    RunbookRun = 22
}
