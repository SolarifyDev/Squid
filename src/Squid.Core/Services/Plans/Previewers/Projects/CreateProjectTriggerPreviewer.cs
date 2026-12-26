using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.Plans.Previewers.Projects;

public sealed class CreateProjectTriggerPreviewer(IProjectTriggerManagementService triggers) : OperationPreviewer<CreateProjectTriggerCommand>
{
    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(CreateProjectTriggerCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        if (preview.Deferred.Any(issue => issue.Code == PlanIssueCodes.UnresolvedReference)) return [];

        try
        {
            var (definition, resources) = await triggers.ValidateCreateAsync(command, ct).ConfigureAwait(false);
            var state = command.IsDisabled ? "disabled" : "enabled";

            preview.Details.Add($"Create {state} trigger \"{PersonText.Value(command.Name.Trim())}\" ({definition.TriggerType} / {definition.ActionType}) for project #{definition.ProjectId}.");

            if (resources.ChannelId is int channelId) preview.Details.Add($"Channel #{channelId}.");
            if (definition.TriggerType == ProjectTriggerTypes.ExternalFeed) DescribeExternalFeed(command.Configuration, preview);

            return resources.Destinations.Concat(new[] { resources.SourceEnvironmentId }.OfType<int>()).Distinct().ToArray();
        }
        catch (ValidationException ex)
        {
            preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Message = ex.Message });
        }
        catch (PermissionDeniedException ex)
        {
            preview.Blockers.Add(PlanIssues.Single(ex));
        }
        catch (ProjectTriggerNotFoundException ex)
        {
            preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.NotFound, Message = ex.Message });
        }

        return [];
    }

    private static void DescribeExternalFeed(JsonElement configuration, PlanOperationPreviewDto preview)
    {
        IEnumerable<JsonElement> sources = configuration.TryGetProperty("sources", out var entries) ? entries.EnumerateArray() : [configuration];

        foreach (var source in sources)
        {
            var action = PersonText.Value(source.GetProperty("actionName").GetString());
            var reference = PersonText.Value(source.GetProperty("packageReferenceName").GetString());

            preview.Details.Add($"Watch package reference \"{reference}\" on action \"{action}\".");
        }

        preview.Details.Add("The first poll establishes a baseline. Later versions matching the channel rules can create a release automatically.");
    }
}
