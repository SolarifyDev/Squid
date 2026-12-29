using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The backups and restores of databases on the real schema: one at a time for each, done once, and due once a day.</summary>
public class AppDatabaseWorkIntegrationTests : IntegrationTestBase<AppDatabaseWorkIntegrationTests>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
    private static readonly AppDatabaseSetting Setting = new();

    public AppDatabaseWorkIntegrationTests() : base("AppDatabaseWork", "squid_it_app_database_work")
    {
    }

    private Task InsertAsync<T>(T entity) where T : class, Squid.Core.Persistence.Entities.IEntity => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();
    });

    private async Task<ServerVolume> DatabaseAsync(Action<ServerVolume> change = null, bool isOff = false)
    {
        var name = $"{Guid.NewGuid():N}";
        var machine = new Machine { SpaceId = 1, Name = name, Slug = name, Endpoint = "{}", EnvironmentIds = "[1]", Roles = "[]", IsDisabled = isOff };
        var project = new Project { Name = name, Slug = name, SpaceId = 1, VariableSetId = 0, DeploymentProcessId = 0, ProjectGroupId = 1, LifecycleId = 1, IncludedLibraryVariableSetIds = "[]", Json = "", LastModifiedDate = Now };
        await InsertAsync(machine);
        await InsertAsync(project);

        var volume = new ServerVolume { SpaceId = 1, MachineId = machine.Id, ProjectId = project.Id, EnvironmentId = 1, MachineName = name, AppName = name, EnvironmentName = "Test", Volume = name, Kind = ServerVolumeKinds.Database };
        change?.Invoke(volume);
        await InsertAsync(volume);

        // The date of a new row is set as it is saved.
        await Run<IRepository>(r => r.ExecuteUpdateAsync<ServerVolume>(v => v.Id == volume.Id, set => set.SetProperty(v => v.CreatedDate, _created), CancellationToken.None));

        return volume;
    }

    private DateTimeOffset _created = Now.AddDays(-9);

    private Task<int?> AddAsync(ServerVolume volume, DateTimeOffset at, string kind = AppDatabaseWorkKinds.Backup, string file = "f") => Run<IAppDatabaseWorkStore, int?>(s => s.AddAsync(new AppDatabaseWork { VolumeId = volume.Id, Kind = kind, File = file, CreatedDate = at }, CancellationToken.None));

    private Task<AppDatabaseWork> FindAsync(int id) => Run<IAppDatabaseWorkStore, AppDatabaseWork>(s => s.FindAsync(id, CancellationToken.None));

    private async Task<bool> EndAsync(int id, DatabaseWorkResult answer, DateTimeOffset? at = null)
    {
        var work = await FindAsync(id);

        return await Run<IAppDatabaseWorkStore, bool>(s => s.EndAsync(work, answer, at ?? Now, CancellationToken.None));
    }

    private async Task DoneAsync(ServerVolume volume, DateTimeOffset at, string code = null, string kind = AppDatabaseWorkKinds.Backup) => await EndAsync((await AddAsync(volume, at, kind)).ShouldNotBeNull(), new DatabaseWorkResult(code), at);

    private async Task<bool> IsDueAsync(ServerVolume volume, DateTimeOffset? now = null) => (await Run<IAppDatabaseWorkStore, List<ServerVolume>>(s => s.FindDueAsync(now ?? Now, CancellationToken.None))).Any(v => v.Id == volume.Id);

    [Fact]
    public async Task OfManyAtOnce_OneIsTaken_AndOnlyOneServerDoesIt()
    {
        var volume = await DatabaseAsync();

        var added = (await Task.WhenAll(Enumerable.Range(0, 6).Select(n => AddAsync(volume, Now, n % 2 == 0 ? AppDatabaseWorkKinds.Backup : AppDatabaseWorkKinds.Restore)))).Where(id => id != null).ShouldHaveSingleItem().Value;
        (await AddAsync(await DatabaseAsync(), Now)).ShouldNotBeNull("another database");

        (await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Run<IAppDatabaseWorkStore, bool>(s => s.TakeAsync(added, Now, CancellationToken.None))))).Count(taken => taken).ShouldBe(1);
        (await EndAsync(added, new DatabaseWorkResult(null))).ShouldBeTrue();
        (await AddAsync(volume, Now)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ALostOne_MakesRoom_AndItsLateAnswerDoesNotCount()
    {
        var volume = await DatabaseAsync();
        var lost = (await AddAsync(volume, Now)).Value;

        (await AddAsync(volume, Now + Setting.LostAfter - TimeSpan.FromMinutes(1))).ShouldBeNull();
        (await AddAsync(volume, Now + Setting.LostAfter + TimeSpan.FromMinutes(1))).ShouldNotBeNull();

        (await FindAsync(lost)).Code.ShouldBe(AppDatabaseProblems.Interrupted);
        (await EndAsync(lost, new DatabaseWorkResult(null))).ShouldBeFalse();
        (await FindAsync(lost)).Code.ShouldBe(AppDatabaseProblems.Interrupted);
        (await Run<IAppDatabaseWorkStore, bool>(s => s.TakeAsync(lost, Now, CancellationToken.None))).ShouldBeFalse();
    }

    [Fact]
    public async Task WhichBackupsAreThere_IsWhatTheServerSaidLast()
    {
        var volume = await DatabaseAsync();
        var other = await DatabaseAsync();
        var first = (await AddAsync(volume, Now, file: "1")).Value;
        await EndAsync(first, new DatabaseWorkResult(null, Size: 5_000_000_000, Backups: ["1"]));
        var others = (await AddAsync(other, Now, file: "1")).Value;
        await EndAsync(others, new DatabaseWorkResult(null, Backups: ["1"]));
        (await FindAsync(first)).ShouldSatisfyAllConditions(w => w.IsOnServer.ShouldBeTrue(), w => w.SizeBytes.ShouldBe(5_000_000_000));

        var failed = (await AddAsync(volume, Now, file: "2")).Value;
        await EndAsync(failed, new DatabaseWorkResult(AppDatabaseProblems.BackupFailed, "why"));
        (await FindAsync(first)).IsOnServer.ShouldBeTrue("nothing was said of it");
        (await FindAsync(failed)).ShouldSatisfyAllConditions(w => w.IsOnServer.ShouldBeFalse(), w => (w.Code, w.Detail).ShouldBe((AppDatabaseProblems.BackupFailed, "why")));

        var restored = (await AddAsync(volume, Now, AppDatabaseWorkKinds.Restore, "3")).Value;
        await EndAsync(restored, new DatabaseWorkResult(null, Size: 1, IsSavedBefore: true, Backups: ["3"]));
        (await FindAsync(first)).IsOnServer.ShouldBeFalse();
        (await FindAsync(restored)).ShouldSatisfyAllConditions(w => w.IsOnServer.ShouldBeTrue(), w => w.SizeBytes.ShouldBeNull("that is the size of the one put back"));
        (await FindAsync(others)).IsOnServer.ShouldBeTrue();

        var unsaved = (await AddAsync(volume, Now, AppDatabaseWorkKinds.Restore, "4")).Value;
        await EndAsync(unsaved, new DatabaseWorkResult(null, Backups: ["3"]));
        (await FindAsync(unsaved)).ShouldSatisfyAllConditions(w => w.File.ShouldBeNull(), w => w.IsOnServer.ShouldBeFalse());
    }

    // The backup of the day is due from 18:00 UTC, and it is 20:00.
    [Fact]
    public async Task ABackup_IsDueOnceADay_AndAgainSoonAfterAFailure()
    {
        var volume = await DatabaseAsync();
        (await IsDueAsync(volume)).ShouldBeTrue("it never had one");

        await DoneAsync(volume, Now.AddHours(-2.95));
        (await IsDueAsync(volume)).ShouldBeFalse("there was one just now");
        (await IsDueAsync(volume, Now.AddMinutes(5))).ShouldBeTrue("the one before 18:00 is the day before's");

        await DoneAsync(volume, Now.AddHours(-1), AppDatabaseProblems.NoRoom);
        (await IsDueAsync(volume)).ShouldBeFalse();
        (await IsDueAsync(volume, Now.AddHours(2.1))).ShouldBeTrue();

        await DoneAsync(volume, Now.AddMinutes(-30), kind: AppDatabaseWorkKinds.Restore);
        (await IsDueAsync(volume, Now.AddHours(2.1))).ShouldBeTrue("a restore is no backup");

        await DoneAsync(volume, Now);
        (await IsDueAsync(volume, Now.AddHours(21.9))).ShouldBeFalse();
        (await IsDueAsync(volume, Now.AddHours(22.1))).ShouldBeTrue();
    }

    [Fact]
    public async Task WhatCannotBeBackedUp_IsNotDue()
    {
        var working = await DatabaseAsync();
        await AddAsync(working, Now, AppDatabaseWorkKinds.Restore);

        (await IsDueAsync(working)).ShouldBeFalse();
        (await IsDueAsync(await DatabaseAsync(isOff: true))).ShouldBeFalse();
        (await IsDueAsync(await DatabaseAsync(v => v.IsMade = false))).ShouldBeFalse();
        (await IsDueAsync(await DatabaseAsync(v => v.Kind = ServerVolumeKinds.Files))).ShouldBeFalse();
        (await IsDueAsync(await DatabaseAsync(v => v.ProjectId = 999_999))).ShouldBeFalse("its app is deleted");
        (await IsDueAsync(await DatabaseAsync(v => v.MachineId = 999_999))).ShouldBeFalse();

        _created = Now.AddHours(-1);
        (await IsDueAsync(await DatabaseAsync())).ShouldBeFalse("made after 18:00, so its first is tomorrow's");
    }

    [Fact]
    public async Task OnlySoMany_AreWorkedOnAtOnce()
    {
        for (var n = 0; n < Setting.MaxAtOnce + 2; n++) await DatabaseAsync();
        Task<List<ServerVolume>> DueAsync() => Run<IAppDatabaseWorkStore, List<ServerVolume>>(s => s.FindDueAsync(Now, CancellationToken.None));

        var due = await DueAsync();
        due.Count.ShouldBe(Setting.MaxAtOnce);

        foreach (var volume in due.Take(Setting.MaxAtOnce - 1)) await AddAsync(volume, Now);
        (await DueAsync()).Count.ShouldBe(1);

        await AddAsync(due[^1], Now);
        (await DueAsync()).ShouldBeEmpty();
    }

    // It is not looked for any more, and what is known of it stays: when it is found again, or a new one is made in its place, the backups can still be restored.
    [Fact]
    public async Task AForgottenDatabase_IsNotLookedFor_AndKeepsItsBackups()
    {
        var volume = await DatabaseAsync();
        var backup = (await AddAsync(volume, Now, file: "kept")).Value;
        await EndAsync(backup, new DatabaseWorkResult(null, Backups: ["kept"]));
        Task<bool> ForgetAsync(int project) => Run<IServerVolumeStore, bool>(s => s.ForgetDatabaseAsync(project, volume.Id, CancellationToken.None));

        (await ForgetAsync(volume.ProjectId + 1)).ShouldBeFalse("another app's");
        (await ForgetAsync(volume.ProjectId)).ShouldBeTrue();
        (await ForgetAsync(volume.ProjectId)).ShouldBeFalse();
        (await Run<IServerVolumeStore, ServerVolume>(s => s.FindAsync(volume.Id, CancellationToken.None))).IsMade.ShouldBeFalse();
        (await IsDueAsync(volume, Now.AddDays(2))).ShouldBeFalse();

        await Run<IServerVolumeStore>(s => s.RecordDatabaseAsync(volume.MachineId, volume.Volume, 17, CancellationToken.None));
        (await Run<IServerVolumeStore, ServerVolume>(s => s.FindAsync(volume.Id, CancellationToken.None))).IsMade.ShouldBeTrue();
        (await FindAsync(backup)).IsOnServer.ShouldBeTrue();
    }

    [Fact]
    public async Task OfADeletedDatabase_NothingIsKept_AndOfOthersAll()
    {
        var volume = await DatabaseAsync();
        var other = await DatabaseAsync();
        await DoneAsync(volume, Now);
        await DoneAsync(other, Now);

        await Run<IAppDatabaseWorkStore>(s => s.ForgetAsync(volume.Id, CancellationToken.None));

        (await Run<IAppDatabaseWorkStore, List<AppDatabaseWork>>(s => s.FindOfAsync(volume.Id, 9, CancellationToken.None))).ShouldBeEmpty();
        (await Run<IAppDatabaseWorkStore, List<AppDatabaseWork>>(s => s.FindOfAsync(other.Id, 9, CancellationToken.None))).Count.ShouldBe(1);
    }

    [Fact]
    public async Task OnlyOldBackupsThatAreGone_AreForgotten()
    {
        var volume = await DatabaseAsync();
        var old = Now - Setting.KeepHistory - TimeSpan.FromDays(1);
        await DoneAsync(volume, old, AppDatabaseProblems.NoRoom);
        await DoneAsync(volume, old, kind: AppDatabaseWorkKinds.Restore);
        await DoneAsync(volume, old + TimeSpan.FromDays(2));
        var kept = (await AddAsync(volume, old, file: "kept")).Value;
        await EndAsync(kept, new DatabaseWorkResult(null, Backups: ["kept"]), old);

        await Run<IAppDatabaseWorkStore>(s => s.ForgetOldAsync(Now, CancellationToken.None));

        (await Run<IAppDatabaseWorkStore, List<AppDatabaseWork>>(s => s.FindOfAsync(volume.Id, 20, CancellationToken.None))).Select(w => (w.Kind, w.IsOnServer)).ShouldBe([("backup", true), ("backup", false), ("restore", false)]);
        (await Run<IAppDatabaseWorkStore, List<AppDatabaseWork>>(s => s.FindOfAsync(volume.Id, 0, CancellationToken.None))).ShouldHaveSingleItem().Id.ShouldBe(kept, "a backup that is there is always shown");
    }
}
