using System.Globalization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>Backups of the databases Squid made for apps, every day and when somebody asks, restores and deletions. A row says what is to be done; a background job does it on the server; the row says how it went.</summary>
public interface IAppDatabaseService : IScopedDependency
{
    Task<List<AppDatabaseDto>> GetAsync(int spaceId, int projectId, CancellationToken ct);

    Task<PagedResult<AppDatabaseDto>> GetOfDeletedAppsAsync(int spaceId, PagedRequest page, CancellationToken ct);

    Task<AppDatabaseWorkDto> BackUpAsync(BackUpAppDatabaseCommand command, CancellationToken ct);

    Task<AppDatabaseWorkDto> RestoreAsync(RestoreAppDatabaseCommand command, CancellationToken ct);

    /// <summary>Null when it was only taken off the list.</summary>
    Task<AppDatabaseWorkDto> DeleteAsync(DeleteAppDatabaseCommand command, CancellationToken ct);

    Task ForgetAsync(ForgetAppDatabaseCommand command, CancellationToken ct);

    Task WorkAsync(int workId, CancellationToken ct);

    Task StartDueBackupsAsync(CancellationToken ct);
}

public sealed partial class AppDatabaseService(IAppPlacementDataProvider apps, IServerVolumeStore volumes, IAppDatabaseWorkStore store, IDatabaseOnServer servers, IResourceScopeFilter scopes, ISquidBackgroundJobClient jobs, IEventService events, IUnitOfWork unitOfWork, ICurrentUser currentUser, AppDatabaseSetting setting, TimeProvider time = null) : IAppDatabaseService
{
    private const int ShownWork = 20;

    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    public async Task<List<AppDatabaseDto>> GetAsync(int spaceId, int projectId, CancellationToken ct)
    {
        var app = await FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);
        var made = (await volumes.FindDatabasesAsync(projectId, ct).ConfigureAwait(false)).Where(v => v.IsMade);

