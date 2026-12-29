using FluentValidation;
using System.Linq;
using Squid.Core.Validators.Deployments.Runbooks;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.UnitTests.Validators.Deployments.Runbooks;

public class RunbookCommandValidatorTests
{
    [Fact]
    public void Create_ValidCommand_Passes()
    {
        var result = new CreateRunbookCommandValidator().Validate(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = 10,
                SpaceId = 20,
                Name = "Payment Recovery",
                Description = "Handles failed payments",
                Tags = ["recovery", "payments"]
            }
        });

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, "Recovery")]
    [InlineData(10, "")]
    [InlineData(10, " ")]
    public void Create_InvalidProjectOrName_Fails(int projectId, string name)
    {
        var result = new CreateRunbookCommandValidator().Validate(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = projectId,
                SpaceId = 20,
                Name = name
            }
        });

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Create_OverlongAndDuplicateTagLimits_AreRejected()
    {
        var tooMany = Enumerable.Range(0, 51).Select(index => $"tag-{index}").ToList();
        var tooLong = new List<string> { new('a', 101) };

        new CreateRunbookCommandValidator().Validate(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = 10,
                SpaceId = 20,
                Name = "Recovery",
                Tags = tooMany
            }
        }).IsValid.ShouldBeFalse();

        new CreateRunbookCommandValidator().Validate(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = 10,
                SpaceId = 20,
                Name = "Recovery",
                Tags = tooLong
            }
        }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Update_WithoutSpace_AllowsHeaderInjection()
    {
        var result = new UpdateRunbookCommandValidator().Validate(new UpdateRunbookCommand
        {
            Id = 30,
            ProjectId = 10,
            Runbook = new UpdateRunbookModel
            {
                Name = "Updated"
            }
        });

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(30, 0)]
    public void Update_InvalidIdentity_Fails(int id, int projectId)
    {
        var result = new UpdateRunbookCommandValidator().Validate(new UpdateRunbookCommand
        {
            Id = id,
            ProjectId = projectId,
            Runbook = new UpdateRunbookModel { Name = "Updated" }
        });

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public void CopyAndDelete_RequireSourceAndProjectIdentity()
    {
        new CopyRunbookCommandValidator().Validate(new CopyRunbookCommand
        {
            SourceRunbookId = 30,
            ProjectId = 10
        }).IsValid.ShouldBeTrue();

        new CopyRunbookCommandValidator().Validate(new CopyRunbookCommand
        {
            SourceRunbookId = 0,
            ProjectId = 10
        }).IsValid.ShouldBeFalse();

        new DeleteRunbookCommandValidator().Validate(new DeleteRunbookCommand
        {
            Id = 30,
            ProjectId = 10
        }).IsValid.ShouldBeTrue();

        new DeleteRunbookCommandValidator().Validate(new DeleteRunbookCommand
        {
            Id = 30,
            ProjectId = 0
        }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetRunbook_ValidRequest_Passes()
    {
        var result = new GetRunbookRequestValidator().Validate(new GetRunbookRequest
        {
            Id = 30,
            ProjectId = 10,
            SpaceId = 20
        });

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public void GetRunbook_WithoutSpace_AllowsHeaderInjection()
    {
        var result = new GetRunbookRequestValidator().Validate(new GetRunbookRequest
        {
            Id = 30,
            ProjectId = 10
        });

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 10, 20)]
    [InlineData(30, 0, 20)]
    [InlineData(30, 10, 0)]
    public void GetRunbook_InvalidIdentity_Fails(int id, int projectId, int spaceId)
    {
        var result = new GetRunbookRequestValidator().Validate(new GetRunbookRequest
        {
            Id = id,
            ProjectId = projectId,
            SpaceId = spaceId
        });

        result.IsValid.ShouldBeFalse();
    }

    [Fact]
    public void PublishRunbook_ValidatesRequiredIds()
    {
        new PublishRunbookCommandValidator().Validate(new PublishRunbookCommand
        {
            Id = 30,
            ProjectId = 10,
            SpaceId = 1
        }).IsValid.ShouldBeTrue();

        new PublishRunbookCommandValidator().Validate(new PublishRunbookCommand
        {
            Id = 0,
            ProjectId = 10
        }).IsValid.ShouldBeFalse();

        new PublishRunbookCommandValidator().Validate(new PublishRunbookCommand
        {
            Id = 30,
            ProjectId = 0
        }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void RunRunbook_ValidatesRequiredIdsAndOptionalSnapshot()
    {
        new RunRunbookCommandValidator().Validate(new RunRunbookCommand
        {
            Id = 30,
            ProjectId = 10,
            EnvironmentId = 5,
            SpaceId = 1,
            ExpectedSnapshotId = 7
        }).IsValid.ShouldBeTrue();

        new RunRunbookCommandValidator().Validate(new RunRunbookCommand
        {
            Id = 30,
            ProjectId = 10,
            EnvironmentId = 0
        }).IsValid.ShouldBeFalse();

        new RunRunbookCommandValidator().Validate(new RunRunbookCommand
        {
            Id = 30,
            ProjectId = 10,
            EnvironmentId = 5,
            ExpectedSnapshotId = 0
        }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetEligibleEnvironments_ValidatesRequiredIds()
    {
        new GetRunbookEligibleEnvironmentsRequestValidator().Validate(new GetRunbookEligibleEnvironmentsRequest
        {
            Id = 30,
            ProjectId = 10
        }).IsValid.ShouldBeTrue();

        new GetRunbookEligibleEnvironmentsRequestValidator().Validate(new GetRunbookEligibleEnvironmentsRequest
        {
            Id = 0,
            ProjectId = 10
        }).IsValid.ShouldBeFalse();

        new GetRunbookEligibleEnvironmentsRequestValidator().Validate(new GetRunbookEligibleEnvironmentsRequest
        {
            Id = 30,
            ProjectId = 0
        }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetRunbooks_ValidatesProjectAndOptionalSpaceId()
    {
        new GetRunbooksRequestValidator().Validate(new GetRunbooksRequest { ProjectId = 10 }).IsValid.ShouldBeTrue();
        new GetRunbooksRequestValidator().Validate(new GetRunbooksRequest { ProjectId = 10, SpaceId = 1 }).IsValid.ShouldBeTrue();
        new GetRunbooksRequestValidator().Validate(new GetRunbooksRequest { ProjectId = 0 }).IsValid.ShouldBeFalse();
        new GetRunbooksRequestValidator().Validate(new GetRunbooksRequest { ProjectId = 10, SpaceId = 0 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetRunbookRuns_ValidatesRunbookProjectAndOptionalSpaceId()
    {
        new GetRunbookRunsRequestValidator().Validate(new GetRunbookRunsRequest { Id = 30, ProjectId = 10 }).IsValid.ShouldBeTrue();
        new GetRunbookRunsRequestValidator().Validate(new GetRunbookRunsRequest { Id = 0, ProjectId = 10 }).IsValid.ShouldBeFalse();
        new GetRunbookRunsRequestValidator().Validate(new GetRunbookRunsRequest { Id = 30, ProjectId = 0 }).IsValid.ShouldBeFalse();
        new GetRunbookRunsRequestValidator().Validate(new GetRunbookRunsRequest { Id = 30, ProjectId = 10, SpaceId = 0 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetRunbookRun_ValidatesRunIdAndOptionalSpaceId()
    {
        new GetRunbookRunRequestValidator().Validate(new GetRunbookRunRequest { RunId = 47 }).IsValid.ShouldBeTrue();
        new GetRunbookRunRequestValidator().Validate(new GetRunbookRunRequest { RunId = 47, SpaceId = 1 }).IsValid.ShouldBeTrue();
        new GetRunbookRunRequestValidator().Validate(new GetRunbookRunRequest { RunId = 0 }).IsValid.ShouldBeFalse();
        new GetRunbookRunRequestValidator().Validate(new GetRunbookRunRequest { RunId = 47, SpaceId = 0 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void GetRunbookRunLogs_ValidatesRunIdCursorTakeAndSpaceId()
    {
        new GetRunbookRunLogsRequestValidator().Validate(new GetRunbookRunLogsRequest { RunId = 47, AfterSequenceNumber = 0, Take = 10, SpaceId = 1 }).IsValid.ShouldBeTrue();
        new GetRunbookRunLogsRequestValidator().Validate(new GetRunbookRunLogsRequest { RunId = 0 }).IsValid.ShouldBeFalse();
        new GetRunbookRunLogsRequestValidator().Validate(new GetRunbookRunLogsRequest { RunId = 47, SpaceId = 0 }).IsValid.ShouldBeFalse();
        new GetRunbookRunLogsRequestValidator().Validate(new GetRunbookRunLogsRequest { RunId = 47, AfterSequenceNumber = -1 }).IsValid.ShouldBeFalse();
        new GetRunbookRunLogsRequestValidator().Validate(new GetRunbookRunLogsRequest { RunId = 47, Take = 0 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void CancelRunbookRun_ValidatesRunIdAndOptionalSpaceId()
    {
        new CancelRunbookRunCommandValidator().Validate(new CancelRunbookRunCommand { RunId = 47 }).IsValid.ShouldBeTrue();
        new CancelRunbookRunCommandValidator().Validate(new CancelRunbookRunCommand { RunId = 47, SpaceId = 2 }).IsValid.ShouldBeTrue();
        new CancelRunbookRunCommandValidator().Validate(new CancelRunbookRunCommand { RunId = 0 }).IsValid.ShouldBeFalse();
        new CancelRunbookRunCommandValidator().Validate(new CancelRunbookRunCommand { RunId = 47, SpaceId = 0 }).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void Update_ValidatesAllowedEnvironmentIdsAndRetentionPolicy()
    {
        UpdateRunbookCommand Build(int[] envIds = null, RunbookRunRetentionPolicy policy = null) => new()
        {
            Id = 30,
            ProjectId = 10,
            Runbook = new UpdateRunbookModel
            {
                Name = "Updated",
                AllowedEnvironmentIds = envIds,
                RunRetentionPolicy = policy
            }
        };

        var validator = new UpdateRunbookCommandValidator();

        validator.Validate(Build(envIds: [])).IsValid.ShouldBeTrue();
        validator.Validate(Build(envIds: [1, 2])).IsValid.ShouldBeTrue();
        validator.Validate(Build(envIds: [1, 0])).IsValid.ShouldBeFalse();
        validator.Validate(Build(envIds: [-1])).IsValid.ShouldBeFalse();

        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Default))).IsValid.ShouldBeTrue();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Forever))).IsValid.ShouldBeTrue();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Runs, 10))).IsValid.ShouldBeTrue();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Days, 30))).IsValid.ShouldBeTrue();

        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Default, 5))).IsValid.ShouldBeFalse();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Forever, 5))).IsValid.ShouldBeFalse();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Runs, 0))).IsValid.ShouldBeFalse();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Runs, null))).IsValid.ShouldBeFalse();
        validator.Validate(Build(policy: new(RunbookRunRetentionMode.Days, -1))).IsValid.ShouldBeFalse();
    }
}
