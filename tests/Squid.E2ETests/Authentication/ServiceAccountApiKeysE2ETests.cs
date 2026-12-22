using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>Account API key management and user creation routes are intentionally disabled.</summary>
[Trait("Category", "E2E")]
public class ServiceAccountApiKeysE2ETests : IClassFixture<ApiHostE2EFixture<ServiceAccountApiKeysE2ETests>>
{
    private static readonly (string Method, string Path)[] DisabledRoutes =
    [
        ("GET", "auth/api-keys"),
        ("POST", "auth/api-keys"),
        ("DELETE", "auth/api-keys/{apiKeyId:int}"),
        ("GET", "api/v2/users/{userId:int}/api-keys"),
        ("GET", "api/v2/users/me/api-keys"),
        ("POST", "api/v2/users/{userId:int}/api-keys"),
        ("POST", "api/v2/users/me/api-keys"),
        ("DELETE", "api/v2/users/{userId:int}/api-keys/{id:int}"),
        ("DELETE", "api/v2/users/me/api-keys/{id:int}"),
        ("GET", "api/v2/api-keys"),
        ("POST", "api/v2/users"),
        ("POST", "api/users/create")
    ];

    private readonly ApiHostE2EFixture<ServiceAccountApiKeysE2ETests> _fixture;

    public ServiceAccountApiKeysE2ETests(ApiHostE2EFixture<ServiceAccountApiKeysE2ETests> fixture) => _fixture = fixture;

    [Fact]
    public void UserCreationAndApiKeyManagementRoutes_AreNotRegistered()
    {
        var hosted = _fixture.ControllerEndpoints()
            .Select(e => (Method: e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single(), Path: e.RoutePattern.RawText))
            .ToHashSet();

        foreach (var route in DisabledRoutes)
            hosted.ShouldNotContain(route, $"{route.Method} /{route.Path} must stay disabled");
    }
}
