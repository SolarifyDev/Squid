using System.Linq;
using System.Threading;
using System.Linq.Expressions;
using MockQueryable.Moq;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Events;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Message.Models.Events;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Secrets;
using Squid.Core.Services.Secrets.Reveal;
using Squid.Core.Settings.Server;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Secrets;
using Squid.Message.Models.Events;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;

namespace Squid.UnitTests.Services.Secrets;

/// <summary>
/// <see cref="PersonRevealService"/>: an AI agent's answer has each <c>[RevealedToPerson]</c> value kept in a reveal slot for the person who owns
/// the agent's key and the link written next to it; anyone else's answer, an empty value and an answer that cannot hold one are left alone.
/// </summary>
public class PersonRevealServiceTests
{
    private readonly Mock<ICallerOriginAccessor> _origin = new();
    private readonly Mock<ISecretSlotService> _slots = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<IRequestProvenanceAccessor> _provenance = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IEventService> _events = new();
    private readonly Mock<IDryRunScope> _dryRun = new();
    private readonly List<RecordEventRequest> _recorded = [];
    private UserAccount _person = new() { Id = 41, UserName = "person" };
    private readonly List<(SecretSlotCaller Caller, SecretSlotAsk Ask, string Value)> _kept = [];

    public PersonRevealServiceTests()
    {
        _user.Setup(u => u.Id).Returns(41);
        _provenance.Setup(p => p.Current).Returns(new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 9, null));
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> where) => new[] { _person }.AsQueryable().Where(where).BuildMock());
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>((r, _) => _recorded.Add(r)).Returns(Task.CompletedTask);
        _slots.Setup(s => s.KeepForRevealAsync(It.IsAny<SecretSlotCaller>(), It.IsAny<SecretSlotAsk>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback<SecretSlotCaller, SecretSlotAsk, string, CancellationToken>((c, a, v, _) => _kept.Add((c, a, v))).ReturnsAsync(new SecretSlotDto { Id = "slot-1", Kind = SecretSlotKind.Reveal });
    }

    [Fact]
    public async Task AnAgentsAnswer_KeepsTheValueForThePerson_AndCarriesTheLink()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        var answer = Answer("raw-key");

        await Service("https://squid.example/").RevealToPersonAsync(new CreateUserApiKeyCommand(), answer, CancellationToken.None);

        answer.Data.RevealUrl.ShouldBe("https://squid.example/secrets/slot-1");
        answer.Data.ApiKey.ShouldBe("raw-key", "the answer object keeps it for the server; every answer to an agent masks it");
        _kept.Count.ShouldBe(1);
        (_kept[0].Caller, _kept[0].Value, _kept[0].Ask.Label, _kept[0].Ask.SpaceId).ShouldBe((new SecretSlotCaller(41, 9), "raw-key", "API key", 0));
        (_kept[0].Ask.Target.Message, _kept[0].Ask.Target.Field, _kept[0].Ask.Target.BodyDigest).ShouldBe((nameof(CreateUserApiKeyCommand), "/Data/ApiKey", PersonRevealService.NoBodyDigest));
        _kept[0].Ask.Target.Description.ShouldContain("Create an API key for yourself or for a service account.");
        _recorded.ShouldHaveSingleItem().Category.ShouldBe(Squid.Message.Enums.Events.EventCategory.SecretKeptForPerson);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task AnAgentCallNobodyCouldViewTheValueOf_IsRefusedBeforeAnythingIsMade(bool service, bool system, bool disabled)
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        _person = new UserAccount { Id = 41, UserName = "svc", IsService = service, IsSystem = system, IsDisabled = disabled };

        await Should.ThrowAsync<RevealNeedsAPersonException>(() => Service("").BeginAsync(new CreateUserApiKeyCommand(), CancellationToken.None));
    }

    [Fact]
    public async Task APersonsAgent_MayMakeIt_AndAPreviewOpensNoTransaction()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        _dryRun.Setup(d => d.IsMarked(It.IsAny<object>())).Returns(true);

        await Service("").BeginAsync(new CreateUserApiKeyCommand(), CancellationToken.None);

        _repository.Verify(r => r.Database, Times.Never());
    }

    [Fact]
    public async Task AnotherMessage_OrAnotherCaller_IsNeverChecked()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        _person = new UserAccount { Id = 41, IsService = true };

        await Service("").BeginAsync(new GenerateTentacleInstallScriptCommand(), CancellationToken.None);

        _origin.Setup(o => o.IsAiAgent).Returns(false);

        await Service("").BeginAsync(new CreateUserApiKeyCommand(), CancellationToken.None);
    }

    [Fact]
    public void OnlyMessagesAnsweredWithOne_CanReveal()
    {
        RevealedFields.CanBeAnsweredWithOne(typeof(CreateUserApiKeyCommand)).ShouldBeTrue();
        RevealedFields.CanBeAnsweredWithOne(typeof(GenerateTentacleInstallScriptCommand)).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutAnExternalUrl_TheLinkIsThePath()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        var answer = Answer("raw-key");

        await Service("").RevealToPersonAsync(new CreateUserApiKeyCommand(), answer, CancellationToken.None);

        answer.Data.RevealUrl.ShouldBe("/secrets/slot-1");
    }

    [Fact]
    public async Task AnyoneElsesAnswer_IsLeftExactlyAsItIs()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(false);
        var answer = Answer("raw-key");

        await Service("").RevealToPersonAsync(new CreateUserApiKeyCommand(), answer, CancellationToken.None);

        (answer.Data.ApiKey, answer.Data.RevealUrl).ShouldBe(("raw-key", null));
        _kept.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AnEmptyValue_KeepsNothing(string value)
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);

        await Service("").RevealToPersonAsync(new CreateUserApiKeyCommand(), Answer(value), CancellationToken.None);

        _kept.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACallWithoutAPerson_KeepsNothing()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        _user.Setup(u => u.Id).Returns((int?)null);

        await Service("").RevealToPersonAsync(new CreateUserApiKeyCommand(), Answer("raw-key"), CancellationToken.None);

        _kept.ShouldBeEmpty();
    }

    // An applied plan's operation data was answered by the operation's own call, which revealed it already: an object property is not followed.
    [Fact]
    public async Task AnAppliedPlansOperationData_IsNotRevealedTwice()
    {
        _origin.Setup(o => o.IsAiAgent).Returns(true);
        var applied = new ApplyPlanResultDto { Operations = [new PlanOperationResultDto { Data = Answer("raw-key").Data }] };

        await Service("").RevealToPersonAsync(new Squid.Message.Commands.Plans.ApplyPlanCommand(), applied, CancellationToken.None);

        _kept.ShouldBeEmpty();
    }

    [Fact]
    public void OnlyAnswersThatCanHoldOne_AreWalked()
    {
        RevealedFields.CanHoldOne(typeof(CreateUserApiKeyResponse)).ShouldBeTrue();
        RevealedFields.CanHoldOne(typeof(GenerateTentacleInstallScriptResponse)).ShouldBeFalse();
        RevealedFields.CanHoldOne(typeof(ApplyPlanResultDto)).ShouldBeFalse("an object property is never followed");
    }

    [Fact]
    public void FieldsInCollections_AreFound_WithTheirPaths()
    {
        var found = RevealedFields.Of(new List<CreateUserApiKeyResponseData> { new() { ApiKey = "a" }, new() { ApiKey = null }, new() { ApiKey = "c" } });

        found.Select(f => f.Path).ShouldBe(["/0/ApiKey", "/2/ApiKey"]);
    }

    private PersonRevealService Service(string externalUrl) => new(_origin.Object, new Lazy<ISecretSlotService>(() => _slots.Object), _user.Object, _provenance.Object, new ServerUrlSetting { ExternalUrl = externalUrl }, _repository.Object, new Mock<IUnitOfWork>().Object, _events.Object, _dryRun.Object);

    private static CreateUserApiKeyResponse Answer(string key) => new() { Data = new CreateUserApiKeyResponseData { Id = 3, ApiKey = key } };
}
