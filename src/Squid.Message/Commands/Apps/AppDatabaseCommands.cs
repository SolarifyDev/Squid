using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>Backs up a database Squid made for an app, on its own server. Answers at once; the app's databases tell how it went. Refused (409) while another backup or a restore of it runs.</summary>
[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Back up the database Squid made for an app now.")]
[ChangeRisk(ChangeRisk.Medium)]
public class BackUpAppDatabaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the databases of the app")]
    public int DatabaseId { get; set; }
}

public class BackUpAppDatabaseResponse : SquidResponse<AppDatabaseWorkDto>
{
}

/// <summary>
/// Puts a backup in place of what the app's database holds now. What is there now is backed up first, so it can be put back the same way. The app loses its connections for a moment; when it does not run with the
/// restored data, it gets its own back. What is written while it is being restored is only in the data of before. Answers at once.
/// </summary>
[RequiresPermission(Permission.ProjectEdit)]
[HumanOnly]
[MessageSummary("Restore a backup of the database Squid made for an app.")]
[NotPlannable("only a person replaces the data of an app")]
[ChangeRisk(ChangeRisk.High)]
public class RestoreAppDatabaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the databases of the app")]
    public int DatabaseId { get; set; }

    /// <summary>The number of the backup, or of an earlier restore for what was there before it.</summary>
    [ResourceScopeExempt("looked for only among the backups of the database")]
    public int BackupId { get; set; }
}

public class RestoreAppDatabaseResponse : SquidResponse<AppDatabaseWorkDto>
{
}

/// <summary>
/// Deletes a database Squid made for an app and its backups from the server, for good. Refused (409) unless the app's name is typed as the list shows it, and it ends with <c>database_in_use</c> while a container
/// uses it. It works for an app that was deleted too: its database stays on the server until a person deletes it here. Answers at once; one that went well is no longer among the app's databases.
/// </summary>
[RequiresPermission(Permission.ProjectDelete)]
[HumanOnly]
[MessageSummary("Delete the database Squid made for an app, with its backups, for good.")]
[NotPlannable("only a person deletes the data of an app")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteAppDatabaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    [FromRouteValue("projectId")]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the databases of the app")]
    [FromRouteValue("databaseId")]
    public int DatabaseId { get; set; }

    /// <summary>The name of the app, typed by the person.</summary>
    public string AppName { get; set; }

    /// <summary>Only takes it off the list, for a server that is no longer in Squid: nobody can ask it any more. Whatever is on it stays. Refused (409) while Squid has the server.</summary>
    public bool ServerIsGone { get; set; }
}

/// <summary>Without data when the database was only taken off the list.</summary>
public class DeleteAppDatabaseResponse : SquidResponse<AppDatabaseWorkDto>
{
}

/// <summary>
/// Says that the data of an app's database is lost or not needed, so that the app may start with an empty one. Until then its publishes there fail with <c>database_files_gone</c> or <c>database_elsewhere</c>.
/// Nothing on the server is touched: a database that is there after all is found and used by the next publish, and so are the backups that are left. A person decides it, because the app is without its data afterwards.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[HumanOnly]
[MessageSummary("Accept that the database of an app is lost, so that it can start with an empty one.")]
[NotPlannable("only a person decides that data is lost")]
[ChangeRisk(ChangeRisk.High)]
public class ForgetAppDatabaseCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    [ResourceScopeExempt("looked for only among the databases of the app")]
    public int DatabaseId { get; set; }
}

public class ForgetAppDatabaseResponse : SquidResponse
{
}

/// <summary>System-triggered: does a backup, restore or deletion on the server. Not exposed via a controller; it names the work and nothing else, and does nothing for one that was taken before.</summary>
[MessageSummary("Do a backup, restore or deletion of an app's database on its server.")]
[ChangeRisk(ChangeRisk.High)]
public class WorkOnAppDatabaseCommand : ICommand
{
    public int WorkId { get; set; }
}

public class WorkOnAppDatabaseResponse : SquidResponse
{
}

/// <summary>System-triggered every few minutes: starts the backups of the day that are due, a few at a time. Not exposed via a controller.</summary>
[MessageSummary("Start the due backups of the databases Squid made for apps.")]
[ChangeRisk(ChangeRisk.Medium)]
public class StartDueAppDatabaseBackupsCommand : ICommand
{
}

public class StartDueAppDatabaseBackupsResponse : SquidResponse
{
}
