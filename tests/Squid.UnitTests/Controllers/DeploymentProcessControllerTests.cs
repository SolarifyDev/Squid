using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Mediator.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.AiAgents;
using Squid.Api.Controllers;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.Plans;
using Squid.Message.Requests.Deployments.Process;
using Squid.UnitTests.OpenApi;

namespace Squid.UnitTests.Controllers;

public class DeploymentProcessControllerTests
{
    [Fact]
    public async Task GetDeploymentProcessAsync_ForwardsExplicitRunbookContext()
    {
        var mediator = new Mock<IMediator>();
        mediator
            .Setup(m => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                It.Is<GetDeploymentProcessRequest>(request =>
                    request.Id == 31
                    && request.ProjectId == 11
                    && request.SpaceId == 7
                    && request.RunbookId == 21),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetDeploymentProcessResponse
            {
                Data = new GetDeploymentProcessResponseData()
            });

        var controller = new DeploymentProcessController(mediator.Object);
        var result = await controller.GetDeploymentProcessAsync(
            id: 31,
            request: new GetDeploymentProcessRequest
            {
                ProjectId = 11,
                SpaceId = 7,
                RunbookId = 21
            });

        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task GetDeploymentProcessAsync_WithNullQueryModel_StillBindsRouteId()
    {
        var mediator = new Mock<IMediator>();
        mediator
            .Setup(m => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                It.Is<GetDeploymentProcessRequest>(request =>
                    request.Id == 42
                    && request.ProjectId == null
                    && request.SpaceId == null
                    && request.RunbookId == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetDeploymentProcessResponse
            {
                Data = new GetDeploymentProcessResponseData()
            });

        var controller = new DeploymentProcessController(mediator.Object);
        var result = await controller.GetDeploymentProcessAsync(id: 42, request: null);

        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task GetLegacyDeploymentProcessAsync_BindsRouteIdOnly()
    {
        var mediator = new Mock<IMediator>();
        mediator
            .Setup(m => m.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                It.Is<GetDeploymentProcessRequest>(request =>
                    request.Id == 42
                    && request.ProjectId == null
                    && request.SpaceId == null
                    && request.RunbookId == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetDeploymentProcessResponse
            {
                Data = new GetDeploymentProcessResponseData()
            });

        var controller = new DeploymentProcessController(mediator.Object);
        var result = await controller.GetLegacyDeploymentProcessAsync(id: 42);

        result.ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public void CanonicalGetDeploymentProcess_HasStableOperationId_BoundMessage_AndLegacyRoute()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers(o => o.Conventions.Add(new CanonicalRouteConvention()))
            .ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Clear();
                m.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(DeploymentProcessController)));
            });

        using var provider = services.BuildServiceProvider();
        var apiDescriptions = provider.GetRequiredService<IApiDescriptionGroupCollectionProvider>();

        (Type, Type)[] handled =
        [
            (typeof(GetDeploymentProcessRequest), typeof(GetDeploymentProcessResponse)),
            (typeof(ListDeploymentProcessesRequest), typeof(ListDeploymentProcessesResponse)),
            (typeof(GetPackageReferencesRequest), typeof(GetPackageReferencesResponse))
        ];

        var messageCatalog = new MediatorMessageCatalog(handled);
        var operationMessages = new OperationMessages(messageCatalog);
        var canonicalOps = new CanonicalOperations(apiDescriptions, operationMessages);
        var catalog = new OperationCatalog(canonicalOps, messageCatalog, new DeclaredPlannableOperations(), OpenApiSchemaFlattenerTests.Generator());

        var canonical = canonicalOps.Find("DeploymentProcess_GetDeploymentProcess");
        canonical.ShouldNotBeNull();
        canonical.HttpMethod.ShouldBe("GET");
        canonical.Template.ShouldBe("api/v2/deployment-processes/{id}");
        canonical.MessageType.ShouldBe(typeof(GetDeploymentProcessRequest));
        canonical.Derived.ShouldBeFalse("the canonical action binds [FromQuery] GetDeploymentProcessRequest so agents can discover and invoke it");

        var description = catalog.Describe("DeploymentProcess_GetDeploymentProcess");
        description.ShouldNotBeNull();
        description.RouteParameters.Select(p => p.Name).ShouldBe(["id"]);
        var queryProps = JsonNode.Parse(description.InputSchema!.Value.GetRawText())!["properties"]!.AsObject().Select(p => p.Key).ToList();
        queryProps.ShouldContain("projectId");
        queryProps.ShouldContain("spaceId");
        queryProps.ShouldContain("runbookId");
        queryProps.ShouldNotContain("id");

        var legacy = apiDescriptions.ApiDescriptionGroups.Items
            .SelectMany(g => g.Items)
            .Single(d => d.HttpMethod == "GET" && d.ActionDescriptor.AttributeRouteInfo?.Template == "api/deployment-processes/detail/{id:int}");
        var legacyMeta = legacy.ActionDescriptor.EndpointMetadata.OfType<LegacyRouteMetadata>().SingleOrDefault();
        legacyMeta.ShouldNotBeNull();
        legacyMeta.SuccessorTemplate.ShouldBe("api/v2/deployment-processes/{id:int}");
        legacy.ActionDescriptor.Parameters
            .Where(p => p.ParameterType != typeof(CancellationToken))
            .Select(p => $"{p.Name}:{p.BindingInfo?.BindingSource?.Id ?? "-"}")
            .ShouldBe(["id:Path"]);
    }

    private sealed class SingleControllerFeatureProvider(Type controllerType) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(controllerType.GetTypeInfo());
    }
}
