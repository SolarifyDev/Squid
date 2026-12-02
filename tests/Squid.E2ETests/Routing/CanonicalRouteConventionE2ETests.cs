using System.Collections;
using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Shouldly;
using Squid.Api.Routing;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Response;
using Swashbuckle.AspNetCore.Swagger;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: reads the route table, ApiExplorer descriptions and OpenAPI document of the real API host (Program host builder + Startup
/// on a TestServer, real Postgres and Redis), so every controller and action is covered without editing this class. Two guards: the legacy
/// route table (everything outside <see cref="CanonicalRoutesAttribute.Prefix"/>) matches the main baseline and the explicit Runbook
/// compatibility routes, binding included; and every controller migrated off <see cref="NotYetCanonical"/> follows the REST conventions on its
/// canonical routes (the ratchet: later batches only delete names from it).
/// </summary>
[Trait("Category", "E2E")]
public class CanonicalRouteConventionE2ETests : IClassFixture<ApiHostE2EFixture<CanonicalRouteConventionE2ETests>>
{
    private const string LegacyRouteTableFile = "Routing/legacy-route-table.txt";
    private const string MainProcessDetailRoute = "GET api/deployment-processes/detail/{id:int} [id:Path]";
    private const string RunbookProcessDetailRoute = "GET api/deployment-processes/detail/{id:int} [id:Path, projectId:Query, spaceId:Query, runbookId:Query]";

    // Keep the URLs used by the Runbook UI pinned until that client can move to canonical routes.
    private static readonly string[] RunbookCompatibilityRoutes =
    [
        "GET api/runbooks/detail/{id:int} [id:Path, projectId:Query, spaceId:Query]",
        "GET api/runbooks/eligible-environments/{id:int} [id:Path, projectId:Query, spaceId:Query]",
        "GET api/runbooks/list [request:Query]",
        "GET api/runbooks/runs/list/{id:int} [id:Path, request:Query]",
        "GET api/runbooks/runs/{runId:int} [runId:Path]",
        "GET api/runbooks/runs/{runId:int}/logs [runId:Path, afterSequenceNumber:Query, take:Query]",
        "POST api/runbooks/copy [command:Body]",
        "POST api/runbooks/create [command:Body]",
        "POST api/runbooks/delete [command:Body]",
        "POST api/runbooks/publish [command:Body]",
        "POST api/runbooks/run [command:Body]",
        "POST api/runbooks/update [command:Body]"
    ];

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] NotYetCanonical =
    [
        "AccountController",
        "CertificateController",
        "ChannelController",
        "ChatController",
        "DeploymentAccountController",
        "DeploymentController",
        "DeploymentProcessController",
        "DeploymentStepController",
        "EventsController",
        "InterruptionController",
        "LifeCycleController",
        "MachineController",
        "MachinePolicyController",
        "ReleaseController",
        "RunbookController",
        "ServerConfigurationController",
        "ServerTaskController",
        "SetupStatusController",
        "VariableSetController",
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
    public void LegacyRouteTable_MatchesMainAndRunbookContracts_BindingIncluded()
    {
        var hosted = _fixture.ControllerEndpoints().Where(e => !IsUnderPrefix(e)).Select(DescribeWithBinding).OrderBy(d => d, StringComparer.Ordinal).ToList();
        var expected = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, LegacyRouteTableFile))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l == MainProcessDetailRoute ? RunbookProcessDetailRoute : l)
            .Concat(RunbookCompatibilityRoutes)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();

        hosted.Except(expected).ShouldBeEmpty("new routes belong under api/v2");
        expected.Except(hosted).ShouldBeEmpty("routes clients call today that are lost or bind differently");
    }

    [Fact]
    public void CanonicalMetadata_IsExactlyTheRoutesUnderThePrefix_AndNothingThereIsLegacy()
    {
        var misplaced = _fixture.ControllerEndpoints().Where(e => IsCanonical(e) != IsUnderPrefix(e) || (IsUnderPrefix(e) && IsLegacy(e))).Select(Describe).ToList();

        misplaced.ShouldBeEmpty($"canonical routes live under {CanonicalRoutesAttribute.Prefix}/ and only there");
    }

    [Fact]
    public void NotYetCanonical_ListsExactlyTheControllersWithoutCanonicalRoutes()
    {
        var unmigrated = ControllerTypeNames().Where(c => !EndpointsOf(c).Any(IsCanonical)).ToArray();

        unmigrated.ShouldBe(NotYetCanonical.OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "after migrating a controller, delete its name from NotYetCanonical so the conventions below hold it");
    }

    [Fact]
    public void NotYetCanonical_IsSortedWithoutDuplicates()
    {
        NotYetCanonical.ShouldBe(NotYetCanonical.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "one entry per line, sorted ordinally, so parallel migrations merge cleanly");
    }

    [Fact]
    public void LegacyRoutes_EverySuccessorIsACanonicalRoute()
    {
        var canonical = _fixture.ControllerEndpoints().Where(IsCanonical).Select(Describe).ToHashSet();

        var orphans = _fixture.ControllerEndpoints().Where(IsLegacy).Where(e => !canonical.Contains(SuccessorOf(e))).Select(e => $"{Describe(e)} → {SuccessorOf(e)}").ToList();

        orphans.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_TemplatesAreLowercaseKebabPluralResourceNouns(string controller)
    {
        var violations = CanonicalEndpointsOf(controller).Where(e => !IsResourceTemplate(e.RoutePattern)).Select(Describe).ToList();

        violations.ShouldBeEmpty("canonical templates are api/v2/<plural-noun>/..., lowercase-kebab literal segments and no RPC verb segments (create/update/delete/list/detail/save/set/get/add/remove)");
    }

    [Theory]
    [MemberData(nameof(CanonicalControllers))]
    public void CanonicalController_VerbsMatchWhatTheActionDoes(string controller)
    {
        var violations = CanonicalEndpointsOf(controller).Where(e => HttpMethodOf(e) != ExpectedHttpMethod(e)).Select(e => $"{Describe(e)} → expected {ExpectedHttpMethod(e)}").ToList();

        violations.ShouldBeEmpty("GET reads (IRequest), DELETE removes, PUT replaces (Update*, Save*), POST creates or runs an action");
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
    public void CanonicalController_EveryCanonicalRouteDeclaresATyped200Response(string controller)
    {
        var untyped = CanonicalEndpointsOf(controller).Where(e => Typed200Response(e) == null).Select(Describe).ToList();

        untyped.ShouldBeEmpty("declare [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(XResponse))]");
    }

    [Fact]
    public void OpenApi_CanonicalOperationsHaveUniqueStableIds_AndOnlyLegacyRoutesWithASuccessorAreDeprecated()
    {
        var document = _fixture.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var canonicalIds = _fixture.ControllerEndpoints().Where(IsCanonical).Select(e => e.Metadata.GetMetadata<CanonicalRouteMetadata>().OperationId).ToList();

        canonicalIds.ShouldBeUnique();

        foreach (var endpoint in _fixture.ControllerEndpoints())
        {
            var operation = OperationOf(document, endpoint);

            operation.Deprecated.ShouldBe(IsLegacy(endpoint), $"{Describe(endpoint)}: deprecated only when it has a canonical successor");

            if (IsCanonical(endpoint)) operation.OperationId.ShouldBe(endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>().OperationId);
        }
    }

    // ── Route table ──────────────────────────────────────────────────────────

    private static string[] ControllerTypeNames() => typeof(Squid.Api.Startup).Assembly.GetTypes().Where(t => t.IsClass && t.IsPublic && !t.IsAbstract && typeof(Microsoft.AspNetCore.Mvc.ControllerBase).IsAssignableFrom(t)).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private IEnumerable<RouteEndpoint> EndpointsOf(string controller) => _fixture.ControllerEndpoints().Where(e => ActionOf(e).ControllerTypeInfo.Name == controller);

    private IEnumerable<RouteEndpoint> CanonicalEndpointsOf(string controller) => EndpointsOf(controller).Where(IsCanonical);

    private static ControllerActionDescriptor ActionOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>();

    private static bool IsUnderPrefix(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText == CanonicalRoutesAttribute.Prefix || endpoint.RoutePattern.RawText!.StartsWith(CanonicalRoutesAttribute.Prefix + "/", StringComparison.Ordinal);

    private static bool IsCanonical(Endpoint endpoint) => endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>() != null;

    private static bool IsLegacy(Endpoint endpoint) => endpoint.Metadata.GetMetadata<LegacyRouteMetadata>() != null;

    private static string SuccessorOf(Endpoint endpoint) => $"{endpoint.Metadata.GetMetadata<LegacyRouteMetadata>().SuccessorHttpMethod} {endpoint.Metadata.GetMetadata<LegacyRouteMetadata>().SuccessorTemplate}";

    private static string HttpMethodOf(Endpoint endpoint) => endpoint.Metadata.GetMetadata<HttpMethodMetadata>().HttpMethods.Single();

    private static string Describe(RouteEndpoint endpoint) => $"{HttpMethodOf(endpoint)} {endpoint.RoutePattern.RawText}";

    private static string DescribeWithBinding(RouteEndpoint endpoint) => $"{Describe(endpoint)} [{string.Join(", ", ActionOf(endpoint).Parameters.Where(p => p.ParameterType != typeof(CancellationToken)).Select(p => $"{p.Name}:{p.BindingInfo?.BindingSource?.Id ?? "-"}"))}]";

    // ── Conventions ──────────────────────────────────────────────────────────

    private static bool IsResourceTemplate(RoutePattern pattern)
    {
        var literals = pattern.PathSegments.Where(s => s.IsSimple && s.Parts[0] is RoutePatternLiteralPart).Select(s => ((RoutePatternLiteralPart)s.Parts[0]).Content).Skip(2).ToList();

        return literals.Count > 0 && literals[0].EndsWith('s') && literals.All(KebabSegment.IsMatch) && !literals.Any(RpcSegments.Contains);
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
            _ when intent.StartsWith("Update", StringComparison.Ordinal) || intent.StartsWith("Replace", StringComparison.Ordinal) || intent.StartsWith("Save", StringComparison.Ordinal) => HttpMethods.Put,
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

    private ApiDescription DescriptionOf(Endpoint endpoint) => _fixture.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items).Single(d => d.ActionDescriptor.Id == ActionOf(endpoint).Id);

    private Type Typed200Response(Endpoint endpoint)
    {
        var ok = DescriptionOf(endpoint).SupportedResponseTypes.SingleOrDefault(r => r.StatusCode == StatusCodes.Status200OK)?.Type;

        return ok == null || ok == typeof(void) || ok == typeof(object) ? null : ok;
    }

    private OpenApiOperation OperationOf(OpenApiDocument document, Endpoint endpoint)
    {
        var description = DescriptionOf(endpoint);

        return document.Paths["/" + description.RelativePath].Operations[Enum.Parse<OperationType>(description.HttpMethod!, ignoreCase: true)];
    }
}
