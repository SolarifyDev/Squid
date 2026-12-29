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

/// <summary>System-triggered: does a backup or restore on the server. Not exposed via a controller; it names the work and nothing else, and does nothing for one that was taken before.</summary>
[MessageSummary("Do a backup or restore of an app's database on its server.")]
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
