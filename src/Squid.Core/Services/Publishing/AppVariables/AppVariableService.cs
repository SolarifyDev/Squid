using System.Security.Cryptography;
using System.Text;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppVariables;

/// <summary>The variables a published app itself runs with: project variables named <see cref="AppVariableNames.Prefix"/> plus the name the app reads, each for one environment.</summary>
public interface IAppVariableService : IScopedDependency
{
    /// <summary>
    /// What the request does to the variables of the app in one environment, found without writing anything. The project is null when publishing creates it. Refuses a request that cannot be
    /// carried out, one that names variables by somebody who may not see the project's, and any change by somebody who may not change them.
    /// </summary>
    Task<AppVariablePlan> PlanAsync(Persistence.Entities.Deployments.Project project, int spaceId, PublishTarget target, IReadOnlyList<AppVariableModel> given, CancellationToken ct);

    /// <summary>Stores what was planned. Returns whether anything changed.</summary>
    Task<bool> ApplyAsync(int variableSetId, int environmentId, AppVariablePlan plan, CancellationToken ct);
}

/// <summary>Where a publish goes, as far as a permission on variables depends on it. The group is the one a new project gets, and <paramref name="CallerWillOwnIt"/> says that there is no project yet and this publish makes the caller its owner in the environment.</summary>
public sealed record PublishTarget(int EnvironmentId, int? ProjectGroupId, bool CallerWillOwnIt = false);

public sealed class AppVariableService(IAppVariableDataProvider data, IResourceScopeGuard scopeGuard, IAuthorizationService authorization, ICurrentUser currentUser) : IAppVariableService
{
    /// <summary>The field of the request that every refusal here names.</summary>
    public const string Field = "variables";

    public const int MaxVariables = 200;

    /// <summary>The column holds 200 characters, the prefix included.</summary>
    public const int MaxNameLength = 180;

    /// <summary>Linux gives a program at most 128 KB for one variable.</summary>
    public const int MaxValueBytes = 100_000;

    private const int GeneratedCharacters = 64;

    public async Task<AppVariablePlan> PlanAsync(Persistence.Entities.Deployments.Project project, int spaceId, PublishTarget target, IReadOnlyList<AppVariableModel> given, CancellationToken ct)
    {
        given ??= [];

        EnsureWellFormed(given);

        // The project was only found by its package: whoever may not see it learns nothing about its variables.
        if (project != null) await scopeGuard.EnsureAsync(project.SpaceId, [ScopeOf(project, target)], ct).ConfigureAwait(false);

        // Whether a name has a value, and whether that is a secret, shows in the answer.
        if (project != null && given.Count > 0) await EnsureMayAsync(Permission.VariableView, spaceId, ScopeOf(project, target), "You may publish this app but not see its variables. Publish without them and it keeps the ones it has, or ask somebody who may see the project's variables.", ct).ConfigureAwait(false);

        var stored = project == null ? [] : await data.GetAsync(project.VariableSetId, ct).ConfigureAwait(false);
        var planned = given.Select(g => PlanOne(g, stored, target.EnvironmentId) with { AlsoOnVariablesPage = stored.Any(v => v.IsNamed(g.Name) && v.AppliesIn(target.EnvironmentId) && !v.IsOwnedIn(target.EnvironmentId)) }).ToList();
        var plan = Summarize(planned, stored, target.EnvironmentId);

        // The owner of a project may change its variables: whoever becomes it with this publish could do so right after it.
        if (plan.ChangesAnything && !target.CallerWillOwnIt) await EnsureMayAsync(Permission.VariableEdit, spaceId, ScopeOf(project, target), "You may publish this app but not change its variables. Publish without them and it keeps the ones it has, or ask somebody who may edit the project's variables.", ct).ConfigureAwait(false);

        return plan;
    }

    public async Task<bool> ApplyAsync(int variableSetId, int environmentId, AppVariablePlan plan, CancellationToken ct)
    {
        return plan.ChangesAnything && await data.ApplyAsync(variableSetId, environmentId, plan.Variables, ct).ConfigureAwait(false);
    }

    private static ResourceScopeTarget ScopeOf(Persistence.Entities.Deployments.Project project, PublishTarget target) => new(project?.Id, project?.ProjectGroupId ?? target.ProjectGroupId, target.EnvironmentId);

