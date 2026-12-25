using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Events;

public sealed class EventFactoryTests
{
    private static readonly RecordEventRequest Request = new() { Category = EventCategory.DocumentModified, SpaceId = 1 };

    [Theory]
    [InlineData(EventIdentityEstablishedWith.Server, null, null)]
    [InlineData(EventIdentityEstablishedWith.SessionCookie, null, "Mozilla/5.0")]
    [InlineData(EventIdentityEstablishedWith.ApiKey, 42, "squid-cli/2.1")]
    [InlineData(EventIdentityEstablishedWith.Cli, null, "octo/9")]
    public void Build_RecordsTheProvenanceItIsGiven(EventIdentityEstablishedWith establishedWith, int? apiKeyId, string userAgent)
    {
        var @event = EventFactory.Build(Request, ActingUser(7, "alice"), new RequestProvenance(establishedWith, apiKeyId, userAgent));

        @event.EstablishedWith.ShouldBe(establishedWith);
        @event.ApiKeyId.ShouldBe(apiKeyId);
        @event.UserAgent.ShouldBe(userAgent);
        @event.UserId.ShouldBe(7);
        @event.Username.ShouldBe("alice");
    }

    [Theory]
    [InlineData(CallerOrigin.None)]
    [InlineData(CallerOrigin.AiAgentKey)]
    [InlineData(CallerOrigin.Mcp)]
    [InlineData(CallerOrigin.Assistant)]
    public void Build_RecordsTheCallerOrigin(CallerOrigin origin)
    {
        var provenance = new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 42, "agent/1.0") { Origin = origin };

        EventFactory.Build(Request, ActingUser(7, "alice"), provenance).Origin.ShouldBe(origin);
    }

    [Fact]
    public void Build_OnServer_RecordsNoAgentOrigin()
    {
        EventFactory.Build(Request, new InternalUser(), RequestProvenance.Server).Origin.ShouldBe(CallerOrigin.None);
    }

    [Fact]
    public void Build_InternalUserOnServer_IsAttributedToSystem()
    {
        var @event = EventFactory.Build(Request, new InternalUser(), RequestProvenance.Server);

        @event.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.Server);
        @event.ApiKeyId.ShouldBeNull();
        @event.UserAgent.ShouldBeNull();
        @event.UserId.ShouldBeNull();
        @event.Username.ShouldBe("system");
    }

    [Fact]
    public void Build_AnonymousHttpUser_FallsBackToRequestActor()
    {
        var anonymousHttpUser = new Mock<ICurrentUser>();
        anonymousHttpUser.Setup(u => u.IsInternal).Returns(false);
        anonymousHttpUser.Setup(u => u.Id).Returns((int?)null);
        anonymousHttpUser.Setup(u => u.Name).Returns((string)null);

        var request = new RecordEventRequest
        {
            Category = EventCategory.UserTwoFactorEnrolled,
            SpaceId = 0,
            DocumentId = 7,
            ActorUserId = 7,
            ActorUsername = "alice"
        };

        var provenance = new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 12, "browser") { Origin = CallerOrigin.AiAgentKey };
        var @event = EventFactory.Build(request, anonymousHttpUser.Object, provenance);

        @event.UserId.ShouldBe(7);
        @event.Username.ShouldBe("alice");
        @event.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.Server);
        @event.ApiKeyId.ShouldBeNull();
        @event.Origin.ShouldBe(CallerOrigin.None);
        @event.UserAgent.ShouldBe("browser");
    }

    [Fact]
    public void Build_AuthenticatedUser_PrefersCurrentUserOverRequestActor()
    {
        var request = new RecordEventRequest
        {
            Category = EventCategory.UserTwoFactorEnrolled,
            SpaceId = 0,
            ActorUserId = 99,
            ActorUsername = "spoofed"
        };

        var provenance = new RequestProvenance(EventIdentityEstablishedWith.SessionCookie, null, "browser");
        var @event = EventFactory.Build(request, ActingUser(7, "alice"), provenance);

        @event.UserId.ShouldBe(7);
        @event.Username.ShouldBe("alice");
        @event.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.SessionCookie);
        @event.UserAgent.ShouldBe("browser");
    }

    [Theory]
    [InlineData(EventIdentityEstablishedWith.ApiKey, 12, CallerOrigin.AiAgentKey)]
    [InlineData(EventIdentityEstablishedWith.SessionCookie, null, CallerOrigin.None)]
    [InlineData(EventIdentityEstablishedWith.Server, null, CallerOrigin.None)]
    public void Build_SignInChallenge_UsesOnlyTheVerifiedActorAndTheRequestUserAgent(
        EventIdentityEstablishedWith method, int? keyId, CallerOrigin origin)
    {
        var request = new RecordEventRequest
        {
            Category = EventCategory.UserTwoFactorEnrolled,
            SpaceId = 0,
            DocumentId = 42,
            ActorUserId = 42,
            ActorUsername = "bob",
            PreferRequestActor = true
        };

        var provenance = new RequestProvenance(method, keyId, "browser") { Origin = origin };
        var currentUser = method == EventIdentityEstablishedWith.Server ? null : ActingUser(7, "alice");
        var @event = EventFactory.Build(request, currentUser, provenance);

        @event.UserId.ShouldBe(42);
        @event.Username.ShouldBe("bob");
        @event.ApiKeyId.ShouldBeNull();
        @event.Origin.ShouldBe(CallerOrigin.None);
        @event.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.SignInChallenge);
        @event.UserAgent.ShouldBe("browser");
    }

    [Fact]
    public void Build_AuthenticatedUserWithBlankName_DoesNotMixCurrentUserIdWithRequestActorName()
    {
        var request = new RecordEventRequest
        {
            Category = EventCategory.UserTwoFactorEnrolled,
            SpaceId = 0,
            ActorUserId = 99,
            ActorUsername = "other-user"
        };

        var @event = EventFactory.Build(request, ActingUser(7, ""), RequestProvenance.Server);

        @event.UserId.ShouldBe(7);
        @event.Username.ShouldBe("system");
    }

    private static ICurrentUser ActingUser(int id, string name)
    {
        var user = new Mock<ICurrentUser>();
        user.Setup(u => u.Id).Returns(id);
        user.Setup(u => u.Name).Returns(name);

        return user.Object;
    }
}
