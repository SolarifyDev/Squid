using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Events;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Apps;

/// <summary>When the kept files of an app may be deleted, and what Squid still remembers of them afterwards.</summary>
public class AppKeptFilesServiceTests
{
    private readonly Mock<IAppPlacementDataProvider> _apps = new();
    private readonly Mock<IServerVolumeStore> _volumes = new();
    private readonly Mock<IKeptFilesOnServer> _server = new();
    private readonly Mock<IEventService> _events = new();
    private readonly Machine _machine = new() { Id = 4, Name = "web-01", SpaceId = 1 };
    private readonly ServerVolume _volume = new() { Id = 9, SpaceId = 1, MachineId = 4, MachineName = "web-01", ProjectId = 7, EnvironmentId = 3, AppName = "Old name", Folder = "/data", Volume = "squid-shop-p7-e3-files-2" };

    public AppKeptFilesServiceTests()
    {
        _apps.Setup(a => a.FindAppAsync(1, 7, It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = 7, Name = "Shop" });
        _apps.Setup(a => a.FindMachineAsync(1, 4, It.IsAny<CancellationToken>())).ReturnsAsync(_machine);
        _volumes.Setup(v => v.FindFilesAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync([_volume]);
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>(Tells);
        Answers(KeptFilesAnswer.Deleted);
    }

    private void Answers(string state) => _server.Setup(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>())).ReturnsAsync(new KeptFilesAnswer(state, "", state == KeptFilesAnswer.Used ? ["shop"] : []));

    private readonly List<string> _history = [];

    private Task DeleteAsync(string typed = "Shop", int id = 9, int space = 1, bool serverIsGone = false, CancellationToken ct = default) => new AppKeptFilesService(_apps.Object, _volumes.Object, _server.Object, Mock.Of<IResourceScopeFilter>(), _events.Object, Mock.Of<IUnitOfWork>()).DeleteAsync(new DeleteAppKeptFilesCommand { SpaceId = space, ProjectId = 7, KeptFilesId = id, AppName = typed, ServerIsGone = serverIsGone }, ct);

    private void Tells(RecordEventRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var change = ((DocumentEventReferences)request.References).Changes.Single();
        (request.ProjectId, change.OldValue).ShouldBe((7, "/data in squid-shop-p7-e3-files-2 on web-01"));
        _history.Add(change.NewValue);
    }

    private void Remembered(bool still) => _volumes.Verify(v => v.RemoveAsync(9, It.Is<CancellationToken>(t => !t.IsCancellationRequested)), still ? Times.Never() : Times.Once());

    private void TheServerWasNotAsked() => _server.Verify(s => s.DeleteAsync(It.IsAny<Machine>(), It.IsAny<ServerVolume>(), It.IsAny<CancellationToken>()), Times.Never);

    [Theory]
    [InlineData(KeptFilesAnswer.Deleted, null)]
    [InlineData(KeptFilesAnswer.Missing, null)]
    [InlineData(KeptFilesAnswer.Used, "the container shop on the server still has them")]
    [InlineData(KeptFilesAnswer.Foreign, "does not say that it is this app's")]
    [InlineData(KeptFilesAnswer.Present, "does not say that it is this app's")]
    public async Task TheyAreForgotten_OnlyWhenTheServerSaysTheyAreGone(string state, string refusal)
    {
        Answers(state);

        var thrown = await Record.ExceptionAsync(() => DeleteAsync());

        if (refusal == null) thrown.ShouldBeNull();
        else thrown.ShouldBeOfType<KeptFilesNotDeletableException>().Reason.ShouldContain(refusal);

        Remembered(still: refusal != null);
        _history.ShouldBe(["being deleted", refusal == null ? "deleted" : "not deleted"]);
    }

    [Fact]
    public async Task TheHistorySaysIt_BeforeTheServerIsAsked()
    {
        _server.Setup(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>())).Callback(() => _history.ShouldBe(["being deleted"])).ReturnsAsync(new KeptFilesAnswer(KeptFilesAnswer.Deleted, "", []));

