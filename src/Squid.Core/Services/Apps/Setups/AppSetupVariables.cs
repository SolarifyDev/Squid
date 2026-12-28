using System.Text.Json;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Security;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>The variables a run gives its app, between the request that started it and the server that publishes it: one encrypted text, names included.</summary>
public interface IAppSetupVariables : IScopedDependency
{
    /// <summary>The text to store, or null for no variables. Refuses what publishing would refuse of them whatever is stored, so a person hears of it at once.</summary>
    string Protect(IReadOnlyList<AppVariableModel> variables, int spaceId);

    /// <summary>What <see cref="Protect"/> was given. Throws <see cref="AppSetupVariablesUnreadableException"/> when the text cannot be read.</summary>
    List<AppVariableModel> Read(string stored, int spaceId);
}

/// <summary>The stored variables of a run cannot be read any more, such as after Squid's encryption key changed.</summary>
public sealed class AppSetupVariablesUnreadableException() : InvalidOperationException("Squid can no longer read the variables given with this publish, so nothing was published. Publish again and give them again.");

public sealed class AppSetupVariables(IAtRestSecretProtector protector) : IAppSetupVariables
{
    /// <summary>What a run may keep, all variables together. Linux gives a program about two megabytes.</summary>
    public const int MaxStoredLength = 1024 * 1024;

    public string Protect(IReadOnlyList<AppVariableModel> variables, int spaceId)
    {
        if (variables == null || variables.Count == 0) return null;

        AppVariableService.EnsureWellFormed(variables);

        var text = JsonSerializer.Serialize(variables);

        if (text.Length > MaxStoredLength)
            throw new RecipeInputInvalidException(AppVariableService.Field, "all of them together are longer than one megabyte");

        return protector.Protect(text, ContextOf(spaceId));
    }

    // The errors of decrypting and of parsing can quote the text, so neither the person nor the log gets them.
    public List<AppVariableModel> Read(string stored, int spaceId)
    {
        if (stored == null) return [];

        try
        {
            return JsonSerializer.Deserialize<List<AppVariableModel>>(protector.Unprotect(stored, ContextOf(spaceId))) ?? throw new JsonException();
        }
        catch (Exception ex)
        {
            Log.Error("App setup: the stored variables of a run in space {SpaceId} cannot be read ({Error})", spaceId, ex.GetType().Name);

            throw new AppSetupVariablesUnreadableException();
        }
    }

    private static EncryptionContext ContextOf(int spaceId) => new(EncryptionPurposes.AppSetupVariables, spaceId);
}
