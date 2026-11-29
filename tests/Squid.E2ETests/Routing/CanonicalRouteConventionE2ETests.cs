using System.Collections;
using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Api.Routing;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Response;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: reads the route table, ApiExplorer descriptions and OpenAPI document of the real API host (Program host builder + Startup
/// on a TestServer, real Postgres and Redis), so every controller and action is covered without editing this class. Two guards: no route
/// that clients call today is lost or changes behaviour (the snapshot of the route table before canonical routes existed), and every
/// controller migrated off <see cref="NotYetCanonical"/> follows the REST conventions (the ratchet: later batches only delete names from it).
/// </summary>
[Trait("Category", "E2E")]
public class CanonicalRouteConventionE2ETests : IClassFixture<ApiHostE2EFixture<CanonicalRouteConventionE2ETests>>
{
    private const string LegacyRouteTableFile = "Routing/legacy-route-table.txt";

    private static readonly string[] NotYetCanonical =
    [
        "AccountController", "BuiltInPackageController", "CertificateController", "ChannelController", "ChatController", "DeploymentAccountController", "DeploymentController", "DeploymentProcessController",
        "DeploymentStepController", "EnvironmentController", "EventsController", "ExternalFeedController", "InterruptionController", "LifeCycleController", "MachineController", "MachinePolicyController",
        "OctopusImportController", "PackageStoreController", "PackageVersionRuleController", "PermissionController", "ProjectController", "ProjectGroupController", "ReleaseController", "ServerConfigurationController",
        "ServerTaskController", "SetupStatusController", "SpaceController", "SystemController", "TeamController", "UserController", "UserRoleController", "VariableSetController"
    ];

    private static readonly HashSet<string> RpcSegments = new(StringComparer.OrdinalIgnoreCase) { "create", "update", "delete", "list", "detail", "save", "set", "get", "add", "remove" };

    private static readonly Regex KebabSegment = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.Compiled);

    private readonly ApiHostE2EFixture<CanonicalRouteConventionE2ETests> _fixture;

    public CanonicalRouteConventionE2ETests(ApiHostE2EFixture<CanonicalRouteConventionE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public static TheoryData<string> CanonicalControllers => new(ControllerTypeNames().Except(NotYetCanonical));

    [Fact]
    public void LegacyRouteTable_EveryRouteStillAnswersWithItsOldBehaviour()
    {
        var hosted = _fixture.ControllerEndpoints().ToLookup(Describe);

        var lost = LegacyRoutes().Where(r => !hosted.Contains(r)).ToList();
        var nowCanonical = LegacyRoutes().Where(r => hosted[r].Any(IsCanonical)).ToList();

        lost.ShouldBeEmpty("these routes clients call today no longer resolve to an action; keep them with [LegacyRoute]");
        nowCanonical.ShouldBeEmpty("these routes clients call today would switch to canonical status codes; an existing route must keep answering HTTP 200 with the status in the envelope");
    }

    [Fact]
    public void NotYetCanonical_ListsExactlyTheControllersWithoutCanonicalRoutes()
    {
        var unmigrated = ControllerTypeNames().Where(c => !EndpointsOf(c).Any(e => IsCanonical(e) || IsLegacy(e))).ToArray();

        unmigrated.ShouldBe(NotYetCanonical.OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "after migrating a controller, delete its name from NotYetCanonical so the conventions below hold it");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_EveryEndpointIsCanonicalOrLegacy(string controller)
    {
        EndpointsOf(controller).Where(e => !IsCanonical(e) && !IsLegacy(e)).Select(Describe).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_TemplatesAreLowercaseKebabResourceNouns(string controller)
    {
        var violations = CanonicalEndpointsOf(controller).Where(e => !IsResourceTemplate(e.RoutePattern)).Select(Describe).ToList();

        violations.ShouldBeEmpty("canonical templates start with api/, use lowercase-kebab literal segments and no RPC verb segments (create/update/delete/list/detail/save/set/get/add/remove)");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_VerbsMatchWhatTheActionDoes(string controller)
    {
        var violations = CanonicalEndpointsOf(controller).Where(e => HttpMethodOf(e) != ExpectedHttpMethod(e)).Select(e => $"{Describe(e)} → expected {ExpectedHttpMethod(e)}").ToList();

        violations.ShouldBeEmpty("GET reads (IRequest), DELETE removes, PUT replaces (Update*), POST creates or runs an action");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_ListsReturnAPagedResult(string controller)
    {
        var violations = CanonicalEndpointsOf(controller).Where(IsList).Where(e => !ReturnsPagedResult(e)).Select(Describe).ToList();

        violations.ShouldBeEmpty("a list (the successor of a legacy .../list route, or any action returning a collection) answers SquidResponse<PagedResult<T>>");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_EveryEndpointDeclaresATyped200Response(string controller)
    {
        var untyped = EndpointsOf(controller).Where(e => Typed200Response(e) == null).Select(Describe).ToList();

        untyped.ShouldBeEmpty("declare [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(XResponse))]");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_EveryLegacyRouteHasACanonicalSuccessor(string controller)
    {
        var canonical = EndpointsOf(controller).Where(IsCanonical).Select(Describe).ToHashSet();

        var orphans = EndpointsOf(controller).Where(IsLegacy).Where(e => !canonical.Contains(SuccessorOf(e))).Select(e => $"{Describe(e)} → {SuccessorOf(e)}").ToList();

        orphans.ShouldBeEmpty("a legacy route must point at a canonical route of the same controller");
    }

    [Fact]
    public void OpenApi_CanonicalAndLegacyOperationsHaveUniqueIds_AndOnlyLegacyOnesAreDeprecated()
    {
        var operations = _fixture.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1").Paths.Values.SelectMany(p => p.Operations.Values).Where(o => o.OperationId != null).ToList();
        var expected = _fixture.ControllerEndpoints().Where(e => IsCanonical(e) || IsLegacy(e)).ToList();

        operations.Select(o => o.OperationId).ShouldBeUnique();

        foreach (var endpoint in expected)
        {
            var operation = operations.SingleOrDefault(o => o.OperationId == OperationIdOf(endpoint));

            operation.ShouldNotBeNull($"{Describe(endpoint)} has no OpenAPI operation with id {OperationIdOf(endpoint)}");
            operation.Deprecated.ShouldBe(IsLegacy(endpoint), $"{Describe(endpoint)}: only legacy operations are deprecated");
        }
    }

    // ── Route table ──────────────────────────────────────────────────────────

    private static IEnumerable<string> LegacyRoutes() => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, LegacyRouteTableFile)).Where(l => !string.IsNullOrWhiteSpace(l));

    private static string[] ControllerTypeNames() => typeof(Squid.Api.Startup).Assembly.GetTypes().Where(t => t.IsClass && t.IsPublic && !t.IsAbstract && typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t)).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private IEnumerable<RouteEndpoint> EndpointsOf(string controller) => _fixture.ControllerEndpoints().Where(e => ActionOf(e).ControllerTypeInfo.Name == controller);

    private IEnumerable<RouteEndpoint> CanonicalEndpointsOf(string controller) => EndpointsOf(controller).Where(IsCanonical);

    private static ControllerActionDescriptor ActionOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();

    private static bool IsCanonical(Endpoint endpoint) => endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>() != null;

    private static bool IsLegacy(Endpoint endpoint) => endpoint.Metadata.GetMetadata<LegacyRouteMetadata>() != null;

    private static string OperationIdOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>()?.OperationId ?? endpoint.Metadata.GetMetadata<LegacyRouteMetadata>().OperationId;

    private static string SuccessorOf(Endpoint endpoint) => $"{endpoint.Metadata.GetMetadata<LegacyRouteMetadata>().SuccessorHttpMethod} {endpoint.Metadata.GetMetadata<LegacyRouteMetadata>().SuccessorTemplate}";

    private static string HttpMethodOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<HttpMethodMetadata>().HttpMethods.Single();

    private static string Describe(RouteEndpoint endpoint) => $"{HttpMethodOf(endpoint)} {endpoint.RoutePattern.RawText}";

    // ── Conventions ──────────────────────────────────────────────────────────

    private static bool IsResourceTemplate(RoutePattern pattern)
    {
        var literals = pattern.PathSegments.Where(s => s.IsSimple && s.Parts[0] is RoutePatternLiteralPart).Select(s => ((RoutePatternLiteralPart)s.Parts[0]).Content).ToList();

        return pattern.RawText!.StartsWith("api/", StringComparison.Ordinal) && literals.All(KebabSegment.IsMatch) && !literals.Any(RpcSegments.Contains);
    }

    private static string ExpectedHttpMethod(Endpoint endpoint)
    {
        var message = ActionOf(endpoint).Parameters.Select(p => p.ParameterType).FirstOrDefault(t => typeof(IMessage).IsAssignableFrom(t));

        if (message != null && typeof(IRequest).IsAssignableFrom(message)) return HttpMethods.Get;

        var intent = message?.Name ?? ActionOf(endpoint).MethodInfo.Name;

        return intent switch
        {
            _ when intent.StartsWith("Get", StringComparison.Ordinal) || intent.StartsWith("List", StringComparison.Ordinal) => HttpMethods.Get,
            _ when intent.StartsWith("Delete", StringComparison.Ordinal) || intent.StartsWith("Remove", StringComparison.Ordinal) => HttpMethods.Delete,
            _ when intent.StartsWith("Update", StringComparison.Ordinal) || intent.StartsWith("Replace", StringComparison.Ordinal) => HttpMethods.Put,
            _ => HttpMethods.Post
        };
    }

    private bool IsList(RouteEndpoint endpoint) => IsSuccessorOfLegacyList(endpoint) || IsCollection(EnvelopeDataType(Typed200Response(endpoint)));

    private bool IsSuccessorOfLegacyList(RouteEndpoint endpoint) => _fixture.ControllerEndpoints().Where(IsLegacy).Any(l => l.RoutePattern.RawText!.EndsWith("/list", StringComparison.Ordinal) && SuccessorOf(l) == Describe(endpoint));

    private bool ReturnsPagedResult(RouteEndpoint endpoint)
    {
        var data = EnvelopeDataType(Typed200Response(endpoint));

        return data is { IsGenericType: true } && data.GetGenericTypeDefinition() == typeof(PagedResult<>);
    }

    private static bool IsCollection(Type type) => type != null && type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);

    private static Type EnvelopeDataType(Type response)
    {
        for (var type = response; type != null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(SquidResponse<>)) return type.GetGenericArguments()[0];
        }

        return null;
    }

    private Type Typed200Response(Endpoint endpoint)
    {
        var description = _fixture.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items).Single(d => d.ActionDescriptor.Id == ActionOf(endpoint).Id);
        var ok = description.SupportedResponseTypes.SingleOrDefault(r => r.StatusCode == StatusCodes.Status200OK)?.Type;

        return ok == null || ok == typeof(void) || ok == typeof(object) ? null : ok;
    }
}
