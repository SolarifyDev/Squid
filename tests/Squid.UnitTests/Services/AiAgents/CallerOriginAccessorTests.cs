using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.AiAgents;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Services.AiAgents;

public sealed class CallerOriginAccessorTests
{
    private const string JwtAuthenticationType = AuthenticationSchemeConstants.JwtSessionAuthenticationType;

    public enum Caller
    {
        NoHttpContextAccessor,
        NoHttpContext,
        Anonymous,
        Jwt,
        UserKey,
        BootstrapKey,
        AiAgentKey,
        KeyWithoutKindClaim,
        JwtAndUserKey,
        JwtAndAiAgentKey,
        JwtBehindAUserKey,
        JwtCarryingAnAiAgentKindClaim,
        McpEntryWithUserKey,
        AssistantEntryWithJwt,
        NoneEntryWithAiAgentKey,
        PackageUploadTicket,
        TargetEnrollmentTicket,
        UnknownFutureScheme,
        SecondJwtBearerSchemeWithDefaults
    }

    [Theory]
    [InlineData(Caller.NoHttpContextAccessor, CallerOrigin.None)]
    [InlineData(Caller.NoHttpContext, CallerOrigin.None)]
    [InlineData(Caller.Anonymous, CallerOrigin.None)]
    [InlineData(Caller.Jwt, CallerOrigin.None)]
    [InlineData(Caller.UserKey, CallerOrigin.None)]
    [InlineData(Caller.BootstrapKey, CallerOrigin.None)]
    [InlineData(Caller.AiAgentKey, CallerOrigin.AiAgentKey)]
    [InlineData(Caller.KeyWithoutKindClaim, CallerOrigin.None)]
    [InlineData(Caller.JwtAndUserKey, CallerOrigin.None)]
    [InlineData(Caller.JwtAndAiAgentKey, CallerOrigin.AiAgentKey)]
    [InlineData(Caller.JwtBehindAUserKey, CallerOrigin.None)]
    [InlineData(Caller.JwtCarryingAnAiAgentKindClaim, CallerOrigin.None)]
    [InlineData(Caller.McpEntryWithUserKey, CallerOrigin.Mcp)]
    [InlineData(Caller.AssistantEntryWithJwt, CallerOrigin.Assistant)]
    [InlineData(Caller.NoneEntryWithAiAgentKey, CallerOrigin.AiAgentKey)]
    [InlineData(Caller.PackageUploadTicket, CallerOrigin.None)]
    [InlineData(Caller.TargetEnrollmentTicket, CallerOrigin.None)]
    [InlineData(Caller.UnknownFutureScheme, CallerOrigin.None)]
    public void Current_EntryFeatureFirst_ThenTheKindOfThePrimaryApiKey_ElseNone(Caller caller, CallerOrigin expected)
    {
        var accessor = new HttpCallerOriginAccessor(AccessorFor(caller));

        accessor.Current.ShouldBe(expected);
        accessor.IsAiAgent.ShouldBe(expected != CallerOrigin.None);
    }

    [Theory]
    [InlineData(Caller.NoHttpContextAccessor, false)]
    [InlineData(Caller.NoHttpContext, false)]
    [InlineData(Caller.Anonymous, false)]
    [InlineData(Caller.Jwt, true)]
    [InlineData(Caller.UserKey, false)]
    [InlineData(Caller.BootstrapKey, false)]
    [InlineData(Caller.AiAgentKey, false)]
    [InlineData(Caller.KeyWithoutKindClaim, false)]
    [InlineData(Caller.JwtAndUserKey, false)]
    [InlineData(Caller.JwtAndAiAgentKey, false)]
    [InlineData(Caller.JwtBehindAUserKey, false)]
    [InlineData(Caller.JwtCarryingAnAiAgentKindClaim, true)]
    [InlineData(Caller.McpEntryWithUserKey, false)]
    [InlineData(Caller.AssistantEntryWithJwt, false)]
    [InlineData(Caller.NoneEntryWithAiAgentKey, false)]
    [InlineData(Caller.PackageUploadTicket, false)]
    [InlineData(Caller.TargetEnrollmentTicket, false)]
    [InlineData(Caller.UnknownFutureScheme, false)]
    [InlineData(Caller.SecondJwtBearerSchemeWithDefaults, false)]
    public void IsInteractiveSession_OnlyForAJwtSession_WithNoApiKeyAnywhere_AndNoAiAgentEntry(Caller caller, bool expected)
    {
        new HttpCallerOriginAccessor(AccessorFor(caller)).IsInteractiveSession.ShouldBe(expected);
    }

    [Fact]
    public void InteractiveSessionAuthenticationType_IsPinned()
    {
        // The allowlisted value, also set on the bearer validation parameters: renaming it silently demotes every signed-in person to "not interactive".
        AuthenticationSchemeConstants.JwtSessionAuthenticationType.ShouldBe("SquidJwtSession");
    }

