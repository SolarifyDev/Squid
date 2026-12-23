using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Core.Services.DeploymentExecution.Filtering;

namespace Squid.Core.Services.Authorization.Scopes.Resolvers;

public sealed class MachineScopeResolver(IRepository repository) : LocatingResourceScopeResolver
{
    public override ResourceKind Kind => ResourceKind.Machine;

    public override bool IsInsideAProject => false;

    // A machine sits in every environment it belongs to, so a caller must be allowed in all of them.
    public override async Task<IReadOnlyList<LocatedResource>> LocateAsync(IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        var idList = ids.ToList();

        var rows = await repository.QueryNoTracking<Machine>(m => idList.Contains(m.Id)).Select(m => new { m.Id, m.SpaceId, m.EnvironmentIds }).TagWith(ResourceScopeQueryTags.Resolver).ToListAsync(ct).ConfigureAwait(false);

        return rows.Select(r => ScopePlacement.Locate(Kind, r.Id, r.SpaceId, DeploymentTargetFinder.ParseIds(r.EnvironmentIds).Distinct().Select(ScopePlacement.OfEnvironment).ToArray())).ToList();
    }
}
