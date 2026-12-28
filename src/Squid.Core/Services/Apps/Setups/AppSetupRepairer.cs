using System.Globalization;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Events;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupRepairer : IScopedDependency
{
    /// <summary>When Squid knows what was wrong and may publish again, changes that and queues the run. False: the run ends with the failure as it is.</summary>
    Task<bool> RepairAsync(AppSetupState state, int claim, IReadOnlyList<PublishOutcome> outcomes, CancellationToken ct);

    /// <summary>Puts what was changed for the publish that was just made into the app's history. Nothing for a first publish.</summary>
    Task KeepTraceAsync(AppSetupState state, int projectId, CancellationToken ct);
}

/// <summary>
/// The one repair there is: the app listens on another port than Squid expected. The new version was checked on the wrong port, so it never took over; with the right one it is checked again, on the same page, before it does.
/// Only the side inside the container changes, never where the app is reached.
/// </summary>
public sealed class AppSetupRepairer(IAppSetupStore store, IAppSetupQueue queue, IAppPlacementDataProvider apps, IPublishedProjectDataProvider publishedProjects, IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IDeployRecipeRegistry recipes, IEventService events, IUnitOfWork unitOfWork) : IAppSetupRepairer
{
    public async Task<bool> RepairAsync(AppSetupState state, int claim, IReadOnlyList<PublishOutcome> outcomes, CancellationToken ct)
    {
        if (AppSetupPortRule.PortToUse(outcomes) is not { } port || WasTried(state, outcomes[0])) return false;
        if (await FindPortInUseAsync(state, ct).ConfigureAwait(false) is not { } current || current == port) return false;

        var repair = new AppSetupRepair(outcomes[0].FailureCode, outcomes[0].FailureDetail, current, port);

        if (!await store.RepairAsync(state.Run.Id, claim, repair, ct).ConfigureAwait(false)) return false;

        queue.Continue(state.Run.Id);

        return true;
    }

    // The same answer a second time: changing it back and forth would not end.
    private static bool WasTried(AppSetupState state, PublishOutcome failure) => state.Attempts.Any(a => a.ResultCode == failure.FailureCode && a.ResultDetail == failure.FailureDetail);

    /// <summary>The port the failed publish used; null when it cannot be told, when the app's recipe takes none, or when somebody deployed the app since.</summary>
    private async Task<int?> FindPortInUseAsync(AppSetupState state, CancellationToken ct)
    {
        var projectId = state.Run.ProjectId.GetValueOrDefault();
        var app = await apps.FindAppAsync(state.Run.SpaceId, projectId, ct).ConfigureAwait(false);
        var last = await apps.FindLastDeploymentAsync(projectId, ct).ConfigureAwait(false);

        if (app == null || last == null || last.Id != state.Attempt.DeploymentId || !TakesAPort(app)) return null;

        var given = await publishedProjects.FindEnvironmentVariableValueAsync(app.VariableSetId, PlanInputVariables.Name(PlanInputNames.ContainerPort), last.EnvironmentId, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(given)) return AppSetupPortRule.Port(given.Trim());

        return await FindDeclaredPortAsync(state, ct).ConfigureAwait(false);
    }

    private bool TakesAPort(ProjectEntity app) => recipes.Find(PublishedProjectMarker.TryParse(app.Json).Recipe)?.Declaration.Inputs.Any(i => i.Name == PlanInputNames.ContainerPort) == true;

    private async Task<int?> FindDeclaredPortAsync(AppSetupState state, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(state.Run.SpaceId, ct).ConfigureAwait(false);
        var package = await packages.GetAsync(feed.Id, state.Run.PackageId, state.Run.Version, ct).ConfigureAwait(false);

        return PackageFactsJson.Deserialize(package?.Facts) is { } facts ? ContainerAppPlan.DeclaredPort(facts) : null;
    }

    public async Task KeepTraceAsync(AppSetupState state, int projectId, CancellationToken ct)
    {
        if (state.Attempt?.Changed == null) return;

        var app = await apps.FindAppAsync(state.Run.SpaceId, projectId, ct).ConfigureAwait(false);

        if (app == null) return;

        await events.RecordAsync(TraceOf(app, state), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    // An ordinary change of the project, which every server version and page can show.
    private static RecordEventRequest TraceOf(ProjectEntity app, AppSetupState state) => new()
    {
        Category = EventCategory.DocumentModified,
        SpaceId = app.SpaceId,
        ProjectId = app.Id,
        DocumentId = app.Id,
        References = new DocumentEventReferences
        {
            DocumentType = "Project",
            Name = app.Name,
            DocumentId = app.Id,
            Changes =
            [
                new DocumentFieldChange { Field = "ContainerPort", OldValue = state.Attempt.ChangedFrom, NewValue = state.Attempt.ChangedTo },
                new DocumentFieldChange { Field = "ChangedBySquidBecause", NewValue = $"{state.Run.ResultCode}, version {state.Run.Version}, publish {state.Attempt.Number} of at most {state.Run.MaxPublishes}, started by user {state.Run.UserId}" }
            ]
        }
    };
}
