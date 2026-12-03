using Squid.Core.Persistence.Db;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Which of the environments an operation touches are marked protected, as <see cref="PlanRiskReasonDto.ProtectedEnvironment"/> risk reasons
/// (one per environment, by id). Only environments of the plan's space are ever looked up, so an id of another space reveals nothing. A preview
/// only reports them: the AI-agent risk gate is what acts on them.
/// </summary>
public interface IProtectedEnvironmentReasons : IScopedDependency
{
    Task<List<PlanRiskReasonDto>> OfAsync(int spaceId, IEnumerable<int> environmentIds, CancellationToken ct);
}

public sealed class ProtectedEnvironmentReasons(IRepository repository) : IProtectedEnvironmentReasons
{
    public async Task<List<PlanRiskReasonDto>> OfAsync(int spaceId, IEnumerable<int> environmentIds, CancellationToken ct)
    {
        var ids = environmentIds.Where(id => id > 0).Distinct().ToList();

        if (spaceId <= 0 || ids.Count == 0) return [];

        var protectedOnes = await repository.QueryNoTracking<DeploymentEnvironment>(e => e.SpaceId == spaceId && ids.Contains(e.Id) && e.IsProtected).OrderBy(e => e.Id).Select(e => new { e.Id, e.Name }).ToListAsync(ct).ConfigureAwait(false);

        return protectedOnes.Select(e => new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = e.Id, EnvironmentName = e.Name }).ToList();
    }

    /// <summary>
    /// The environments an operation's resolved targets touch: each environment it names, and the environment each named resource of
    /// <paramref name="spaceId"/> sits in (a deployment's, a machine's placements). A target of another space or that matches nothing adds none.
    /// </summary>
    public static IEnumerable<int> EnvironmentIdsOf(IEnumerable<PlanTargetDto> targets, int spaceId) => targets.Where(t => t.Found && t.SpaceId == spaceId).SelectMany(EnvironmentIdsOf);

    private static IEnumerable<int> EnvironmentIdsOf(PlanTargetDto target) => target.Placements.Select(p => p.EnvironmentId).OfType<int>().Concat(target.Kind == ResourceKind.Environment ? [target.Id] : []);
}
