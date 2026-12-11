using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Identity;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Identity;

public sealed class RequestProvenanceTests
{
    private const int JwtUserId = 11;
    private const int KeyOwnerId = 22;
    private const int KeyId = 33;
    private const string Client = "squid-cli/2.1 (darwin)";

    // What JwtBearer stamps on the identities it creates when TokenValidationParameters.AuthenticationType is not set.
    private const string JwtAuthenticationType = "AuthenticationTypes.Federation";

    public enum Caller
    {
        NoHttpContextAccessor,
        NoHttpContext,
        Anonymous,
        Jwt,
        ApiKey,
        ApiKeyWithoutKeyIdClaim,
        JwtAndApiKey
    }

    [Theory]
    [InlineData(Caller.NoHttpContextAccessor, EventIdentityEstablishedWith.Server, null, null, null)]
    [InlineData(Caller.NoHttpContext, EventIdentityEstablishedWith.Server, null, null, null)]
    [InlineData(Caller.Anonymous, EventIdentityEstablishedWith.Server, null, Client, null)]
    [InlineData(Caller.Jwt, EventIdentityEstablishedWith.SessionCookie, null, Client, JwtUserId)]
    [InlineData(Caller.ApiKey, EventIdentityEstablishedWith.ApiKey, KeyId, Client, KeyOwnerId)]
    [InlineData(Caller.ApiKeyWithoutKeyIdClaim, EventIdentityEstablishedWith.ApiKey, null, Client, KeyOwnerId)]
    [InlineData(Caller.JwtAndApiKey, EventIdentityEstablishedWith.ApiKey, KeyId, Client, KeyOwnerId)]
    public void Current_ReportsTheCredentialOfTheActorApiUserResolves(Caller caller, EventIdentityEstablishedWith establishedWith, int? apiKeyId, string userAgent, int? actorId)
    {
        var accessor = AccessorFor(caller);

        var provenance = new HttpRequestProvenanceAccessor(accessor).Current;

        provenance.ShouldBe(new RequestProvenance(establishedWith, apiKeyId, userAgent));

        if (accessor != null) new ApiUser(accessor).Id.ShouldBe(actorId, customMessage: "provenance must describe the same identity ICurrentUser takes the actor from");
    }

    [Theory]
    [InlineData(null, CallerOrigin.None)]
    [InlineData(nameof(ApiKeyKind.User), CallerOrigin.None)]
    [InlineData(nameof(ApiKeyKind.AiAgent), CallerOrigin.AiAgentKey)]
    public void Current_RecordsTheCallerOrigin(string keyKind, CallerOrigin expected)
    {
        var identity = ApiKeyIdentity(withKeyId: true);

        if (keyKind != null) identity.AddClaim(new Claim(SquidClaimTypes.ApiKeyKind, keyKind));

        new HttpRequestProvenanceAccessor(Accessor(Request(new ClaimsPrincipal(identity)))).Current.Origin.ShouldBe(expected);
    }

    [Fact]
    public void Server_HasNoCallerOrigin()
    {
        RequestProvenance.Server.Origin.ShouldBe(CallerOrigin.None);
    }

    [Fact]
    public void Current_SanitizesTheUserAgent()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "evil\r\nX-Injected: 1";

        new HttpRequestProvenanceAccessor(Accessor(context)).Current.UserAgent.ShouldBe("evilX-Injected: 1");
    }

    [Fact]
    public void ApiKeyIdClaimType_IsPinned()
    {
        // Read back from principals issued by the API-key handler; renaming it silently drops the key id from every audit event.
        SquidClaimTypes.ApiKeyId.ShouldBe("squid:api_key_id");
    }

    private static IHttpContextAccessor AccessorFor(Caller caller) => caller switch
    {
        Caller.NoHttpContextAccessor => null,
        Caller.NoHttpContext => Accessor(null),
        Caller.Anonymous => Accessor(Request(new ClaimsPrincipal(new ClaimsIdentity()))),
        Caller.Jwt => Accessor(Request(new ClaimsPrincipal(JwtIdentity()))),
        Caller.ApiKey => Accessor(Request(new ClaimsPrincipal(ApiKeyIdentity(withKeyId: true)))),
        Caller.ApiKeyWithoutKeyIdClaim => Accessor(Request(new ClaimsPrincipal(ApiKeyIdentity(withKeyId: false)))),
        Caller.JwtAndApiKey => Accessor(Request(new ClaimsPrincipal(new[] { ApiKeyIdentity(withKeyId: true), JwtIdentity() }))),
        _ => throw new ArgumentOutOfRangeException(nameof(caller))
    };

    // The authorization policy evaluator merges each later scheme's identities in FRONT of the earlier ones, so with [JwtBearer, ApiKey]
    // and both valid the API key identity comes first. ApiAuthenticationE2ETests proves this ordering against the real pipeline.
    private static ClaimsIdentity JwtIdentity() => new(new[] { new Claim(ClaimTypes.NameIdentifier, JwtUserId.ToString()), new Claim(ClaimTypes.Name, "jwt-user") }, JwtAuthenticationType);

    private static ClaimsIdentity ApiKeyIdentity(bool withKeyId)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, KeyOwnerId.ToString()), new(ClaimTypes.Name, "key-owner") };

        if (withKeyId) claims.Add(new Claim(SquidClaimTypes.ApiKeyId, KeyId.ToString()));

        return new ClaimsIdentity(claims, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
    }

    private static HttpContext Request(ClaimsPrincipal user)
    {
        var context = new DefaultHttpContext { User = user };
        context.Request.Headers.UserAgent = Client;

        return context;
    }

    private static IHttpContextAccessor Accessor(HttpContext context)
    {
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(context);

        return accessor.Object;
    }
}
