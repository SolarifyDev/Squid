using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Publishing;
using Squid.Message.Constants;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

/// <summary>What deciding whether a package is an app's own has to look up. The number of queries never depends on how much the space holds.</summary>
public interface IAppPackageDataProvider : IScopedDependency
{
    /// <summary>The space's built-in feed; null when it has none.</summary>
    Task<int?> FindBuiltInFeedIdAsync(int spaceId, CancellationToken ct);

    /// <summary>What the steps publishing made say about packages.</summary>
    Task<List<AppPackageProperty>> GetOwnedPropertiesAsync(ProjectEntity app, CancellationToken ct);

    /// <summary>Whether another project of the space is the app of this package.</summary>
    Task<bool> IsAnotherAppAsync(ProjectEntity app, string packageId, CancellationToken ct);

    /// <summary>
    /// What the steps of the space's other projects say about packages, those of their runbooks included, where they name this package or a variable: whoever may see those projects, whichever
    /// channels the steps are for and whether they are disabled.
    /// </summary>
    Task<List<AppPackageProperty>> GetPropertiesElsewhereAsync(ProjectEntity app, string packageId, CancellationToken ct);

    /// <summary>The readable variables of the projects and of the library sets they include, in every scope, whose value can be part of the package id.</summary>
    Task<List<AppPackageVariable>> GetVariablesAsync(IReadOnlyCollection<int> projectIds, string packageId, CancellationToken ct);
}

public sealed class AppPackageDataProvider(IRepository repository) : IAppPackageDataProvider
{
    public async Task<int?> FindBuiltInFeedIdAsync(int spaceId, CancellationToken ct)
    {
        return await repository.QueryNoTracking<ExternalFeed>(f => f.SpaceId == spaceId && f.FeedType == BuiltInFeed.FeedType).Select(f => (int?)f.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public Task<List<AppPackageProperty>> GetOwnedPropertiesAsync(ProjectEntity app, CancellationToken ct)
    {
        var owned = from step in repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == app.DeploymentProcessId)
                    join mark in repository.QueryNoTracking<DeploymentStepProperty>(p => p.PropertyName == PublishedProjectMarker.OwnedStepProperty) on step.Id equals mark.StepId
                    join action in repository.QueryNoTracking<DeploymentAction>() on step.Id equals action.StepId
                    join property in repository.QueryNoTracking<DeploymentActionProperty>(p => AppPackageReferences.PropertyNames.Contains(p.PropertyName)) on action.Id equals property.ActionId
                    select new AppPackageProperty(app.Id, action.Id, property.PropertyName, property.PropertyValue);

        return owned.ToListAsync(ct);
    }

    public async Task<bool> IsAnotherAppAsync(ProjectEntity app, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();
        var candidates = await repository.QueryNoTracking<ProjectEntity>(p => p.SpaceId == app.SpaceId && p.Id != app.Id && p.Json.Contains(PublishedProjectMarker.JsonKey) && p.Json.ToLower().Contains(lowered)).Select(p => p.Json).ToListAsync(ct).ConfigureAwait(false);

        return candidates.Any(json => string.Equals(PublishedProjectMarker.TryParse(json)?.PackageId, packageId, StringComparison.OrdinalIgnoreCase));
    }

    public Task<List<AppPackageProperty>> GetPropertiesElsewhereAsync(ProjectEntity app, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();
        var projects = repository.QueryNoTracking<ProjectEntity>(p => p.SpaceId == app.SpaceId && p.Id != app.Id);
        var processes = projects.Select(p => new { ProjectId = p.Id, ProcessId = p.DeploymentProcessId })
            .Union(from project in projects join process in repository.QueryNoTracking<DeploymentProcess>() on project.Id equals process.ProjectId select new { ProjectId = project.Id, ProcessId = process.Id });

        // A feed is only read where the step names a package that can be this one, so the feeds of every other step stay in the database.
        var naming = repository.QueryNoTracking<DeploymentActionProperty>(p => (p.PropertyName == SpecialVariables.Action.PackageId || p.PropertyName == KubernetesProperties.Containers) && (p.PropertyValue.ToLower().Contains(lowered) || p.PropertyValue.Contains("#{")));

        var elsewhere = from process in processes
                        join step in repository.QueryNoTracking<DeploymentStep>() on process.ProcessId equals step.ProcessId
                        join action in repository.QueryNoTracking<DeploymentAction>() on step.Id equals action.StepId
                        join property in repository.QueryNoTracking<DeploymentActionProperty>(p => AppPackageReferences.PropertyNames.Contains(p.PropertyName)) on action.Id equals property.ActionId
                        where naming.Any(n => n.ActionId == action.Id)
                        select new AppPackageProperty(process.ProjectId, action.Id, property.PropertyName, property.PropertyValue);

        return elsewhere.ToListAsync(ct);
    }

    public async Task<List<AppPackageVariable>> GetVariablesAsync(IReadOnlyCollection<int> projectIds, string packageId, CancellationToken ct)
    {
        var lowered = packageId.ToLowerInvariant();
        var projects = await repository.QueryNoTracking<ProjectEntity>(p => projectIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);
        var included = projects.SelectMany(p => p.GetIncludedLibraryVariableSetIdList()).Distinct().ToList();
        var librarySets = await repository.QueryNoTracking<LibraryVariableSet>(s => included.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.VariableSetId, ct).ConfigureAwait(false);

        var sets = projects.SelectMany(p => p.GetIncludedLibraryVariableSetIdList().Where(librarySets.ContainsKey).Select(id => librarySets[id]).Append(p.VariableSetId).Distinct().Select(setId => (ProjectId: p.Id, SetId: setId))).ToList();
        var setIds = sets.Select(s => s.SetId).Distinct().ToList();
        var variables = (await repository.QueryNoTracking<Variable>(v => setIds.Contains(v.VariableSetId) && !v.IsSensitive && v.Value != null && lowered.Contains(v.Value.ToLower())).Select(v => new { v.VariableSetId, v.Name, v.Value }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(v => v.VariableSetId);

        return sets.SelectMany(s => variables[s.SetId].Select(v => new AppPackageVariable(s.ProjectId, v.Name, v.Value))).ToList();
    }
}
