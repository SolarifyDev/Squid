using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Mediator.Net;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Api.Controllers;
using Squid.Api.Filters;
using Squid.Api.Routing;
using Squid.Core.Middlewares.Logging;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.UnitTests.Services.ProjectTriggers.Management;

public class ProjectTriggerApiContractTests
{
    // GET /{id:int} is bound from the path; the query string may only carry projectId/spaceId. Leaving TriggerId out of the query used to
    // resolve trigger 0 and answer 403, which the frontend showed as "load failed". The legacy route still binds it from the query.
    [Theory]
    [InlineData(31, 0, 31)]
    [InlineData(null, 31, 31)]
    public async Task DetailAsync_TakesTheTriggerIdFromThePathOrTheLegacyQuery(int? routeId, int queryId, int expected)
    {
        var mediator = new Mock<IMediator>();
        GetProjectTriggerRequest captured = null;
        mediator
            .Setup(m => m.RequestAsync<GetProjectTriggerRequest, GetProjectTriggerResponse>(
                It.IsAny<GetProjectTriggerRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetProjectTriggerRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new GetProjectTriggerResponse
            {
                Code = HttpStatusCode.OK,
                Data = new ProjectTriggerDto { Id = 31 }
            });

        var result = await new ProjectTriggerController(mediator.Object).GetProjectTriggerAsync(
            routeId, new GetProjectTriggerRequest { ProjectId = 17, SpaceId = 1, TriggerId = queryId }, default);

        captured.TriggerId.ShouldBe(expected);
        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public void RoutesRequireAuthenticationAndExposeAllManagementOperations()
    {
        var controller = typeof(ProjectTriggerController);

        controller.GetCustomAttribute<AuthorizeAttribute>().ShouldNotBeNull();
        var canonical = controller.GetCustomAttribute<CanonicalRoutesAttribute>();
        canonical.ShouldNotBeNull();
        CanonicalRouteConvention.CanonicalBase(controller.GetCustomAttribute<RouteAttribute>().Template, canonical.Resource)
            .ShouldBe("api/v2/project-triggers");
        controller.GetMethods().SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>()).ShouldBeEmpty();

        var routes = controller.GetMethods()
            .SelectMany(method => method.GetCustomAttributes<CanonicalRouteAttribute>())
            .Select(route => $"{route.HttpMethod} /{route.Template.TrimStart('/')}")
            .ToArray();

        routes.ShouldBe(
        [
            "GET /",
            "GET /{id:int}",
            "GET /{id:int}/history",
            "GET /types",
            "GET /api/v2/projects/{projectId:int}/git-trigger-sources",
            "POST /",
            "PUT /{id:int}",
            "POST /{id:int}/enable",
            "POST /{id:int}/disable",
            "DELETE /{id:int}"
        ], ignoreOrder: true);

        controller.GetMethod(nameof(ProjectTriggerController.CreateProjectTriggerAsync))!
            .GetCustomAttribute<CanonicalRouteAttribute>()!.CreatedAt
            .ShouldBe(nameof(ProjectTriggerController.GetProjectTriggerAsync));
    }

    [Theory]
    [InlineData("/api/v2/project-triggers", false)]
    [InlineData("/api/v2/project-triggers", true)]
    [InlineData("/api/channels/create", false)]
    [InlineData("/api/channels/create", true)]
    public void UnexpectedErrorsUseTheRepositoryMessageFormat(string path, bool hasInnerException)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        var failure = new InvalidOperationException("Operation failed.", hasInnerException ? new Exception("Provider unavailable.") : null);
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [])
            { Exception = failure };

        new GlobalExceptionFilter().OnException(context);

