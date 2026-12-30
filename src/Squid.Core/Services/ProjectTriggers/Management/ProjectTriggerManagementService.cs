using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests;
using Squid.Message.Requests.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Core.Services.ProjectTriggers.Management;

public interface IProjectTriggerManagementService : IScopedDependency
{
    Task<PagedResult<ProjectTriggerSummaryDto>> ListAsync(GetProjectTriggersRequest request, CancellationToken ct);

    Task<ProjectTriggerDto> DetailAsync(GetProjectTriggerRequest request, CancellationToken ct);

    Task<PagedResult<ProjectTriggerCapability>> TypesAsync(GetProjectTriggerTypesRequest request, CancellationToken ct);

    Task<PagedResult<ProjectTriggerRunDto>> HistoryAsync(GetProjectTriggerHistoryRequest request, CancellationToken ct);

    Task<ProjectTriggerChangeDto> CreateAsync(CreateProjectTriggerCommand command, CancellationToken ct);

    Task<(ProjectTriggerDefinition Definition, TriggerResourceScope Resources)> ValidateCreateAsync(CreateProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerChangeDto> UpdateAsync(UpdateProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerChangeDto> EnableAsync(EnableProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerChangeDto> DisableAsync(DisableProjectTriggerCommand command, CancellationToken ct);

    Task<ProjectTriggerChangeDto> DeleteAsync(DeleteProjectTriggerCommand command, CancellationToken ct);
}

public sealed partial class ProjectTriggerManagementService : IProjectTriggerManagementService
{
    private readonly IProjectTriggerDataProvider _projectTriggerDataProvider;
    private readonly IProjectTriggerAccess _access;
    private readonly IProjectTriggerRegistry _registry;
    private readonly ICurrentUser _currentUser;

    public ProjectTriggerManagementService(
        IProjectTriggerDataProvider data,
        IProjectTriggerAccess access,
        IProjectTriggerRegistry registry,
        ICurrentUser currentUser)
    {
        _projectTriggerDataProvider = data;
        _access = access;
        _registry = registry;
        _currentUser = currentUser;
    }

    private int UserId => _currentUser.IsInternal ? 0 : _currentUser.Id.GetValueOrDefault();

    public async Task<PagedResult<ProjectTriggerSummaryDto>> ListAsync(
        GetProjectTriggersRequest request, CancellationToken ct)
    {
        var project = await ProjectAsync(request, Permission.ProjectView, ct).ConfigureAwait(false);
        var (skip, take) = PageBounds(request);
        var page = await _projectTriggerDataProvider.ListAsync(project, skip, take, ct).ConfigureAwait(false);

        foreach (var item in page.Items)
        {
            item.IsAvailable = IsAvailable(item.TriggerType, item.ActionType);
            if (!item.IsAvailable) item.UnavailableReason = Unsupported(item.TriggerType, item.ActionType);
        }

        return page;
    }

    public async Task<ProjectTriggerDto> DetailAsync(GetProjectTriggerRequest request, CancellationToken ct)
    {
        var project = await ProjectAsync(request, Permission.ProjectView, ct).ConfigureAwait(false);
        var (model, config) = await _projectTriggerDataProvider.DetailAsync(project, request.TriggerId, ct)
            .ConfigureAwait(false);

        if (model.ActionType == ProjectTriggerActions.CreateRelease
            && await _access.CanViewReleasesAsync(UserId, project, ct).ConfigureAwait(false))
            await _projectTriggerDataProvider.ApplyLastReleaseAsync(model, ct).ConfigureAwait(false);

        model.IsAvailable = IsAvailable(model.TriggerType, model.ActionType);

        if (!model.IsAvailable)
        {
            model.UnavailableReason = Unsupported(model.TriggerType, model.ActionType);
            return model;
        }

        var definition = new ProjectTriggerDefinition(
            project.Id, project.SpaceId, model.TriggerType, model.ActionType, config);

        await ReadConfigurationAsync(model, definition, ct).ConfigureAwait(false);

        return model;
    }

    public async Task<PagedResult<ProjectTriggerCapability>> TypesAsync(
        GetProjectTriggerTypesRequest request, CancellationToken ct)
    {
        await ProjectAsync(request, Permission.ProjectView, ct).ConfigureAwait(false);
        var (skip, take) = PageBounds(request);
        var capabilities = _registry.Capabilities;

        return new PagedResult<ProjectTriggerCapability>
        {
            TotalCount = capabilities.Count,
            Items = capabilities.Skip(skip).Take(take).ToList()
        };
    }

    public async Task<PagedResult<ProjectTriggerRunDto>> HistoryAsync(
        GetProjectTriggerHistoryRequest request, CancellationToken ct)
    {
        var project = await ProjectAsync(request, Permission.ProjectView, ct).ConfigureAwait(false);
        var (skip, take) = PageBounds(request);

        return await _projectTriggerDataProvider.HistoryAsync(
            project, request.TriggerId, skip, take, EnrichHistoryItem, ct).ConfigureAwait(false);
    }

    private void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson)
    {
        if (_registry.TryResolve(model.TriggerType, model.ActionType, out var handler))
            handler.EnrichHistoryItem(model, evidenceJson, actionPlanJson);
    }

    private async Task ReadConfigurationAsync(
        ProjectTriggerDto model, ProjectTriggerDefinition definition, CancellationToken ct)
    {
        try
        {
            // Older payloads may predate this handler. Only expose configuration the installed handler accepts.
            await ValidatedScopeAsync(definition, ct).ConfigureAwait(false);
            model.Configuration = JsonSerializer.Deserialize<JsonElement>(definition.ConfigurationJson);
        }
        catch (ValidationException)
        {
            // The row stays editable so a newer client can repair it, but the opaque stored payload is never returned.
            model.Configuration = null;
            model.UnavailableReason = "The stored configuration is invalid for this trigger.";
        }
    }

    private static string Unsupported(string triggerType, string actionType) =>
        $"Trigger type {triggerType} with action {actionType} is not supported by this server version.";

    private static (int Skip, int Take) PageBounds(PagedRequest request)
    {
        if (request.Skip < 0 || request.Take is < 1 or > PagedRequest.MaxTake)
            throw new ValidationException($"Skip must be non-negative and Take must be between 1 and {PagedRequest.MaxTake}.");

        return (request.Skip, request.Take);
    }

    private Task<Project> ProjectAsync(
        IProjectTriggerProjectScope request, Permission permission, CancellationToken ct)
    {
        return _access.EnsureProjectAsync(UserId, request.ProjectId, request.SpaceId, permission, ct);
    }

    private bool IsAvailable(string triggerType, string actionType) =>
        ProjectTriggerDefinitionValidator.IsAvailable(_registry, triggerType, actionType);

    private Task<TriggerResourceScope> ValidatedScopeAsync(
        ProjectTriggerDefinition definition, CancellationToken ct) =>
        ProjectTriggerDefinitionValidator.ValidateScopeAsync(_registry, definition, ct);
}
