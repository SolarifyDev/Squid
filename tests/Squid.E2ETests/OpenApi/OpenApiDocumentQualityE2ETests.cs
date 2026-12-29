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
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Messaging;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Contracts;
using Squid.Message.Models.Deployments.Runbook;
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

    // Info, security schemes and the shared envelope schemas: what a document carries whatever its operations.
    private const int DocumentFixedOverheadBytes = 4_000;

    private static readonly Regex ReadableSchemaId = new("^[A-Za-z][A-Za-z0-9]*$", RegexOptions.Compiled);

    private static readonly Regex KeyShapedLiteral = new("API" + "-" + "[A-Z0-9]" + "{26,}", RegexOptions.Compiled);

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] EmptyBody200 =
    [
        "POST api/releases/update-variables",
    ];

    // Bound actions whose message cannot be derived from the action's declared success response type.
    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] BoundButNotDerivable =
    [
        "POST api/releases/delete: bound DeleteReleaseCommand, derived none",
        "POST api/releases/update-variables: bound UpdateReleaseVariableCommand, derived none",
    ];

    // Actions that bind no message and whose success response type no single handler produces, or that send no Mediator message at all.
    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] WithoutKnownMessage =
    [
        "GET api/server-configuration",
        "GET api/setup/status",
        "GET api/v2/apps/setups/{setupId}/events",
        "GET api/v2/assistant-conversations/{conversationId}/runs/{runId}/events",
        "GET api/v2/machines/{machineId}/upgrade-progress",
        "GET api/v2/packages/{packageId}/versions/{version}/advice/events",
        "GET api/v2/tasks/{taskId}/events",
    ];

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
    public async Task EveryOperation_DeclaresATypedSuccessResponse_OrIsAKnownEmptyBody()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        var untyped = Operations(document).Where(o => !HasTypedSuccess(o.Key, o.Operation)).Select(o => o.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();

        untyped.ShouldBe(EmptyBody200, ignoreOrder: false, customMessage: "declare a typed 200 or 201 response, or a typed 202 for starting a Runbook");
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
    public async Task Permissions_AreTheOperationMessagesAttributes_ForAProgrammaticSample()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var sample = PermissionSample().ToList();

        sample.Count.ShouldBeGreaterThanOrEqualTo(MinimumPermissionSample);

        foreach (var endpoint in sample)
        {
            var operation = OperationOf(document, endpoint);
            var message = MessageOf(endpoint);

            if (message == null)
            {
                operation.Extensions.ShouldNotContainKey(PermissionsFilter.Extension, KeyOf(endpoint));
                continue;
            }

            var expected = message.GetCustomAttributes<RequiresPermissionAttribute>(true).Select(a => a.Permission.ToString()).Distinct().ToList();

            PermissionNames(operation).ShouldBe(expected, ignoreOrder: false, customMessage: KeyOf(endpoint));
            ((OpenApiString)((OpenApiObject)operation.Extensions[MessageFilter.Extension])["name"]).Value.ShouldBe(message.Name, KeyOf(endpoint));
        }
    }

    [Fact]
    public void HandlerMap_DerivesExactlyTheBoundMessage_ForEveryActionThatBindsOne()
    {
        var mismatches = _fixture.ControllerEndpoints().Where(e => BoundMessages(e).Count == 1).Where(e => !DerivationAgrees(e)).Select(e => $"{KeyOf(e)}: bound {BoundMessages(e)[0].Name}, derived {DerivedMessage(e)?.Name ?? "none"}").ToList();

        mismatches.ShouldBe(BoundButNotDerivable, ignoreOrder: true, customMessage: "the response-type → message map must agree with the bound message wherever it names one, and the bound message must be among the producers of the response it answers; the not-derivable list may only shrink");
    }

    [Fact]
    public void OperationsWithoutAKnownMessage_AreExactlyThePinnedOnes()
    {
        var unknown = _fixture.ControllerEndpoints().Where(e => MessageOf(e) == null).Select(KeyOf).ToList();

        unknown.ShouldBe(WithoutKnownMessage, ignoreOrder: true, customMessage: "an action whose message is neither bound nor the only producer of its success response type; the list may only shrink");
    }

    public static TheoryData<string, string[]> PinnedLists => new() { { nameof(EmptyBody200), EmptyBody200 }, { nameof(BoundButNotDerivable), BoundButNotDerivable }, { nameof(WithoutKnownMessage), WithoutKnownMessage } };

    [Theory]
    [MemberData(nameof(PinnedLists))]
    public void PinnedList_IsSortedWithoutDuplicates(string name, string[] entries)
    {
        entries.ShouldBe(entries.Distinct().OrderBy(e => e, StringComparer.Ordinal).ToArray(), customMessage: $"{name}: one entry per line, sorted ordinally, so parallel migrations merge cleanly");
    }

    [Fact]
    public async Task SpaceScopedOperations_DocumentTheSpaceHeader()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(e => MessageOf(e) != null))
        {
            var operation = OperationOf(document, endpoint);
            var scoped = typeof(ISpaceScoped).IsAssignableFrom(MessageOf(endpoint));
            var space = (OpenApiObject)operation.Extensions[SpaceScopeFilter.Extension];

            ((OpenApiBoolean)space["scoped"]).Value.ShouldBe(scoped, KeyOf(endpoint));
            operation.Parameters.Any(p => p.In == ParameterLocation.Header && p.Name == SpaceScopeFilter.HeaderName).ShouldBe(scoped, KeyOf(endpoint));
        }
    }

    [Fact]
    public async Task CommandOperations_DocumentTheOptionalIdempotencyKey_AndReadsDoNot()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints().Where(e => MessageOf(e) != null))
        {
            var message = MessageOf(endpoint);
            var header = OperationOf(document, endpoint).Parameters.SingleOrDefault(p => p.In == ParameterLocation.Header && p.Name == IdempotencyHeaders.Key);
            var expectsHeader = typeof(ICommand).IsAssignableFrom(message)
                && !message.IsDefined(typeof(NoIdempotencyAttribute), inherit: false);

            (header != null).ShouldBe(expectsHeader, KeyOf(endpoint));
            header?.Required.ShouldBeFalse(KeyOf(endpoint));
        }
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full)]
    [InlineData(OpenApiDocuments.Canonical)]
    public async Task Descriptions_AreOnlyTheGeneratedOnes_NeverSourceComments(string documentName)
    {
        var document = await ReadAsync(documentName);
        var allowed = new HashSet<string> { SpaceScopeFilter.HeaderDescription, IdempotencyHeaders.KeyDescription, PagingSchema.SkipDescription, PagingSchema.TakeDescription };

        Descriptions(document).Where(d => !string.IsNullOrEmpty(d) && !allowed.Contains(d)).Distinct().ShouldBeEmpty("operation, parameter and schema descriptions are generated; source XML comments are not published");
    }

    [Fact]
    public async Task Operations_CarryTheirMessagesSummary_AndCommandsTheirRiskTier()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        foreach (var endpoint in _fixture.ControllerEndpoints())
        {
            var operation = OperationOf(document, endpoint);
            var message = MessageOf(endpoint);
            var risk = message == null ? null : MessageMetadata.RiskOf(message);

            operation.Summary.ShouldBe(message == null ? null : MessageMetadata.SummaryOf(message), KeyOf(endpoint));
            StringExtension(operation, MessageFilter.RiskExtension).ShouldBe(risk?.ToString(), KeyOf(endpoint));

            if (message != null) operation.Summary.ShouldNotBeNullOrWhiteSpace(KeyOf(endpoint));
            if (message != null) (risk != null).ShouldBe(typeof(ICommand).IsAssignableFrom(message), KeyOf(endpoint));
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
    public async Task RunbookRetentionMode_ListsTheNamesAcceptedByTheApi()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);
        var schema = document.Components.Schemas[OpenApiSchemaIds.For(typeof(RunbookRunRetentionMode))];

        schema.Type.ShouldBe("string");
        schema.Enum.Cast<OpenApiString>().Select(value => value.Value).ShouldBe(["Default", "Forever", "Runs", "Days"]);
    }

    [Fact]
    public async Task SchemaIds_AreReadable()
    {
        var document = await ReadAsync(OpenApiDocuments.Full);

        document.Components.Schemas.Keys.Where(id => !ReadableSchemaId.IsMatch(id)).ShouldBeEmpty();
    }

    // Budget = fixed overhead + operations × allowance, so migrating routes never needs an edit here while bloat per operation still fails.
    // Measured when introduced: v1 461,661 bytes / 200 operations (2,288 per operation beyond the overhead), v2 29,859 bytes / 11 operations
    // (2,351). The allowances leave about 14% (v1) and 28% (v2, few operations yet) headroom; doubling every operation's size overshoots both.
    // Message summaries and x-squid-risk add about 66 bytes per operation: v1 2,188 → 2,254, v2 2,974 → 3,041 (184 operations), past the
    // v2 allowance of 3,000; v2 is raised to 3,300 (about 8% headroom), v1 keeps 2,600. x-squid-agent on every operation, and a 428 response on
    // every canonical command, bring v1 to 2,677 and v2 to 3,511 per operation: v1 is raised to 2,900 and v2 to 3,800 (about 8% headroom each).
    [Theory]
    [InlineData(OpenApiDocuments.Full, 2_900)]
    [InlineData(OpenApiDocuments.Canonical, 3_800)]
    public async Task Document_StaysWithinItsSizeBudget(string documentName, int allowancePerOperation)
    {
        var json = await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName);
        var operations = Operations(OpenApiHttp.Parse(json).Document).Count();

        var size = System.Text.Encoding.UTF8.GetByteCount(json);
        var budget = DocumentFixedOverheadBytes + operations * allowancePerOperation;
        var averagePerOperation = (double)(size - DocumentFixedOverheadBytes) / operations;

        operations.ShouldBeGreaterThan(0);
        averagePerOperation.ShouldBeLessThanOrEqualTo(allowancePerOperation, $"the {documentName} document is {size} bytes for {operations} operations ({averagePerOperation:F0} per operation beyond the {DocumentFixedOverheadBytes}-byte overhead), past its budget of {budget} bytes: raise the allowance only as a deliberate decision");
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

    private Type MessageOf(Endpoint endpoint) => BoundMessages(endpoint).Count switch
    {
        1 => BoundMessages(endpoint)[0],
        0 => DerivedMessage(endpoint),
        _ => null
    };

    // The map names the bound message, or names none because several messages answer that response type and the bound one is among them (a
    // shared response such as RegisterMachineResponse): either way it names no other message.
    private bool DerivationAgrees(Endpoint endpoint)
    {
        var bound = BoundMessages(endpoint)[0];
        var derived = DerivedMessage(endpoint);

        return derived == bound || (derived == null && _fixture.Services.GetRequiredService<MediatorMessageCatalog>().ResponseOf(bound) is { } response && response == DescriptionOf(endpoint).SuccessResponseType());
    }

    private Type DerivedMessage(Endpoint endpoint) => _fixture.Services.GetRequiredService<MediatorMessageCatalog>().MessageProducing(DescriptionOf(endpoint).SuccessResponseType());

    private static IReadOnlyList<Type> BoundMessages(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().Parameters.Select(p => p.ParameterType).Where(t => typeof(IMessage).IsAssignableFrom(t)).Distinct().ToList();

    private ApiDescription DescriptionOf(Endpoint endpoint) => _fixture.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items).Single(d => d.ActionDescriptor.Id == endpoint.Metadata.GetMetadata<ControllerActionDescriptor>().Id);

    private string KeyOf(Endpoint endpoint) => $"{DescriptionOf(endpoint).HttpMethod} {DescriptionOf(endpoint).RelativePath}";

    // ── Document ─────────────────────────────────────────────────────────────

    private async Task<OpenApiDocument> ReadAsync(string documentName) => OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, documentName)).Document;

    private static IEnumerable<(string Key, OpenApiOperation Operation)> Operations(OpenApiDocument document) => document.Paths.SelectMany(p => p.Value.Operations.Select(o => ($"{o.Key.ToString().ToUpperInvariant()} {p.Key.TrimStart('/')}", o.Value)));

    private OpenApiOperation OperationOf(OpenApiDocument document, Endpoint endpoint) => Operations(document).Single(o => o.Key == KeyOf(endpoint)).Operation;

    private static IEnumerable<string> Descriptions(OpenApiDocument document)
    {
        var operations = Operations(document).Select(o => o.Operation).ToList();
        var schemas = document.Components.Schemas.Values.Concat(operations.SelectMany(o => o.Parameters).Select(p => p.Schema)).Where(s => s != null).SelectMany(SchemaTree);

        return operations.SelectMany(o => new[] { o.Description }.Concat(o.Parameters.Select(p => p.Description)).Concat(o.RequestBody == null ? [] : [o.RequestBody.Description])).Concat(schemas.Select(s => s.Description));
    }

    private static IEnumerable<OpenApiSchema> SchemaTree(OpenApiSchema schema) => new[] { schema }.Concat(schema.Properties.Values.Where(p => p.Reference == null).SelectMany(SchemaTree));

    private static OpenApiSchema TakeSchema(OpenApiDocument document, OpenApiOperation operation, Type message) => operation.Parameters.SingleOrDefault(p => string.Equals(p.Name, nameof(PagedRequest.Take), StringComparison.OrdinalIgnoreCase))?.Schema ?? document.Components.Schemas[OpenApiSchemaIds.For(message)].Properties["take"];

    private static bool HasTypedSuccess(string key, OpenApiOperation operation)
    {
        if (key == "POST api/v2/runbooks/{id}/runs")
            return operation.Responses.TryGetValue("202", out var accepted)
                && accepted.Content.Values.Any(media => media.Schema?.Reference?.Id == OpenApiSchemaIds.For(typeof(RunRunbookResponse)));

        return operation.Responses.Any(response => response.Key is "200" or "201"
            && response.Value.Content.Values.Any(media => media.Schema != null));
    }

    private static string StringExtension(OpenApiOperation operation, string name) => operation.Extensions.TryGetValue(name, out var value) ? ((OpenApiString)value).Value : null;

    private static List<string> PermissionNames(OpenApiOperation operation) => ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => ((OpenApiString)p["name"]).Value).ToList();
}
