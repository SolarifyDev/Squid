namespace Squid.Core.Services.Publishing.Databases;

/// <summary>What publishing uses to give an app a database.</summary>
public sealed class AppDatabases(IAppDatabaseGuard guard, IAppDatabasePassword password) : IScopedDependency
{
    public IAppDatabaseGuard Guard { get; } = guard;

    public IAppDatabasePassword Password { get; } = password;
}