        return await DescribeAllAsync(made, app, ct).ConfigureAwait(false);
    }

    public async Task<AppDatabaseWorkDto> BackUpAsync(BackUpAppDatabaseCommand command, CancellationToken ct)
    {
        var (volume, app) = await FindUsableAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, command.DatabaseId, ct).ConfigureAwait(false);
        var work = NewWork(volume, AppDatabaseWorkKinds.Backup, currentUser.Id);

        await AddAsync(work, ct).ConfigureAwait(false);

        return await QueueAndDescribeAsync(volume, app, work, ct).ConfigureAwait(false);
    }

    public async Task<AppDatabaseWorkDto> RestoreAsync(RestoreAppDatabaseCommand command, CancellationToken ct)
    {
        var (volume, app) = await FindUsableAsync(command.SpaceId.GetValueOrDefault(), command.ProjectId, command.DatabaseId, ct).ConfigureAwait(false);
        var work = NewWork(volume, AppDatabaseWorkKinds.Restore, currentUser.Id);

        work.FromFile = await FindBackupAsync(volume, command.BackupId, ct).ConfigureAwait(false);

        await AddAsync(work, ct).ConfigureAwait(false);

        // The history says it before the server is asked.
        await TellHistoryAsync(volume, app.Name, $"being restored from the backup {work.FromFile}", ct).ConfigureAwait(false);

        return await QueueAndDescribeAsync(volume, app, work, ct).ConfigureAwait(false);
    }

    public async Task StartDueBackupsAsync(CancellationToken ct)
    {
        await store.ForgetOldAsync(Now, ct).ConfigureAwait(false);

        foreach (var volume in await store.FindDueAsync(Now, ct).ConfigureAwait(false))
        {
            var work = NewWork(volume, AppDatabaseWorkKinds.Backup, askedBy: null);

            if (await store.AddAsync(work, ct).ConfigureAwait(false) != null) await QueueAsync(work, ct).ConfigureAwait(false);
        }
    }

    public async Task WorkAsync(int workId, CancellationToken ct)
    {
        var work = await store.FindAsync(workId, ct).ConfigureAwait(false);

        if (work is not { StartedDate: null, EndedDate: null } || !await store.TakeAsync(workId, Now, ct).ConfigureAwait(false)) return;

        var answer = IsTooLate(work) ? new DatabaseWorkResult(AppDatabaseProblems.Interrupted) : await DoAsync(work, ct).ConfigureAwait(false);

        await store.EndAsync(work, answer, Now, ct).ConfigureAwait(false);

        if (work.Kind == AppDatabaseWorkKinds.Delete) await EndDeletionAsync(work, answer).ConfigureAwait(false);
    }

    private async Task<DatabaseWorkResult> DoAsync(AppDatabaseWork work, CancellationToken ct)
    {
        var volume = await volumes.FindAsync(work.VolumeId, ct).ConfigureAwait(false);
        var machine = volume == null ? null : await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false);

        if (machine == null) return new DatabaseWorkResult(AppDatabaseProblems.DatabaseNotThere);

        return work.Kind switch
        {
            AppDatabaseWorkKinds.Restore => await servers.RestoreAsync(machine, volume, work.FromFile, work.File, ct).ConfigureAwait(false),
            AppDatabaseWorkKinds.Delete => await servers.DeleteAsync(machine, volume, ct).ConfigureAwait(false),
            _ => await servers.BackUpAsync(machine, volume, work.File, ct).ConfigureAwait(false)
        };
    }

    private async Task AddAsync(AppDatabaseWork work, CancellationToken ct)
    {
        if (await store.AddAsync(work, ct).ConfigureAwait(false) == null)
            throw new AppDatabaseRefusedException("The database is being backed up, restored or deleted right now. Wait until that is done.");
    }

    private async Task<AppDatabaseWorkDto> QueueAndDescribeAsync(ServerVolume volume, Project app, AppDatabaseWork work, CancellationToken ct)
    {
        await QueueAsync(work, ct).ConfigureAwait(false);

        return (await DescribeAsync(volume, app, ct).ConfigureAwait(false)).Work.First(w => w.Id == work.Id);
    }

    private async Task QueueAsync(AppDatabaseWork work, CancellationToken ct)
    {
        try
        {
            jobs.Enqueue<IMediator>(mediator => mediator.SendAsync<WorkOnAppDatabaseCommand, WorkOnAppDatabaseResponse>(new WorkOnAppDatabaseCommand { WorkId = work.Id }, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "The {Kind} {WorkId} of a database could not be queued", work.Kind, work.Id);

            await store.EndAsync(work, new DatabaseWorkResult(AppDatabaseProblems.Interrupted), Now, ct).ConfigureAwait(false);
        }
    }

    private AppDatabaseWork NewWork(ServerVolume volume, string kind, int? askedBy) => new() { VolumeId = volume.Id, Kind = kind, File = kind == AppDatabaseWorkKinds.Delete ? null : NewFile(), AskedBy = askedBy, CreatedDate = Now };

    // To the millisecond: what a restore saves must never have the name of the backup made just before.
    private string NewFile() => $"{Now.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}.dump";

    // The script could still run when somebody may ask again.
    private bool IsTooLate(AppDatabaseWork work) => Now - work.CreatedDate > setting.LostAfter - setting.Patience;

    private async Task<Project> FindAppAsync(int spaceId, int projectId, CancellationToken ct) => await apps.FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);

    private async Task<(ServerVolume Volume, Project App)> FindUsableAsync(int spaceId, int projectId, int databaseId, CancellationToken ct)
    {
        var app = await FindAppAsync(spaceId, projectId, ct).ConfigureAwait(false);
        var volume = await FindMadeAsync(spaceId, projectId, databaseId, ct).ConfigureAwait(false);

        await EnsureServerIsUsableAsync(volume, ct).ConfigureAwait(false);

        return (volume, app);
    }

    private async Task EnsureServerIsUsableAsync(ServerVolume volume, CancellationToken ct)
    {
        var machine = await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false) ?? throw new AppDatabaseRefusedException($"The server {volume.MachineName} is no longer in Squid, so Squid cannot reach the database.");

        if (AppServerRules.ProblemOf(machine) is { } problem)
            throw new AppDatabaseRefusedException($"Squid cannot work on the database on {machine.Name} now. {problem}");
    }

    private async Task<string> FindBackupAsync(ServerVolume volume, int backupId, CancellationToken ct)
    {
        var backup = await store.FindAsync(backupId, ct).ConfigureAwait(false);

        if (backup == null || backup.VolumeId != volume.Id) throw new DeploymentEntityNotFoundException("Backup", backupId);
        if (!CanBeRestored(backup)) throw new AppDatabaseRefusedException("This backup is not on the server any more. Choose another one.");

        return backup.File;
    }

    private static bool CanBeRestored(AppDatabaseWork work) => work is { IsOnServer: true, File: not null };

    private async Task<List<AppDatabaseDto>> DescribeAllAsync(IEnumerable<ServerVolume> databases, Project app, CancellationToken ct)
    {
        var shown = new List<AppDatabaseDto>();

        foreach (var volume in databases) shown.Add(await DescribeAsync(volume, app, ct).ConfigureAwait(false));

        return shown;
    }

    // Without an app when it is deleted.
    private async Task<AppDatabaseDto> DescribeAsync(ServerVolume volume, Project app, CancellationToken ct)
    {
        var work = await store.FindOfAsync(volume.Id, ShownWork, ct).ConfigureAwait(false);
        var machine = await apps.FindMachineAsync(volume.SpaceId, volume.MachineId, ct).ConfigureAwait(false);
        var people = await store.FindNamesAsync([.. work.Where(w => w.AskedBy != null).Select(w => w.AskedBy.Value).Distinct()], ct).ConfigureAwait(false);

        return new AppDatabaseDto
        {
            Id = volume.Id,
            ProjectId = volume.ProjectId,
            AppName = app?.Name ?? volume.AppName,
            Kind = AppDatabaseKinds.PostgreSql,
            Version = volume.Version,
            EnvironmentId = volume.EnvironmentId,
            EnvironmentName = volume.EnvironmentName,
            MachineId = volume.MachineId,
            MachineName = volume.MachineName,
            ServerIsGone = machine == null,
            Volume = volume.Volume,
            BackupHour = setting.BackupHour,
            LastGoodBackup = work.FirstOrDefault(w => w.Kind == AppDatabaseWorkKinds.Backup && CanBeRestored(w))?.CreatedDate,
            Work = work.ConvertAll(w => Describe(w, work, people))
        };
    }

    private AppDatabaseWorkDto Describe(AppDatabaseWork work, List<AppDatabaseWork> all, IReadOnlyDictionary<int, string> people)
    {
        var isLost = work.EndedDate == null && work.CreatedDate < Now - setting.LostAfter;
        var code = isLost ? AppDatabaseProblems.Interrupted : work.Code;

        return new AppDatabaseWorkDto
        {
            Id = work.Id,
            Kind = work.Kind,
            State = code != null ? AppDatabaseWorkStates.Failed : work.EndedDate == null ? AppDatabaseWorkStates.Working : AppDatabaseWorkStates.Done,
            Code = code,
            Message = AppDatabaseWords.Of(work.Kind, code, work.Detail),
            CanBeRestored = CanBeRestored(work),
            SizeBytes = work.SizeBytes,
            IsMuchSmaller = work.IsMuchSmaller,
            FromId = work.FromFile == null ? null : all.Find(w => w.File == work.FromFile)?.Id,
            AskedBy = work.AskedBy is { } id ? people.GetValueOrDefault(id) : null,
            CreatedDate = work.CreatedDate,
            EndedDate = work.EndedDate
        };
    }

    // Saved at once, so that it is there whatever comes next.
    private async Task TellHistoryAsync(ServerVolume volume, string appName, string became, CancellationToken ct)
    {
        await events.RecordAsync(ChangeOf(volume, appName, became), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // A change of the app, which every server version and page can show.
    private static RecordEventRequest ChangeOf(ServerVolume volume, string appName, string became) => new()
    {
        Category = EventCategory.DocumentModified,
        SpaceId = volume.SpaceId,
        ProjectId = volume.ProjectId,
        DocumentId = volume.ProjectId,
        References = new DocumentEventReferences
        {
            DocumentType = "Project",
            Name = appName,
            DocumentId = volume.ProjectId,
            Changes = [new DocumentFieldChange { Field = "Database", OldValue = $"{volume.Volume} on {volume.MachineName}", NewValue = became }]
        }
    };
}
