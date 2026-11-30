using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Api.OpenApi;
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
        var operation = Apply(new PermissionsFilter(), FakeApiDescriptions.Of("GET", "api/widgets", message));

        ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Select(p => $"{((OpenApiString)p["name"]).Value}:{((OpenApiString)p["scope"]).Value}").ShouldBe(expected);
    }

    [Fact]
    public void Permissions_AreAbsent_WhenTheActionBindsNoMessage()
    {
        Apply(new PermissionsFilter(), FakeApiDescriptions.Of("GET", "api/widgets")).Extensions.ShouldNotContainKey(PermissionsFilter.Extension);
    }

    [Theory]
    [InlineData(typeof(SpaceOnlyMessage), true, true)]
    [InlineData(typeof(SystemOnlyScopedMessage), true, false)]
    [InlineData(typeof(UnguardedMessage), false, false)]
    public void Space_IsScopedWhenTheMessageIs_AndTheHeaderIsRequiredOnlyForASpaceOnlyPermission(Type message, bool scoped, bool required)
    {
        var operation = Apply(new SpaceScopeFilter(), FakeApiDescriptions.Of("GET", "api/widgets", message));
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
        var operation = Apply(new SpaceScopeFilter(), FakeApiDescriptions.Of("GET", "api/widgets"));

        operation.Extensions.ShouldNotContainKey(SpaceScopeFilter.Extension);
        operation.Parameters.ShouldBeEmpty();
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
}