    [Theory]
    [InlineData(CallerOrigin.None, 0)]
    [InlineData(CallerOrigin.AiAgentKey, 1)]
    [InlineData(CallerOrigin.Mcp, 2)]
    [InlineData(CallerOrigin.Assistant, 3)]
    public void Origin_PersistedValues_ArePinned(CallerOrigin origin, short stored)
    {
        ((short)origin).ShouldBe(stored, "event.origin stores these values; renumbering rewrites the meaning of every recorded event");
    }

    private static IHttpContextAccessor AccessorFor(Caller caller) => caller switch
    {
        Caller.NoHttpContextAccessor => null,
        Caller.NoHttpContext => Accessor(null),
        Caller.Anonymous => Accessor(Request(new ClaimsIdentity())),
        Caller.Jwt => Accessor(Request(JwtIdentity())),
        Caller.UserKey => Accessor(Request(KeyIdentity(nameof(ApiKeyKind.User)))),
        Caller.BootstrapKey => Accessor(Request(KeyIdentity(nameof(ApiKeyKind.Bootstrap)))),
        Caller.AiAgentKey => Accessor(Request(KeyIdentity(nameof(ApiKeyKind.AiAgent)))),
        Caller.KeyWithoutKindClaim => Accessor(Request(KeyIdentity(null))),
        Caller.JwtAndUserKey => Accessor(Request(KeyIdentity(nameof(ApiKeyKind.User)), JwtIdentity())),
        Caller.JwtAndAiAgentKey => Accessor(Request(KeyIdentity(nameof(ApiKeyKind.AiAgent)), JwtIdentity())),
        Caller.JwtBehindAUserKey => Accessor(Request(JwtIdentity(), KeyIdentity(nameof(ApiKeyKind.User)))),
        Caller.JwtCarryingAnAiAgentKindClaim =>Accessor(Request(JwtIdentity(new Claim(SquidClaimTypes.ApiKeyKind, nameof(ApiKeyKind.AiAgent))))),
        Caller.McpEntryWithUserKey => Accessor(WithEntry(Request(KeyIdentity(nameof(ApiKeyKind.User))), CallerOrigin.Mcp)),
        Caller.AssistantEntryWithJwt => Accessor(WithEntry(Request(JwtIdentity()), CallerOrigin.Assistant)),
        Caller.NoneEntryWithAiAgentKey => Accessor(WithEntry(Request(KeyIdentity(nameof(ApiKeyKind.AiAgent))), CallerOrigin.None)),
        // A one-time upload URL authenticates the caller it was issued to for one upload: never a session, and not an AI agent's key (the gate decided at issue).
        Caller.PackageUploadTicket => Accessor(Request(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "11")], AuthenticationSchemeConstants.PackageUploadTicketScheme))),
        Caller.TargetEnrollmentTicket => Accessor(Request(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "11")], AuthenticationSchemeConstants.TargetEnrollmentTicketScheme))),
        // The regression the allowlist exists for: a scheme added tomorrow must not inherit what only a person's sign-in may do.
        Caller.UnknownFutureScheme => Accessor(Request(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "11")], "SomeFutureScheme"))),
        // Another JwtBearer scheme with default parameters stamps the library default, which must not read as the interactive login.
        Caller.SecondJwtBearerSchemeWithDefaults => Accessor(Request(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "11")], "AuthenticationTypes.Federation"))),
        _ => throw new ArgumentOutOfRangeException(nameof(caller))
    };

    private static ClaimsIdentity JwtIdentity(params Claim[] extra) => new(new[] { new Claim(ClaimTypes.NameIdentifier, "11"), new Claim(ClaimTypes.Name, "jwt-user") }.Concat(extra), JwtAuthenticationType);

    private static ClaimsIdentity KeyIdentity(string kind)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "22"), new(ClaimTypes.Name, "key-owner"), new(SquidClaimTypes.ApiKeyId, "33") };

        if (kind != null) claims.Add(new Claim(SquidClaimTypes.ApiKeyKind, kind));

        return new ClaimsIdentity(claims, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
    }

    // The authorization policy merges the later scheme (API key) in FRONT of the JWT identity, so the first identity passed is the primary one.
    private static HttpContext Request(params ClaimsIdentity[] identities) => new DefaultHttpContext { User = new ClaimsPrincipal(identities) };

    private static HttpContext WithEntry(HttpContext context, CallerOrigin origin)
    {
        context.Features.Set<IAiAgentEntryFeature>(new EntryFeature(origin));

        return context;
    }

    private static IHttpContextAccessor Accessor(HttpContext context)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(context);

        return accessor.Object;
    }

    private sealed record EntryFeature(CallerOrigin Origin) : IAiAgentEntryFeature;
}
