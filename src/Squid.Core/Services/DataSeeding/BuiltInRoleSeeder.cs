using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Message.Enums;

namespace Squid.Core.Services.DataSeeding;

public class BuiltInRoleSeeder : IDataSeeder
{
    public int Order => 100;

    // One server at a time, so that two starting together neither add a role twice nor mix up its permissions.
    public async Task SeedAsync(ILifetimeScope scope)
    {
        var roleProvider = scope.Resolve<IUserRoleDataProvider>();

        await scope.Resolve<IRoleGivingTransaction>().RunAsync(() => SeedRolesAsync(roleProvider), CancellationToken.None).ConfigureAwait(false);

        Log.Information("Built-in role seeding complete");
    }

    private static async Task<int> SeedRolesAsync(IUserRoleDataProvider roleProvider)
    {
        foreach (var definition in BuiltInRoles.All) await SeedRoleAsync(roleProvider, definition).ConfigureAwait(false);

        return BuiltInRoles.All.Count;
    }

    private static async Task SeedRoleAsync(IUserRoleDataProvider roleProvider, BuiltInRoleDefinition definition)
    {
        var role = await roleProvider.GetBuiltInAsync(definition).ConfigureAwait(false) ?? await AddRoleAsync(roleProvider, definition).ConfigureAwait(false);

        if (role == null) return;

        await roleProvider.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roleProvider, BuiltInRoleDefinition definition)
    {
        var name = await FreeNameAsync(roleProvider, definition).ConfigureAwait(false);

        if (name == null)
        {
            Log.Warning("A custom role is already named {RoleName}; leaving it untouched and not seeding the built-in role of that name", definition.Name);
            return null;
        }

        var role = new UserRole { Name = name, Description = definition.Description, IsBuiltIn = true };
        await roleProvider.AddAsync(role).ConfigureAwait(false);

        Log.Information("Seeded built-in role {RoleName} with {Count} permissions", name, definition.Permissions.Count);

        return role;
    }

    private static async Task<string> FreeNameAsync(IUserRoleDataProvider roleProvider, BuiltInRoleDefinition definition)
    {
        foreach (var name in definition.Names)
        {
            if (await roleProvider.GetByNameAsync(name).ConfigureAwait(false) == null) return name;
        }

        return null;
    }
}

public class BuiltInRoleDefinition
{
    public string Name { get; init; }
    public string Description { get; init; }
    public List<Permission> Permissions { get; init; }

    /// <summary>
    /// When <c>true</c>, this role is reserved for system / internal accounts (e.g. the
    /// Tentacle bootstrap key's owner) and must NOT be suggested as a remediation to
    /// human operators hitting a permission denial. Operator-facing 403 hints filter
    /// these out via <c>PermissionRoleResolver.GetBuiltInRolesGranting</c>.
    /// </summary>
    public bool IsReservedForSystem { get; init; }

    /// <summary>Taken, in this order, when a custom role already has <see cref="Name"/>.</summary>
    public IReadOnlyList<string> OtherNames { get; init; } = [];

    public IReadOnlyList<string> Names => [Name, .. OtherNames];
}

public static class BuiltInRoles
{
    public static readonly BuiltInRoleDefinition SystemAdministrator = new()
    {
        Name = "System Administrator",
        Description = "Can manage all system-level settings and has full access to all spaces",
        Permissions = new List<Permission>
        {
            Permission.AdministerSystem,
            Permission.SpaceView, Permission.SpaceCreate, Permission.SpaceEdit, Permission.SpaceDelete,
            Permission.UserView, Permission.UserEdit,
            Permission.UserRoleView, Permission.UserRoleEdit,
            Permission.TeamView, Permission.TeamCreate, Permission.TeamEdit, Permission.TeamDelete,
            Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel,
        }
    };

    public static readonly BuiltInRoleDefinition SpaceOwner = new()
    {
        Name = "Space Owner",
        Description = "Has full access to all resources within a space",
        Permissions = Enum.GetValues<Permission>().Where(p => p.CanApplyAtSpaceLevel()).ToList()
    };

