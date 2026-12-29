using System.Security.Cryptography;
using System.Text;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Inspectors.Parts;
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
public sealed record PublishTarget(int EnvironmentId, int? ProjectGroupId, bool CallerWillOwnIt = false)
{
    /// <summary>The names of the parts the app has once this is done; none for an app that is one program.</summary>
    public IReadOnlyList<string> Parts { get; init; } = [];

    /// <summary>Those the app has now, when this publish goes back to a version that was made with others. A variable for one of them is no mistake.</summary>
    public IReadOnlyList<string> PartsElsewhere { get; init; } = [];

    /// <summary>Those of them the app did not have before.</summary>
    public IReadOnlyList<string> NewParts { get; init; } = [];

    /// <summary>The variable the app had its database in until now, and the one it gets it in; null for none.</summary>
    public DatabaseConnectionChange Database { get; init; } = new(null, null);
}

public sealed class AppVariableService(IAppVariableDataProvider data, IResourceScopeGuard scopeGuard, IAuthorizationService authorization, ICurrentUser currentUser) : IAppVariableService
{
    /// <summary>The field of the request that every refusal here names.</summary>
    public const string Field = "variables";

    public const int MaxVariables = 200;

    /// <summary>The column holds 200 characters, the prefix included.</summary>
    public const int MaxNameLength = 180;

    /// <summary>A part's variable has the part's name before its own, in the same column.</summary>
    public const int MaxPartNameLength = 145;

    /// <summary>Linux gives a program at most 128 KB for one variable.</summary>
    public const int MaxValueBytes = 100_000;

    private const int GeneratedCharacters = 64;

    public async Task<AppVariablePlan> PlanAsync(Persistence.Entities.Deployments.Project project, int spaceId, PublishTarget target, IReadOnlyList<AppVariableModel> given, CancellationToken ct)
    {
        given ??= [];

        EnsureWellFormed(given);

        // The project was only found by its package: whoever may not see it learns nothing about its variables.
        if (project != null) await scopeGuard.EnsureAsync(project.SpaceId, [ScopeOf(project, target)], ct).ConfigureAwait(false);

        EnsurePartsExist(given, target.Parts.Union(target.PartsElsewhere).ToList());

        // Whether a name has a value, and whether that is a secret, shows in the answer.
        if (project != null && given.Count > 0) await EnsureMayAsync(Permission.VariableView, spaceId, ScopeOf(project, target), "You may publish this app but not see its variables. Publish without them and it keeps the ones it has, or ask somebody who may see the project's variables.", ct).ConfigureAwait(false);

        var stored = project == null ? [] : await data.GetAsync(project.VariableSetId, ct).ConfigureAwait(false);
        var planned = given.Select(g => PlanOne(g, stored, target.EnvironmentId) with { Part = PartOf(g), AlsoOnVariablesPage = stored.Any(v => IsFor(v, g) && v.AppliesIn(target.EnvironmentId) && !v.IsOwnedIn(target.EnvironmentId)) }).ToList();
        var mayChange = target.CallerWillOwnIt || planned.All(p => p.Change == AppVariableChange.Keep);

        // The owner of a project may change its variables: whoever becomes it with this publish could do so right after it.
        if (!mayChange) await EnsureMayAsync(Permission.VariableEdit, spaceId, ScopeOf(project, target), "You may publish this app but not change its variables. Publish without them and it keeps the ones it has, or ask somebody who may edit the project's variables.", ct).ConfigureAwait(false);

        // Added after that question: these are Squid's own, and whoever may publish the app may have a database made for it.
        return Summarize(DatabaseVariables.AddTo(planned, stored, target.EnvironmentId, target.Database), stored, target, await StoredForPartsAsync(project, spaceId, target, given, stored, ct).ConfigureAwait(false));
    }

    public async Task<bool> ApplyAsync(int variableSetId, int environmentId, AppVariablePlan plan, CancellationToken ct)
    {
        return plan.ChangesAnything && await data.ApplyAsync(variableSetId, environmentId, plan.Variables, ct).ConfigureAwait(false);
    }

    private static ResourceScopeTarget ScopeOf(Persistence.Entities.Deployments.Project project, PublishTarget target) => new(project?.Id, project?.ProjectGroupId ?? target.ProjectGroupId, target.EnvironmentId);

