using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentValidation;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Management;

public sealed record ProjectTriggerPreviewResult(ProjectTriggerPreviewDto Preview, IReadOnlyList<int> TouchedEnvironmentIds);

public interface IProjectTriggerPreviewService : IScopedDependency
{
    Task<ProjectTriggerPreviewResult> PreviewCreateAsync(CreateProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerPreviewResult> PreviewUpdateAsync(UpdateProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerPreviewResult> PreviewEnableAsync(EnableProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerPreviewResult> PreviewDisableAsync(DisableProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerPreviewResult> PreviewDeleteAsync(DeleteProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerDeferredPreviewResult> PreviewDeferredAsync(object command, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct);
}

public sealed record ProjectTriggerDeferredPreviewResult(IReadOnlyList<string> Details, IReadOnlyList<int> TouchedEnvironmentIds);

public sealed class ProjectTriggerPreviewService(
    IProjectTriggerDataProvider data,
    IProjectTriggerAccess access,
    IProjectTriggerRegistry registry,
    IAuthorizationService authorization,
    IProjectAccessReader projectAccess,
    ICurrentUser currentUser) : IProjectTriggerPreviewService
{
    private int UserId => currentUser.IsInternal ? 0 : currentUser.Id.GetValueOrDefault();

    public async Task<ProjectTriggerPreviewResult> PreviewCreateAsync(CreateProjectTriggerCommand command, CancellationToken ct)
    {
        var project = await access.EnsureProjectAsync(UserId, command.ProjectId, command.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
        var definition = ProjectTriggerDefinitionValidator.BuildDefinition(project, command);
        var scope = await EnsureExecutableAsync(project, definition, ct).ConfigureAwait(false);

        return await BuildPreviewAsync(
            operation: "Create",
            project: project,
            trigger: null,
            name: command.Name.Trim(),
            description: command.Description,
            isDisabled: command.IsDisabled,
            alreadyInTargetState: false,
            requireExecutionPermissions: true,
            definition: definition,
            scope: scope,
            storedScope: null,
            storedTouchedEnvironments: [],
            proposedConfiguration: null,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectTriggerPreviewResult> PreviewUpdateAsync(UpdateProjectTriggerCommand command, CancellationToken ct)
    {
        var project = await access.EnsureProjectAsync(UserId, command.ProjectId, command.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
        var trigger = await LoadRevisionAsync(project, command.TriggerId, command.ExpectedRevision, ct).ConfigureAwait(false);

        if (!ProjectTriggerDefinitionValidator.IsAvailable(registry, trigger.TriggerType, trigger.ActionType))
            throw new ValidationException("The stored trigger type and action are not available for editing.");

        var definition = ProjectTriggerDefinitionValidator.BuildDefinition(project, command);
        var scope = await EnsureExecutableAsync(project, definition, ct).ConfigureAwait(false);

        var storedDefinition = new ProjectTriggerDefinition(trigger.ProjectId, trigger.SpaceId, trigger.TriggerType, trigger.ActionType, trigger.ConfigurationJson);
        var storedScope = await TryValidateScopeAsync(storedDefinition, ct).ConfigureAwait(false);
        var storedTouched = await TouchedEnvironmentsAsync(project, storedScope, requireExecutionPermissions: false, ct).ConfigureAwait(false);

        return await BuildPreviewAsync(
            operation: "Update",
            project: project,
            trigger: trigger,
            name: command.Name.Trim(),
            description: command.Description,
            isDisabled: trigger.IsDisabled,
            alreadyInTargetState: false,
            requireExecutionPermissions: true,
            definition: definition,
            scope: scope,
            storedScope: storedScope,
            storedTouchedEnvironments: storedTouched,
            proposedConfiguration: command.Configuration,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectTriggerPreviewResult> PreviewEnableAsync(EnableProjectTriggerCommand command, CancellationToken ct)
    {
        var project = await access.EnsureProjectAsync(UserId, command.ProjectId, command.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
        var trigger = await LoadRevisionAsync(project, command.TriggerId, command.ExpectedRevision, ct).ConfigureAwait(false);
        var definition = new ProjectTriggerDefinition(trigger.ProjectId, trigger.SpaceId, trigger.TriggerType, trigger.ActionType, trigger.ConfigurationJson);
        var scope = await EnsureExecutableAsync(project, definition, ct).ConfigureAwait(false);

        return await BuildPreviewAsync(
            operation: "Enable",
            project: project,
            trigger: trigger,
            name: trigger.Name,
            description: trigger.Description,
            isDisabled: false,
            alreadyInTargetState: !trigger.IsDisabled,
            requireExecutionPermissions: true,
            definition: definition,
            scope: scope,
            storedScope: null,
            storedTouchedEnvironments: [],
            proposedConfiguration: null,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectTriggerPreviewResult> PreviewDisableAsync(DisableProjectTriggerCommand command, CancellationToken ct)
    {
        var project = await access.EnsureProjectAsync(UserId, command.ProjectId, command.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
        var trigger = await LoadRevisionAsync(project, command.TriggerId, command.ExpectedRevision, ct).ConfigureAwait(false);
        var definition = new ProjectTriggerDefinition(trigger.ProjectId, trigger.SpaceId, trigger.TriggerType, trigger.ActionType, trigger.ConfigurationJson);
        var scope = await TryValidateScopeAsync(definition, ct).ConfigureAwait(false);

        return await BuildPreviewAsync(
            operation: "Disable",
            project: project,
            trigger: trigger,
            name: trigger.Name,
            description: trigger.Description,
            isDisabled: true,
            alreadyInTargetState: trigger.IsDisabled,
            requireExecutionPermissions: false,
            definition: definition,
            scope: scope,
            storedScope: null,
            storedTouchedEnvironments: [],
            proposedConfiguration: null,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectTriggerPreviewResult> PreviewDeleteAsync(DeleteProjectTriggerCommand command, CancellationToken ct)
    {
        var project = await access.EnsureProjectAsync(UserId, command.ProjectId, command.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
        var trigger = await LoadRevisionAsync(project, command.TriggerId, command.ExpectedRevision, ct).ConfigureAwait(false);
        var definition = new ProjectTriggerDefinition(trigger.ProjectId, trigger.SpaceId, trigger.TriggerType, trigger.ActionType, trigger.ConfigurationJson);
        var scope = await TryValidateScopeAsync(definition, ct).ConfigureAwait(false);

        return await BuildPreviewAsync(
            operation: "Delete",
            project: project,
            trigger: trigger,
            name: trigger.Name,
            description: trigger.Description,
            isDisabled: true,
            alreadyInTargetState: false,
            requireExecutionPermissions: false,
            definition: definition,
            scope: scope,
            storedScope: null,
            storedTouchedEnvironments: [],
            proposedConfiguration: null,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<ProjectTriggerDeferredPreviewResult> PreviewDeferredAsync(
        object command, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct)
    {
        var operation = command switch
        {
            CreateProjectTriggerCommand => "Create",
            UpdateProjectTriggerCommand => "Update",
            EnableProjectTriggerCommand => "Enable",
            DisableProjectTriggerCommand => "Disable",
            DeleteProjectTriggerCommand => "Delete",
            _ => "Modify"
        };

        var scope = command as ProjectTriggerProjectScope;
        var spaceId = scope?.SpaceId ?? 0;
        var projectDeferred = PlanReferences.IsAbout(references, nameof(ProjectTriggerProjectScope.ProjectId));
        var triggerDeferred = PlanReferences.IsAbout(references, "TriggerId");
        var details = new List<string>();
        var touched = new HashSet<int>();

        if (command is not ProjectTriggerWriteCommand write)
        {
            details.Add($"{operation} project trigger (references an earlier operation; validated when the plan is applied)");
            return new ProjectTriggerDeferredPreviewResult(details, []);
        }

        Project project = null;
        if (!projectDeferred && scope.ProjectId > 0)
        {
            try
            {
                project = await access.EnsureProjectAsync(UserId, scope.ProjectId, scope.SpaceId, Permission.ProjectEdit, ct).ConfigureAwait(false);
                if (spaceId <= 0) spaceId = project.SpaceId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort project lookup for partial preview; full authorization runs when applied.
            }
        }

        if (command is UpdateProjectTriggerCommand update && project != null && !triggerDeferred && update.TriggerId > 0)
        {
            try
            {
                var existing = await data.GetNoTrackingAsync(project, update.TriggerId, ct).ConfigureAwait(false);
                var storedDef = new ProjectTriggerDefinition(existing.ProjectId, existing.SpaceId, existing.TriggerType, existing.ActionType, existing.ConfigurationJson);
                var storedScope = await TryValidateScopeAsync(storedDef, ct).ConfigureAwait(false);
                foreach (var envId in await TouchedEnvironmentsAsync(project, storedScope, requireExecutionPermissions: false, ct).ConfigureAwait(false))
                    touched.Add(envId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best-effort stored trigger lookup.
            }
        }

        var concrete = ExtractConcreteConfiguration(write, references);

        if (concrete.SourceEnvironmentId is int srcId) touched.Add(srcId);
        foreach (var destId in concrete.DestinationEnvironmentIds) touched.Add(destId);

        if (concrete.AllDestinationEnvironments && spaceId > 0)
        {
            var spaceEnvs = await data.GetSpaceEnvironmentIdsAsync(spaceId, ct).ConfigureAwait(false);
            var envSet = project != null
                ? await FilterAuthorizedEnvironmentsAsync(project, spaceEnvs, requireExecutionPermissions: true, ct).ConfigureAwait(false)
                : spaceEnvs;

            foreach (var envId in envSet) touched.Add(envId);
        }

        var envIdsToName = new List<int>();
        if (concrete.SourceEnvironmentId is int sId) envIdsToName.Add(sId);
        envIdsToName.AddRange(concrete.DestinationEnvironmentIds);
        var readableEnvIds = spaceId > 0 && envIdsToName.Count > 0
            ? await FilterReadableEnvironmentIdsAsync(spaceId, project, envIdsToName.Distinct().ToList(), ct).ConfigureAwait(false)
            : [];
        var envNames = spaceId > 0 && readableEnvIds.Count > 0
            ? await data.GetEnvironmentNamesAsync(readableEnvIds, spaceId, ct).ConfigureAwait(false)
            : new Dictionary<int, string>();

        var channelName = project != null && concrete.ChannelId is int chId
            ? await data.GetChannelNameAsync(chId, project.Id, project.SpaceId, ct).ConfigureAwait(false)
            : null;

        var kind = string.IsNullOrWhiteSpace(write.TriggerType) ? "project trigger" : DescribeTriggerKind(write.TriggerType);
        var namePart = !string.IsNullOrWhiteSpace(write.Name) ? $" \"{V(write.Name.Trim())}\"" : string.Empty;
        var projectPart = project != null
            ? $" in project \"{V(project.Name)}\" (#{project.Id})"
            : " in project (from earlier operation)";
        var disabledPart = command is CreateProjectTriggerCommand { IsDisabled: true } ? " (disabled)" : string.Empty;
        details.Add($"{operation} {kind}{namePart}{projectPart}{disabledPart}");

        var actionLine = DescribeDeferredAction(write, concrete, channelName, envNames);
        if (actionLine != null)
            details.Add($"What it will do: {actionLine}");

        if (concrete.ScheduleSummary != null)
            details.Add($"Schedule: {V(concrete.ScheduleSummary)} ({V(concrete.TimeZoneId ?? "from earlier operation")})");

        if (string.Equals(write.TriggerType, ProjectTriggerTypes.DeploymentTarget, StringComparison.OrdinalIgnoreCase))
            details.Add($"Target tags: {(concrete.TagsDeferred ? "(from earlier operation)" : FormatTags(concrete.Tags))}");

        if (concrete.ShouldRedeploy is bool shouldRedeploy)
            details.Add($"Redeploy if already deployed: {(shouldRedeploy ? "Yes" : "No")}");

        if (concrete.ExtraDetails != null)
            details.AddRange(concrete.ExtraDetails);

        details.Add("Some fields reference an earlier operation and will be validated when the plan is applied.");

        return new ProjectTriggerDeferredPreviewResult(details, touched.Order().ToList());
    }

    private sealed record ConcreteDeferredConfig(
        int? ChannelId,
        bool ChannelDeferred,
        int? SourceEnvironmentId,
        bool SourceEnvironmentDeferred,
        List<int> DestinationEnvironmentIds,
        bool DestinationEnvironmentDeferred,
        bool AllDestinationEnvironments,
        string TimeZoneId,
        string ScheduleSummary,
        List<string> EventCategories,
        bool EventCategoriesDeferred,
        List<string> Tags,
        bool TagsDeferred,
        bool? ShouldRedeploy,
        List<string> ExtraDetails);

    private static ConcreteDeferredConfig ExtractConcreteConfiguration(
        ProjectTriggerWriteCommand write, IReadOnlyList<PlanReferenceSite> references)
    {
        var configWholeDeferred = references.Any(r => string.Equals(r.Field, "/configuration", StringComparison.OrdinalIgnoreCase));

        if (configWholeDeferred || write.Configuration.ValueKind != JsonValueKind.Object)
        {
            return new ConcreteDeferredConfig(
                null, true, null, true, [], true, false, null, null, null, true, null, true, null, null);
        }

        var root = write.Configuration;
        var channelDeferred = PlanReferences.IsAbout(references, "Configuration.ChannelId");
        var sourceDeferred = PlanReferences.IsAbout(references, "Configuration.SourceEnvironmentId");
        var destSingleDeferred = PlanReferences.IsAbout(references, "Configuration.DestinationEnvironmentId");
        var envIdsDeferred = PlanReferences.IsAbout(references, "Configuration.EnvironmentIds");
        var eventCategoriesDeferred = PlanReferences.IsAbout(references, "Configuration.EventCategories");
        var tagsDeferred = PlanReferences.IsAbout(references, "Configuration.Tags");

        var channelId = !channelDeferred ? TryReadPositiveInt(root, "channelId") : null;
        var sourceEnvId = !sourceDeferred ? TryReadPositiveInt(root, "sourceEnvironmentId") : null;
        var destEnvIds = new List<int>();
        var destDeferred = false;
        var allDestinations = false;

        if (string.Equals(write.TriggerType, ProjectTriggerTypes.DeploymentTarget, StringComparison.OrdinalIgnoreCase))
        {
            if (TryGetPropertyIgnoreCase(root, "environmentIds", out var envIdsElement))
            {
                if (envIdsDeferred)
                {
                    destDeferred = true;
                }
                else if (envIdsElement.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    var count = 0;

                    foreach (var item in envIdsElement.EnumerateArray())
                    {
                        count++;
                        if (PlanReferences.IsAbout(references, $"Configuration.EnvironmentIds[{index}]"))
                            destDeferred = true;
                        else if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id) && id > 0)
                            destEnvIds.Add(id);

                        index++;
                    }

                    if (count == 0 && !destDeferred)
                        allDestinations = true;
                }
            }
            else if (!envIdsDeferred)
            {
                allDestinations = true;
            }
        }
        else
        {
            if (destSingleDeferred)
                destDeferred = true;
            else if (TryReadPositiveInt(root, "destinationEnvironmentId") is int destId)
                destEnvIds.Add(destId);
        }

        string timeZoneId = null;
        string scheduleSummary = null;
        if (string.Equals(write.TriggerType, ProjectTriggerTypes.Scheduled, StringComparison.OrdinalIgnoreCase))
        {
            if (!PlanReferences.IsAbout(references, "Configuration.TimeZoneId")
                && TryGetPropertyIgnoreCase(root, "timeZoneId", out var tz) && tz.ValueKind == JsonValueKind.String)
                timeZoneId = tz.GetString();

            if (!PlanReferences.IsAbout(references, "Configuration.Schedule")
                && TryGetPropertyIgnoreCase(root, "schedule", out var scheduleEl) && scheduleEl.ValueKind == JsonValueKind.Object)
            {
                try
                {
                    var schedule = JsonSerializer.Deserialize<DeploymentTriggerSchedule>(scheduleEl.GetRawText(), new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        AllowOutOfOrderMetadataProperties = true,
                        Converters = { new JsonStringEnumConverter<DayOfWeek>() }
                    });
                    scheduleSummary = FormatSchedule(schedule);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    // Schedule contains an unresolved $ref or partial data.
                }
            }
        }

        List<string> eventCategories = null;
        if (!eventCategoriesDeferred && TryGetPropertyIgnoreCase(root, "eventCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
            eventCategories = cats.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToList();

        List<string> tags = null;
        if (!tagsDeferred && TryGetPropertyIgnoreCase(root, "tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            tags = tagsEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).ToList();

        bool? shouldRedeploy = null;
        if (!PlanReferences.IsAbout(references, "Configuration.ShouldRedeploy")
            && TryGetPropertyIgnoreCase(root, "shouldRedeploy", out var redeploy)
            && redeploy.ValueKind is JsonValueKind.True or JsonValueKind.False)
            shouldRedeploy = redeploy.GetBoolean();

        List<string> extraDetails = null;
        if (!references.Any(r => r.Field != null && r.Field.StartsWith("/configuration/", StringComparison.OrdinalIgnoreCase)))
        {
            var rawJson = root.GetRawText();
            var def = new ProjectTriggerDefinition(write.ProjectId, write.SpaceId ?? 0, write.TriggerType, write.ActionType, rawJson);
            extraDetails = DescribeExtraDetails(def, strict: false, includePollingNote: false);
        }

        return new ConcreteDeferredConfig(
            channelId, channelDeferred, sourceEnvId, sourceDeferred, destEnvIds.Distinct().ToList(), destDeferred, allDestinations,
            timeZoneId, scheduleSummary, eventCategories, eventCategoriesDeferred, tags, tagsDeferred, shouldRedeploy, extraDetails);
    }

    private static string DescribeDeferredAction(
        ProjectTriggerWriteCommand write,
        ConcreteDeferredConfig concrete,
        string channelName,
        IReadOnlyDictionary<int, string> envNames)
    {
        if (string.IsNullOrWhiteSpace(write.ActionType)) return null;

        var destDtos = concrete.DestinationEnvironmentIds
            .Select(id => new ProjectTriggerPreviewEnvironmentDto(id, envNames.GetValueOrDefault(id, $"#{id}")))
            .ToList();

        var destText = concrete.AllDestinationEnvironments
            ? "all authorized environments in space"
            : concrete.DestinationEnvironmentDeferred && destDtos.Count == 0
                ? "(environment from earlier operation)"
                : concrete.DestinationEnvironmentDeferred
                    ? $"{FormatDestinations(destDtos, false)} and (environment from earlier operation)"
                    : FormatDestinations(destDtos, false);

        var channelText = concrete.ChannelDeferred
            ? "channel (from earlier operation)"
            : concrete.ChannelId is int chId
                ? $"channel \"{V(channelName ?? $"#{chId}")}\" (#{chId})"
                : "any channel";

        var sourceText = concrete.SourceEnvironmentDeferred
            ? "(source environment from earlier operation)"
            : FormatEnv(concrete.SourceEnvironmentId, concrete.SourceEnvironmentId is int sId ? envNames.GetValueOrDefault(sId) : null);

        return write.ActionType switch
        {
            ProjectTriggerActions.DeployLatestRelease =>
                $"Promote the latest successful release from {sourceText} to {destText} ({channelText})",
            ProjectTriggerActions.DeployNewRelease =>
                $"Create and deploy a new release in {channelText} to {destText}",
            ProjectTriggerActions.DeployLatestReleaseToEnvironment =>
                $"Deploy the latest release in {channelText} to {destText}",
            ProjectTriggerActions.AutoDeploy =>
                $"Automatically deploy to targets in {destText} when a target becomes available ({(concrete.EventCategoriesDeferred ? "events from earlier operation" : DescribeEventCategories(concrete.EventCategories))})",
            ProjectTriggerActions.CreateRelease =>
                $"Create a new release in {channelText}",
            _ => V(write.ActionType)
        };
    }

    private static int? TryReadPositiveInt(JsonElement obj, string propertyName) =>
        TryGetPropertyIgnoreCase(obj, propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value) && value > 0
            ? value
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private async Task<ProjectTrigger> LoadRevisionAsync(Project project, int triggerId, int expectedRevision, CancellationToken ct)
    {
        if (expectedRevision < 1)
            throw new ValidationException("A positive expected revision is required.");

        var trigger = await data.GetNoTrackingAsync(project, triggerId, ct).ConfigureAwait(false);

        if (trigger.Revision != expectedRevision)
            throw new ProjectTriggerRevisionConflictException();

        return trigger;
    }

    private async Task<TriggerResourceScope> EnsureExecutableAsync(Project project, ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var scope = await ProjectTriggerDefinitionValidator.ValidateScopeAsync(registry, definition, ct).ConfigureAwait(false);

        await access.EnsureActionAsync(UserId, definition, scope, ct).ConfigureAwait(false);

        try
        {
            TriggerReleaseVersion.EnsurePolicy(project, definition);
        }
        catch (TriggerActionRejectedException ex)
        {
            throw new ValidationException(ex.Message);
        }

        if (registry.Resolve(definition.TriggerType, definition.ActionType) is IProjectTriggerWriteValidator validator)
        {
            try
            {
                await validator.ValidateForWriteAsync(definition, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not PermissionDeniedException
                && ex is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
            {
                throw new ValidationException(string.IsNullOrWhiteSpace(ex.Message)
                    ? "The configuration references resources that are unavailable for this trigger."
                    : ex.Message);
            }
        }

        return scope;
    }

    private async Task<TriggerResourceScope> TryValidateScopeAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        if (!ProjectTriggerDefinitionValidator.IsAvailable(registry, definition.TriggerType, definition.ActionType))
            return null;

        try
        {
            return await ProjectTriggerDefinitionValidator.ValidateScopeAsync(registry, definition, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or ValidationException or JsonException or KeyNotFoundException or FormatException)
        {
            // Fall back to pure config parsing so Disable/Delete/Update still surface protected environments even if live rules (e.g. lifecycle phases) changed.
            return registry.TryResolve(definition.TriggerType, definition.ActionType, out var handler)
                ? handler.TryExtractScope(definition)
                : null;
        }
    }

    private async Task<ProjectTriggerPreviewResult> BuildPreviewAsync(
        string operation,
        Project project,
        ProjectTrigger trigger,
        string name,
        string description,
        bool isDisabled,
        bool alreadyInTargetState,
        bool requireExecutionPermissions,
        ProjectTriggerDefinition definition,
        TriggerResourceScope scope,
        TriggerResourceScope storedScope,
        IReadOnlyList<int> storedTouchedEnvironments,
        JsonElement? proposedConfiguration,
        CancellationToken ct)
    {
        var touched = await TouchedEnvironmentsAsync(project, scope, requireExecutionPermissions, ct).ConfigureAwait(false);
        var allTouched = touched.Concat(storedTouchedEnvironments).Where(id => id > 0).Distinct().Order().ToList();

        var channelName = scope?.ChannelId is int channelId
            ? await data.GetChannelNameAsync(channelId, project.Id, project.SpaceId, ct).ConfigureAwait(false)
            : null;

        var envIdsToName = new List<int>();
        if (scope?.SourceEnvironmentId is int sourceId) envIdsToName.Add(sourceId);
        if (scope != null) envIdsToName.AddRange(scope.Destinations);
        var envNames = await data.GetEnvironmentNamesAsync(envIdsToName, project.SpaceId, ct).ConfigureAwait(false);

        var (timeZoneId, scheduleSummary, nextDueAt, eventType, eventCategories, tags, shouldRedeploy) = DescribeConfiguration(definition, includeNextDue: !isDisabled);
        var includePollingNote = !isDisabled && operation is "Create" or "Enable";
        var extraDetails = DescribeExtraDetails(definition, strict: requireExecutionPermissions, includePollingNote: includePollingNote);

        var preview = new ProjectTriggerPreviewDto
        {
            Operation = operation,
            ProjectId = project.Id,
            ProjectName = project.Name,
            TriggerId = trigger?.Id,
            Revision = trigger?.Revision,
            Name = name,
            TriggerType = definition.TriggerType,
            ActionType = definition.ActionType,
            IsDisabled = isDisabled,
            AlreadyInTargetState = alreadyInTargetState,
            ChannelId = scope?.ChannelId,
            ChannelName = channelName,
            SourceEnvironmentId = scope?.SourceEnvironmentId,
            SourceEnvironmentName = scope?.SourceEnvironmentId is int srcId ? envNames.GetValueOrDefault(srcId) : null,
            DestinationEnvironments = scope == null
                ? []
                : scope.Destinations.Select(id => new ProjectTriggerPreviewEnvironmentDto(id, envNames.GetValueOrDefault(id, $"#{id}"))).ToList(),
            AllDestinationEnvironments = scope?.AllDestinationEnvironments ?? false,
            TimeZoneId = timeZoneId,
            ScheduleSummary = scheduleSummary,
            NextDueAt = nextDueAt,
            EventType = eventType,
            EventCategories = eventCategories,
            Tags = tags,
            ShouldRedeploy = shouldRedeploy,
            Changes = operation == "Update" && trigger != null
                ? await BuildUpdateChangesAsync(project, trigger, storedScope, definition, description, channelName, previewChannelId: scope?.ChannelId, envNames, new PreviewSnapshot(name, description, definition.TriggerType, definition.ActionType, scope?.ChannelId, channelName, scope?.SourceEnvironmentId, scope?.SourceEnvironmentId is int sId ? envNames.GetValueOrDefault(sId) : null, scope == null ? [] : scope.Destinations.Select(id => new ProjectTriggerPreviewEnvironmentDto(id, envNames.GetValueOrDefault(id, $"#{id}"))).ToList(), scope?.AllDestinationEnvironments ?? false, timeZoneId, scheduleSummary, eventType, eventCategories, tags, shouldRedeploy), proposedConfiguration, ct).ConfigureAwait(false)
                : null,
            ExtraDetails = extraDetails,
            StateStamp = BuildStateStamp(operation, project, trigger, definition, channelName, envNames, allTouched)
        };

        return new ProjectTriggerPreviewResult(preview, allTouched);
    }

    private sealed record PreviewSnapshot(
        string Name,
        string Description,
        string TriggerType,
        string ActionType,
        int? ChannelId,
        string ChannelName,
        int? SourceEnvironmentId,
        string SourceEnvironmentName,
        List<ProjectTriggerPreviewEnvironmentDto> DestinationEnvironments,
        bool AllDestinationEnvironments,
        string TimeZoneId,
        string ScheduleSummary,
        string EventType,
        List<string> EventCategories,
        List<string> Tags,
        bool? ShouldRedeploy);

    private async Task<List<ProjectTriggerPreviewChangeDto>> BuildUpdateChangesAsync(
        Project project,
        ProjectTrigger trigger,
        TriggerResourceScope storedScope,
        ProjectTriggerDefinition proposedDefinition,
        string proposedDescription,
        string proposedChannelName,
        int? previewChannelId,
        IReadOnlyDictionary<int, string> proposedEnvNames,
        PreviewSnapshot after,
        JsonElement? proposedConfiguration,
        CancellationToken ct)
    {
        var storedDefinition = new ProjectTriggerDefinition(trigger.ProjectId, trigger.SpaceId, trigger.TriggerType, trigger.ActionType, trigger.ConfigurationJson);
        var storedChannelName = storedScope?.ChannelId is int storedChannelId
            ? storedChannelId == previewChannelId
                ? proposedChannelName
                : await data.GetChannelNameAsync(storedChannelId, project.Id, project.SpaceId, ct).ConfigureAwait(false)
            : null;

        var missingEnvIds = new List<int>();
        if (storedScope?.SourceEnvironmentId is int srcId && !proposedEnvNames.ContainsKey(srcId)) missingEnvIds.Add(srcId);
        if (storedScope != null) missingEnvIds.AddRange(storedScope.Destinations.Where(id => !proposedEnvNames.ContainsKey(id)));

        var allEnvNames = new Dictionary<int, string>(proposedEnvNames);
        if (missingEnvIds.Count > 0)
        {
            foreach (var (id, envName) in await data.GetEnvironmentNamesAsync(missingEnvIds, project.SpaceId, ct).ConfigureAwait(false))
                allEnvNames[id] = envName;
        }

        var (timeZoneId, scheduleSummary, _, eventType, eventCategories, tags, shouldRedeploy) = DescribeConfiguration(storedDefinition, includeNextDue: false);
        var before = new PreviewSnapshot(
            trigger.Name?.Trim() ?? string.Empty,
            trigger.Description,
            trigger.TriggerType,
            trigger.ActionType,
            storedScope?.ChannelId,
            storedChannelName,
            storedScope?.SourceEnvironmentId,
            storedScope?.SourceEnvironmentId is int sId ? allEnvNames.GetValueOrDefault(sId) : null,
            storedScope == null ? [] : storedScope.Destinations.Select(id => new ProjectTriggerPreviewEnvironmentDto(id, allEnvNames.GetValueOrDefault(id, $"#{id}"))).ToList(),
            storedScope?.AllDestinationEnvironments ?? false,
            timeZoneId,
            scheduleSummary,
            eventType,
            eventCategories,
            tags,
            shouldRedeploy);

        var changes = new List<ProjectTriggerPreviewChangeDto>();
        AddRawChange(changes, "Name", before.Name, after.Name);
        AddRawChange(changes, "Description", TextOrNone(before.Description), TextOrNone(proposedDescription));
        AddChange(changes, "Trigger & action", DescribeTriggerAction(before.TriggerType, before.ActionType), DescribeTriggerAction(after.TriggerType, after.ActionType));

        if (before.ChannelId != after.ChannelId)
            AddChange(changes, "Channel", FormatChannel(before.ChannelId, before.ChannelName), FormatChannel(after.ChannelId, after.ChannelName));

        if (before.SourceEnvironmentId != after.SourceEnvironmentId)
            AddChange(changes, "Source environment", FormatEnv(before.SourceEnvironmentId, before.SourceEnvironmentName), FormatEnv(after.SourceEnvironmentId, after.SourceEnvironmentName));

        if (before.AllDestinationEnvironments != after.AllDestinationEnvironments
            || !before.DestinationEnvironments.Select(e => e.Id).SequenceEqual(after.DestinationEnvironments.Select(e => e.Id)))
            AddChange(changes, "Destination environments", FormatDestinations(before.DestinationEnvironments, before.AllDestinationEnvironments), FormatDestinations(after.DestinationEnvironments, after.AllDestinationEnvironments));

        if (before.ScheduleSummary != null || after.ScheduleSummary != null)
            AddChange(changes, "Schedule", FormatScheduleWithZone(before.ScheduleSummary, before.TimeZoneId), FormatScheduleWithZone(after.ScheduleSummary, after.TimeZoneId));

        if (before.EventType != null || after.EventType != null)
        {
            AddChange(changes, "Availability events", DescribeEventCategories(before.EventCategories), DescribeEventCategories(after.EventCategories));
            AddChange(changes, "Target tags", FormatTags(before.Tags), FormatTags(after.Tags));
        }

        if (before.ShouldRedeploy != after.ShouldRedeploy)
            AddChange(changes, "Redeploy if already deployed", FormatOptionalBool(before.ShouldRedeploy), FormatOptionalBool(after.ShouldRedeploy));

        AddExtraConfigurationChanges(changes, storedDefinition, proposedDefinition);

        var executionChanged = trigger.TriggerType != proposedDefinition.TriggerType
            || trigger.ActionType != proposedDefinition.ActionType
            || (proposedConfiguration.HasValue && !SameConfiguration(trigger.ConfigurationJson, proposedConfiguration.Value, proposedDefinition));

        if (executionChanged && changes.Count == 0)
            changes.Add(new ProjectTriggerPreviewChangeDto("Configuration", "existing JSON", "updated JSON (resets trigger state and rebinds execution user)"));

        return changes;
    }

    private static void AddExtraConfigurationChanges(
        List<ProjectTriggerPreviewChangeDto> changes,
        ProjectTriggerDefinition storedDefinition,
        ProjectTriggerDefinition proposedDefinition)
    {
        var beforeGit = FormatGitRepositoriesSummary(storedDefinition);
        var afterGit = FormatGitRepositoriesSummary(proposedDefinition);

        if (beforeGit != null || afterGit != null)
            AddChange(changes, "Git repositories", beforeGit ?? "(none)", afterGit ?? "(none)");

        var beforeFeed = FormatExternalFeedSourcesSummary(storedDefinition);
        var afterFeed = FormatExternalFeedSourcesSummary(proposedDefinition);

        if (beforeFeed != null || afterFeed != null)
            AddChange(changes, "External feed sources", beforeFeed ?? "(none)", afterFeed ?? "(none)");
    }

    private static string FormatGitRepositoriesSummary(ProjectTriggerDefinition definition)
    {
        if (!string.Equals(definition.TriggerType, ProjectTriggerTypes.GitRepository, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var repositories = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson).Repositories;

            return string.Join("; ", repositories.Select(repo =>
            {
                var url = PersonText.Clean(GitRepositoryTriggerConfiguration.NormalizeUrl(repo.Url), int.MaxValue);
                var branch = PersonText.LongValue(repo.Branch);
                var account = repo.AccountId is int id ? $"account #{id}" : "anonymous";
                var filters = new List<string>();
                if (repo.IncludePaths.Length > 0) filters.Add($"include=[{string.Join(", ", repo.IncludePaths.Select(PersonText.LongValue))}]");
                if (repo.ExcludePaths.Length > 0) filters.Add($"exclude=[{string.Join(", ", repo.ExcludePaths.Select(PersonText.LongValue))}]");
                var suffix = filters.Count > 0 ? $" ({string.Join("; ", filters)})" : string.Empty;

                return $"{branch}@{url} ({account}){suffix}";
            }));
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "(invalid Git configuration)";
        }
    }

    private static string FormatExternalFeedSourcesSummary(ProjectTriggerDefinition definition)
    {
        if (!string.Equals(definition.TriggerType, ProjectTriggerTypes.ExternalFeed, StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var document = JsonDocument.Parse(definition.ConfigurationJson);
            var root = document.RootElement;
            IEnumerable<JsonElement> sources = root.TryGetProperty("sources", out var entries) && entries.ValueKind == JsonValueKind.Array
                ? entries.EnumerateArray()
                : [root];

            var formatted = sources.Select(source =>
            {
                var action = PersonText.Value(source.TryGetProperty("actionName", out var a) ? a.GetString() : string.Empty);
                var reference = PersonText.Value(source.TryGetProperty("packageReferenceName", out var r) ? r.GetString() : string.Empty);

                return reference.Length == 0 ? $"{action} (primary)" : $"{action}/{reference}";
            }).OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

            return string.Join(", ", formatted);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "(invalid external feed configuration)";
        }
    }

    private bool SameConfiguration(string stored, JsonElement proposed, ProjectTriggerDefinition definition)
    {
        if (ProjectTriggerDefinitionValidator.SameConfiguration(stored, proposed)) return true;

        return registry.TryResolve(definition.TriggerType, definition.ActionType, out var handler)
            && handler is IProjectTriggerWriteValidator validator
            && validator.HasEquivalentConfiguration(definition, stored);
    }

    private static void AddRawChange(List<ProjectTriggerPreviewChangeDto> changes, string field, string rawBefore, string rawAfter)
    {
        if (!string.Equals(rawBefore, rawAfter, StringComparison.Ordinal))
            changes.Add(new ProjectTriggerPreviewChangeDto(field, V(rawBefore), V(rawAfter)));
    }

    private static void AddChange(List<ProjectTriggerPreviewChangeDto> changes, string field, string before, string after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
            changes.Add(new ProjectTriggerPreviewChangeDto(field, before, after));
    }

    private async Task<IReadOnlyList<int>> TouchedEnvironmentsAsync(Project project, TriggerResourceScope scope, bool requireExecutionPermissions, CancellationToken ct)
    {
        if (scope == null) return [];

        var ids = new HashSet<int>();

        if (scope.SourceEnvironmentId is int sourceId && sourceId > 0) ids.Add(sourceId);

        foreach (var destId in scope.Destinations.Where(id => id > 0)) ids.Add(destId);

        if (scope.AllDestinationEnvironments)
        {
            var spaceEnvs = await data.GetSpaceEnvironmentIdsAsync(project.SpaceId, ct).ConfigureAwait(false);
            var allowedEnvs = await FilterAuthorizedEnvironmentsAsync(project, spaceEnvs, requireExecutionPermissions, ct).ConfigureAwait(false);

            foreach (var envId in allowedEnvs)
                ids.Add(envId);
        }

        return ids.Order().ToList();
    }

    private async Task<List<int>> FilterReadableEnvironmentIdsAsync(
        int spaceId, Project project, IReadOnlyList<int> environmentIds, CancellationToken ct)
    {
        if (environmentIds.Count == 0) return [];

        var grants = await authorization.GetScopeGrantsAsync(new ResourceScopeRequest
        {
            UserId = UserId,
            SpaceId = spaceId,
            Permission = Permission.EnvironmentView
        }, ct).ConfigureAwait(false);

        if (grants.Count == 0) return [];

        if (project != null)
        {
            var grantSets = new List<PermissionGrants> { new(Permission.EnvironmentView, grants) };
            var targets = environmentIds
                .Select(envId => new ResourceScopeTarget(project.Id, project.ProjectGroupId, envId))
                .ToList();
            var accessLevels = await projectAccess.GetLevelsAsync(grantSets, targets, ct).ConfigureAwait(false);

            return environmentIds.Where(envId =>
                ResourceScopeRules.Covers(grants, [new ResourceScopeTarget(project.Id, project.ProjectGroupId, envId)], accessLevels)).ToList();
        }

        // When projectId is deferred, allow naming only environments covered by a space-wide or environment-matching EnvironmentView grant.
        return environmentIds.Where(envId =>
            grants.Any(g => g.EnvironmentIds.Count == 0 || g.EnvironmentIds.Contains(envId))).ToList();
    }

    private async Task<IEnumerable<int>> FilterAuthorizedEnvironmentsAsync(
        Project project, IReadOnlyList<int> spaceEnvironmentIds, bool requireExecutionPermissions, CancellationToken ct)
    {
        if (spaceEnvironmentIds.Count == 0) return [];

        Permission[] required = requireExecutionPermissions
            ? [Permission.EnvironmentView, Permission.DeploymentView, Permission.DeploymentCreate]
            : [Permission.EnvironmentView];

        var grantSets = new List<PermissionGrants>(required.Length);

        foreach (var permission in required)
        {
            var grants = await authorization.GetScopeGrantsAsync(new ResourceScopeRequest
            {
                UserId = UserId,
                SpaceId = project.SpaceId,
                Permission = permission
            }, ct).ConfigureAwait(false);

            if (grants.Count == 0) return [];

            grantSets.Add(new PermissionGrants(permission, grants));
        }

        var targets = spaceEnvironmentIds
            .Select(envId => new ResourceScopeTarget(project.Id, project.ProjectGroupId, envId))
            .ToList();
        var accessLevels = await projectAccess.GetLevelsAsync(grantSets, targets, ct).ConfigureAwait(false);

        return spaceEnvironmentIds.Where(envId =>
        {
            var target = new ResourceScopeTarget(project.Id, project.ProjectGroupId, envId);

            return grantSets.All(set => ResourceScopeRules.Covers(set.Grants, [target], accessLevels));
        });
    }

    private static (string TimeZoneId, string ScheduleSummary, DateTimeOffset? NextDueAt, string EventType, List<string> EventCategories, List<string> Tags, bool? ShouldRedeploy) DescribeConfiguration(
        ProjectTriggerDefinition definition, bool includeNextDue)
    {
        try
        {
            if (string.Equals(definition.TriggerType, ProjectTriggerTypes.Scheduled, StringComparison.OrdinalIgnoreCase))
            {
                var config = ScheduledDeploymentTriggerHandler.ReadConfiguration(definition.ConfigurationJson);
                var nextDue = includeNextDue ? new ScheduledDeploymentClock(config).Next(DateTimeOffset.UtcNow) : null;
                bool? shouldRedeploy = definition.ActionType == ProjectTriggerActions.DeployNewRelease
                    ? null
                    : config.ShouldRedeploy ?? false;

                return (config.TimeZoneId, FormatSchedule(config.Schedule), nextDue, null, null, null, shouldRedeploy);
            }

            if (string.Equals(definition.TriggerType, ProjectTriggerTypes.DeploymentTarget, StringComparison.OrdinalIgnoreCase))
            {
                var config = DeploymentTargetTriggerHandler.ReadConfiguration(definition.ConfigurationJson);
                var categories = config.EventCategories.Length > 0
                    ? config.EventCategories.ToList()
                    : DeploymentTargetTriggerConfiguration.DefaultEventCategories.ToList();

                return (null, null, null, config.EventType, categories, config.Tags.ToList(), config.ShouldRedeploy);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            // Best-effort enrichment for legacy or invalid configs on Disable/Delete.
        }

        return (null, null, null, null, null, null, null);
    }

    private static string FormatSchedule(DeploymentTriggerSchedule schedule) => schedule switch
    {
        DailyDeploymentSchedule daily when daily.Interval == "Once" =>
            $"Every {FormatDays(daily.DaysOfWeek)} at {daily.StartTime}",
        DailyDeploymentSchedule daily =>
            $"Every {FormatDays(daily.DaysOfWeek)}, every {daily.Every ?? 1} {FormatIntervalUnit(daily.Interval, daily.Every ?? 1)} between {daily.RunAfter} and {daily.RunUntil}",
        MonthlyDeploymentSchedule monthly when monthly.On == "SpecificDate" && monthly.Date == "Last" =>
            $"On the last day of every month at {monthly.StartTime}",
        MonthlyDeploymentSchedule monthly when monthly.On == "SpecificDate" =>
            $"On day {monthly.Date} of every month at {monthly.StartTime}",
        MonthlyDeploymentSchedule monthly =>
            $"On the {monthly.DayOfWeekOrdinal?.ToLowerInvariant()} {monthly.DayOfWeek} of every month at {monthly.StartTime}",
        CronDeploymentSchedule cron =>
            $"Custom cron \"{cron.Expression}\"",
        _ => null
    };

    private static List<string> DescribeExtraDetails(ProjectTriggerDefinition definition, bool strict, bool includePollingNote)
    {
        try
        {
            if (string.Equals(definition.TriggerType, ProjectTriggerTypes.GitRepository, StringComparison.OrdinalIgnoreCase))
                return DescribeGitRepositories(definition.ConfigurationJson, includePollingNote);

            if (string.Equals(definition.TriggerType, ProjectTriggerTypes.ExternalFeed, StringComparison.OrdinalIgnoreCase))
                return DescribeExternalFeed(definition.ConfigurationJson, includePollingNote);
        }
        catch (ValidationException) when (strict)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or KeyNotFoundException or InvalidOperationException or ValidationException)
        {
            // Best-effort enrichment for legacy or invalid configs on Disable/Delete.
        }

        return null;
    }

    private static List<string> DescribeGitRepositories(string configurationJson, bool includePollingNote)
    {
        var details = new List<string>();

        foreach (var repository in GitRepositoryTriggerConfiguration.Read(configurationJson).Repositories)
        {
            var url = PersonText.Clean(GitRepositoryTriggerConfiguration.NormalizeUrl(repository.Url), int.MaxValue);
            var branch = PersonText.LongValue(repository.Branch);
            var account = repository.AccountId is int id ? $"account #{id}" : "anonymous access";
            var detail = $"Watch branch \"{branch}\" of \"{url}\" using {account}.";

            if (detail.Length > PersonText.MaxDetailLength)
                throw new ValidationException("The escaped Git URL is too long to show in the confirmation.");

            details.Add(detail);

            foreach (var path in repository.IncludePaths) details.Add($"Include Git path \"{PersonText.LongValue(path)}\".");
            foreach (var path in repository.ExcludePaths) details.Add($"Exclude Git path \"{PersonText.LongValue(path)}\".");
        }

        if (includePollingNote)
            details.Add("The first poll establishes the Git baseline. Later commits that match the path filters can create a release in the selected channel.");

        return details;
    }

    private static List<string> DescribeExternalFeed(string configurationJson, bool includePollingNote)
    {
        var details = new List<string>();
        using var document = JsonDocument.Parse(configurationJson);
        var root = document.RootElement;
        IEnumerable<JsonElement> sources = root.TryGetProperty("sources", out var entries) && entries.ValueKind == JsonValueKind.Array
            ? entries.EnumerateArray()
            : [root];

        foreach (var source in sources)
        {
            var action = PersonText.Value(source.TryGetProperty("actionName", out var a) ? a.GetString() : string.Empty);
            var reference = PersonText.Value(source.TryGetProperty("packageReferenceName", out var r) ? r.GetString() : string.Empty);

            details.Add(reference.Length == 0
                ? $"Watch primary package on action \"{action}\"."
                : $"Watch package reference \"{reference}\" on action \"{action}\".");
        }

        if (includePollingNote)
            details.Add("The first poll establishes a baseline. Later versions matching the channel rules can create a release automatically.");

        return details;
    }

    internal static string DescribeTriggerKind(string triggerType) => triggerType switch
    {
        ProjectTriggerTypes.Scheduled => "scheduled deployment",
        ProjectTriggerTypes.DeploymentTarget => "auto-deploy trigger",
        ProjectTriggerTypes.GitRepository => "Git repository trigger",
        ProjectTriggerTypes.ExternalFeed => "external feed trigger",
        _ => $"{V(triggerType)} trigger"
    };

    private static string DescribeTriggerAction(string triggerType, string actionType) => (triggerType, actionType) switch
    {
        (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestRelease) => "Scheduled: Deploy latest release from source environment",
        (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployNewRelease) => "Scheduled: Create and deploy new release",
        (ProjectTriggerTypes.Scheduled, ProjectTriggerActions.DeployLatestReleaseToEnvironment) => "Scheduled: Deploy latest release in channel",
        (ProjectTriggerTypes.DeploymentTarget, ProjectTriggerActions.AutoDeploy) => "Deployment target: Auto-deploy",
        (ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease) => "Git repository: Create release",
        (ProjectTriggerTypes.ExternalFeed, ProjectTriggerActions.CreateRelease) => "External feed: Create release",
        _ => $"{V(triggerType)} / {V(actionType)}"
    };

    internal static string DescribeAction(ProjectTriggerPreviewDto preview) => DescribeAction(
        preview.ActionType,
        preview.ChannelId,
        preview.ChannelName,
        preview.SourceEnvironmentId,
        preview.SourceEnvironmentName,
        preview.DestinationEnvironments,
        preview.AllDestinationEnvironments,
        preview.EventCategories);

    private static string DescribeAction(
        string actionType,
        int? channelId,
        string channelName,
        int? sourceEnvironmentId,
        string sourceEnvironmentName,
        IReadOnlyCollection<ProjectTriggerPreviewEnvironmentDto> destinations,
        bool allDestinations,
        IReadOnlyCollection<string> eventCategories)
    {
        var destText = FormatDestinations(destinations, allDestinations);
        var channelText = channelId is int chId ? $"channel \"{V(channelName ?? $"#{chId}")}\" (#{chId})" : "any channel";

        return actionType switch
        {
            ProjectTriggerActions.DeployLatestRelease =>
                $"Promote the latest successful release from {FormatEnv(sourceEnvironmentId, sourceEnvironmentName)} to {destText} ({channelText})",
            ProjectTriggerActions.DeployNewRelease =>
                $"Create and deploy a new release in {channelText} to {destText}",
            ProjectTriggerActions.DeployLatestReleaseToEnvironment =>
                $"Deploy the latest release in {channelText} to {destText}",
            ProjectTriggerActions.AutoDeploy =>
                $"Automatically deploy to targets in {destText} when a target becomes available ({DescribeEventCategories(eventCategories)})",
            ProjectTriggerActions.CreateRelease =>
                $"Create a new release in {channelText}",
            _ => V(actionType)
        };
    }

    private static string FormatChannel(int? channelId, string channelName) =>
        channelId is int chId ? $"\"{V(channelName ?? $"#{chId}")}\" (#{chId})" : "(any)";

    private static string FormatScheduleWithZone(string scheduleSummary, string timeZoneId) =>
        scheduleSummary == null ? "(none)" : $"{V(scheduleSummary)} ({V(timeZoneId)})";

    internal static string DescribeEventCategories(IReadOnlyCollection<string> categories)
    {
        if (categories == null || categories.Count == 0) return "default availability events";

        var labels = categories.Select(c => c switch
        {
            DeploymentTargetTriggerConfiguration.MachineEnabled => "target enabled",
            DeploymentTargetTriggerConfiguration.MachineFoundHealthy => "target healthy",
            DeploymentTargetTriggerConfiguration.MachineFoundWithWarnings => "target healthy with warnings",
            DeploymentTargetTriggerConfiguration.MachineCreated => "target created",
            DeploymentTargetTriggerConfiguration.MachineDeploymentRelatedPropertyModified => "target properties changed",
            DeploymentTargetTriggerConfiguration.MachineDisabled => "target disabled",
            DeploymentTargetTriggerConfiguration.MachineFoundUnavailable => "target unavailable",
            _ => V(c)
        });

        return string.Join(", ", labels);
    }

    internal static string FormatTags(IReadOnlyCollection<string> tags) =>
        tags is { Count: > 0 } ? string.Join(", ", tags.Select(V)) : "any target tag";

    private static string FormatDays(DayOfWeek[] days)
    {
        if (days == null || days.Length == 0) return "day";

        var distinct = days.Distinct().ToHashSet();

        if (distinct.Count == 7) return "day";

        if (distinct.Count == 5
            && distinct.Contains(DayOfWeek.Monday)
            && distinct.Contains(DayOfWeek.Tuesday)
            && distinct.Contains(DayOfWeek.Wednesday)
            && distinct.Contains(DayOfWeek.Thursday)
            && distinct.Contains(DayOfWeek.Friday))
            return "weekday (Mon–Fri)";

        return string.Join(", ", days);
    }

    private static string FormatIntervalUnit(string interval, int every) =>
        string.Equals(interval, "Hours", StringComparison.OrdinalIgnoreCase)
            ? every == 1 ? "hour" : "hours"
            : every == 1 ? "minute" : "minutes";

    private static string FormatDestinations(IReadOnlyCollection<ProjectTriggerPreviewEnvironmentDto> destinations, bool allDestinations)
    {
        if (allDestinations) return "all authorized environments in space";

        if (destinations == null || destinations.Count == 0) return "(none)";

        return string.Join(", ", destinations.Select(e => $"\"{V(e.Name)}\" (#{e.Id})"));
    }

    private static string FormatEnv(int? environmentId, string environmentName) =>
        environmentId is int id ? $"\"{V(environmentName ?? $"#{id}")}\" (#{id})" : "(none)";

    private static string TextOrNone(string value) =>
        string.IsNullOrWhiteSpace(value) ? "(none)" : value.Trim();

    private static string FormatOptionalBool(bool? value) => value switch
    {
        true => "Yes",
        false => "No",
        null => "(not applicable)"
    };

    private static string V(string value) => PersonText.Value(value);

    private static string BuildStateStamp(
        string operation,
        Project project,
        ProjectTrigger trigger,
        ProjectTriggerDefinition definition,
        string channelName,
        IReadOnlyDictionary<int, string> envNames,
        IReadOnlyCollection<int> touchedEnvironments)
    {
        var envs = string.Join(",", envNames.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}:{kv.Value}"));
        var touched = string.Join(",", touchedEnvironments.OrderBy(id => id));
        var configHash = HashJson(definition.ConfigurationJson);

        if (trigger == null)
            return $"{operation}:project={project.Id}:{project.IsDisabled};channel={channelName ?? "-"};envs={envs};touched={touched};cfg={configHash}";

        var storedHash = HashJson(trigger.ConfigurationJson);

        return $"{operation}:project={project.Id}:{project.IsDisabled};trigger={trigger.Id}:rev={trigger.Revision}:disabled={trigger.IsDisabled}:deleted={trigger.IsDeleted};stored={storedHash};channel={channelName ?? "-"};envs={envs};touched={touched};cfg={configHash}";
    }

    private static string HashJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "-";

        try
        {
            var canonical = CanonicalJson.Of(JsonNode.Parse(json));

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }
        catch (JsonException)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
        }
    }
}
