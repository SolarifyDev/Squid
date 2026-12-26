using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Deployments.Process;

public enum ProcessContextKind
{
    ProjectDeployment = 1,
    Runbook = 2
}

public sealed record ProcessContext(
    int ProcessId,
    int ProjectId,
    int SpaceId,
    ProcessContextKind Kind,
    int? RunbookId)
{
    public int? ProjectGroupId { get; init; }
    public int[] AllowedEnvironmentIds { get; init; }
}

public sealed record ProcessContextRequest(
    int ProcessId,
    int? SpaceId = null,
    int? ProjectId = null,
    int? RunbookId = null);

public interface IProcessContextGuard : IScopedDependency
{
    Task<ProcessContext> ResolveAsync(
        ProcessContextRequest request,
        bool allowRunbook,
        CancellationToken cancellationToken = default);

    Task<ProcessContext> ResolveForReadAsync(
        ProcessContextRequest request,
        CancellationToken cancellationToken = default);

    Task<ProcessContext> ResolveForWriteAsync(
        ProcessContextRequest request,
        CancellationToken cancellationToken = default);

    Task<ProcessContext> ResolveProjectDeploymentAsync(
        int processId,
        int? projectId = null,
        int? spaceId = null,
        int? runbookId = null,
        CancellationToken cancellationToken = default);

    Task EnsurePermissionAsync(
        ProcessContext context,
        bool write,
        CancellationToken cancellationToken = default);
}

