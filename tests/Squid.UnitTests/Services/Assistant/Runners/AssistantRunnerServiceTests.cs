using System.Linq;
using Microsoft.Extensions.Time.Testing;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Requests;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.UnitTests.Services.Assistant.Runners;

public class AssistantRunnerServiceTests
{
    private const int UserId = 42;

    private readonly Mock<IAssistantRunnerStore> _store = new();
    private readonly Mock<IAssistantModelStatusReader> _status = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly AssistantRunnerPairingLimiter _limiter = new(new FakeTimeProvider());

    public AssistantRunnerServiceTests()
    {
        _user.Setup(u => u.Id).Returns(UserId);
        _origin.Setup(o => o.IsInteractiveSession).Returns(true);
        AllowLocal(true);
        _repository.Setup(r => r.QueryNoTracking<UserAccount>(It.IsAny<System.Linq.Expressions.Expression<Func<UserAccount, bool>>>())).Returns((System.Linq.Expressions.Expression<Func<UserAccount, bool>> p) => new List<UserAccount> { new() { Id = UserId, UserName = "alice", DisplayName = "Alice A." } }.AsQueryable().Where(p).BuildMock());
    }

    private void AllowLocal(bool allowed) => _status.Setup(s => s.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantModelStatus(false, AssistantModelOptionCatalog.Resolve(null), false, allowed));

    private AssistantRunnerService Service() => new(_store.Object, _status.Object, _limiter, _user.Object, _origin.Object, _repository.Object);

    private static AssistantRunnerRecord Record(string tokenHash, bool revoked = false) => new(Guid.NewGuid(), UserId, "Mars's MacBook", "darwin-arm64", "0.1.0", tokenHash, "[]", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, revoked ? DateTimeOffset.UtcNow : null, !revoked);

    private static PairAssistantRunnerBody Body(string code = "ABCD-EFGH") => new() { Code = code, Name = "Mars's MacBook", Platform = "darwin-arm64", Version = "0.1.0" };

    // ── Pairing code ────────────────────────────────────────────────────────

