using System.Linq;
using System.Security.Claims;
using Squid.Api.Authentication.AssistantRunner;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Constants;

namespace Squid.UnitTests.Assistant.Runners;

/// <summary>A runner token's identity carries only what the runner protocol reads; it is neither a user, a session nor an API key, and no other identity is ever read as one.</summary>
public class AssistantRunnerClaimsTests
{
    private static readonly AssistantRunnerIdentity Runner = new(Guid.NewGuid(), 42, "Mars's MacBook");

    [Fact]
    public void ARunnerIdentity_RoundTrips_AndIsNotAUser()
    {
        var principal = AssistantRunnerClaims.ForRunner(Runner);

        AssistantRunnerClaims.RunnerOf(principal).ShouldBe(Runner);
        principal.Identity!.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.AssistantRunnerTokenScheme);
        principal.Identity.AuthenticationType.ShouldNotBe(AuthenticationSchemeConstants.JwtSessionAuthenticationType);
        principal.Identity.AuthenticationType.ShouldNotBe(AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);
        principal.Identity.IsAuthenticated.ShouldBeTrue();
        principal.FindFirst(ClaimTypes.NameIdentifier).ShouldBeNull("nothing that reads the current user may take it for one");
    }

    [Fact]
    public void ClaimsOfAnotherKindOfIdentity_AreNeverRead_EvenWithTheSameClaimTypes()
    {
        var claims = AssistantRunnerClaims.ForRunner(Runner).Claims.ToList();

        AssistantRunnerClaims.RunnerOf(new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"))).ShouldBeNull();
        AssistantRunnerClaims.RunnerOf(new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationSchemeConstants.JwtSessionAuthenticationType))).ShouldBeNull();
        AssistantRunnerClaims.RunnerOf(new ClaimsPrincipal(new ClaimsIdentity(claims))).ShouldBeNull("an identity that never authenticated");
        AssistantRunnerClaims.RunnerOf(null).ShouldBeNull();
    }

    [Fact]
    public void AMergedPrincipal_ThatAlsoCarriesAnotherCredential_StillYieldsTheRunnersIdentity_NotTheOtherOnes()
    {
        var merged = new ClaimsPrincipal([new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "999")], "ApiKey"), AssistantRunnerClaims.ForRunner(Runner).Identities.Single()]);

        AssistantRunnerClaims.RunnerOf(merged)!.UserId.ShouldBe(42);
    }

    [Fact]
    public void AnIdentityMissingAClaim_IsNone()
    {
        var incomplete = new ClaimsPrincipal(new ClaimsIdentity(AssistantRunnerClaims.ForRunner(Runner).Claims.Where(c => c.Type != AssistantRunnerClaims.RunnerUserId), AuthenticationSchemeConstants.AssistantRunnerTokenScheme));

        AssistantRunnerClaims.RunnerOf(incomplete).ShouldBeNull();
    }
}
