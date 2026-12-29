using System.Globalization;
using System.Security.Cryptography;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Enums;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>The password of an app's database, a sensitive project variable for one environment. A database takes it once, so it is made once and never made again.</summary>
public interface IAppDatabasePassword : IScopedDependency
{
    /// <summary>Returns whether there was none.</summary>
    Task<bool> EnsureAsync(int variableSetId, int environmentId, CancellationToken ct);
}

public sealed class AppDatabasePassword(IPublishedProjectDataProvider publishedProjects, IVariableDataProvider variables, IVariableScopeDataProvider scopes) : IAppDatabasePassword
{
    // It is written into addresses and connection strings, where any other character would have to be escaped, in each its own way.
    private const string Characters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const int Length = 40;

    public Task<bool> EnsureAsync(int variableSetId, int environmentId, CancellationToken ct) => variables.ExecuteWithVariableSetLockedAsync(variableSetId, token => EnsureLockedAsync(variableSetId, environmentId, token), ct);

    private async Task<bool> EnsureLockedAsync(int variableSetId, int environmentId, CancellationToken ct)
    {
        if (await publishedProjects.FindEnvironmentVariableValueAsync(variableSetId, AppDatabase.PasswordVariable, environmentId, ct).ConfigureAwait(false) != null) return false;

        var variable = new Variable { Name = AppDatabase.PasswordVariable, Value = RandomNumberGenerator.GetString(Characters, Length), IsSensitive = true, Type = VariableType.String, Description = "The password of the database Squid made for the app. The database does not take another one from here" };

        await variables.AddVariablesAsync(variableSetId, [variable], ct).ConfigureAwait(false);
        await scopes.AddVariableScopesAsync([new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = environmentId.ToString(CultureInfo.InvariantCulture) }], ct).ConfigureAwait(false);
        await BumpVersionAsync(variableSetId, ct).ConfigureAwait(false);

        return true;
    }

    // So that a save of the Variables page that read the set before is refused.
    private async Task BumpVersionAsync(int variableSetId, CancellationToken ct)
    {
        var variableSet = await variables.GetVariableSetByIdAsync(variableSetId, ct).ConfigureAwait(false);

        variableSet.Version++;

        await variables.UpdateVariableSetAsync(variableSet, cancellationToken: ct).ConfigureAwait(false);
    }
}
