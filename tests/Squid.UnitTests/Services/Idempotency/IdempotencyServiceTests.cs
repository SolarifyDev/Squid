using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Idempotency;
using Squid.Message.Commands.Account;
using Squid.Message.Contracts;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Events;
using Squid.Message.Models.Idempotency;

namespace Squid.UnitTests.Services.Idempotency;

public class IdempotencyServiceTests
{
    private const int UserId = 42;
    private const int ApiKeyId = 17;

    private readonly Mock<IAgentCallContext> _callContext = new();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IRequestProvenanceAccessor> _provenance = new();
    private readonly Mock<IIdempotencyStore> _store = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly IdempotencySetting _setting = new();

    public IdempotencyServiceTests()
    {
        _currentUser.Setup(u => u.Id).Returns(UserId);
        _provenance.Setup(p => p.Current).Returns(new RequestProvenance(EventIdentityEstablishedWith.ApiKey, ApiKeyId, null));
        _unitOfWork.SetupProperty(u => u.ShouldSaveChanges);
    }

    [Fact]
    public async Task WithoutAKey_NothingIsReserved()
    {
        (await Service().BeginAsync(new SpacedCommand(), CancellationToken.None)).ShouldBeNull();

        _store.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("comma,separated")]
    [InlineData("slash/")]
    [InlineData("ünicode")]
    public async Task MalformedKey_IsRefused_BeforeAnythingIsReserved(string key)
    {
        WithKey(key);

        await Should.ThrowAsync<IdempotencyKeyInvalidException>(() => Service().BeginAsync(new SpacedCommand(), CancellationToken.None));

        _store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task KeyLongerThan128_IsRefused_And128IsAccepted()
    {
        WithKey(new string('a', 129));
        await Should.ThrowAsync<IdempotencyKeyInvalidException>(() => Service().BeginAsync(new SpacedCommand(), CancellationToken.None));

        WithKey(new string('a', 127) + ":");
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.Acquired, 1));
        (await Service().BeginAsync(new SpacedCommand(), CancellationToken.None)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(UserId, true)]
    public async Task AnonymousOrInternalCaller_IsNotHonoured(int? userId, bool isInternal)
    {
        WithKey("k-1");
        _currentUser.Setup(u => u.Id).Returns(userId);
        _currentUser.Setup(u => u.IsInternal).Returns(isInternal);

        (await Service().BeginAsync(new SpacedCommand(), CancellationToken.None)).ShouldBeNull();

        _store.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(EventIdentityEstablishedWith.ApiKey, ApiKeyId, 5, ApiKeyId, 5)]
    [InlineData(EventIdentityEstablishedWith.SessionCookie, null, null, 0, 0)]
    public async Task Claim_IsScopedByUserApiKeySpaceAndMessageType(EventIdentityEstablishedWith establishedWith, int? apiKeyId, int? spaceId, int expectedApiKeyId, int expectedSpaceId)
    {
        WithKey("k-1");
        _provenance.Setup(p => p.Current).Returns(new RequestProvenance(establishedWith, apiKeyId, null));
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.Acquired, 3));

        await Service().BeginAsync(new SpacedCommand { SpaceId = spaceId }, CancellationToken.None);

        _store.Verify(s => s.ReserveAsync(It.Is<IdempotencyClaim>(c => c.UserId == UserId && c.ApiKeyId == expectedApiKeyId && c.SpaceId == expectedSpaceId && c.MessageType == typeof(SpacedCommand).FullName && c.Key == "k-1" && c.RequestHash.Length == 64), _setting.LockTimeout, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Acquired_GivesATicketForTheRecord()
    {
        WithKey("k-1");
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.Acquired, 11));

        (await Service().BeginAsync(new SpacedCommand(), CancellationToken.None)).ShouldBe(new IdempotencyTicket(11));
    }

    [Fact]
    public async Task Reused_IsRefused()
    {
        WithKey("k-1");
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.Reused, 11));

        await Should.ThrowAsync<IdempotencyKeyReusedException>(() => Service().BeginAsync(new SpacedCommand(), CancellationToken.None));
    }

    [Fact]
    public async Task InFlight_IsAConflictToRetry()
    {
        WithKey("k-1");
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.InFlight, 11));

        await Should.ThrowAsync<IdempotentRequestInFlightException>(() => Service().BeginAsync(new SpacedCommand(), CancellationToken.None));
    }

    [Fact]
    public async Task Replay_AnswersTheStoredResponse_AndMarksTheCallReplayed()
    {
        WithKey("k-1");
        var stored = new CreateApiKeyResponse { Data = new CreateApiKeyResponseData { Id = 5, Description = "ci" } };
        Reserves(new IdempotencyReservation(IdempotencyReservationOutcome.Replay, 11, IdempotencyJson.TypeName(stored.GetType()), IdempotencyJson.SerializeResponse(stored)));

        var replay = await Should.ThrowAsync<IdempotentReplayException>(() => Service().BeginAsync(new SpacedCommand(), CancellationToken.None));

        var response = replay.Response.ShouldBeOfType<CreateApiKeyResponse>();
        response.Data.Id.ShouldBe(5);
        response.Data.Description.ShouldBe("ci");
        _callContext.Verify(c => c.MarkReplayed(It.IsAny<object>()), Times.Once);
    }

    [Fact]
    public async Task Complete_StoresTheResponseWithoutItsSecrets_AndSavesTogetherWithTheCommandsWrites()
    {
        string storedJson = null;
        _store.Setup(s => s.Complete(11, It.IsAny<string>(), It.IsAny<string>())).Callback<long, string, string>((_, _, json) => storedJson = json);
        _unitOfWork.Object.ShouldSaveChanges = true;

        await Service().CompleteAsync(new IdempotencyTicket(11), new CreateApiKeyResponse { Data = new CreateApiKeyResponseData { Id = 5, ApiKey = "API-RAWSECRET", Description = "ci" } }, CancellationToken.None);

        storedJson.ShouldNotContain("API-RAWSECRET");
        storedJson.ShouldContain("\"description\":\"ci\"");
        _store.Verify(s => s.Complete(11, IdempotencyJson.TypeName(typeof(CreateApiKeyResponse)), It.IsAny<string>()));
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Object.ShouldSaveChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task Complete_SavesEvenWhenTheCallerHasGoneAway_SinceTheHandlerAlreadyRan()
    {
        using var disconnected = new CancellationTokenSource();
        disconnected.Cancel();

        await Service().CompleteAsync(new IdempotencyTicket(11), new CreateApiKeyResponse(), disconnected.Token);

        _unitOfWork.Verify(u => u.SaveChangesAsync(CancellationToken.None), Times.Once, "a client disconnect after the handler committed must not cost the call its key");
    }

    [Fact]
    public async Task Abandon_ReleasesTheRecord_AndNeverThrows()
    {
        _store.Setup(s => s.ReleaseAsync(new IdempotencyTicket(11, null, null), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("database down"));

        await Service().AbandonAsync(new IdempotencyTicket(11));

        _store.Verify(s => s.ReleaseAsync(new IdempotencyTicket(11, null, null), CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task Purge_UsesTheRetentionPeriod()
    {
        _store.Setup(s => s.PurgeAsync(TimeSpan.FromHours(24), It.IsAny<CancellationToken>())).ReturnsAsync(3);

        (await Service().PurgeAsync(CancellationToken.None)).ShouldBe(3);
    }

    private IdempotencyService Service() => new(_callContext.Object, new IdempotencyClaims(_currentUser.Object, _provenance.Object, new IdempotencyRequestHash(new JwtSymmetricKeySetting(Configuration()))), _store.Object, _unitOfWork.Object, _setting);

    private void WithKey(string key) => _callContext.Setup(c => c.CredentialsFor(It.IsAny<object>())).Returns(new AgentCallCredentials(key));

    private void Reserves(IdempotencyReservation reservation) => _store.Setup(s => s.ReserveAsync(It.IsAny<IdempotencyClaim>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(reservation);

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "unit-test-jwt-key" }).Build();

    private sealed class SpacedCommand : Mediator.Net.Contracts.ICommand, ISpaceScoped
    {
        public int? SpaceId { get; set; }
    }
}
