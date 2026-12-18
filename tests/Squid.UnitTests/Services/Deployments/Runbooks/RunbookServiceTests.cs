using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Runbook;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookServiceTests
{
    private const int SpaceId = 1;
    private const int ProjectId = 10;
    private const int ProjectGroupId = 3;
    private const int RunbookId = 42;
    private const int UserId = 7;

    private readonly Mock<IRunbookDataProvider> _runbookDataProvider = new();
    private readonly Mock<IRunbookAggregateDataProvider> _aggregateDataProvider = new();
    private readonly Mock<IProjectDataProvider> _projectDataProvider = new();
    private readonly Mock<IAuthorizationService> _authorizationService = new();
    private readonly Mock<ICurrentUser> _currentUser = new();
    private readonly Mock<IRunbookPublicationDataProvider> _publicationDataProvider = new();
    private readonly Mock<IEnvironmentDataProvider> _environmentDataProvider = new();
    private readonly Mock<IMachineDataProvider> _machineDataProvider = new();
    private readonly Mock<IRunbookRunDataProvider> _runbookRunDataProvider = new();
    private readonly Mock<IServerTaskDataProvider> _serverTaskDataProvider = new();
    private readonly Mock<ISquidBackgroundJobClient> _backgroundJobClient = new();

    private readonly RunbookService _service;

    public RunbookServiceTests()
    {
        _currentUser.SetupGet(u => u.Id).Returns(UserId);
        _currentUser.SetupGet(u => u.IsInternal).Returns(false);

        _projectDataProvider
            .Setup(p => p.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Project { Id = ProjectId, SpaceId = SpaceId, ProjectGroupId = ProjectGroupId, Name = "Test Project" });

        _aggregateDataProvider
            .Setup(a => a.UpdateMetadataAsync(
                It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Runbook r, string name, string desc, string tagsJson, CancellationToken _) =>
            {
                r.Name = name;
                r.Description = desc;
                r.TagsJson = tagsJson;
                return r;
            });

        _service = new RunbookService(
            _runbookDataProvider.Object,
            _aggregateDataProvider.Object,
            _projectDataProvider.Object,
            _authorizationService.Object,
            _currentUser.Object,
            _publicationDataProvider.Object,
            _environmentDataProvider.Object,
            _machineDataProvider.Object,
            _runbookRunDataProvider.Object,
            _serverTaskDataProvider.Object,
            _backgroundJobClient.Object);
    }

    // === EnsureCanManageRunHistoryAsync (RunRetentionPolicy) ===

    [Fact]
    public async Task UpdateRunbookAsync_ModifyingRunRetentionPolicy_RejectedForEnvironmentScopedUser()
    {
        SetupRunbook(new Runbook { Id = RunbookId, ProjectId = ProjectId, SpaceId = SpaceId, Name = "Backup" });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var command = new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Backup",
                RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 5)
            }
        };

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.UpdateRunbookAsync(command));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
        _aggregateDataProvider.Verify(
            a => a.UpdateMetadataAsync(It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdateRunbookAsync_ModifyingRunRetentionPolicy_AllowedForUnrestrictedUser()
    {
        var runbook = new Runbook { Id = RunbookId, ProjectId = ProjectId, SpaceId = SpaceId, Name = "Backup" };
        SetupRunbook(runbook);
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int>()));

        var policy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Days, 14);
        var result = await _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Backup",
                RunRetentionPolicy = policy
            }
        });

        result.RunRetentionPolicy.ShouldBe(policy);
        runbook.RunRetentionPolicy.ShouldBe(policy);
    }

    [Fact]
    public async Task UpdateRunbookAsync_UnchangedRunRetentionPolicy_AllowedForEnvironmentScopedUser()
    {
        var existingPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 20);
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Backup",
            AllowedEnvironmentIds = [100],
            RunRetentionPolicy = existingPolicy
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var result = await _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Backup Renamed",
                RunRetentionPolicy = existingPolicy
            }
        });

        result.Name.ShouldBe("Backup Renamed");
    }

    // === EnsureCanChangeAllowedEnvironmentsAsync ===

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserAddingUncoveredEnvironment_RejectedWith403()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = [100]
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100, 200]
            }
        }));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
        _aggregateDataProvider.Verify(
            a => a.UpdateMetadataAsync(It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserClearingAllowedEnvironments_RejectedWith403()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = [100]
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = []
            }
        }));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
        _aggregateDataProvider.Verify(
            a => a.UpdateMetadataAsync(It.IsAny<Runbook>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserNarrowingFromAllEnvironments_RejectedWith403()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = []
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100]
            }
        }));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
    }

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserSendingUnchangedAllowedEnvironments_AllowedWhenCovered()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = [100, 200]
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100, 200 }));
        _environmentDataProvider
            .Setup(e => e.GetEnvironmentsByIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 100, 200 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Environment>
            {
                new() { Id = 100, SpaceId = SpaceId },
                new() { Id = 200, SpaceId = SpaceId }
            });

        var result = await _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [200, 100, 100]
            }
        });

        result.AllowedEnvironmentIds.ShouldBe([100, 200]);
    }

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserWithoutCoverageOfExistingEnvironments_Denied()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = [100, 200]
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy Renamed"
            }
        }));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
    }

    [Fact]
    public async Task UpdateRunbookAsync_EnvironmentScopedUserChangingCoveredEnvironments_Allowed()
    {
        SetupRunbook(new Runbook
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Name = "Deploy",
            AllowedEnvironmentIds = [100]
        });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100, 200 }));
        _environmentDataProvider
            .Setup(e => e.GetEnvironmentsByIdsAsync(It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 100, 200 })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Environment>
            {
                new() { Id = 100, SpaceId = SpaceId },
                new() { Id = 200, SpaceId = SpaceId }
            });

        var result = await _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100, 200]
            }
        });

        result.AllowedEnvironmentIds.ShouldBe([100, 200]);
    }

    // === runbook.invalid_allowed_environments ===

    [Fact]
    public async Task UpdateRunbookAsync_MissingAllowedEnvironmentId_ThrowsValidationException()
    {
        SetupRunbook(new Runbook { Id = RunbookId, ProjectId = ProjectId, SpaceId = SpaceId, Name = "Deploy" });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int>()));
        _environmentDataProvider
            .Setup(e => e.GetEnvironmentsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Environment> { new() { Id = 100, SpaceId = SpaceId } });

        var ex = await Should.ThrowAsync<RunbookValidationException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [100, 999]
            }
        }));

        ex.Code.ShouldBe("runbook.invalid_allowed_environments");
        ex.Field.ShouldBe(nameof(UpdateRunbookModel.AllowedEnvironmentIds));
    }

    [Fact]
    public async Task UpdateRunbookAsync_ForeignSpaceAllowedEnvironmentId_ThrowsValidationException()
    {
        SetupRunbook(new Runbook { Id = RunbookId, ProjectId = ProjectId, SpaceId = SpaceId, Name = "Deploy" });
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int>()));
        _environmentDataProvider
            .Setup(e => e.GetEnvironmentsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Environment> { new() { Id = 500, SpaceId = SpaceId + 1 } });

        var ex = await Should.ThrowAsync<RunbookValidationException>(() => _service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = "Deploy",
                AllowedEnvironmentIds = [500]
            }
        }));

        ex.Code.ShouldBe("runbook.invalid_allowed_environments");
        ex.Field.ShouldBe(nameof(UpdateRunbookModel.AllowedEnvironmentIds));
    }

    // === DeleteRunbookAsync ===

    [Fact]
    public async Task DeleteRunbookAsync_EnvironmentScopedUser_RejectedWith403()
    {
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int> { 100 }));

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => _service.DeleteRunbookAsync(new DeleteRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId
        }));

        ex.Permission.ShouldBe(Permission.RunbookEdit);
        _aggregateDataProvider.Verify(
            a => a.DeleteAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteRunbookAsync_UnrestrictedUser_DeletesRunbook()
    {
        SetupEditScopeGrants(new RoleScopeGrant(new HashSet<int> { ProjectId }, new HashSet<int>(), new HashSet<int>()));

        var result = await _service.DeleteRunbookAsync(new DeleteRunbookCommand
        {
            Id = RunbookId,
            ProjectId = ProjectId,
            SpaceId = SpaceId
        });

        result.Id.ShouldBe(RunbookId);
        _aggregateDataProvider.Verify(
            a => a.DeleteAsync(RunbookId, ProjectId, SpaceId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private void SetupRunbook(Runbook runbook)
    {
        _runbookDataProvider
            .Setup(r => r.GetRunbookByIdAndProjectAsync(runbook.Id, runbook.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(runbook);
        _runbookDataProvider
            .Setup(r => r.GetRunbookByIdAndProjectForUpdateAsync(runbook.Id, runbook.ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(runbook);
    }

    private void SetupEditScopeGrants(params RoleScopeGrant[] grants)
    {
        _authorizationService
            .Setup(a => a.GetScopeGrantsAsync(
                It.Is<ResourceScopeRequest>(req => req.UserId == UserId && req.Permission == Permission.RunbookEdit && req.SpaceId == SpaceId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(grants);
    }
}
