using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>Making a database on somebody's server, and no longer giving an app the one it has, are for a person to decide. An agent can propose either in a plan.</summary>
public interface IAppDatabaseGuard : IScopedDependency
{
    bool IsPersonThere { get; }

    void EnsureMayChange(string before, string asked);
}

public sealed class AppDatabaseGuard(IPersonBehindCall person) : IAppDatabaseGuard
{
    public bool IsPersonThere => person.IsThere;

    public void EnsureMayChange(string before, string asked)
    {
        if (asked == null || Plain(asked) == Plain(before) || person.IsThere) return;

        throw new RecipeInputInvalidException(PlanInputNames.Database, $"only a person decides whether Squid {(Plain(asked).Length == 0 ? "goes on giving the app its database" : "makes a database on the server")}: do it signed in on the app's page, or approve a plan with it. Leave the database out to keep it as it is");
    }

    private static string Plain(string kind) => kind?.Trim().ToLowerInvariant() ?? string.Empty;
}
