using Xunit;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Serializes the integration test classes that use the real Redis. Each class has its own database, so entity ids (machines, tasks) restart at 1
/// in every class, but Redis is one server shared by the whole run and keys derived from those ids (squid:health:machine:{id}, the global
/// squid:health:sweep, squid:upgrade:machine:{id}) are not. Two classes running at once then contend for each other's locks: a sweep skips a
/// machine another class is checking and leaves it Unknown (seen on CI in MachineHealthSweepIntegrationTests). Running them one after another
/// keeps the real Redis without that cross-class interference. <c>SharedRedisCollectionGuardTests</c> fails for a class that uses the real Redis
/// outside this collection.
/// </summary>
[CollectionDefinition(Name)]
public sealed class SharedRedisCollection
{
    public const string Name = "SharedRedis";
}