    public static readonly BuiltInRoleDefinition ProjectDeployer = new()
    {
        Name = "Project Deployer",
        Description = "Can deploy releases and manage deployments within a space",
        Permissions = new List<Permission>
        {
            Permission.ProjectView, Permission.ProcessView, Permission.ReleaseView,
            Permission.RunbookView,
            Permission.RunbookRun,
            Permission.DeploymentView, Permission.DeploymentCreate,
            Permission.EnvironmentView, Permission.MachineView,
            Permission.VariableView, Permission.AccountView, Permission.FeedView,
            Permission.LifecycleView, Permission.ChannelView,
            Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel,
            Permission.InterruptionView, Permission.InterruptionSubmit,
        }
    };

    public static readonly BuiltInRoleDefinition ProjectContributor = new()
    {
        Name = "Project Contributor",
        Description = "Can edit projects, processes, variables, and channels within a space",
        Permissions = new List<Permission>
        {
            Permission.ProjectView, Permission.ProjectEdit,
            Permission.ProcessView, Permission.ProcessEdit,
            Permission.RunbookView, Permission.RunbookEdit, Permission.RunbookPublish,
            Permission.VariableView, Permission.VariableEdit,
            Permission.ReleaseView, Permission.ReleaseCreate,
            Permission.ChannelView, Permission.ChannelCreate, Permission.ChannelEdit, Permission.ChannelDelete,
            Permission.EnvironmentView, Permission.MachineView,
            Permission.LifecycleView, Permission.FeedView,
            Permission.DeploymentView, Permission.TaskView,
        }
    };

    public static readonly BuiltInRoleDefinition ProjectViewer = new()
    {
        Name = "Project Viewer",
        Description = "Has read-only access to projects and related resources",
        Permissions = new List<Permission>
        {
            Permission.ProjectView, Permission.ProcessView, Permission.ReleaseView,
            Permission.RunbookView,
            Permission.DeploymentView, Permission.EnvironmentView,
            Permission.VariableView, Permission.TaskView,
            Permission.LifecycleView, Permission.ChannelView,
            Permission.MachineView, Permission.FeedView,
        }
    };

    public static readonly BuiltInRoleDefinition EnvironmentManager = new()
    {
        Name = "Environment Manager",
        Description = "Can manage environments, machines, and accounts",
        Permissions = new List<Permission>
        {
            Permission.EnvironmentView, Permission.EnvironmentCreate, Permission.EnvironmentEdit, Permission.EnvironmentDelete,
            Permission.MachineView, Permission.MachineCreate, Permission.MachineEdit, Permission.MachineDelete,
            Permission.AccountView, Permission.AccountCreate, Permission.AccountEdit, Permission.AccountDelete,
            Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel,
        }
    };

    /// <summary>
    /// Reserved for system-generated bootstrap operations (Tentacle install-script API keys,
    /// automation pipelines). Deliberately narrower than <see cref="EnvironmentManager"/>:
    /// has <c>MachineView</c> + <c>MachineCreate</c> + <c>MachineEdit</c> only -- enough for a
    /// Tentacle to onboard itself, but explicitly NOT <c>MachineDelete</c> (bootstrap must not
    /// be able to remove machines) and no account / environment / task permissions.
    ///
    /// <para><b>Operator-facing warning</b>: do NOT assign this role to a human user.
    /// Reserved for the internal account (<c>CurrentUsers.InternalUser.Id</c>) that owns the
    /// shared Tentacle bootstrap API key. Assigning to humans silently grants MachineCreate
    /// without going through the documented Environment Manager / Space Owner paths.</para>
    /// </summary>
    public static readonly BuiltInRoleDefinition SystemServiceAccount = new()
    {
        Name = "System Service Account",
        Description = "Reserved for system-generated bootstrap (Tentacle install scripts). " +
                      "Do NOT assign to human users -- use Environment Manager or Space Owner instead.",
        Permissions = new List<Permission>
        {
            Permission.MachineView, Permission.MachineCreate, Permission.MachineEdit,
        },
        IsReservedForSystem = true
    };