    // As the Variables page asks for it.
    private async Task EnsureMayAsync(Permission permission, int spaceId, ResourceScopeTarget scope, string refusal, CancellationToken ct)
    {
        if (!currentUser.IsInternal && currentUser.Id == null)
            throw new PermissionDeniedException(permission, "User identity not resolved.");

        if (!await MayAsync(permission, spaceId, scope, ct).ConfigureAwait(false))
            throw new PermissionDeniedException(permission, refusal);
    }

    private async Task<bool> MayAsync(Permission permission, int spaceId, ResourceScopeTarget scope, CancellationToken ct)
    {
        if (currentUser.IsInternal) return true;
        if (currentUser.Id is not { } userId) return false;

        return (await authorization.CheckPermissionAsync(new PermissionCheckRequest { UserId = userId, Permission = permission, SpaceId = spaceId, Targets = [scope] }, ct).ConfigureAwait(false)).IsAuthorized;
    }

    // ── The parts of the app ────────────────────────────────────────────────

    // A form sends an empty text for a field nobody filled in.
    private static string PartOf(AppVariableModel given) => string.IsNullOrWhiteSpace(given.Part) ? null : given.Part;

    private static bool IsFor(StoredAppVariable stored, AppVariableModel given) => stored.IsNamed(given.Name, PartOf(given));

    private static string Label(AppVariableModel given) => PartOf(given) is { } part ? $"'{given.Name}' of the part '{part}'" : $"'{given.Name}'";

    // One that is left over from an earlier part can still be taken away.
    private static void EnsurePartsExist(IReadOnlyList<AppVariableModel> given, IReadOnlyList<string> parts)
    {
        var wrong = given.FirstOrDefault(g => !g.Remove && PartOf(g) is { } part && !parts.Contains(part));

        if (wrong == null) return;

        throw Refused($"'{wrong.Name}' is for the part '{wrong.Part}', and {(parts.Count == 0 ? "this app has no parts" : $"the parts of this app are {string.Join(", ", parts)}")}. {(parts.Count == 0 ? "Leave" : "Name one of them, or leave")} the part out to give it to the whole app");
    }

    /// <summary>
    /// Variables outlive their part, so none is lost by a wrong list. That also means that a new part of the same name gets them, which nobody asked for in words: whoever publishes is told of both.
    /// </summary>
    private async Task<List<PublishPreviewStoredVariableDto>> StoredForPartsAsync(Persistence.Entities.Deployments.Project project, int spaceId, PublishTarget target, IReadOnlyList<AppVariableModel> given, List<StoredAppVariable> stored, CancellationToken ct)
    {
        var unsaid = stored.Where(v => v.Part != null && v.AppliesIn(target.EnvironmentId) && !given.Any(g => IsFor(v, g)) && (target.NewParts.Contains(v.Part) || !target.Parts.Contains(v.Part)))
            .GroupBy(v => AppVariableNames.Name(v.Name, v.Part), StringComparer.OrdinalIgnoreCase).Select(g => new PublishPreviewStoredVariableDto { Part = g.First().Part, Name = g.First().Name, IsSensitive = g.Any(v => v.IsSensitive), Used = target.Parts.Contains(g.First().Part) }).ToList();

        if (unsaid.Count == 0 || await MayAsync(Permission.VariableView, spaceId, ScopeOf(project, target), ct).ConfigureAwait(false)) return unsaid;

        return unsaid.Where(v => v.Used).Select(v => v.Part).Distinct().Select(part => new PublishPreviewStoredVariableDto { Part = part, IsSensitive = true, Used = true }).ToList();
    }

    // ── The request ─────────────────────────────────────────────────────────

