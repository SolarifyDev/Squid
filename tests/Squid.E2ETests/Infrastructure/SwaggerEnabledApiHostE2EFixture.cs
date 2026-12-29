using Microsoft.Extensions.Configuration;

namespace Squid.E2ETests.Infrastructure;

/// <summary>The production API host of <see cref="ApiHostE2EFixture{TTestClass}"/> with <c>Swagger:Enabled</c> set to <c>true</c>.</summary>
public class SwaggerEnabledApiHostE2EFixture<TTestClass> : ApiHostE2EFixture<TTestClass>
{
    protected override void ConfigureAppConfiguration(IConfigurationBuilder configuration)
    {
        base.ConfigureAppConfiguration(configuration);
        configuration.AddInMemoryCollection(new Dictionary<string, string> { ["Swagger:Enabled"] = "true" });
    }
}
