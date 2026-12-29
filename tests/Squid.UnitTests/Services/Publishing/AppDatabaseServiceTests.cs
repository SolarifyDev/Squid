using System.Linq;
using System.Linq.Expressions;
using Hangfire;
using Mediator.Net;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Who may have a database backed up or restored when, and that each is done once.</summary>
public class AppDatabaseServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);

    private readonly Mock<IAppPlacementDataProvider> _apps = new();
    private readonly Mock<IServerVolumeStore> _volumes = new();
    private readonly Mock<IAppDatabaseWorkStore> _store = new();
    private readonly Mock<IDatabaseOnServer> _server = new();
    private readonly Mock<ISquidBackgroundJobClient> _jobs = new();
    private readonly Mock<IEventService> _events = new();
    private readonly AppDatabaseSetting _setting = new();
    private readonly List<string> _order = [];
    private readonly List<string> _said = [];
    private readonly Machine _machine = new() { Id = 4, Name = "web-01", SpaceId = 1, Endpoint = """{"CommunicationStyle":"TentaclePolling"}""", EnvironmentIds = "[3]", Roles = """["web"]""" };
    private readonly ServerVolume _volume = new() { Id = 9, SpaceId = 1, MachineId = 4, MachineName = "web-01", ProjectId = 7, EnvironmentId = 3, Volume = "squid-shop-p7-e3-database-data", Version = 17 };
    private AppDatabaseWork _added;
    private DateTimeOffset _now = Now;

    public AppDatabaseServiceTests()
    {
        _apps.Setup(a => a.FindAppAsync(1, 7, It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, SpaceId = 1, Name = "Shop" });
        _apps.Setup(a => a.FindMachineAsync(1, 4, It.IsAny<CancellationToken>())).ReturnsAsync(_machine);
        _volumes.Setup(v => v.FindDatabasesAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync([_volume]);
        _volumes.Setup(v => v.FindAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(_volume);
        _store.Setup(s => s.AddAsync(It.IsAny<AppDatabaseWork>(), It.IsAny<CancellationToken>())).Callback<AppDatabaseWork, CancellationToken>((work, _) => { (_added, work.Id) = (work, 50); _order.Add("added"); }).ReturnsAsync(50);
        _store.Setup(s => s.FindOfAsync(9, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _added == null ? [] : [_added]);
        _store.Setup(s => s.FindNamesAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<int, string> { [12] = "Ann" });
        _store.Setup(s => s.TakeAsync(It.IsAny<int>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _jobs.Setup(j => j.Enqueue(It.IsAny<Expression<Func<IMediator, Task>>>(), It.IsAny<string>())).Callback(() => _order.Add("queued")).Returns("1");
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>((e, _) => { _order.Add("history"); _said.Add(((DocumentEventReferences)e.References).Changes.Single().NewValue); });
        Has(new AppDatabaseWork { Id = 30, VolumeId = 9, Kind = AppDatabaseWorkKinds.Backup, File = "20261228-180000-9.dump", IsOnServer = true });
    }

    private void Has(AppDatabaseWork work) => _store.Setup(s => s.FindAsync(work.Id, It.IsAny<CancellationToken>())).ReturnsAsync(work);

    private AppDatabaseService Service()
    {
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(() => _now);

        return new AppDatabaseService(_apps.Object, _volumes.Object, _store.Object, _server.Object, Mock.Of<IResourceScopeFilter>(), _jobs.Object, _events.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICurrentUser>(u => u.Id == 12), _setting, time.Object);
    }

    private Task<AppDatabaseWorkDto> BackUpAsync(int database = 9) => Service().BackUpAsync(new BackUpAppDatabaseCommand { SpaceId = 1, ProjectId = 7, DatabaseId = database }, CancellationToken.None);

    private Task<AppDatabaseWorkDto> RestoreAsync(int backup = 30) => Service().RestoreAsync(new RestoreAppDatabaseCommand { SpaceId = 1, ProjectId = 7, DatabaseId = 9, BackupId = backup }, CancellationToken.None);

    private void NothingIsBegun() => _order.ShouldBeEmpty();

    [Fact]
    public async Task ABackup_IsWrittenDownWithWho_AndQueued()
    {
        var begun = await BackUpAsync();

        (begun.Id, begun.Kind, begun.State, begun.AskedBy).ShouldBe((50, "backup", "working", "Ann"));
        (_added.File, _added.CreatedDate).ShouldBe(("20261229-200000-000.dump", Now));
        _order.ShouldBe(["added", "queued"]);
    }

    [Fact]
    public async Task WhatARestoreSaves_NeverHasTheNameOfTheBackupOfTheSameSecond()
    {
        await BackUpAsync();
        var backup = _added.File;
        _now = Now.AddMilliseconds(1);
        await RestoreAsync();

        _added.File.ShouldBe("20261229-200000-001.dump");
        string.CompareOrdinal(_added.File, backup).ShouldBeGreaterThan(0, "the newest is the last by its name");
    }

    [Fact]
    public async Task ARestore_IsInTheHistory_BeforeTheServerIsAsked()
    {
        var begun = await RestoreAsync();

        (begun.Kind, begun.State).ShouldBe(("restore", "working"));
        (_added.FromFile, _added.File).ShouldBe(("20261228-180000-9.dump", "20261229-200000-000.dump"));
        _order.ShouldBe(["added", "history", "queued"]);
    }

    [Fact]
    public async Task WhileAnotherOneRuns_NothingIsBegun()
    {
        _store.Setup(s => s.AddAsync(It.IsAny<AppDatabaseWork>(), It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);

        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => BackUpAsync())).Message.ShouldContain("right now");
        await Should.ThrowAsync<AppDatabaseRefusedException>(() => RestoreAsync());
        NothingIsBegun();
    }

    [Fact]
    public async Task OnlyABackupOfThisDatabase_ThatIsStillThere_IsRestored()
    {
        Has(new AppDatabaseWork { Id = 31, VolumeId = 8, File = "x", IsOnServer = true });
        Has(new AppDatabaseWork { Id = 32, VolumeId = 9, File = "x", IsOnServer = false });
        Has(new AppDatabaseWork { Id = 33, VolumeId = 9, File = null, IsOnServer = true });

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => RestoreAsync(31));
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => RestoreAsync(99));
        await Should.ThrowAsync<AppDatabaseRefusedException>(() => RestoreAsync(32));
        await Should.ThrowAsync<AppDatabaseRefusedException>(() => RestoreAsync(33));
        NothingIsBegun();
    }

    [Fact]
    public async Task ADatabaseThatIsNotTheApps_OrNotMadeYet_OrOnAServerSquidCannotUse_IsLeftAlone()
    {
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => BackUpAsync(database: 10));

        _machine.IsDisabled = true;
        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => BackUpAsync())).Message.ShouldContain("turned off");

        _volume.IsMade = false;
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => BackUpAsync());
        (await Service().GetAsync(1, 7, CancellationToken.None)).ShouldBeEmpty();

        _volume.IsMade = true;
        _apps.Setup(a => a.FindMachineAsync(1, 4, It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);
        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => BackUpAsync())).Message.ShouldContain("web-01 is no longer in Squid");
        NothingIsBegun();
    }

    // when it was asked for → whether the server is still asked
    [Theory]
    [InlineData(0, true)]
    [InlineData(14, true)]
    [InlineData(16, false)]
    public async Task WhatWaitedTooLong_IsNotDoneAnyMore(int minutes, bool isDone)
    {
        var work = new AppDatabaseWork { Id = 40, VolumeId = 9, Kind = AppDatabaseWorkKinds.Backup, File = "f", CreatedDate = Now.AddMinutes(-minutes) };
        var good = new DatabaseWorkResult(null);
        Has(work);
        _server.Setup(s => s.BackUpAsync(_machine, _volume, "f", It.IsAny<CancellationToken>())).ReturnsAsync(good);

        await Service().WorkAsync(40, CancellationToken.None);

        _server.Verify(s => s.BackUpAsync(_machine, _volume, "f", It.IsAny<CancellationToken>()), isDone ? Times.Once : Times.Never);
        _store.Verify(s => s.EndAsync(work, It.Is<DatabaseWorkResult>(a => a.Code == (isDone ? null : AppDatabaseProblems.Interrupted)), Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARestore_AsksForItsBackup()
    {
        Has(new AppDatabaseWork { Id = 40, VolumeId = 9, Kind = AppDatabaseWorkKinds.Restore, File = "now", FromFile = "then", CreatedDate = Now });

        await Service().WorkAsync(40, CancellationToken.None);

        _server.Verify(s => s.RestoreAsync(_machine, _volume, "then", "now", It.IsAny<CancellationToken>()), Times.Once);
        _server.VerifyNoOtherCalls();
    }

    // Background jobs can come twice, also while the first still runs.
    [Fact]
    public async Task AJobThatComesTwice_DoesItOnce()
    {
        Has(new AppDatabaseWork { Id = 40, VolumeId = 9, Kind = AppDatabaseWorkKinds.Restore, CreatedDate = Now });
        _store.Setup(s => s.TakeAsync(40, It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Service().WorkAsync(40, CancellationToken.None);

        _server.VerifyNoOtherCalls();
        _store.Verify(s => s.EndAsync(It.IsAny<AppDatabaseWork>(), It.IsAny<DatabaseWorkResult>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhatIsDue_IsBegunInTheNameOfNobody_AndAFullQueueEndsIt()
    {
        _store.Setup(s => s.FindDueAsync(Now, It.IsAny<CancellationToken>())).ReturnsAsync([_volume]);
        await Service().StartDueBackupsAsync(CancellationToken.None);
        (_added.Kind, _added.AskedBy).ShouldBe((AppDatabaseWorkKinds.Backup, null));
        _order.ShouldBe(["added", "queued"]);

        _jobs.Setup(j => j.Enqueue(It.IsAny<Expression<Func<IMediator, Task>>>(), It.IsAny<string>())).Throws(new InvalidOperationException("no storage"));
        await Service().StartDueBackupsAsync(CancellationToken.None);
        _store.Verify(s => s.EndAsync(_added, It.Is<DatabaseWorkResult>(a => a.Code == AppDatabaseProblems.Interrupted), Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ThePage_SaysWhenTheLastGoodOneWas_AndWhatWasLostInBetween()
    {
        AppDatabaseWork Work(int id, string kind, bool isThere, string code, int hours, bool ended = true) => new() { Id = id, VolumeId = 9, Kind = kind, File = $"f{id}", IsOnServer = isThere, Code = code, CreatedDate = Now.AddHours(-hours), EndedDate = ended ? Now : null };
        var restore = Work(4, AppDatabaseWorkKinds.Restore, true, null, 3);
        restore.FromFile = "f1";
        _store.Setup(s => s.FindOfAsync(9, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Work(5, "backup", false, null, 2, ended: false), restore, Work(3, "backup", false, AppDatabaseProblems.NoRoom, 5), Work(1, "backup", true, null, 26)]);

        var shown = (await Service().GetAsync(1, 7, CancellationToken.None)).ShouldHaveSingleItem();

        shown.LastGoodBackup.ShouldBe(Now.AddHours(-26), "a restore is none");
        shown.Work.Select(w => (w.Id, w.State, w.Code, w.CanBeRestored, w.FromId)).ShouldBe([(5, "failed", AppDatabaseProblems.Interrupted, false, null), (4, "done", null, true, 1), (3, "failed", AppDatabaseProblems.NoRoom, false, null), (1, "done", null, true, null)]);
    }

    // ── Delete ──

    private Task<AppDatabaseWorkDto> DeleteAsync(string typed = "Shop", bool serverIsGone = false, int database = 9, int space = 1) => Service().DeleteAsync(new DeleteAppDatabaseCommand { SpaceId = space, ProjectId = 7, DatabaseId = database, AppName = typed, ServerIsGone = serverIsGone }, CancellationToken.None);

    private void TheAppIsDeleted() => _apps.Setup(a => a.FindAppAsync(1, 7, It.IsAny<CancellationToken>())).ReturnsAsync((Project)null);

    private void ShouldBeKnownStill()
    {
        _volumes.Verify(v => v.RemoveAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.ForgetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletion_IsInTheHistory_BeforeTheServerIsAsked_AlsoForADeletedApp(bool appIsDeleted)
    {
        _volume.AppName = "Old shop";
        if (appIsDeleted) TheAppIsDeleted();

        var begun = await DeleteAsync(appIsDeleted ? " Old shop " : "Shop");

        (begun.Kind, begun.State, begun.AskedBy, begun.CanBeRestored).ShouldBe(("delete", "working", "Ann", false));
        _added.File.ShouldBeNull();
        _order.ShouldBe(["added", "history", "queued"]);
        _server.VerifyNoOtherCalls();
        ShouldBeKnownStill();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("shop")]
    [InlineData("squid-shop-p7-e3-database-data")]
    public async Task WithoutTheNameOfTheApp_NothingIsDeleted(string typed)
    {
        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => DeleteAsync(typed))).Message.ShouldContain("Shop");
        await Should.ThrowAsync<AppDatabaseRefusedException>(() => DeleteAsync(typed, serverIsGone: true));
        NothingIsBegun();
        ShouldBeKnownStill();
    }

    [Fact]
    public async Task OnlyThisDatabase_IsDeleted_AndNotWhileSomethingIsDoneWithIt()
    {
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => DeleteAsync(database: 10));
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => DeleteAsync(space: 2));

        _machine.IsDisabled = true;
        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => DeleteAsync())).Message.ShouldContain("web-01");

        _machine.IsDisabled = false;
        _store.Setup(s => s.AddAsync(It.IsAny<AppDatabaseWork>(), It.IsAny<CancellationToken>())).ReturnsAsync((int?)null);
        (await Should.ThrowAsync<AppDatabaseRefusedException>(() => DeleteAsync())).Message.ShouldContain("right now");
        NothingIsBegun();
    }

    [Fact]
    public async Task ItIsTakenOffTheList_OnlyWhenItsServerIsGone()
    {
        async Task<bool> SaysItIsGoneAsync() => (await Service().GetAsync(1, 7, CancellationToken.None)).ShouldHaveSingleItem().ServerIsGone;

        await Should.ThrowAsync<AppDatabaseRefusedException>(() => DeleteAsync(serverIsGone: true));
        (await SaysItIsGoneAsync()).ShouldBeFalse();
        ShouldBeKnownStill();

        _apps.Setup(a => a.FindMachineAsync(1, 4, It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);
        (await SaysItIsGoneAsync()).ShouldBeTrue();
        (await DeleteAsync(serverIsGone: true)).ShouldBeNull();

        _volumes.Verify(v => v.RemoveAsync(9, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.ForgetAsync(9, It.IsAny<CancellationToken>()), Times.Once);
        _said.ShouldBe(["taken off the list, not deleted"]);
        _order.ShouldNotContain("queued");
    }

    // what the server says → whether it is known still, and the history
    [Theory]
    [InlineData(null, false, "deleted with its backups")]
    [InlineData(AppDatabaseProblems.DatabaseInUse, true, "not deleted")]
    [InlineData(AppDatabaseProblems.DatabaseNotThere, true, "not deleted")]
    [InlineData(AppDatabaseProblems.ServerDidNotAnswer, true, "not known whether deleted")]
    [InlineData(AppDatabaseProblems.TookTooLong, true, "not known whether deleted")]
    public async Task OnlyWhatTheServerDeleted_IsForgotten(string code, bool isKnownStill, string said)
    {
        TheAppIsDeleted();
        Has(new AppDatabaseWork { Id = 40, VolumeId = 9, Kind = AppDatabaseWorkKinds.Delete, CreatedDate = Now });
        _server.Setup(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>())).ReturnsAsync(new DatabaseWorkResult(code));

        await Service().WorkAsync(40, CancellationToken.None);

        _said.ShouldBe([said]);
        if (isKnownStill) ShouldBeKnownStill();
        else _volumes.Verify(v => v.RemoveAsync(9, It.IsAny<CancellationToken>()), Times.Once);
        _server.Verify(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>()), Times.Once);
        _server.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ABackup_NeverTakesTheDatabaseOffTheList()
    {
        Has(new AppDatabaseWork { Id = 40, VolumeId = 9, Kind = AppDatabaseWorkKinds.Backup, CreatedDate = Now });
        _server.Setup(s => s.BackUpAsync(_machine, _volume, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DatabaseWorkResult(null));

        await Service().WorkAsync(40, CancellationToken.None);

        ShouldBeKnownStill();
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALostOne_IsSaidByAPerson_AndNothingIsAskedOfTheServer()
    {
        _volumes.Setup(v => v.ForgetDatabaseAsync(7, 9, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Service().ForgetAsync(new ForgetAppDatabaseCommand { SpaceId = 1, ProjectId = 7, DatabaseId = 9 }, CancellationToken.None);

        _said.ShouldBe(["said to be lost"]);
        _order.ShouldBe(["history"]);
        ShouldBeKnownStill();
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => Service().ForgetAsync(new ForgetAppDatabaseCommand { SpaceId = 1, ProjectId = 7, DatabaseId = 10 }, CancellationToken.None));
    }

    [Fact]
    public void ALostOne_IsOnlyCountedAsLost_WhenItsScriptCannotRunAnyMore() => _setting.LostAfter.ShouldBeGreaterThan(_setting.Patience);
}
