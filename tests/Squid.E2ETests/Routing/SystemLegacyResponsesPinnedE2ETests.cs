using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>Bootstrap API key rotation is disabled with the other key management routes.</summary>
[Trait("Category", "E2E")]
public class SystemLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests> _fixture;

    public SystemLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests> fixture) => _fixture = fixture;

    [Fact]
    public void BootstrapKeyRotationRoutes_AreNotRegistered()
    {
        var routes = _fixture.ControllerEndpoints().OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();

        routes.ShouldNotContain("system/bootstrap-keys/rotate");
        routes.ShouldNotContain("api/v2/bootstrap-keys/rotation");
    }
}
