using System.Net;
using Mediator.Net;
using Microsoft.AspNetCore.Mvc;
using Squid.Api.Controllers;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.UnitTests.Controllers;

public class RunbookControllerTests
{
    [Fact]
    public async Task CreateAsync_DispatchesCreateCommandAndReturnsEnvelope()
    {
        var mediator = new Mock<IMediator>();
        var command = CreateCommand(projectId: 11, spaceId: 7);
        var response = new CreateRunbookResponse
        {
            Data = new RunbookDto { Id = 21, ProjectId = 11, SpaceId = 7, ProcessId = 31 }
        };

        mediator
            .Setup(m => m.SendAsync<CreateRunbookCommand, CreateRunbookResponse>(
                command,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var controller = new RunbookController(mediator.Object);
        var result = await controller.CreateAsync(command, CancellationToken.None);

        var ok = result.ShouldBeOfType<OkObjectResult>();
        ok.Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task PublishAsync_DispatchesPublishCommandAndReturnsEnvelope()
    {
        var mediator = new Mock<IMediator>();
        var command = new PublishRunbookCommand { Id = 21, ProjectId = 11, SpaceId = 7 };
        var response = new PublishRunbookResponse
        {
            Data = new RunbookPublishedSnapshotDto
            {
                Id = 41,
                RunbookId = 21,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = 9
            }
        };

        mediator
            .Setup(m => m.SendAsync<PublishRunbookCommand, PublishRunbookResponse>(
                command,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var controller = new RunbookController(mediator.Object);
        var result = await controller.PublishAsync(command, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task EligibleEnvironmentsAsync_ForwardsRunbookAndScopeIds()
    {
        var mediator = new Mock<IMediator>();
        var response = new GetRunbookEligibleEnvironmentsResponse();
        mediator.Setup(m => m.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                It.Is<GetRunbookEligibleEnvironmentsRequest>(r => r.Id == 21 && r.ProjectId == 11 && r.SpaceId == 7),
                CancellationToken.None))
            .ReturnsAsync(response);
        var controller = new RunbookController(mediator.Object);

        var result = await controller.GetEligibleEnvironmentsAsync(21, 11, 7, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task RunAsync_ReturnsAdmissionStatus(HttpStatusCode code)
    {
        var mediator = new Mock<IMediator>();
        var command = new RunRunbookCommand { Id = 21, ProjectId = 11, SpaceId = 7, EnvironmentId = 9 };
        var response = new RunRunbookResponse { Code = code };
        mediator.Setup(m => m.SendAsync<RunRunbookCommand, RunRunbookResponse>(command, CancellationToken.None))
            .ReturnsAsync(response);
        var controller = new RunbookController(mediator.Object);

        var result = await controller.RunAsync(command, CancellationToken.None);

        var objectResult = result.ShouldBeAssignableTo<ObjectResult>();
        objectResult.StatusCode.ShouldBe((int)code);
        objectResult.Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task GetRunStatusAsync_ForwardsRunIdAndOptionalSpaceId()
    {
        var mediator = new Mock<IMediator>();
        var response = new GetRunbookRunResponse();
        mediator.Setup(m => m.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                It.Is<GetRunbookRunRequest>(r => r.RunId == 47 && r.SpaceId == 7), CancellationToken.None))
            .ReturnsAsync(response);

        var result = await new RunbookController(mediator.Object).GetRunStatusAsync(47, 7, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task GetRunLogsAsync_ForwardsRunIdCursorAndOptionalSpaceId()
    {
        var mediator = new Mock<IMediator>();
        var response = new GetRunbookRunLogsResponse();
        mediator.Setup(m => m.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                It.Is<GetRunbookRunLogsRequest>(r => r.RunId == 47 && r.AfterSequenceNumber == 32 && r.Take == 10 && r.SpaceId == 7),
                CancellationToken.None))
            .ReturnsAsync(response);

        var result = await new RunbookController(mediator.Object).GetRunLogsAsync(47, 32, 10, 7, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task ListAsync_DispatchesProjectScopedListRequest()
    {
        var mediator = new Mock<IMediator>();
        var request = new GetRunbooksRequest
        {
            ProjectId = 11,
            SpaceId = 7,
            PageIndex = 2,
            PageSize = 5
        };
        var response = new GetRunbooksResponse
        {
            Data = new PagedResult<RunbookDto>
            {
                TotalCount = 6,
                Items = [new RunbookDto { Id = 21, ProjectId = 11, SpaceId = 7 }]
            }
        };

        mediator
            .Setup(m => m.RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(
                request,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var controller = new RunbookController(mediator.Object);
        var result = await controller.ListAsync(request, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task ListRunsAsync_SetsRouteRunbookIdAndReturnsPagedEnvelope()
    {
        var mediator = new Mock<IMediator>();
        var request = new GetRunbookRunsRequest { ProjectId = 11, SpaceId = 7, PageIndex = 1, PageSize = 10 };
        var response = new GetRunbookRunsResponse
        {
            Data = new PagedResult<RunbookRunStatusDto>
            {
                TotalCount = 1,
                Items = [new RunbookRunStatusDto { Id = 99, RunbookId = 21 }]
            }
        };

        mediator
            .Setup(m => m.RequestAsync<GetRunbookRunsRequest, GetRunbookRunsResponse>(
                It.Is<GetRunbookRunsRequest>(r => r.Id == 21 && r.ProjectId == 11 && r.SpaceId == 7),
                CancellationToken.None))
            .ReturnsAsync(response);

        var result = await new RunbookController(mediator.Object).ListRunsAsync(21, request, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task CancelRunAsync_ForwardsRunIdAndOptionalSpaceId()
    {
        var mediator = new Mock<IMediator>();
        var response = new CancelRunbookRunResponse();
        mediator
            .Setup(m => m.SendAsync<CancelRunbookRunCommand, CancelRunbookRunResponse>(
                It.Is<CancelRunbookRunCommand>(c => c.RunId == 47 && c.SpaceId == 7),
                CancellationToken.None))
            .ReturnsAsync(response);

        var result = await new RunbookController(mediator.Object).CancelRunAsync(47, 7, CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeSameAs(response);
    }

    [Fact]
    public async Task DetailAsync_RequiresProjectAndForwardsOptionalSpaceContext()
    {
        var mediator = new Mock<IMediator>();
        mediator
            .Setup(m => m.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                It.Is<GetRunbookRequest>(request =>
                    request.Id == 21
                    && request.ProjectId == 11
                    && request.SpaceId == 7),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetRunbookResponse
            {
                Data = new RunbookDto { Id = 21, ProjectId = 11, SpaceId = 7, ProcessId = 31 }
            });

        var controller = new RunbookController(mediator.Object);
        var result = await controller.GetDetailAsync(
            id: 21,
            projectId: 11,
            spaceId: 7,
            CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task DetailAsync_WhenProjectIsMissing_DispatchesForStructuredValidation()
    {
        var mediator = new Mock<IMediator>();
        mediator
            .Setup(m => m.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                It.Is<GetRunbookRequest>(request =>
                    request.Id == 21
                    && request.ProjectId == 0
                    && request.SpaceId == 7),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetRunbookResponse());
        var controller = new RunbookController(mediator.Object);

        var result = await controller.GetDetailAsync(
            id: 21,
            projectId: null,
            spaceId: 7,
            CancellationToken.None);

        result.ShouldBeOfType<OkObjectResult>();
        mediator.Verify(m => m.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
            It.IsAny<GetRunbookRequest>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateCopyAndDelete_ReturnEnvelopes()
    {
        var mediator = new Mock<IMediator>();
        var update = new UpdateRunbookCommand
        {
            Id = 21,
            ProjectId = 11,
            SpaceId = 7,
            Runbook = new UpdateRunbookModel { Name = "Updated" }
        };
        var copy = new CopyRunbookCommand
        {
            SourceRunbookId = 21,
            ProjectId = 11,
            SpaceId = 7
        };
        var delete = new DeleteRunbookCommand
        {
            Id = 21,
            ProjectId = 11,
            SpaceId = 7
        };

        mediator
            .Setup(m => m.SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(
                update,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpdateRunbookResponse { Data = new RunbookDto { Id = 21 } });
        mediator
            .Setup(m => m.SendAsync<CopyRunbookCommand, CopyRunbookResponse>(
                copy,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CopyRunbookResponse { Data = new RunbookDto { Id = 22 } });
        mediator
            .Setup(m => m.SendAsync<DeleteRunbookCommand, DeleteRunbookResponse>(
                delete,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteRunbookResponse
            {
                Data = new DeleteRunbookResponseData { Id = 21 }
            });

        var controller = new RunbookController(mediator.Object);

        (await controller.UpdateAsync(update, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();
        (await controller.CopyAsync(copy, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();
        (await controller.DeleteAsync(delete, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();
    }

    private static CreateRunbookCommand CreateCommand(int projectId, int spaceId) => new()
    {
        Runbook = new CreateRunbookModel
        {
            ProjectId = projectId,
            SpaceId = spaceId,
            Name = "Payment Recovery"
        }
    };
}