    /// <summary>What can be said of the request without knowing what is stored.</summary>
    public static void EnsureWellFormed(IReadOnlyList<AppVariableModel> given)
    {
        if (given.Count > MaxVariables) throw Refused($"at most {MaxVariables} can be given at once");

        foreach (var variable in given) EnsureWellFormed(variable);

        if (given.GroupBy(v => AppVariableNames.Name(v.Name, PartOf(v)), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw Refused($"{Label(twice.First())} is given twice; names that differ only by case are the same variable");
    }

    private static void EnsureWellFormed(AppVariableModel variable)
    {
        var name = variable?.Name;

        if (name == null || name.Length > MaxNameLength || !ScriptVariablesFile.IsUsableName(name))
            throw Refused($"a name has 1 to {MaxNameLength} characters, no spaces and no '=', and does not start with '#'");

        if (PartOf(variable) is { } part) EnsureWellFormed(name, part);

        if (new[] { variable.Remove, variable.Generate, GivesValue(variable) }.Count(x => x) > 1)
            throw Refused($"'{name}' can be given a value, a random one, or be removed, but only one of these");

        if (!GivesValue(variable)) return;

        if (variable.Value.Contains('\0') || Encoding.UTF8.GetByteCount(variable.Value) > MaxValueBytes)
            throw Refused($"the value of '{name}' is longer than {MaxValueBytes} bytes, or has a null character in it");

        // Said now rather than by the script in the middle of a deployment.
        if (DockerVariableRules.WhyNot(name, variable.Value) is { } reason) throw Refused(reason);
    }

    private static void EnsureWellFormed(string name, string part)
    {
        if (!PartName.IsValid(part))
            throw Refused($"'{name}' is for a part that cannot exist: a part's name has lower case letters, digits and dashes only. Leave the part out to give it to the whole app");

        if (name.Length > MaxPartNameLength)
            throw Refused($"the name of a variable for one part has at most {MaxPartNameLength} characters. Leave the part out to give it to the whole app");
    }

    // A masked value is what a page shows for a stored secret: it was not changed.
    private static bool GivesValue(AppVariableModel variable) => variable.Value != null && !SecretMasks.IsMask(variable.Value);

    // ── The plan ────────────────────────────────────────────────────────────

    private static PlannedAppVariable PlanOne(AppVariableModel given, List<StoredAppVariable> stored, int environmentId)
    {
        var own = stored.LastOrDefault(v => IsFor(v, given) && v.IsOwnedIn(environmentId));
        var effective = own ?? stored.LastOrDefault(v => IsFor(v, given) && v.AppliesIn(environmentId));

        if (given.Remove) return PlanRemoval(given, own, effective);

        if (given.Generate && effective == null) return new PlannedAppVariable(given.Name, AppVariableChange.Generate, true, RandomNumberGenerator.GetHexString(GeneratedCharacters, lowercase: true));

        if (!GivesValue(given)) return effective == null ? throw Refused($"{Label(given)} has no value yet; give it one") : Kept(effective);

        // A secret is never compared with the stored one: the answer would tell somebody who guesses whether they guessed right.
        var unchanged = own is { IsSensitive: false } && !given.IsSensitive && own.Name == given.Name && own.StoredValue == given.Value;

        return unchanged ? Kept(own) : new PlannedAppVariable(given.Name, AppVariableChange.Set, given.IsSensitive, given.Value);
    }

    private static PlannedAppVariable PlanRemoval(AppVariableModel given, StoredAppVariable own, StoredAppVariable effective)
    {
        if (own == null && effective != null)
            throw Refused($"{Label(given)} was set on the project's Variables page for more than this environment; remove it there");

        return new PlannedAppVariable(given.Name, own == null ? AppVariableChange.Keep : AppVariableChange.Remove, own?.IsSensitive ?? given.IsSensitive, null);
    }

    private static PlannedAppVariable Kept(StoredAppVariable stored) => new(stored.Name, AppVariableChange.Keep, stored.IsSensitive, null);

    private static AppVariablePlan Summarize(List<PlannedAppVariable> planned, List<StoredAppVariable> stored, PublishTarget target, List<PublishPreviewStoredVariableDto> storedForParts)
    {
        var removed = planned.Where(p => p.Change == AppVariableChange.Remove).ToList();
        var left = stored.Where(v => ReachesTheApp(v) && !(v.IsOwnedIn(target.EnvironmentId) && removed.Any(r => v.IsNamed(r.Name, r.Part)))).ToList();
        var added = planned.Where(p => p.Change is AppVariableChange.Set or AppVariableChange.Generate).ToList();
        var leftHere = left.Where(v => v.AppliesIn(target.EnvironmentId)).ToList();
        var here = added.Select(p => p.Part).Concat(leftHere.Select(v => v.Part)).Select(part => part == null ? AppVariableNames.Prefix : AppVariableNames.PartPrefix).Distinct().ToList();

        return new AppVariablePlan { Variables = planned, StoredForParts = storedForParts, HasAny = added.Count > 0 || left.Count > 0, HasAnyInEnvironment = here.Count > 0, PrefixesInEnvironment = here, NamesInEnvironment = added.Where(p => p.Part == null).Select(p => p.Name).Concat(leftHere.Where(v => v.Part == null).Select(v => v.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase) };

        bool ReachesTheApp(StoredAppVariable variable) => variable.Part == null || target.Parts.Contains(variable.Part);
    }

    private static AppVariableRefusedException Refused(string reason) => new(reason);
}
