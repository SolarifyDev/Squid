using Autofac;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Requests.OctopusImport;

namespace Squid.IntegrationTests.Services.OctopusImport;

/// <summary>
/// The wait for an import, against the real confirmation. The fallback read of this class is a minute away, so a wait ends in time only because the import said that it ended, and only after its transaction was committed or rolled back.
/// </summary>
public partial class OctopusImportRetryableConfirmationIntegrationTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Wait_EndsWithTheRealImport_AndTellsHowFarItIs()
    {
        await WithArchiveAsync(async (archivePath, _) =>
        {
            var sessionId = await ValidateAsync(archivePath);
            var told = new List<string>();

            (await WaitAsync(sessionId, seconds: 1)).State.ShouldBe(OctopusImportRunState.NotStarted);

            var begun = new TaskCompletionSource();
            var wait = WaitAsync(sessionId, told: told, begun: begun);
            await begun.Task.WaitAsync(Soon);
            await ConfirmAsync(sessionId);
            var ended = await wait.WaitAsync(Soon);

            (ended.State, ended.SessionState).ShouldBe((OctopusImportRunState.Finished, OctopusImportSessionState.Succeeded));
            ended.Outcomes.ShouldContainKey(OctopusImportResourceOutcomeState.Created);
            ended.Problems.ShouldBeEmpty();
            told.ShouldContain("The Octopus import has not started yet");
            told.ShouldBeUnique();
        });
    }

    // The failure of the attempt before stays on the session until the next one begins, and must not end the wait for that one.
    [Fact]
    public async Task Wait_EndsWithARollback_AndTheNextAttemptIsWaitedForPastIt()
    {
        await WithArchiveAsync(async (archivePath, _) =>
        {
            var sessionId = await ValidateAsync(archivePath);
            await InjectFaultAsync("RAISE EXCEPTION 'injected bug' USING ERRCODE = 'P0001'", times: int.MaxValue);
            var wait = WaitAsync(sessionId);
            await ConfirmAsync(sessionId);

            var failed = await wait.WaitAsync(Soon);

            (failed.State, failed.SessionState).ShouldBe((OctopusImportRunState.Finished, OctopusImportSessionState.Validated));
            failed.FailedAttemptId.ShouldNotBeNull();
            failed.Problems.ShouldNotBeEmpty();
            failed.Outcomes.ShouldBeEmpty("nothing was imported");

            (await WaitAsync(sessionId, seconds: 1, after: failed.FailedAttemptId)).State.ShouldBe(OctopusImportRunState.NotStarted);

            await DropFaultAsync();
            var next = WaitAsync(sessionId, after: failed.FailedAttemptId);
            await ConfirmAsync(sessionId);

            (await next.WaitAsync(Soon)).SessionState.ShouldBe(OctopusImportSessionState.Succeeded);
        });
    }

    [Fact]
    public async Task Wait_EndsWhenTheImportOfAServerThatStopped_IsRecovered()
    {
        var (sessionId, attemptId) = await SeedImportingAsync(DateTimeOffset.UtcNow.AddHours(-1));
        var wait = WaitAsync(sessionId);
        await Task.Delay(TimeSpan.FromSeconds(1));
        wait.IsCompleted.ShouldBeFalse();

        await Run<IOctopusImportConfirmationRecoveryService>(recovery => recovery.RecoverInterruptedAsync());

        var ended = await wait.WaitAsync(Soon);
        (ended.State, ended.FailedAttemptId).ShouldBe((OctopusImportRunState.Finished, attemptId));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Wait_RefusesWhatTheCallerMayNotRead_AtOnce(bool anotherSpace, bool unknownSession)
    {
        var (sessionId, _) = await SeedImportingAsync(DateTimeOffset.UtcNow);

        await Should.ThrowAsync<OctopusImportSessionNotFoundException>(() => WaitAsync(unknownSession ? Guid.NewGuid() : sessionId, spaceId: anotherSpace ? SpaceId + 1 : SpaceId).WaitAsync(Soon));
    }

    private Task<OctopusImportRunDto> WaitAsync(Guid sessionId, int seconds = 25, Guid? after = null, List<string> told = null, int spaceId = SpaceId, TaskCompletionSource begun = null) => Run<ILifetimeScope, OctopusImportRunDto>(scope =>
    {
        if (told != null) scope.Resolve<ICallProgress>().Listen((message, _) =>
        {
            told.Add(message);
            begun?.TrySetResult();

            return Task.CompletedTask;
        });

        return scope.Resolve<IOctopusImportWaiter>().WaitAsync(new WaitOctopusImportRequest { SpaceId = spaceId, SessionId = sessionId, WaitSeconds = seconds, AfterAttemptId = after }, CancellationToken.None);
    });
}
