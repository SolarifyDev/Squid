using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.Plans;
using Squid.Message.Models.ProjectTriggers;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.Core.Services.Plans.Previewers.Projects;

public sealed class CreateProjectTriggerPreviewer(IProjectTriggerManagementService triggers, IRepository repository) : OperationPreviewer<CreateProjectTriggerCommand>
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
            if (definition.TriggerType == ProjectTriggerTypes.GitRepository) DescribeGitRepositories(definition.ConfigurationJson, preview);
            if (definition.TriggerType == ProjectTriggerTypes.ExternalFeed) DescribeExternalFeed(command.Configuration, preview);

            if (resources.AllDestinationEnvironments)
                return await repository.QueryNoTracking<DeploymentEnvironment>(e => e.SpaceId == definition.SpaceId)
                    .Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);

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

    private static void DescribeGitRepositories(string configurationJson, PlanOperationPreviewDto preview)
    {
        foreach (var repository in GitRepositoryTriggerConfiguration.Read(configurationJson).Repositories)
        {
            var url = PersonText.Clean(GitRepositoryTriggerConfiguration.NormalizeUrl(repository.Url), int.MaxValue);
            var branch = PersonText.LongValue(repository.Branch);
            var account = repository.AccountId is int id ? $"account #{id}" : "anonymous access";
            var detail = $"Watch branch \"{branch}\" of \"{url}\" using {account}.";
            if (detail.Length > PersonText.MaxDetailLength)
                throw new ValidationException("The escaped Git URL is too long to show in the confirmation.");
            preview.Details.Add(detail);

            foreach (var path in repository.IncludePaths) preview.Details.Add($"Include Git path \"{PersonText.LongValue(path)}\".");
            foreach (var path in repository.ExcludePaths) preview.Details.Add($"Exclude Git path \"{PersonText.LongValue(path)}\".");
        }

        preview.Details.Add("The first poll establishes the Git baseline. Later commits that match the path filters can create a release in the selected channel.");
    }

    private static void DescribeExternalFeed(JsonElement configuration, PlanOperationPreviewDto preview)
    {
        IEnumerable<JsonElement> sources = configuration.TryGetProperty("sources", out var entries) ? entries.EnumerateArray() : [configuration];

        foreach (var source in sources)
        {
            var action = PersonText.Value(source.GetProperty("actionName").GetString());
            var reference = PersonText.Value(source.GetProperty("packageReferenceName").GetString());

            preview.Details.Add(reference.Length == 0
                ? $"Watch primary package on action \"{action}\"."
                : $"Watch package reference \"{reference}\" on action \"{action}\".");
        }

        preview.Details.Add("The first poll establishes a baseline. Later versions matching the channel rules can create a release automatically.");
    }
}