    /// <summary>
    /// For a service account that publishes builds from CI or an agent: pushes packages, creates projects and releases, edits processes and
    /// deploys them. Deliberately no Delete, no variable / channel / lifecycle edits, no machine or account changes, no task cancellation.
    /// </summary>
    public static readonly BuiltInRoleDefinition AgentPublisher = new()
    {
        Name = "Agent Publisher",
        Description = "For service accounts that publish builds: push packages, create projects and releases, edit processes and deploy them within a space",
        Permissions = new List<Permission>
        {
            Permission.FeedView, Permission.FeedEdit,
            Permission.ProjectView, Permission.ProjectCreate,
            Permission.ProcessView, Permission.ProcessEdit,
            Permission.VariableView,
            Permission.ReleaseView, Permission.ReleaseCreate, Permission.ReleaseEdit,
            Permission.DeploymentView, Permission.DeploymentCreate,
            Permission.EnvironmentView, Permission.MachineView,
            Permission.LifecycleView, Permission.TaskView,
        }
    };

    /// <summary>
    /// For whoever is responsible for a project: everything about the project itself, and who gets into it. Sees the environments, targets, feeds and lifecycles it uses without changing them,
    /// sees no accounts, and does not approve in the place of others.
    /// </summary>
    public static readonly BuiltInRoleDefinition ProjectOwner = new()
    {
        Name = "Project Owner",
        OtherNames = ["Project Owner (built-in)", "Project Owner (built-in, 2)"],
        Description = "Can do everything with a project, including deleting it and deciding who gets into it; sees the environments, targets, feeds and lifecycles it uses without changing them",
        Permissions = new List<Permission>
        {
            Permission.ProjectView, Permission.ProjectEdit, Permission.ProjectDelete, Permission.ProjectAccessEdit,
            Permission.ProcessView, Permission.ProcessEdit,
            Permission.RunbookView, Permission.RunbookEdit, Permission.RunbookPublish, Permission.RunbookRun,
            Permission.VariableView, Permission.VariableEdit,
            Permission.ChannelView, Permission.ChannelCreate, Permission.ChannelEdit, Permission.ChannelDelete,
            Permission.ReleaseView, Permission.ReleaseCreate, Permission.ReleaseEdit, Permission.ReleaseDelete,
            Permission.DeploymentView, Permission.DeploymentCreate, Permission.DeploymentDelete,
            Permission.TaskView, Permission.TaskCreate, Permission.TaskCancel,
            Permission.InterruptionView, Permission.InterruptionSubmit,
            Permission.EnvironmentView, Permission.MachineView, Permission.FeedView, Permission.LifecycleView,
        }
    };

    /// <summary>Project Deployer without the accounts, so that whoever owns a project holds all of it and can give it to others.</summary>
    public static readonly BuiltInRoleDefinition ProjectPublisher = new()
    {
        Name = "Project Publisher",
        OtherNames = ["Project Publisher (built-in)", "Project Publisher (built-in, 2)"],
        Description = "Can deploy releases that exist and follow their deployments; creates no releases, changes nothing in the project and sees no accounts",
        Permissions = ProjectDeployer.Permissions.Where(p => p != Permission.AccountView).ToList()
    };

    public static bool IsSpaceOwner(UserRole role) => role.IsBuiltIn && role.Name == SpaceOwner.Name;

    public static readonly List<BuiltInRoleDefinition> All = new()
    {
        SystemAdministrator,
        SpaceOwner,
        ProjectDeployer,
        ProjectContributor,
        ProjectViewer,
        EnvironmentManager,
        SystemServiceAccount,
        AgentPublisher,
        ProjectOwner,
        ProjectPublisher,
    };
}
