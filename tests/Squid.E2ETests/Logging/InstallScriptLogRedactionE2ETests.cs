using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Logging;

/// <summary>Install script endpoints that hand out bootstrap keys are disabled.</summary>
[Trait("Category", "E2E")]
public class InstallScriptLogRedactionE2ETests : IClassFixture<ApiHostE2EFixture<InstallScriptLogRedactionE2ETests>>
{
    private readonly ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> _fixture;

    public InstallScriptLogRedactionE2ETests(ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> fixture) => _fixture = fixture;

    [Fact]
    public void BootstrapKeyInstallScriptRoutes_AreNotRegistered()
    {
        var routes = _fixture.ControllerEndpoints().OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();

        routes.ShouldNotContain("api/machines/generate-tentacle-install-script");
        routes.ShouldNotContain("api/machines/generate-kubernetes-agent-install-script");
    }
}