public class ProcessContextGuard(
    IRepository repository,
    IAuthorizationService authorizationService,
    ICurrentUser currentUser,
    IProjectAccessReader projectAccess = null) : IProcessContextGuard
{
    private const string ContextMismatchMessage =
        "The requested deployment process does not match the requested context.";
    public Task<ProcessContext> ResolveAsync(
        ProcessContextRequest request,
        bool allowRunbook,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return ResolveCoreAsync(request, allowRunbook, cancellationToken);
    }

    public async Task<ProcessContext> ResolveForReadAsync(
        ProcessContextRequest request,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveAsync(request, allowRunbook: true, cancellationToken).ConfigureAwait(false);
        await EnsurePermissionAsync(context, write: false, cancellationToken).ConfigureAwait(false);
        return context;
    }

    public async Task<ProcessContext> ResolveForWriteAsync(
        ProcessContextRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var context = await ResolveCoreAsync(request, allowRunbook: true, cancellationToken, lockRunbookForShare: true).ConfigureAwait(false);
        await EnsurePermissionAsync(context, write: true, cancellationToken).ConfigureAwait(false);
        return context;
    }

    public async Task<ProcessContext> ResolveProjectDeploymentAsync(
        int processId,
        int? projectId = null,
        int? spaceId = null,
        int? runbookId = null,
        CancellationToken cancellationToken = default)
    {
        var context = await ResolveCoreAsync(
            new ProcessContextRequest(processId, spaceId, projectId, runbookId),
            allowRunbook: false,
            cancellationToken).ConfigureAwait(false);

        if (context.Kind != ProcessContextKind.ProjectDeployment)
        {
            throw new ProcessContextMismatchException(
                "The requested process is not a project deployment process.");
        }

        return context;
    }

    public async Task EnsurePermissionAsync(
        ProcessContext context,
        bool write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (currentUser.IsInternal)
        {
            return;
        }

        var userId = currentUser.Id;
        if (userId == null)
        {
            var permission = ResolvePermission(context, write);
            throw new PermissionDeniedException(
                permission,
                "Authorization rejected: user identity not resolved.");
        }

        var requiredPermission = ResolvePermission(context, write);
        await authorizationService.EnsurePermissionAsync(
            new PermissionCheckRequest
            {
                UserId = userId.Value,
                Permission = requiredPermission,
                SpaceId = context.SpaceId > 0 ? context.SpaceId : null,
                ProjectId = context.ProjectId > 0 ? context.ProjectId : null,
                ProjectGroupId = context.ProjectGroupId
            },
            cancellationToken).ConfigureAwait(false);

        if (write && context.Kind == ProcessContextKind.Runbook && context.AllowedEnvironmentIds != null)
        {
            var grants = await authorizationService.GetScopeGrantsAsync(
                new ResourceScopeRequest
                {
                    UserId = userId.Value,
                    Permission = requiredPermission,
                    SpaceId = context.SpaceId > 0 ? context.SpaceId : null
                },
                cancellationToken).ConfigureAwait(false);
            var projectScope = new ResourceScopeTarget(context.ProjectId, context.ProjectGroupId);
            var access = projectAccess == null
                ? ProjectAccessLevels.AllFollowSpace
                : await projectAccess.GetLevelsAsync([new PermissionGrants(requiredPermission, grants)], [projectScope], cancellationToken).ConfigureAwait(false);
            var allowed = context.AllowedEnvironmentIds.Length == 0
                ? grants.Any(grant => !ResourceScopeRules.IsEnvironmentRestricted(grant) && ResourceScopeRules.Allows(grant, projectScope, access))
                : ResourceScopeRules.Covers(grants, context.AllowedEnvironmentIds.Select(id => new ResourceScopeTarget(context.ProjectId, context.ProjectGroupId, id)).ToArray(), access);

            if (!allowed)
            {
                throw new PermissionDeniedException(
                    requiredPermission,
                    "Runbook edit permission does not cover all environments allowed by this Runbook.");
            }
        }
    }

    private async Task<ProcessContext> ResolveCoreAsync(
        ProcessContextRequest request,
        bool allowRunbook,
        CancellationToken cancellationToken,
        bool lockRunbookForShare = false)
    {
        if (request.ProcessId <= 0)
        {
            throw new ProcessContextMismatchException("A positive ProcessId is required.");
        }

        var process = await repository.QueryNoTracking<DeploymentProcess>(
                p => p.Id == request.ProcessId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (process == null)
        {
            throw new DeploymentEntityNotFoundException("DeploymentProcess", request.ProcessId);
        }

        return process.ProcessKind switch
        {
            DeploymentProcessKind.ProjectDeployment => await ResolveProjectContextAsync(process, request, cancellationToken).ConfigureAwait(false),
            DeploymentProcessKind.Runbook => allowRunbook
                ? await ResolveRunbookContextAsync(process, request, lockRunbookForShare, cancellationToken).ConfigureAwait(false)
                : throw new ProcessContextMismatchException(ContextMismatchMessage),
            _ => throw new ProcessContextMismatchException(
                $"Unsupported deployment process kind '{process.ProcessKind}'.")
        };
    }

    private async Task<ProcessContext> ResolveProjectContextAsync(
        DeploymentProcess process,
        ProcessContextRequest request,
        CancellationToken cancellationToken)
    {
        if (request.RunbookId.HasValue)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        if (process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        Persistence.Entities.Deployments.Project project = null;
        if (process.ProjectId > 0)
        {
            project = await repository.QueryNoTracking<Persistence.Entities.Deployments.Project>(
                    p => p.Id == process.ProjectId)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        project ??= await repository.QueryNoTracking<Persistence.Entities.Deployments.Project>(
                p => p.DeploymentProcessId == process.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var effectiveProjectId = project?.Id ?? process.ProjectId;
        var effectiveSpaceId = project?.SpaceId ?? (process.SpaceId > 0 ? process.SpaceId : request.SpaceId ?? 0);

        if (request.ProjectId.HasValue && effectiveProjectId > 0 && request.ProjectId.Value != effectiveProjectId)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        return new ProcessContext(
            process.Id,
            effectiveProjectId,
            effectiveSpaceId,
            ProcessContextKind.ProjectDeployment,
            null) { ProjectGroupId = project?.ProjectGroupId };
    }

    private async Task<ProcessContext> ResolveRunbookContextAsync(
        DeploymentProcess process,
        ProcessContextRequest request,
        bool lockRunbookForShare,
        CancellationToken cancellationToken)
    {
        if (request.SpaceId.HasValue && request.SpaceId.Value != process.SpaceId)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        var project = await repository.QueryNoTracking<Persistence.Entities.Deployments.Project>(
                p => p.Id == process.ProjectId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (project == null || project.SpaceId != process.SpaceId)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        if (!request.RunbookId.HasValue || request.RunbookId.Value <= 0)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        if (!process.OwnerId.HasValue)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        if (request.ProjectId.HasValue && request.ProjectId.Value != process.ProjectId)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        if (lockRunbookForShare && repository.Database?.CurrentTransaction != null && repository.Database.IsRelational())
        {
            await repository.Database.ExecuteSqlRawAsync(
                "SELECT id FROM runbook WHERE id = {0} FOR SHARE",
                [request.RunbookId.Value],
                cancellationToken).ConfigureAwait(false);
        }

        var runbook = await repository.QueryNoTracking<Runbook>(
                r => r.Id == request.RunbookId.Value
                     && r.ProcessId == process.Id
                     && r.ProjectId == process.ProjectId
                     && r.SpaceId == process.SpaceId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (runbook == null || process.OwnerId != runbook.Id)
        {
            throw new ProcessContextMismatchException(ContextMismatchMessage);
        }

        return new ProcessContext(
            process.Id,
            runbook.ProjectId,
            runbook.SpaceId,
            ProcessContextKind.Runbook,
            runbook.Id)
        {
            ProjectGroupId = project.ProjectGroupId,
            AllowedEnvironmentIds = runbook.AllowedEnvironmentIds ?? []
        };
    }

    private static Permission ResolvePermission(ProcessContext context, bool write)
    {
        return context.Kind switch
        {
            ProcessContextKind.Runbook when write => Permission.RunbookEdit,
            ProcessContextKind.Runbook => Permission.RunbookView,
            ProcessContextKind.ProjectDeployment when write => Permission.ProcessEdit,
            ProcessContextKind.ProjectDeployment => Permission.ProcessView,
            _ => throw new ProcessContextMismatchException(
                $"Process context kind '{context.Kind}' is not supported.")
        };
    }
}
