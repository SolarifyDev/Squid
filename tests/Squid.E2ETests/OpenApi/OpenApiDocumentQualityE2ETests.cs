using System.Reflection;
using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>
/// High fidelity: the documents are fetched from the real API host (Program host builder + Startup on a TestServer, Production environment,
/// real Postgres and Redis) over HTTP as a signed-in caller and parsed with the OpenAPI 3 reader; every expectation is derived from the hosted
/// route table and the bound message types, so a new controller, action or message is covered without editing this class.
/// </summary>
[Trait("Category", "E2E")]
public class OpenApiDocumentQualityE2ETests : IClassFixture<ApiHostE2EFixture<OpenApiDocumentQualityE2ETests>>
{
    private const int MinimumPermissionSample = 30;

    private static readonly Regex ReadableSchemaId = new("^[A-Za-z][A-Za-z0-9]*$", RegexOptions.Compiled);

    private static readonly Regex KeyShapedLiteral = new("API" + "-" + "[A-Z0-9]" + "{26,}", RegexOptions.Compiled);

    private static readonly string[] EmptyBody200 = ["POST api/releases/update-variables"];

    private readonly ApiHostE2EFixture<OpenApiDocumentQualityE2ETests> _fixture;

    public OpenApiDocumentQualityE2ETests(ApiHostE2EFixture<OpenApiDocumentQualityE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full)]
    [InlineData(OpenApiDocuments.Canonical)]
    public async Task Document_IsValidOpenApi3(string documentName)
    {
        var (_, diagnostic) = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName));

        diagnostic.SpecificationVersion.ShouldBe(OpenApiSpecVersion.OpenApi3_0);
        diagnostic.Errors.Select(e => $"{e.Pointer}: {e.Message}").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full, false)]
    [InlineData(OpenApiDocuments.Canonical, true)]
    public async Task Document_DescribesEveryHostedRouteItCovers_ExactlyOnce(string documentName, bool canonicalOnly)
    {
        var document = await ReadAsync(documentName);
        var expected = _fixture.ControllerEndpoints().Where(e => !canonicalOnly || IsCanonical(e)).Select(KeyOf).ToList();
        var described = Operations(document).Select(o => o.Key).ToList();

        expected.ShouldBeUnique();
        described.ShouldBeUnique();
        described.OrderBy(k => k, StringComparer.Ordinal).ShouldBe(expected.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public async Task OperationIds_AreUnique_AndACanonicalOneIsItsRoutesId()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        Operations(document).Select(o => o.Operation.OperationId).ShouldAllBe(id => !string.IsNullOrEmpty(id));
        Operations(document).Select(o => o.Operation.OperationId).ShouldBeUnique();

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(IsCanonical)) OperationOf(document, endpoint).OperationId.ShouldBe(endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>().OperationId);
    }

    [Fact]
    public async Task EveryOperation_RequiresJwtOrApiKey_UnlessItsEndpointAllowsAnonymousCallers()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints())
        {
            var schemes = OperationOf(document, endpoint).Security.SelectMany(r => r.Keys).Select(s => s.Reference.Id).ToList();
            var expected = endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null ? Array.Empty<string>() : new[] { OpenApiSecuritySchemes.BearerAuth, OpenApiSecuritySchemes.ApiKeyAuth };

            schemes.ShouldBe(expected, ignoreOrder: false, customMessage: KeyOf(endpoint));
        }

        document.Components.SecuritySchemes.Keys.OrderBy(k => k, StringComparer.Ordinal).ShouldBe([OpenApiSecuritySchemes.ApiKeyAuth, OpenApiSecuritySchemes.BearerAuth]);
    }

    [Fact]
    public async Task EveryOperation_DeclaresATyped200Response_OrIsAKnownEmptyBody()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        var untyped = Operations(document).Where(o => !HasTyped200(o.Operation)).Select(o => o.Key).ToList();

        untyped.ShouldBe(EmptyBody200, ignoreOrder: false, customMessage: "declare [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(XResponse))] with the real response type");
    }

    [Fact]
    public async Task EveryOperation_HasARouteRole_AndALegacySuccessorIsACanonicalOperation()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var canonicalIds = _fixture.ControllerEndpoints().Where(IsCanonical).Select(e => e.Metadata.GetMetadata<CanonicalRouteMetadata>().OperationId).ToHashSet();

        foreach (var endpoint in _fixture.ControllerEndpoints())
        {
            var operation = OperationOf(document, endpoint);

            StringExtension(operation, RouteRoleFilter.RoleExtension).ShouldBe(IsCanonical(endpoint) ? RouteRoleFilter.CanonicalRole : RouteRoleFilter.LegacyRole, customMessage: KeyOf(endpoint));
            operation.Deprecated.ShouldBe(endpoint.Metadata.GetMetadata<LegacyRouteMetadata>() != null, KeyOf(endpoint));

            if (operation.Deprecated) canonicalIds.ShouldContain(StringExtension(operation, RouteRoleFilter.SuccessorExtension), KeyOf(endpoint));
        }
    }

    [Fact]
    public async Task Permissions_AreTheBoundMessagesAttributes_ForAProgrammaticSample()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var sample = PermissionSample().ToList();

        sample.Count.ShouldBeGreaterThanOrEqualTo(MinimumPermissionSample);

        foreach (var endpoint in sample)
        {
            var operation = OperationOf(document, endpoint);
            var messages = BoundMessages(endpoint);

            if (messages.Count == 0)
            {
                operation.Extensions.ShouldNotContainKey(PermissionsFilter.Extension, KeyOf(endpoint));
                continue;
            }

            var expected = messages.SelectMany(m => m.GetCustomAttributes<RequiresPermissionAttribute>(true)).Select(a => a.Permission.ToString()).Distinct().ToList();

            PermissionNames(operation).ShouldBe(expected, ignoreOrder: false, customMessage: KeyOf(endpoint));
        }
    }

    [Fact]
    public async Task SpaceScopedOperations_DocumentTheSpaceHeader()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(e => BoundMessages(e).Count > 0))
        {
            var operation = OperationOf(document, endpoint);
            var scoped = BoundMessages(endpoint).Any(m => typeof(ISpaceScoped).IsAssignableFrom(m));
            var space = (OpenApiObject)operation.Extensions[SpaceScopeFilter.Extension];

            ((OpenApiBoolean)space["scoped"]).Value.ShouldBe(scoped, KeyOf(endpoint));
            operation.Parameters.Any(p => p.In == ParameterLocation.Header && p.Name == SpaceScopeFilter.HeaderName).ShouldBe(scoped, KeyOf(endpoint));
        }
    }

    [Fact]
    public async Task PagedOperations_AreMarked_AndTheirTakeCarriesTheDefaultAndMaximum()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var paged = _fixture.ControllerEndpoints().Where(e => BoundMessages(e).Any(m => typeof(PagedRequest).IsAssignableFrom(m))).ToList();

        paged.ShouldNotBeEmpty();

        foreach (var endpoint in paged)
        {
            var operation = OperationOf(document, endpoint);
            var take = TakeSchema(document, operation, BoundMessages(endpoint).First(m => typeof(PagedRequest).IsAssignableFrom(m)));

            ((OpenApiBoolean)operation.Extensions[PagingOperationFilter.Extension]).Value.ShouldBeTrue(KeyOf(endpoint));
            take.Maximum.ShouldBe(PagedRequest.MaxTake);
            ((OpenApiInteger)take.Default).Value.ShouldBe(PagedRequest.DefaultTake);
        }
    }

    [Fact]
    public async Task CanonicalOperations_Reference_TheOneEnvelopeSchema_FromTheir4xxResponses()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(IsCanonical))
        {
            var responses = OperationOf(document, endpoint).Responses;

            foreach (var status in ErrorResponsesFilter.CanonicalErrorStatuses) responses[status.ToString()].Content["application/json"].Schema.Reference.Id.ShouldBe("SquidResponse", $"{KeyOf(endpoint)} {status}");
        }

        document.Components.Schemas["SquidResponse"].Properties.Keys.ShouldBe(["msg", "code", "missingPermission", "suggestedRoles", "errorKind", "fieldErrors"], ignoreOrder: true);
    }

    [Fact]
    public async Task IntegerEnums_NameEveryValue()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var integerEnums = document.Components.Schemas.Where(s => s.Value.Enum.Count > 0 && s.Value.Type == "integer").ToList();

        integerEnums.ShouldNotBeEmpty();

        foreach (var (id, schema) in integerEnums) ((OpenApiArray)schema.Extensions[EnumNamesSchemaFilter.Extension]).Count.ShouldBe(schema.Enum.Count, id);
    }

    [Fact]
    public async Task SchemaIds_AreReadable()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        document.Components.Schemas.Keys.Where(id => !ReadableSchemaId.IsMatch(id)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full, 850_000)]
    [InlineData(OpenApiDocuments.Canonical, 20_000)]
    public async Task Document_StaysWithinItsSizeBudget(string documentName, int budgetBytes)
    {
        var json = await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName);

        System.Text.Encoding.UTF8.GetByteCount(json).ShouldBeLessThanOrEqualTo(budgetBytes, "the document grew past its budget: raise the budget here only as a deliberate decision");
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full)]
    [InlineData(OpenApiDocuments.Canonical)]
    public async Task Document_HoldsNoKeyShapedLiteral(string documentName)
    {
        var json = await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName);

        KeyShapedLiteral.IsMatch(json).ShouldBeFalse();
    }

    // ── Route table ──────────────────────────────────────────────────────────

    private IEnumerable<RouteEndpoint> PermissionSample()
    {
        var legacy = _fixture.ControllerEndpoints().Where(e => !IsCanonical(e)).OrderBy(KeyOf, StringComparer.Ordinal).ToList();
        var step = Math.Max(1, legacy.Count / MinimumPermissionSample);

        return _fixture.ControllerEndpoints().Where(IsCanonical).Concat(legacy.Where((_, i) => i % step == 0));
    }

    private static bool IsCanonical(Endpoint endpoint) => endpoint.Metadata.GetMetadata<CanonicalRouteMetadata>() != null;

    private static IReadOnlyList<Type> BoundMessages(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().Parameters.Select(p => p.ParameterType).Where(t => typeof(IMessage).IsAssignableFrom(t)).Distinct().ToList();

    private ApiDescription DescriptionOf(Endpoint endpoint) => _fixture.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items).Single(d => d.ActionDescriptor.Id == endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().Id);

    private string KeyOf(Endpoint endpoint) => $"{DescriptionOf(endpoint).HttpMethod} {DescriptionOf(endpoint).RelativePath}";

    // ── Document ─────────────────────────────────────────────────────────────

    private async Task<OpenApiDocument> ReadAsync(string documentName) => OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName)).Document;

    private static IEnumerable<(string Key, OpenApiOperation Operation)> Operations(OpenApiDocument document) => document.Paths.SelectMany(p => p.Value.Operations.Select(o => ($"{o.Key.ToString().ToUpperInvariant()} {p.Key.TrimStart('/')}", o.Value)));

    private OpenApiOperation OperationOf(OpenApiDocument document, Endpoint endpoint) => Operations(document).Single(o => o.Key == KeyOf(endpoint)).Operation;

    private static OpenApiSchema TakeSchema(OpenApiDocument document, OpenApiOperation operation, Type message) => operation.Parameters.SingleOrDefault(p => string.Equals(p.Name, nameof(PagedRequest.Take), StringComparison.OrdinalIgnoreCase))?.Schema ?? document.Components.Schemas[OpenApiSchemaIds.For(message)].Properties["take"];

    private static bool HasTyped200(OpenApiOperation operation) => operation.Responses.TryGetValue(StatusCodes.Status200OK.ToString(), out var ok) && ok.Content.Values.Any(m => m.Schema != null);

    private static string StringExtension(OpenApiOperation operation, string name) => operation.Extensions.TryGetValue(name, out var value) ? ((OpenApiString)value).Value : null;

    private static List<string> PermissionNames(OpenApiOperation operation) => ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => ((OpenApiString)p["name"]).Value).ToList();
}
