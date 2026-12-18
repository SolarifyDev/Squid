using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Plans.Previewers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Plans;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Which of the environments an operation touches are marked protected, as <see cref="PlanRiskReasonDto.ProtectedEnvironment"/> risk reasons
/// (one per environment, by id). What an operation touches is the one answer of <see cref="OfOperationAsync"/>: the environments its resolved
/// targets sit in, those every resource it names or references reaches (<see cref="IEnvironmentReach"/>: an environment, a machine's, a machine
/// policy's machines'), and those its previewer reports (a variable's scopes). Environments are looked up in the spaces the operation's
/// resources really are in (as authorization found them, so the caller was allowed to act there), plus the space it names: never in the named
/// space alone, which the caller controls, and never in a space the operation has nothing in, so an id of an unrelated space reveals nothing.
/// For an AI agent each reason raises the operation to High: the plan's risk, the risk gate on a direct change, and the risk an apply recomputes.
/// </summary>
public interface IProtectedEnvironmentReasons : IScopedDependency
{
    /// <summary>The protected environments an operation touches, from what was already found about it: its <paramref name="targets"/> and what its previewer reported.</summary>
    Task<List<PlanRiskReasonDto>> OfOperationAsync(IReadOnlyCollection<int> spaceIds, object message, IReadOnlyCollection<PlanTargetDto> targets, IEnumerable<int> previewedEnvironmentIds, CancellationToken ct);

    /// <summary>
    /// The same for a message nothing was found about yet: its targets are resolved and its previewer is run first. Only for a message the
    /// pipeline already let through (the previewer reads with the service's rights); throws what the lookup throws.
    /// </summary>
    Task<List<PlanRiskReasonDto>> OfMessageAsync(IReadOnlyCollection<int> spaceIds, object message, CancellationToken ct);
}

public sealed class ProtectedEnvironmentReasons(IRepository repository, IResourceScopeResolverRegistry scopeResolvers, IEnvironmentReach reach, Lazy<IEnumerable<IOperationPreviewer>> previewers) : IProtectedEnvironmentReasons
{
    public async Task<List<PlanRiskReasonDto>> OfMessageAsync(IReadOnlyCollection<int> spaceIds, object message, CancellationToken ct)
    {
        var targets = await PlanTargets.ResolveAsync(scopeResolvers, message, ct).ConfigureAwait(false);
        var previewed = await PreviewedEnvironmentIdsAsync(message, ct).ConfigureAwait(false);

        return await OfOperationAsync(spaceIds, message, targets, previewed, ct).ConfigureAwait(false);
    }

    public async Task<List<PlanRiskReasonDto>> OfOperationAsync(IReadOnlyCollection<int> spaceIds, object message, IReadOnlyCollection<PlanTargetDto> targets, IEnumerable<int> previewedEnvironmentIds, CancellationToken ct)
    {
        var spaces = SpacesOf(targets).Concat(spaceIds).ToList();

        if (WidensToAllEnvironmentsInSpace(message))
            return await LookUpAllProtectedAsync(spaces, ct).ConfigureAwait(false);

        var reached = await reach.EnvironmentIdsAsync(ReferencesOf(message, targets), ct).ConfigureAwait(false);
        var environmentIds = PlacementsOf(targets).Concat(reached).Concat(previewedEnvironmentIds);

        return await LookUpAsync(spaces, environmentIds, ct).ConfigureAwait(false);
    }

    // Setting AllowedEnvironmentIds to an empty array clears the Runbook's restriction and permits every environment in its space,
    // yet [ReferencesResource] extracts zero ids from it; check every protected environment in the operation's spaces.
    private static bool WidensToAllEnvironmentsInSpace(object message) =>
        message is UpdateRunbookCommand { Runbook.AllowedEnvironmentIds: { Length: 0 } };

    // What the previewer finds goes to a preview nobody reads: only the environments it reports matter here. The previewers are built only when
    // asked for: they pull in the deployment services (and the variable encryption), which the pipe around every message must not build.
    private async Task<IReadOnlyCollection<int>> PreviewedEnvironmentIdsAsync(object message, CancellationToken ct)
    {
        if (previewers.Value.SingleOrDefault(p => p.MessageType == message.GetType()) is not { } previewer) return [];

        return await previewer.PreviewAsync(message, new PlanOperationPreviewDto(), ct).ConfigureAwait(false);
    }

    private async Task<List<PlanRiskReasonDto>> LookUpAllProtectedAsync(IReadOnlyCollection<int> spaceIds, CancellationToken ct)
    {
        var spaces = spaceIds.Where(id => id > 0).Distinct().ToList();

        if (spaces.Count == 0) return [];

        var protectedOnes = await repository.QueryNoTracking<DeploymentEnvironment>(e => spaces.Contains(e.SpaceId) && e.IsProtected).OrderBy(e => e.Id).Select(e => new { e.Id, e.Name }).ToListAsync(ct).ConfigureAwait(false);

        return protectedOnes.Select(e => new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = e.Id, EnvironmentName = e.Name }).ToList();
    }

    private async Task<List<PlanRiskReasonDto>> LookUpAsync(IReadOnlyCollection<int> spaceIds, IEnumerable<int> environmentIds, CancellationToken ct)
    {
        var ids = environmentIds.Where(id => id > 0).Distinct().ToList();
        var spaces = spaceIds.Where(id => id > 0).Distinct().ToList();

        if (spaces.Count == 0 || ids.Count == 0) return [];

        var protectedOnes = await repository.QueryNoTracking<DeploymentEnvironment>(e => spaces.Contains(e.SpaceId) && ids.Contains(e.Id) && e.IsProtected).OrderBy(e => e.Id).Select(e => new { e.Id, e.Name }).ToListAsync(ct).ConfigureAwait(false);

        return protectedOnes.Select(e => new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = e.Id, EnvironmentName = e.Name }).ToList();
    }

    /// <summary>Every resource an operation names (its found targets) or references without naming it for authorization (<c>[ReferencesResource]</c>), by kind and id.</summary>
    public static IEnumerable<(Squid.Message.Enums.ResourceKind Kind, int Id)> ReferencesOf(object message, IEnumerable<PlanTargetDto> targets)
    {
        var referenced = MessageScopeDeclarations.ReferencesFor(message.GetType()).SelectMany(declaration => MessageScopeDeclarations.ReadIds(declaration, message).Select(id => (declaration.Kind, id)));

        // Executing a Runbook only affects the explicit EnvironmentId target, not every environment in AllowedEnvironmentIds.
        var foundTargets = targets.Where(t => t.Found && !(message is RunRunbookCommand && t.Kind == Squid.Message.Enums.ResourceKind.Runbook));

        return foundTargets.Select(t => (t.Kind, t.Id)).Concat(referenced);
    }

    /// <summary>The spaces an operation's resolved targets are in (a target that matches nothing, or of no space, adds none).</summary>
    public static IEnumerable<int> SpacesOf(IEnumerable<PlanTargetDto> targets) => targets.Where(t => t.Found).Select(t => t.SpaceId).OfType<int>();

    /// <summary>The environments an operation's resolved targets sit in (a deployment's, a machine's placements). A target that matches nothing adds none.</summary>
    public static IEnumerable<int> PlacementsOf(IEnumerable<PlanTargetDto> targets) => targets.Where(t => t.Found).SelectMany(t => t.Placements.Select(p => p.EnvironmentId).OfType<int>());
}
