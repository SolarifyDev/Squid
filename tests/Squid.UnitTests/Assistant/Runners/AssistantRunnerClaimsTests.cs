using System.Linq;
using System.Security.Claims;
using Squid.Api.Authentication.AssistantRunner;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Constants;

namespace Squid.UnitTests.Assistant.Runners;

/// <summary>The two runner identities carry only what the protocol and /mcp read; neither is a user, a session or an API key, and one is never read as the other.</summary>
public class AssistantRunnerClaimsTests
{
    private static readonly AssistantRunnerIdentity Runner = new(Guid.NewGuid(), 42, "Mars's MacBook");
    private static readonly AssistantRunIdentity Run = new(Guid.NewGuid(), Guid.NewGuid(), 3, 42, 7, Guid.NewGuid(), "antigravity");

    [Fact]
    public void ARunnerIdentity_RoundTrips_AndIsNeitherAUserNorARunToken()
    {
        var principal = AssistantRunnerClaims.ForRunner(Runner);

        AssistantRunnerClaims.RunnerOf(principal).ShouldBe(Runner);
        AssistantRunnerClaims.RunOf(principal).ShouldBeNull();
        principal.Identity!.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.AssistantRunnerTokenScheme);
        principal.Identity.IsAuthenticated.ShouldBeTrue();
        principal.FindFirst(ClaimTypes.NameIdentifier).ShouldBeNull("nothing that reads the current user may take it for one");
    }

    [Fact]
    public void ARunIdentity_RoundTrips_AndIsNeitherAUserNorARunnerToken()
    {
        var principal = AssistantRunnerClaims.ForRun(Run);

        AssistantRunnerClaims.RunOf(principal).ShouldBe(Run);
        AssistantRunnerClaims.RunnerOf(principal).ShouldBeNull();
        principal.Identity!.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.AssistantRunTokenScheme);
        principal.FindFirst(ClaimTypes.NameIdentifier).ShouldBeNull();
        principal.Identity.AuthenticationType.ShouldNotBe(AuthenticationSchemeConstants.JwtSessionAuthenticationType);
        principal.Identity.AuthenticationType.ShouldNotBe(AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
    }

    [Fact]
    public void ClaimsOfAnotherKindOfIdentity_AreNeverRead_EvenWithTheSameClaimTypes()
    {
        var forged = new ClaimsPrincipal(new ClaimsIdentity(AssistantRunnerClaims.ForRun(Run).Claims, AuthenticationSchemeConstants.JwtSessionAuthenticationType));
        var unauthenticated = new ClaimsPrincipal(new ClaimsIdentity(AssistantRunnerClaims.ForRun(Run).Claims));

        AssistantRunnerClaims.RunOf(forged).ShouldBeNull();
        AssistantRunnerClaims.RunOf(unauthenticated).ShouldBeNull();
        AssistantRunnerClaims.RunnerOf(new ClaimsPrincipal(new ClaimsIdentity(AssistantRunnerClaims.ForRunner(Runner).Claims, "ApiKey"))).ShouldBeNull();
        AssistantRunnerClaims.RunOf(null).ShouldBeNull();
        AssistantRunnerClaims.RunnerOf(null).ShouldBeNull();
    }

    [Fact]
    public void AMergedPrincipal_ThatAlsoCarriesAnotherCredential_StillYieldsTheRunIdentity()
    {
        var merged = new ClaimsPrincipal([new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "999")], "ApiKey"), AssistantRunnerClaims.ForRun(Run).Identities.Single()]);

        AssistantRunnerClaims.RunOf(merged)!.UserId.ShouldBe(42, "the run's user comes from the server's record of the run, never from another credential on the request");
    }

    [Fact]
    public void ARunIdentityMissingAClaim_IsNone()
    {
        var incomplete = new ClaimsPrincipal(new ClaimsIdentity(AssistantRunnerClaims.ForRun(Run).Claims.Where(c => c.Type != AssistantRunnerClaims.RunAttempt), AuthenticationSchemeConstants.AssistantRunTokenScheme));

        AssistantRunnerClaims.RunOf(incomplete).ShouldBeNull();
    }
}