        var response = context.Result.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<SquidResponse>();
        response.Code.ShouldBe(HttpStatusCode.InternalServerError);
        response.Msg.ShouldBe(hasInnerException ? "Operation failed. → Provider unavailable." : "Operation failed.");
    }

    [Theory]
    [InlineData(typeof(ProjectTriggerController), "missing", HttpStatusCode.NotFound)]
    [InlineData(typeof(ProjectTriggerController), "stale revision", HttpStatusCode.Conflict)]
    [InlineData(typeof(ProjectTriggerController), "space membership", HttpStatusCode.Forbidden)]
    [InlineData(typeof(ChannelController), "space membership", HttpStatusCode.Forbidden)]
    public void CanonicalErrorsReturnTheExpectedHttpStatusAndResponseCode(Type controller, string problem, HttpStatusCode expected)
    {
        var http = new DefaultHttpContext();
        var metadata = new EndpointMetadataCollection(new CanonicalRouteMetadata(controller.Name));
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, metadata, controller.Name));

        var action = new ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo() };
        var actionContext = new ActionContext(http, new RouteData(), action);
        var context = new ExceptionContext(actionContext, [])
        {
            Exception = problem switch
            {
                "missing" => new ProjectTriggerNotFoundException(),
                "stale revision" => new ProjectTriggerRevisionConflictException(),
                "space membership" => new CrossSpaceAccessDeniedException(3, 2),
                _ => throw new ArgumentOutOfRangeException(nameof(problem))
            }
        };

        new GlobalExceptionFilter().OnException(context);

        var result = context.Result.ShouldBeOfType<OkObjectResult>();
        var resultContext = new ResultExecutingContext(actionContext, [], result, controller: new object());
        new RouteRoleResultFilter().OnResultExecuting(resultContext);

        result.StatusCode.ShouldBe((int)expected);
        result.Value.ShouldBeOfType<SquidResponse>().Code.ShouldBe(expected);
    }

    [Fact]
    public async Task MediatorLogsOmitWriteConfigurationBeforeValidation()
    {
        const string privateValue = "unrecognized-private-material";
        var config = JsonSerializer.Deserialize<JsonElement>($$"""{"schemaVersion":1,"arbitrary":"{{privateValue}}"}""");
        var sink = new Capture();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var sut = new LoggerSpecification<IContext<IMessage>>(logger);
        var context = new Mock<IContext<IMessage>>();

        foreach (var message in new IMessage[] { new CreateProjectTriggerCommand { ProjectId = 41, Configuration = config },
                     new UpdateProjectTriggerCommand { ProjectId = 41, TriggerId = 5, Configuration = config } })
        {
            context.SetupGet(c => c.Message).Returns(message);
            await sut.BeforeExecute(context.Object, default);
        }

        sink.Lines.Count.ShouldBe(2);
        sink.Lines.ShouldAllBe(line => !line.Contains(privateValue));
        sink.Lines.First().ShouldContain("41");
    }

    [Fact]
    public async Task MediatorLogsKeepDetailFieldsAndUseCommonRedaction()
    {
        const string apiKey = "opaque-test-value-129";
        const string password = "opaque-test-value-251";
        var config = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1,
            channelId = 4,
            environmentId = 9,
            authentication = new { apiKey, password }
        });
        var sink = new Capture();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var sut = new LoggerSpecification<IContext<IMessage>>(logger);
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(new GetProjectTriggerRequest { ProjectId = 41, TriggerId = 5 });
        context.SetupGet(c => c.Result).Returns(new GetProjectTriggerResponse
        {
            Data = new ProjectTriggerDto
            {
                Id = 5,
                ProjectId = 41,
                Revision = 2,
                Name = "Daily deployment",
                TriggerType = ProjectTriggerTypes.Scheduled,
                ActionType = ProjectTriggerActions.DeployNewRelease,
                Configuration = config
            }
        });

        await sut.AfterExecute(context.Object, default);

        var line = sink.Lines.Single();
        line.ShouldContain("Daily deployment");
        line.ShouldContain(ProjectTriggerTypes.Scheduled);
        line.ShouldContain(ProjectTriggerActions.DeployNewRelease);
        line.ShouldContain("channelId");
        line.ShouldContain("environmentId");
        line.ShouldContain("[redacted]");
        line.ShouldNotContain(apiKey);
        line.ShouldNotContain(password);
    }

    private sealed class Capture : ILogEventSink
    {
        public List<string> Lines { get; } = [];
        public void Emit(LogEvent message) => Lines.Add(message.RenderMessage());
    }
}