        await DeleteAsync();

        _history.Count.ShouldBe(2);
    }

    // The browser is closed at the very moment the files go.
    [Fact]
    public async Task WhoeverStopsWaitingRightAfterTheyAreDeleted_FindsItInTheHistory()
    {
        using var request = new CancellationTokenSource();
        _server.Setup(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>())).Callback(request.Cancel).ReturnsAsync(new KeptFilesAnswer(KeptFilesAnswer.Deleted, "", []));

        await DeleteAsync(ct: request.Token);

        _history.ShouldBe(["being deleted", "deleted"]);
        Remembered(still: false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAnAnswer_TheyStayOnTheList_AndTheHistorySaysThatNobodyKnows(bool gaveUp)
    {
        using var request = new CancellationTokenSource();
        Exception failure = gaveUp ? new OperationCanceledException() : new KeptFilesServerException("web-01", "it did not answer in time", mayBeDeleted: true);
        _server.Setup(s => s.DeleteAsync(_machine, _volume, It.IsAny<CancellationToken>())).Callback(() => { if (gaveUp) request.Cancel(); }).ThrowsAsync(failure);

        (await Record.ExceptionAsync(() => DeleteAsync(ct: request.Token))).ShouldBeSameAs(failure);
        Remembered(still: true);
        _history.ShouldBe(["being deleted", "not known whether deleted"]);

        Answers(KeptFilesAnswer.Missing);
        await DeleteAsync();
        Remembered(still: false);
    }

    // whether Squid still has the server, and whether the name is right → off the list
    [Theory]
    [InlineData(false, "Shop", true)]
    [InlineData(false, "other", false)]
    [InlineData(true, "Shop", false)]
    public async Task FilesOnAServerThatIsGone_CanBeTakenOffTheList(bool exists, string typed, bool taken)
    {
        if (!exists) _apps.Setup(a => a.FindMachineAsync(1, 4, It.IsAny<CancellationToken>())).ReturnsAsync((Machine)null);

        var thrown = await Record.ExceptionAsync(() => DeleteAsync(typed, serverIsGone: true));

        if (taken) thrown.ShouldBeNull();
        else thrown.ShouldBeOfType<KeptFilesNotDeletableException>();
        Remembered(still: !taken);
        TheServerWasNotAsked();
        _history.ShouldBe(taken ? ["taken off the list, not deleted"] : []);
    }

    // what was typed, whether the app is still there → deleted
    [Theory]
    [InlineData("Shop", true, true)]
    [InlineData(" Shop ", true, true)]
    [InlineData("shop", true, false)]
    [InlineData("Old name", true, false)]
    [InlineData("", true, false)]
    [InlineData(null, true, false)]
    [InlineData("Old name", false, true)]
    [InlineData("Shop", false, false)]
    public async Task TheNameOfTheApp_HasToBeTyped(string typed, bool exists, bool deleted)
    {
        if (!exists) _apps.Setup(a => a.FindAppAsync(1, 7, It.IsAny<CancellationToken>())).ReturnsAsync((Project)null);

        var thrown = await Record.ExceptionAsync(() => DeleteAsync(typed));

        if (deleted) { thrown.ShouldBeNull(); return; }

        thrown.ShouldBeOfType<KeptFilesNotDeletableException>();
        TheServerWasNotAsked();
    }

    [Theory]
    [InlineData(10, 1)]
    [InlineData(9, 2)]
    public async Task FilesOfAnotherAppOrSpace_AreNotFound(int id, int space)
    {
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => DeleteAsync(id: id, space: space));

        TheServerWasNotAsked();
    }

    [Fact]
    public async Task AServerThatIsTurnedOff_IsNotAsked()
    {
        _machine.IsDisabled = true;

        await Should.ThrowAsync<KeptFilesServerException>(() => DeleteAsync());

        TheServerWasNotAsked();
        Remembered(still: true);
    }
}
