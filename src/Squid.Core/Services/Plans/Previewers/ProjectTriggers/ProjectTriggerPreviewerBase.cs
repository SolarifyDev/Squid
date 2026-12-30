using System.Text.Json;
using FluentValidation;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.ProjectTriggers;

public abstract class ProjectTriggerPreviewerBase<TCommand>(IProjectTriggerPreviewService previewService)
    : OperationPreviewer<TCommand>, IOperationStateStamper where TCommand : ICommand
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    // Cache the last previewed command in this scope so StampAsync does not repeat database lookups.
    private (object Command, ProjectTriggerPreviewResult Result) _last;

    protected IProjectTriggerPreviewService PreviewService => previewService;

    protected abstract Task<ProjectTriggerPreviewResult> ExecutePreviewAsync(TCommand command, CancellationToken ct);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(TCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var references = ReferencesOf(preview);

        if (HasDeferredTriggerReference(references))
        {
            preview.Details.Add(DeferredDetail(command));

            return [];
        }

        try
        {
            var result = await PreviewOnceAsync(command, ct).ConfigureAwait(false);

            preview.Rich = JsonSerializer.SerializeToElement(result.Preview, RichOptions);
            preview.Details.AddRange(DetailsOf(result.Preview));

            return result.TouchedEnvironmentIds;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            preview.Blockers.AddRange(PlanIssues.Of(ex, references).Blockers);

            return [];
        }
    }

    public async Task<string> StampAsync(object message, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct)
    {
        if (references is { Count: > 0 }) return null;

        try
        {
            return (await PreviewOnceAsync((TCommand)message, ct).ConfigureAwait(false)).Preview.StateStamp;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            var code = PlanIssues.Of(ex, []).Blockers.FirstOrDefault()?.Code ?? PlanIssueCodes.Rejected;

            return $"refused:{code}:{ex.Message}";
        }
    }

    public static bool IsRefusal(Exception exception) =>
        exception is ValidationException
            or PermissionDeniedException
            or CrossSpaceAccessDeniedException
            or IResourceNotFoundException
            or IResourceConflictException;

    public static IEnumerable<string> DetailsOf(ProjectTriggerPreviewDto preview)
    {
        yield return HeaderLine(preview);

        if (preview.Changes != null)
        {
            if (preview.Changes.Count == 0)
            {
                yield return "No configuration changes (revision update only)";
            }
            else
            {
                foreach (var change in preview.Changes)
                    yield return PersonText.Line($"Change — {change.Field}: {change.Before} -> {change.After}");
            }

            if (preview.NextDueAt is { } updateDue)
                yield return $"Next run: {FormatNextRun(updateDue, preview.TimeZoneId)}";

            yield break;
        }

        yield return $"What it will do: {ProjectTriggerPreviewService.DescribeAction(preview)}";

        if (preview.ScheduleSummary != null)
        {
            var nextRun = preview.NextDueAt is { } due ? $" — next run: {FormatNextRun(due, preview.TimeZoneId)}" : string.Empty;

            yield return $"Schedule: {V(preview.ScheduleSummary)} ({V(preview.TimeZoneId)}){nextRun}";
        }

        if (preview.EventType != null)
            yield return $"Target tags: {ProjectTriggerPreviewService.FormatTags(preview.Tags)}";

        if (preview.ShouldRedeploy is bool shouldRedeploy)
            yield return $"Redeploy if already deployed: {(shouldRedeploy ? "Yes" : "No")}";

        if (preview.ExtraDetails != null)
        {
            foreach (var detail in preview.ExtraDetails)
                yield return detail;
        }
    }

    private async Task<ProjectTriggerPreviewResult> PreviewOnceAsync(TCommand command, CancellationToken ct)
    {
        if (ReferenceEquals(_last.Command, command)) return _last.Result;

        var result = await ExecutePreviewAsync(command, ct).ConfigureAwait(false);

        _last = (command, result);

        return result;
    }

    private static IReadOnlyList<PlanReferenceSite> ReferencesOf(PlanOperationPreviewDto preview) =>
        preview.Deferred.Where(d => d.Code == PlanIssueCodes.UnresolvedReference)
            .Select(d => new PlanReferenceSite(d.Field, null, null))
            .ToList();

    private static bool HasDeferredTriggerReference(IReadOnlyList<PlanReferenceSite> references) =>
        references is { Count: > 0 }
        && (PlanReferences.IsAbout(references, "ProjectId")
            || PlanReferences.IsAbout(references, "TriggerId")
            || references.Any(IsConfigurationReference));

    private static bool IsConfigurationReference(PlanReferenceSite site) =>
        site.Field != null
        && (site.Field.Equals("/configuration", StringComparison.OrdinalIgnoreCase)
            || site.Field.StartsWith("/configuration/", StringComparison.OrdinalIgnoreCase));

    private static string DeferredDetail(TCommand command)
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

        if (command is ProjectTriggerWriteCommand write && !string.IsNullOrWhiteSpace(write.Name))
            return $"{operation} project trigger \"{V(write.Name.Trim())}\" (references an earlier operation; validated when the plan is applied)";

        return $"{operation} project trigger (references an earlier operation; validated when the plan is applied)";
    }

    private static string HeaderLine(ProjectTriggerPreviewDto preview)
    {
        var kind = ProjectTriggerPreviewService.DescribeTriggerKind(preview.TriggerType);

        if (preview.TriggerId is int triggerId)
        {
            var noop = preview.AlreadyInTargetState ? " (already in target state)" : string.Empty;

            return $"{V(preview.Operation)} {kind} \"{V(preview.Name)}\" (#{triggerId}, rev {preview.Revision}) in project \"{V(preview.ProjectName)}\" (#{preview.ProjectId}){noop}";
        }

        var state = preview.IsDisabled ? " (disabled)" : string.Empty;

        return $"Create {kind} \"{V(preview.Name)}\" in project \"{V(preview.ProjectName)}\" (#{preview.ProjectId}){state}";
    }

    private static string FormatNextRun(DateTimeOffset due, string timeZoneId)
    {
        var utc = $"{due.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC";

        if (string.IsNullOrWhiteSpace(timeZoneId)
            || string.Equals(timeZoneId, "UTC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(timeZoneId, "Etc/UTC", StringComparison.OrdinalIgnoreCase)
            || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out var zone))
            return utc;

        var local = TimeZoneInfo.ConvertTime(due, zone);

        return $"{local:yyyy-MM-dd HH:mm:ss} {V(timeZoneId)} ({utc})";
    }

    private static string V(string value) => PersonText.Value(value);
}