    // As the Variables page asks for it.
    private async Task EnsureMayAsync(Permission permission, int spaceId, ResourceScopeTarget scope, string refusal, CancellationToken ct)
    {
        if (currentUser.IsInternal) return;

        if (currentUser.Id is not { } userId)
            throw new PermissionDeniedException(permission, "User identity not resolved.");

        var result = await authorization.CheckPermissionAsync(new PermissionCheckRequest { UserId = userId, Permission = permission, SpaceId = spaceId, Targets = [scope] }, ct).ConfigureAwait(false);

        if (!result.IsAuthorized)
            throw new PermissionDeniedException(permission, refusal);
    }

    // ── The request ─────────────────────────────────────────────────────────

    /// <summary>What can be said of the request without knowing what is stored.</summary>
    public static void EnsureWellFormed(IReadOnlyList<AppVariableModel> given)
    {
        if (given.Count > MaxVariables) throw Refused($"at most {MaxVariables} can be given at once");

        foreach (var variable in given) EnsureWellFormed(variable);

        if (given.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw Refused($"'{twice.Key}' is given twice; names that differ only by case are the same variable");
    }

    private static void EnsureWellFormed(AppVariableModel variable)
    {
        var name = variable?.Name;

        if (name == null || name.Length > MaxNameLength || !ScriptVariablesFile.IsUsableName(name))
            throw Refused($"a name has 1 to {MaxNameLength} characters, no spaces and no '=', and does not start with '#'");

        if (new[] { variable.Remove, variable.Generate, GivesValue(variable) }.Count(x => x) > 1)
            throw Refused($"'{name}' can be given a value, a random one, or be removed, but only one of these");

        if (!GivesValue(variable)) return;

        if (variable.Value.Contains('\0') || Encoding.UTF8.GetByteCount(variable.Value) > MaxValueBytes)
            throw Refused($"the value of '{name}' is longer than {MaxValueBytes} bytes, or has a null character in it");

        // Said now rather than by the script in the middle of a deployment.
        if (DockerVariableRules.WhyNot(name, variable.Value) is { } reason) throw Refused(reason);
    }

    // A masked value is what a page shows for a stored secret: it was not changed.
    private static bool GivesValue(AppVariableModel variable) => variable.Value != null && !SecretMasks.IsMask(variable.Value);

    // ── The plan ────────────────────────────────────────────────────────────

    private static PlannedAppVariable PlanOne(AppVariableModel given, List<StoredAppVariable> stored, int environmentId)
    {
        var own = stored.LastOrDefault(v => v.IsNamed(given.Name) && v.IsOwnedIn(environmentId));
        var effective = own ?? stored.LastOrDefault(v => v.IsNamed(given.Name) && v.AppliesIn(environmentId));

        if (given.Remove) return PlanRemoval(given, own, effective);

        if (given.Generate && effective == null) return new PlannedAppVariable(given.Name, AppVariableChange.Generate, true, RandomNumberGenerator.GetHexString(GeneratedCharacters, lowercase: true));

        if (!GivesValue(given)) return effective == null ? throw Refused($"'{given.Name}' has no value yet; give it one") : Kept(effective);

        // A secret is never compared with the stored one: the answer would tell somebody who guesses whether they guessed right.
        var unchanged = own is { IsSensitive: false } && !given.IsSensitive && own.Name == given.Name && own.StoredValue == given.Value;

        return unchanged ? Kept(own) : new PlannedAppVariable(given.Name, AppVariableChange.Set, given.IsSensitive, given.Value);
    }

    private static PlannedAppVariable PlanRemoval(AppVariableModel given, StoredAppVariable own, StoredAppVariable effective)
    {
        if (own == null && effective != null)
            throw Refused($"'{given.Name}' was set on the project's Variables page for more than this environment; remove it there");

        return new PlannedAppVariable(given.Name, own == null ? AppVariableChange.Keep : AppVariableChange.Remove, own?.IsSensitive ?? given.IsSensitive, null);
    }

    private static PlannedAppVariable Kept(StoredAppVariable stored) => new(stored.Name, AppVariableChange.Keep, stored.IsSensitive, null);

    private static AppVariablePlan Summarize(List<PlannedAppVariable> planned, List<StoredAppVariable> stored, int environmentId)
    {
        var removed = planned.Where(p => p.Change == AppVariableChange.Remove).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = stored.Where(v => !(v.IsOwnedIn(environmentId) && removed.Contains(v.Name))).ToList();
        var adds = planned.Any(p => p.Change is AppVariableChange.Set or AppVariableChange.Generate);

        return new AppVariablePlan { Variables = planned, HasAny = adds || left.Count > 0, HasAnyInEnvironment = adds || left.Any(v => v.AppliesIn(environmentId)) };
    }

    private static AppVariableRefusedException Refused(string reason) => new(reason);
}
