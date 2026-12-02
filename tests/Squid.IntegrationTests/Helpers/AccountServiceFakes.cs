using Moq;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.IntegrationTests.Services.Account;

namespace Squid.IntegrationTests.Helpers;

/// <summary>What a scope needs to resolve the account service without JWT configuration or Redis: a token service stand-in and an in-memory cache.</summary>
public static class AccountServiceFakes
{
    public static void Register(ContainerBuilder builder)
    {
        builder.RegisterInstance(new Mock<IUserTokenService>().Object).As<IUserTokenService>();
        builder.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
    }
}
