using Microsoft.Extensions.Hosting;

namespace Squid.E2ETests.Infrastructure;

/// <summary>The production API host of <see cref="ApiHostE2EFixture{TTestClass}"/>, run in the Development environment so its Development-only pipeline (the Swagger UI) is live.</summary>
public class DevelopmentApiHostE2EFixture<TTestClass> : ApiHostE2EFixture<TTestClass>
{
    protected override string EnvironmentName => Environments.Development;
}