    [Fact]
    public async Task APairingCode_IsMadeForTheCaller_AndOnlyItsHashIsStored()
    {
        string storedHash = null;

        _store.Setup(s => s.SavePairingAsync(UserId, It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((int _, string hash, CancellationToken _) => storedHash = hash).ReturnsAsync(DateTimeOffset.UtcNow.AddMinutes(10));

        var pairing = await Service().CreatePairingAsync(CancellationToken.None);

        pairing.Code.Length.ShouldBe(9);
        storedHash.ShouldBe(AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NormalizeCode(pairing.Code)));
        storedHash.ShouldNotContain(pairing.Code.Replace("-", string.Empty));
    }

    [Fact]
    public async Task APairingCode_NeedsAPersonSignedInInteractively()
    {
        _origin.Setup(o => o.IsInteractiveSession).Returns(false);

        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().CreatePairingAsync(CancellationToken.None));
        await Should.ThrowAsync<InteractiveSessionRequiredException>(() => Service().RevokeAsync(new DeleteAssistantRunnerCommand { RunnerId = Guid.NewGuid() }, CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WithMyComputerSwitchedOff_NoCodeIsMade_AndNoCodeIsExchanged()
    {
        AllowLocal(false);

        await Should.ThrowAsync<AssistantLocalEnginesDisabledException>(() => Service().CreatePairingAsync(CancellationToken.None));
        await Should.ThrowAsync<AssistantLocalEnginesDisabledException>(() => Service().PairAsync(Body(), "1.1.1.1", CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task APersonWithTheMostComputersAllowed_GetsAClearErrorInsteadOfACode()
    {
        _store.Setup(s => s.CountActiveAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(AssistantRunnerLimits.MaxRunnersPerUser);

        var refused = await Should.ThrowAsync<RunnerLimitReachedException>(() => Service().CreatePairingAsync(CancellationToken.None));

        refused.Limit.ShouldBe(20);
        _store.Verify(s => s.SavePairingAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APersonJustBelowTheLimit_StillGetsACode()
    {
        _store.Setup(s => s.CountActiveAsync(UserId, It.IsAny<CancellationToken>())).ReturnsAsync(AssistantRunnerLimits.MaxRunnersPerUser - 1);
        _store.Setup(s => s.SavePairingAsync(UserId, It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(DateTimeOffset.UtcNow.AddMinutes(10));

        (await Service().CreatePairingAsync(CancellationToken.None)).Code.Length.ShouldBe(9);
    }

    // ── Exchange ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ARightCode_IsExchangedForAToken_OfWhichOnlyTheHashReachesTheStore()
    {
        string tokenHash = null;

        _store.Setup(s => s.RedeemPairingAsync(AssistantRunnerCredentials.Hash("ABCDEFGH"), It.IsAny<Guid>(), "Mars's MacBook", "darwin-arm64", "0.1.0", It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((string _, Guid _, string _, string _, string _, string hash, CancellationToken _) => tokenHash = hash).ReturnsAsync((string _, Guid id, string _, string _, string _, string hash, CancellationToken _) => Record(hash) with { Id = id });

        var paired = await Service().PairAsync(Body("abcd-efgh"), "1.1.1.1", CancellationToken.None);

        paired.Token.ShouldStartWith("sqr_");
        tokenHash.ShouldBe(AssistantRunnerCredentials.Hash(paired.Token));
        tokenHash.ShouldNotContain(paired.Token);
    }

    [Fact]
    public async Task AWrongUsedOrExpiredCode_IsOneAnswer_AndCountsAsAFailure()
    {
        _store.Setup(s => s.RedeemPairingAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((AssistantRunnerRecord)null);

        for (var i = 0; i < AssistantRunnerLimits.PairingFailuresPerAddress; i++) await Should.ThrowAsync<RunnerPairingInvalidException>(() => Service().PairAsync(Body(), "9.9.9.9", CancellationToken.None));

        await Should.ThrowAsync<RunnerPairingRateLimitedException>(() => Service().PairAsync(Body(), "9.9.9.9", CancellationToken.None));
        _store.Verify(s => s.RedeemPairingAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(AssistantRunnerLimits.PairingFailuresPerAddress));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a code")]
    [InlineData("ABCD-EFG0")]
    [InlineData(null)]
    public async Task ACodeThatCannotBeOne_NeverReachesTheStore_ButStillCounts(string code)
    {
        await Should.ThrowAsync<RunnerPairingInvalidException>(() => Service().PairAsync(Body(code), "8.8.8.8", CancellationToken.None));

        _store.Verify(s => s.RedeemPairingAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        for (var i = 1; i < AssistantRunnerLimits.PairingFailuresPerAddress; i++) await Should.ThrowAsync<RunnerPairingInvalidException>(() => Service().PairAsync(Body(code), "8.8.8.8", CancellationToken.None));

        await Should.ThrowAsync<RunnerPairingRateLimitedException>(() => Service().PairAsync(Body(code), "8.8.8.8", CancellationToken.None));
    }

    [Fact]
    public async Task APairedComputer_GetsADefaultName_AndTidyTexts()
    {
        string name = null;

        _store.Setup(s => s.RedeemPairingAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((string _, Guid _, string n, string _, string _, string _, CancellationToken _) => name = n).ReturnsAsync((string _, Guid id, string _, string _, string _, string hash, CancellationToken _) => Record(hash));

        await Service().PairAsync(new PairAssistantRunnerBody { Code = "ABCD-EFGH", Name = "  \n " }, "1.1.1.1", CancellationToken.None);

        name.ShouldBe(AssistantRunnerService.DefaultName);
    }

    // ── The token ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AKnownToken_IsWhoItSays_AndIsASignOfLife()
    {
        var token = AssistantRunnerCredentials.NewRunnerToken();
        var record = Record(AssistantRunnerCredentials.Hash(token));

        _store.Setup(s => s.FindByTokenHashAsync(AssistantRunnerCredentials.Hash(token), It.IsAny<CancellationToken>())).ReturnsAsync(record);

        var identity = await Service().AuthenticateAsync(token, CancellationToken.None);

        identity.ShouldBe(new AssistantRunnerIdentity(record.Id, UserId, "Mars's MacBook"));
        _store.Verify(s => s.TouchAsync(record.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARevokedComputersToken_SaysSo_AndIsNoSignOfLife()
    {
        var token = AssistantRunnerCredentials.NewRunnerToken();

        _store.Setup(s => s.FindByTokenHashAsync(AssistantRunnerCredentials.Hash(token), It.IsAny<CancellationToken>())).ReturnsAsync(Record(AssistantRunnerCredentials.Hash(token), revoked: true));

        await Should.ThrowAsync<RunnerRevokedException>(() => Service().AuthenticateAsync(token, CancellationToken.None));

        _store.Verify(s => s.TouchAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sqt_runtokenshapedvalue")]
    [InlineData("a-jwt-or-an-api-key")]
    public async Task ATokenThatIsNotARunnerToken_IsRefused_WithoutAskingTheStore(string token)
    {
        await Should.ThrowAsync<RunnerTokenInvalidException>(() => Service().AuthenticateAsync(token, CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnUnknownToken_IsRefused()
    {
        _store.Setup(s => s.FindByTokenHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((AssistantRunnerRecord)null);

        await Should.ThrowAsync<RunnerTokenInvalidException>(() => Service().AuthenticateAsync(AssistantRunnerCredentials.NewRunnerToken(), CancellationToken.None));
    }

    [Fact]
    public async Task ARecordWhoseHashIsNotThatOfTheToken_IsRefused_EvenIfTheStoreAnswersIt()
    {
        _store.Setup(s => s.FindByTokenHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Record(AssistantRunnerCredentials.Hash("another")));

        await Should.ThrowAsync<RunnerTokenInvalidException>(() => Service().AuthenticateAsync(AssistantRunnerCredentials.NewRunnerToken(), CancellationToken.None));
    }

    // ── Presence, list, revoke ──────────────────────────────────────────────

    [Fact]
    public async Task Presence_StoresWhatTheComputerReports_AndAnswersTheOwnersName()
    {
        string stored = null;
        var identity = new AssistantRunnerIdentity(Guid.NewGuid(), UserId, "x");

        _store.Setup(s => s.UpdatePresenceAsync(identity.RunnerId, "Mars's MacBook", "darwin-arm64", "0.1.0", It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((Guid _, string _, string _, string _, string json, CancellationToken _) => stored = json).ReturnsAsync(true);

        var presence = await Service().UpdatePresenceAsync(identity, new RunnerPresenceBody { Name = "Mars's MacBook", Platform = "darwin-arm64", Version = "0.1.0", Harnesses = [new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Version = "1.5.31", Ready = true }] }, CancellationToken.None);

        presence.ShouldBeEquivalentTo(new RunnerPresenceDto { Id = identity.RunnerId, Owner = "Alice A.", Protocol = 1, MinProtocol = 1 });
        AssistantRunnerHarnesses.Find(stored, "antigravity").Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task Presence_OfARevokedComputer_IsRefused()
    {
        _store.Setup(s => s.UpdatePresenceAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<RunnerRevokedException>(() => Service().UpdatePresenceAsync(new AssistantRunnerIdentity(Guid.NewGuid(), UserId, "x"), new RunnerPresenceBody(), CancellationToken.None));
    }

    [Fact]
    public async Task List_IsTheCallersOwn_WithAClampedPage_AndTheHarnessesParsed()
    {
        var record = Record("h") with { HarnessesJson = AssistantRunnerHarnesses.Serialize([new AssistantRunnerHarnessDto { Id = "antigravity", DisplayName = "Antigravity", Ready = true }]) };

        _store.Setup(s => s.ListAsync(UserId, 3, PagedRequest.MaxTake, It.IsAny<CancellationToken>())).ReturnsAsync(new PagedResult<AssistantRunnerRecord> { Items = [record], TotalCount = 7 });

        var page = await Service().ListAsync(new ListAssistantRunnersRequest { Skip = 3, Take = 100000 }, CancellationToken.None);

        page.TotalCount.ShouldBe(7);
        page.Items.Single().Online.ShouldBeTrue();
        page.Items.Single().Harnesses.Single().Id.ShouldBe("antigravity");
    }

    [Fact]
    public async Task Revoke_OfAnotherPersonsComputer_IsNotFound()
    {
        var id = Guid.NewGuid();

        _store.Setup(s => s.RevokeAsync(id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<RunnerNotFoundException>(() => Service().RevokeAsync(new DeleteAssistantRunnerCommand { RunnerId = id }, CancellationToken.None));
    }

    [Fact]
    public async Task Revoke_OfTheCallersOwn_Revokes()
    {
        var id = Guid.NewGuid();

        _store.Setup(s => s.RevokeAsync(id, UserId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Service().RevokeAsync(new DeleteAssistantRunnerCommand { RunnerId = id }, CancellationToken.None);

        _store.Verify(s => s.RevokeAsync(id, UserId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
