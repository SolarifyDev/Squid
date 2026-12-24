using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Api.OpenApi;
using Squid.Message.Commands.Account;
using Squid.Api.Routing;
using Squid.Message.Enums;
using Squid.Message.Requests;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.UnitTests.OpenApi;

public class OpenApiFiltersTests
{
    [Theory]
    [InlineData(typeof(SpaceOnlyMessage), new[] { "ProjectView:SpaceOnly", "ProjectEdit:SpaceOnly" })]
    [InlineData(typeof(SystemOnlyScopedMessage), new[] { "UserView:SystemOnly" })]
    [InlineData(typeof(UnguardedMessage), new string[0])]
    public void Permissions_AreTheBoundMessagesAttributes_WithTheirScope(Type message, string[] expected)
    {
        var operation = Apply(new PermissionsFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("GET", "api/widgets", message));

        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => $"{((OpenApiString)p["name"]).Value}:{((OpenApiString)p["scope"]).Value}").ShouldBe(expected);
    }

    [Theory]
    [InlineData(typeof(SelfOrPermissionMessage), new[] { "UserView:SystemOnly:unlessSelf", "UserEdit:SystemOnly" })]   // waived for the caller's own resources; the other one is always required
    [InlineData(typeof(UnlessSelfWithoutUserScopeMessage), new[] { "UserView:SystemOnly" })]                         // the pipe cannot tell whose resource it is, so it never waives
    [InlineData(typeof(SpaceOnlyMessage), new[] { "ProjectView:SpaceOnly", "ProjectEdit:SpaceOnly" })]
    public void Permissions_MarkUnlessSelf_ExactlyWhenThePipeWaivesItForTheCaller(Type message, string[] expected)
    {
        var operation = Apply(new PermissionsFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("GET", "api/widgets", message));

        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(Describe).ShouldBe(expected);
    }

    private static string Describe(OpenApiObject permission) => $"{((OpenApiString)permission["name"]).Value}:{((OpenApiString)permission["scope"]).Value}{(permission.TryGetValue("unlessSelf", out var flag) && ((OpenApiBoolean)flag).Value ? ":unlessSelf" : string.Empty)}";

    [Fact]
    public void Permissions_NameTheFieldThatWaivesOne()
    {
        var operation = Apply(new PermissionsFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("POST", "api/widgets", typeof(UnlessNamedMessage)));

        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => (((OpenApiString)p["name"]).Value, p.TryGetValue("unlessNamed", out var field) ? ((OpenApiString)field).Value : null))
            .ShouldBe([("ProjectCreate", "projectId"), ("ReleaseCreate", null)]);
    }

    [Fact]
    public void Permissions_AreAbsent_WhenTheActionBindsNoMessage()
    {
        Apply(new PermissionsFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("GET", "api/widgets")).Extensions.ShouldNotContainKey(PermissionsFilter.Extension);
    }

    [Theory]
    [InlineData(typeof(SpaceOnlyMessage), true, true)]
    [InlineData(typeof(SystemOnlyScopedMessage), true, false)]
    [InlineData(typeof(UnguardedMessage), false, false)]
    public void Space_IsScopedWhenTheMessageIs_AndTheHeaderIsRequiredOnlyForASpaceOnlyPermission(Type message, bool scoped, bool required)
    {
        var operation = Apply(new SpaceScopeFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("GET", "api/widgets", message));
        var space = (OpenApiObject)operation.Extensions[SpaceScopeFilter.Extension];
        var header = operation.Parameters.SingleOrDefault(p => p.Name == SpaceScopeFilter.HeaderName);

        ((OpenApiBoolean)space["scoped"]).Value.ShouldBe(scoped);
        (header != null).ShouldBe(scoped);

        if (!scoped) return;

        header.In.ShouldBe(ParameterLocation.Header);
        header.Required.ShouldBe(required);
        ((OpenApiBoolean)space["required"]).Value.ShouldBe(required);
    }

    [Fact]
    public void Space_IsAbsent_WhenTheActionBindsNoMessage()
    {
        var operation = Apply(new SpaceScopeFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("GET", "api/widgets"));

        operation.Extensions.ShouldNotContainKey(SpaceScopeFilter.Extension);
        operation.Parameters.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(UnguardedMessage), true)]
    [InlineData(typeof(SpaceOnlyMessage), false)]
    [InlineData(typeof(ConfirmSelfMfaEnrollmentCommand), false)]
    [InlineData(typeof(VerifyMfaChallengeCommand), false)]
    public void IdempotencyKey_IsAnOptionalHeader_OnCommandsOnly(Type message, bool documented)
    {
        var operation = Apply(new IdempotencyKeyFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("POST", "api/widgets", message));
        var header = operation.Parameters.SingleOrDefault(p => p.Name == "Idempotency-Key");

        (header != null).ShouldBe(documented);

        if (!documented) return;

        header.In.ShouldBe(ParameterLocation.Header);
        header.Required.ShouldBeFalse();
        header.Schema.MaxLength.ShouldBe(128);
    }

    [Fact]
    public void IdempotencyKey_IsAbsent_WhenTheActionBindsNoMessage()
    {
        Apply(new IdempotencyKeyFilter(FakeApiDescriptions.Messages()), FakeApiDescriptions.Of("POST", "api/widgets")).Parameters.ShouldBeEmpty();
    }

    [Fact]
    public void Message_IsTheBoundOne_OrTheOneWhoseHandlerProducesTheDeclaredResponse()
    {
        var messages = FakeApiDescriptions.Messages((typeof(SpaceOnlyMessage), typeof(WidgetResponse)), (typeof(PagedMessage), typeof(SharedResponse)), (typeof(UnguardedMessage), typeof(SharedResponse)));

        messages.Resolve(FakeApiDescriptions.Of("GET", "api/widgets", typeof(SystemOnlyScopedMessage)).Returning(typeof(WidgetResponse))).ShouldBe(new OperationMessage(typeof(SystemOnlyScopedMessage), false));
        messages.Resolve(FakeApiDescriptions.Of("GET", "api/widgets/{id}").Returning(typeof(WidgetResponse))).ShouldBe(new OperationMessage(typeof(SpaceOnlyMessage), true));
        messages.Resolve(FakeApiDescriptions.Of("GET", "api/widgets/{id}").Returning(typeof(SharedResponse))).ShouldBeNull();
        messages.Resolve(FakeApiDescriptions.Of("GET", "api/widgets/{id}").Returning(typeof(PagedResponseNobodyProduces))).ShouldBeNull();
        messages.Resolve(FakeApiDescriptions.Of("GET", "api/widgets/{id}")).ShouldBeNull();
    }

    [Fact]
    public void DerivedMessage_GivesPermissionsSpaceAndTheMessageName_MarkedAsFromTheHandler()
    {
        var messages = FakeApiDescriptions.Messages((typeof(SpaceOnlyMessage), typeof(WidgetResponse)));
        var description = FakeApiDescriptions.Of("GET", "api/widgets/{id}").Returning(typeof(WidgetResponse));
        var operation = FakeApiDescriptions.Operation();
        var context = FakeApiDescriptions.Context(description);

        foreach (var filter in new IOperationFilter[] { new MessageFilter(messages), new PermissionsFilter(messages), new SpaceScopeFilter(messages) }) filter.Apply(operation, context);

        var message = (OpenApiObject)operation.Extensions[MessageFilter.Extension];

        ((OpenApiString)message["name"]).Value.ShouldBe(nameof(SpaceOnlyMessage));
        ((OpenApiString)message["source"]).Value.ShouldBe(OperationMessage.HandlerSource);
        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Count.ShouldBe(2);
        operation.Parameters.Single().Required.ShouldBeTrue();
    }

    [Fact]
    public void Catalog_ReadsTheResponseOfEveryRequestAndCommandHandler_AndSkipsHandlersWithoutOne()
    {
        var catalog = MediatorMessageCatalog.FromHandlers(typeof(OpenApiFiltersTests).Assembly);

        catalog.MessageProducing(typeof(WidgetResponse)).ShouldBe(typeof(SpaceOnlyMessage));
        catalog.MessageProducing(typeof(SharedResponse)).ShouldBe(typeof(UnguardedMessage));
        catalog.MessageProducing(typeof(PagedResponseNobodyProduces)).ShouldBeNull();
    }

    [Fact]
    public void RouteRole_Canonical_IsMarkedCanonical_AndNotDeprecated()
    {
        var canonical = FakeApiDescriptions.Of("GET", "api/v2/widgets", metadata: new CanonicalRouteMetadata("Widgets_List"));

        var operation = Apply(new RouteRoleFilter(FakeApiDescriptions.Provider(canonical)), canonical);

        ((OpenApiString)operation.Extensions[RouteRoleFilter.RoleExtension]).Value.ShouldBe(RouteRoleFilter.CanonicalRole);
        operation.Deprecated.ShouldBeFalse();
    }

    [Fact]
    public void RouteRole_LegacyWithASuccessor_IsDeprecated_AndNamesTheSuccessorsOperationId()
    {
        var canonical = FakeApiDescriptions.Of("GET", "api/v2/widgets", metadata: new CanonicalRouteMetadata("Widgets_List"));
        var legacy = FakeApiDescriptions.Of("GET", "api/widgets/list", metadata: new LegacyRouteMetadata("GET", "api/v2/widgets", DateTimeOffset.UnixEpoch));

        var operation = Apply(new RouteRoleFilter(FakeApiDescriptions.Provider(canonical, legacy)), legacy);

        ((OpenApiString)operation.Extensions[RouteRoleFilter.RoleExtension]).Value.ShouldBe(RouteRoleFilter.LegacyRole);
        ((OpenApiString)operation.Extensions[RouteRoleFilter.SuccessorExtension]).Value.ShouldBe("Widgets_List");
        operation.Deprecated.ShouldBeTrue();
    }

    [Fact]
    public void RouteRole_LegacyWithoutASuccessor_IsLegacyOnly()
    {
        var legacy = FakeApiDescriptions.Of("POST", "api/widgets/archive");

        var operation = Apply(new RouteRoleFilter(FakeApiDescriptions.Provider(legacy)), legacy);

        ((OpenApiString)operation.Extensions[RouteRoleFilter.RoleExtension]).Value.ShouldBe(RouteRoleFilter.LegacyRole);
        operation.Extensions.ShouldNotContainKey(RouteRoleFilter.SuccessorExtension);
        operation.Deprecated.ShouldBeFalse();
    }

    [Fact]
    public void Paging_MarksAPagedMessage_AndDescribesSkipAndTake()
    {
        var operation = FakeApiDescriptions.Operation();
        operation.Parameters = [new OpenApiParameter { Name = "Skip", Schema = new OpenApiSchema { Type = "integer" } }, new OpenApiParameter { Name = "Take", Schema = new OpenApiSchema { Type = "integer" } }];

        new PagingOperationFilter().Apply(operation, FakeApiDescriptions.Context(FakeApiDescriptions.Of("GET", "api/v2/widgets", typeof(PagedMessage))));

        ((OpenApiBoolean)operation.Extensions[PagingOperationFilter.Extension]).Value.ShouldBeTrue();
        operation.Parameters[0].Schema.Minimum.ShouldBe(0);
        operation.Parameters[1].Schema.Maximum.ShouldBe(PagedRequest.MaxTake);
        ((OpenApiInteger)operation.Parameters[1].Schema.Default).Value.ShouldBe(PagedRequest.DefaultTake);
    }

    [Fact]
    public void Paging_LeavesAnUnpagedMessageAlone()
    {
        Apply(new PagingOperationFilter(), FakeApiDescriptions.Of("GET", "api/widgets", typeof(SpaceOnlyMessage))).Extensions.ShouldNotContainKey(PagingOperationFilter.Extension);
    }

    [Fact]
    public void PagingSchema_DescribesTheTakeOfAPagedMessagesBodySchema()
    {
        var schema = new OpenApiSchema { Properties = new Dictionary<string, OpenApiSchema> { ["skip"] = new(), ["take"] = new() } };

        new PagingSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(PagedMessage), FakeApiDescriptions.Generator(), new SchemaRepository()));

        schema.Properties["take"].Maximum.ShouldBe(PagedRequest.MaxTake);
        schema.Properties["skip"].Minimum.ShouldBe(0);
    }

    [Theory]
    [InlineData(false, new[] { OpenApiSecuritySchemes.BearerAuth, OpenApiSecuritySchemes.ApiKeyAuth })]
    [InlineData(true, new string[0])]
    public void Security_EitherSchemeSignsIn_UnlessTheEndpointAllowsAnonymousCallers(bool anonymous, string[] expected)
    {
        var description = anonymous ? FakeApiDescriptions.Of("GET", "api/widgets", metadata: new AllowAnonymousAttribute()) : FakeApiDescriptions.Of("GET", "api/widgets");

        var operation = Apply(new SecurityRequirementFilter(), description);

        operation.Security.SelectMany(r => r.Keys).Select(s => s.Reference.Id).ShouldBe(expected);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 0)]
    public void ErrorResponses_OnlyACanonicalOperationReferencesTheEnvelopeFrom4xx(bool canonical, int expectedResponses)
    {
        var description = canonical ? FakeApiDescriptions.Of("GET", "api/v2/widgets", metadata: new CanonicalRouteMetadata("Widgets_List")) : FakeApiDescriptions.Of("GET", "api/widgets/list");

        var operation = Apply(new ErrorResponsesFilter(), description);

        operation.Responses.Count.ShouldBe(expectedResponses);
        operation.Responses.Values.ShouldAllBe(r => r.Content["application/json"].Schema.Reference.Id == "SquidResponse");
    }

    [Theory]
    [InlineData("api/v2/widgets/{id:int}", "201")]   // canonical create: its success is described as 201 with a Location
    [InlineData(null, "200")]                        // canonical route that creates nothing
    public void CreatedResponse_DescribesACanonicalCreatesSuccessAs201(string createdAtTemplate, string expectedSuccess)
    {
        var description = FakeApiDescriptions.Of("POST", "api/v2/widgets", metadata: new CanonicalRouteMetadata("Widgets_Create", createdAtTemplate));
        var operation = FakeApiDescriptions.Operation();
        var success = new OpenApiResponse { Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = new OpenApiSchema() } } };

        operation.Responses["200"] = success;
        new CreatedResponseFilter().Apply(operation, FakeApiDescriptions.Context(description));

        operation.Responses.Keys.ShouldBe([expectedSuccess]);
        operation.Responses[expectedSuccess].ShouldBeSameAs(success);
        operation.Responses[expectedSuccess].Headers.ContainsKey("Location").ShouldBe(createdAtTemplate != null);
    }

    [Fact]
    public void EnumNames_NameEachValueOfAnIntegerEnum_InSchemaOrder()
    {
        var schema = new OpenApiSchema { Type = "integer", Enum = [new OpenApiInteger(2), new OpenApiInteger(0)] };

        new EnumNamesSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(PermissionScope), FakeApiDescriptions.Generator(), new SchemaRepository()));

        ((OpenApiArray)schema.Extensions[EnumNamesSchemaFilter.Extension]).Cast<OpenApiString>().Select(s => s.Value).ShouldBe(["Mixed", "SpaceOnly"]);
    }

    [Fact]
    public void EnumNames_LeaveAnEnumSentAsItsNameAlone()
    {
        var schema = new OpenApiSchema { Type = "string", Enum = [new OpenApiString("SpaceOnly")] };

        new EnumNamesSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(PermissionScope), FakeApiDescriptions.Generator(), new SchemaRepository()));

        schema.Extensions.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(typeof(PagedMessage), "PagedMessage")]
    [InlineData(typeof(Squid.Message.Response.PagedResult<PagedMessage>), "PagedResultOfPagedMessage")]
    [InlineData(typeof(Dictionary<string, List<int>>), "DictionaryOfStringAndListOfInt32")]
    [InlineData(typeof(int[]), "ArrayOfInt32")]
    public void SchemaIds_SpellGenericArgumentsOut(Type type, string expected)
    {
        OpenApiSchemaIds.For(type).ShouldBe(expected);
    }

    private static OpenApiOperation Apply(IOperationFilter filter, Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription description)
    {
        var operation = FakeApiDescriptions.Operation();

        filter.Apply(operation, FakeApiDescriptions.Context(description));

        return operation;
    }

    private sealed class PagedResponseNobodyProduces
    {
    }

    private sealed class WidgetRequestHandler : Mediator.Net.Contracts.IRequestHandler<SpaceOnlyMessage, WidgetResponse>
    {
        public Task<WidgetResponse> Handle(Mediator.Net.Context.IReceiveContext<SpaceOnlyMessage> context, CancellationToken cancellationToken) => Task.FromResult(new WidgetResponse());
    }

    private sealed class SharedCommandHandler : Mediator.Net.Contracts.ICommandHandler<UnguardedMessage, SharedResponse>
    {
        public Task<SharedResponse> Handle(Mediator.Net.Context.IReceiveContext<UnguardedMessage> context, CancellationToken cancellationToken) => Task.FromResult(new SharedResponse());
    }

    private sealed class ResponselessCommandHandler : Mediator.Net.Contracts.ICommandHandler<UnguardedMessage>
    {
        public Task Handle(Mediator.Net.Context.IReceiveContext<UnguardedMessage> context, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
