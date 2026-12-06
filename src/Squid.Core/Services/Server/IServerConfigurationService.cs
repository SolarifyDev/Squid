using Squid.Message.Models.Server;

namespace Squid.Core.Services.Server;

public interface IServerConfigurationService : IScopedDependency
{
    /// <summary>The connection details agents need, from the server URL, Halibut and self-certificate settings.</summary>
    ServerConfigurationDto Get();
}
