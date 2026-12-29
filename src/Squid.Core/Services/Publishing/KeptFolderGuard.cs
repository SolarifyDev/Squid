using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>Whoever may publish may start keeping a folder. Giving one up, or taking another, leaves files behind that the app then runs without: only a person decides that.</summary>
public interface IKeptFolderGuard : IScopedDependency
{
    void EnsureMayChange(string before, string asked);
}

public sealed class KeptFolderGuard(IPersonBehindCall person) : IKeptFolderGuard
{
    public void EnsureMayChange(string before, string asked)
    {
        if (asked == null || string.IsNullOrEmpty(before) || Plain(asked) == Plain(before) || person.IsThere) return;

        throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, $"the app keeps the files in '{before}', and would run without them. Only a person decides that: do it signed in on the app's page, or approve a plan with it. Leave the folder out to go on keeping it");
    }

    private static string Plain(string folder) => folder.Trim().TrimEnd('/');
}
