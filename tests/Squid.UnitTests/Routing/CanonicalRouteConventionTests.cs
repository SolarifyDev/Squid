using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Routing;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Routing;

/// <summary>Runs the convention inside the real MVC application-model pipeline (<c>AddControllers</c> + <c>[ApiController]</c>) over test controllers and inspects the action descriptors it produces.</summary>
public class CanonicalRouteConventionTests
{
    private static readonly DateTimeOffset DeprecatedSince = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void LegacyRoutes_AreExactlyTheDeclaredOnes_WithTheirDeclaredBinding()
    {
        var withConvention = Build(true, typeof(WidgetsController)).Where(a => Metadata<CanonicalRouteMetadata>(a) == null).Select(DescribeWithBinding).OrderBy(d => d);
        var withoutConvention = Build(false, typeof(WidgetsController)).Where(a => a.MethodInfo.Name != nameof(WidgetsController.ListWidgetsAsync)).Select(DescribeWithBinding).OrderBy(d => d);

        withConvention.ShouldBe(withoutConvention);
    }

    [Theory]
    [InlineData("POST", "api/v2/widgets", "Widgets_CreateWidget", "Body")]
    [InlineData("POST", "api/v2/widget-things", "Widgets_CreateWidget2", "Body")]
    [InlineData("PUT", "api/v2/widgets/{id:int}", "Widgets_UpdateWidget", "Body")]
    [InlineData("DELETE", "api/v2/widgets/{id:int}", "Widgets_DeleteWidgets", "Query")]
    [InlineData("GET", "api/v2/widgets", "Widgets_ListWidgets", "Query")]
    public void CanonicalRoute_IsACopyUnderTheVersionPrefix_BindingABodyFromTheQueryOnlyWhenBodyless(string method, string template, string operationId, string bindingSource)
    {
        var canonical = Single(Build(true, typeof(WidgetsController)), method, template);

        Metadata<CanonicalRouteMetadata>(canonical).OperationId.ShouldBe(operationId);
        Metadata<LegacyRouteMetadata>(canonical).ShouldBeNull();
        canonical.EndpointMetadata.OfType<HttpMethodMetadata>().Single().HttpMethods.ShouldBe([method]);
        canonical.Parameters.Single(p => p.ParameterType != typeof(CancellationToken)).BindingInfo!.BindingSource!.Id.ShouldBe(bindingSource);
    }

    [Theory]
    [InlineData("POST", "api/widgets/create", "POST", "api/v2/widgets")]
    [InlineData("POST", "api/widgets/update", "PUT", "api/v2/widgets/{id:int}")]
    [InlineData("POST", "api/widgets/delete", "DELETE", "api/v2/widgets/{id:int}")]
    [InlineData("GET", "api/widgets/list", "GET", "api/v2/widgets")]
    public void LegacyRouteWithASuccessor_PointsAtIt(string method, string template, string successorMethod, string successorTemplate)
    {
        Metadata<LegacyRouteMetadata>(Single(Build(true, typeof(WidgetsController)), method, template)).ShouldBe(new LegacyRouteMetadata(successorMethod, successorTemplate, DeprecatedSince));
    }

    [Fact]
    public void LegacyRouteWithoutASuccessor_CarriesNoRouteMetadata()
    {
        var legacy = Single(Build(true, typeof(WidgetsController)), "POST", "api/widgets/archive");

        Metadata<LegacyRouteMetadata>(legacy).ShouldBeNull();
        Metadata<CanonicalRouteMetadata>(legacy).ShouldBeNull();
    }

    [Fact]
    public void CanonicalRoute_KeepsTheActionsOtherEndpointMetadata_ButNotItsRouteAttributes()
    {
        var canonical = Single(Build(true, typeof(WidgetsController)), "PUT", "api/v2/widgets/{id:int}");

        canonical.EndpointMetadata.OfType<AllowAnonymousAttribute>().ShouldNotBeEmpty("an action-level attribute such as [AllowAnonymous] must reach the canonical endpoint too");
        canonical.EndpointMetadata.OfType<HttpPostAttribute>().ShouldBeEmpty("the legacy verb attribute must not leak onto the canonical route");
        canonical.EndpointMetadata.OfType<CanonicalRouteAttribute>().ShouldBeEmpty();
    }

    [Fact]
    public void ControllerWithoutMarker_IsLeftExactlyAsDeclared()
    {
        var routes = Build(true, typeof(UntouchedController));

        routes.Select(Describe).ShouldBe(["POST api/untouched/create"]);
        routes.SelectMany(a => a.EndpointMetadata).ShouldNotContain(m => m is CanonicalRouteMetadata || m is LegacyRouteMetadata);
    }

    [Theory]
    [InlineData("api/target-tags", null, "api/v2/target-tags")]
    [InlineData("api", null, "api/v2")]
    [InlineData("auth", null, "api/v2/auth")]
    [InlineData("system", null, "api/v2/system")]
    [InlineData("api/userroles", "user-roles", "api/v2/user-roles")]
    public void CanonicalBase_ReplacesTheLeadingApiSegmentWithThePrefix_UnlessOverridden(string controllerRoute, string resource, string expected)
    {
        CanonicalRouteConvention.CanonicalBase(controllerRoute, resource).ShouldBe(expected);
    }

    [Theory]
    [InlineData("GET", "api/gadgets/list", "GET", "api/v2/widgets")]
    [InlineData("POST", "api/gadgets/create", "POST", "api/v2/widgets")]
    public void LegacyRouteOfAnUnmigratedController_CanNameASuccessorInAnotherController(string method, string template, string successorMethod, string successorTemplate)
    {
        var routes = Build(true, typeof(GadgetsController), typeof(WidgetsController));

        Metadata<LegacyRouteMetadata>(Single(routes, method, template)).ShouldBe(new LegacyRouteMetadata(successorMethod, successorTemplate, DeprecatedSince), "the date comes from the successor's controller, since this one is not migrated");
        routes.Where(a => a.ControllerName == "Gadgets").ShouldAllBe(a => Metadata<CanonicalRouteMetadata>(a) == null, "a successor link alone migrates nothing: the controller gets no canonical route");
        Metadata<LegacyRouteMetadata>(Single(routes, "POST", "api/gadgets/archive")).ShouldBeNull();
    }

    [Theory]
    [InlineData(typeof(CanonicalWithoutMarkerController), "is not marked [CanonicalRoutes]")]
    [InlineData(typeof(SameControllerSuccessorWithoutMarkerController), "is not marked [CanonicalRoutes]")]
    [InlineData(typeof(SuccessorInUnmarkedControllerController), "which is not a [CanonicalRoutes] controller")]
    [InlineData(typeof(UnknownCrossControllerSuccessorController), "names no action that declares a [CanonicalRoute] (looked in Widgets)")]
    [InlineData(typeof(UnknownSuccessorController), "names no action that declares a [CanonicalRoute]")]
    [InlineData(typeof(UnboundRouteParameterController), "matches no action parameter")]
    [InlineData(typeof(BadDateController), "needs DeprecatedSince as yyyy-MM-dd")]
    [InlineData(typeof(CreatedAtOnPutController), "belongs on a POST route, not PUT")]
    [InlineData(typeof(CreatedAtUnknownController), "names no action of CreatedAtUnknown with a canonical GET route")]
    [InlineData(typeof(CreatedAtUnresolvedController), "route parameter 'id' of api/v2/unresolved/{id:int} is neither a property of ThingWithoutId nor of exactly one object it wraps (up to 3 deep)")]
    [InlineData(typeof(CreatedAtUntypedController), "needs a typed 200 response")]
    [InlineData(typeof(NotFoundWhenNullOnDeleteController), "NotFoundWhenNull on NotFoundWhenNullOnDelete.Delete belongs on a GET route, not DELETE")]
    public void Misconfiguration_FailsAtStartup(Type controller, string expectedMessage)
    {
        var exception = Should.Throw<InvalidOperationException>(() => Build(true, controller, typeof(WidgetsController), typeof(UntouchedController)));

        exception.Message.ShouldContain(expectedMessage);
    }

    [Theory]
    [InlineData("POST", "api/v2/things", "api/v2/things/{id:int}")]   // a create names its resource's canonical GET
    [InlineData("GET", "api/v2/things/{id:int}", null)]
    [InlineData("POST", "api/things/create", null)]                   // the legacy route is not a canonical create
    public void CreatedAt_IsResolvedToTheFullTemplateOfTheCanonicalGet(string method, string template, string expected)
    {
        var action = Single(Build(true, typeof(ThingsController)), method, template);

        Metadata<CanonicalRouteMetadata>(action)?.CreatedAtTemplate.ShouldBe(expected);
    }

    [Theory]
    [InlineData("POST", "api/v2/widgets", EmptyBodyBehavior.Allow)]            // canonical copy: inputs may all come from the route
    [InlineData("PUT", "api/v2/widgets/{id:int}", EmptyBodyBehavior.Allow)]
    [InlineData("POST", "api/widgets/create", EmptyBodyBehavior.Default)]      // legacy action keeps its binding exactly
    [InlineData("POST", "api/widgets/update", EmptyBodyBehavior.Default)]
    public void CanonicalCopy_AllowsAnEmptyBody_TheLegacyActionDoesNot(string method, string template, EmptyBodyBehavior expected)
    {
        var action = Single(Build(true, typeof(WidgetsController)), method, template);

        action.Parameters.Single(p => p.BindingInfo?.BindingSource?.Id == "Body").BindingInfo!.EmptyBodyBehavior.ShouldBe(expected);
    }

    [Theory]
    [InlineData("GET", "api/v2/things/{id:int}", true)]   // declared on the resource GET
    [InlineData("POST", "api/v2/things", false)]
    public void NotFoundWhenNull_IsCarriedOnlyByTheRouteThatDeclaresIt(string method, string template, bool expected)
    {
        Metadata<CanonicalRouteMetadata>(Single(Build(true, typeof(ThingsController)), method, template)).NotFoundWhenNull.ShouldBe(expected);
    }

    [Fact]
    public void CanonicalOnlyAction_PreservesExplicitPathAndQueryBindings()
    {
        var action = Single(Build(true, typeof(CanonicalOnlyPrimitivesController)), "GET", "api/v2/items/{id:int}");

        action.Parameters.Single(p => p.Name == "id").BindingInfo?.BindingSource?.Id.ShouldBe("Path");
        action.Parameters.Single(p => p.Name == "filter").BindingInfo?.BindingSource?.Id.ShouldBe("Query");
    }

    private static T Metadata<T>(ControllerActionDescriptor action) where T : class => action.EndpointMetadata.OfType<T>().SingleOrDefault();

    private static ControllerActionDescriptor Single(IReadOnlyList<ControllerActionDescriptor> actions, string method, string template) => actions.Single(a => Describe(a) == $"{method} {template}");

    private static string Describe(ControllerActionDescriptor action) => $"{action.ActionConstraints.OfType<HttpMethodActionConstraint>().Single().HttpMethods.Single()} {action.AttributeRouteInfo!.Template}";

    private static string DescribeWithBinding(ControllerActionDescriptor action) => $"{Describe(action)} [{string.Join(", ", action.Parameters.Select(p => $"{p.Name}:{p.BindingInfo?.BindingSource?.Id}"))}] {string.Join(",", action.FilterDescriptors.Select(f => f.Filter.GetType().Name))}";

    private static IReadOnlyList<ControllerActionDescriptor> Build(bool withConvention, params Type[] controllers)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddControllers(o => AddConvention(o, withConvention)).ConfigureApplicationPartManager(m => ReplaceControllers(m, controllers));

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToList();
    }

    private static void AddConvention(MvcOptions options, bool withConvention)
    {
        if (withConvention) options.Conventions.Add(new CanonicalRouteConvention());
    }

    private static void ReplaceControllers(ApplicationPartManager manager, Type[] controllers)
    {
        manager.ApplicationParts.Clear();
        manager.FeatureProviders.Add(new FixedControllers(controllers));
    }

    private sealed class FixedControllers(Type[] controllers) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in controllers) feature.Controllers.Add(controller.GetTypeInfo());
        }
    }

    public class WidgetCommand
    {
        public int Id { get; set; }

        public string Name { get; set; }
    }

    public class DeleteWidgetsCommand
    {
        [FromRouteValue("id")]
        public List<int> Ids { get; set; }
    }

    public class ListWidgetsRequest
    {
        public int Skip { get; set; }
    }

    [ApiController]
    [Route("api/widgets")]
    [CanonicalRoutes("2026-11-29")]
    public class WidgetsController : ControllerBase
    {
        [HttpPost("create")]
        [CanonicalRoute("POST", "")]
        [CanonicalRoute("POST", "/api/v2/widget-things")]
        public IActionResult CreateWidgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpPost("update")]
        [CanonicalRoute("PUT", "{id:int}")]
        [AllowAnonymous]
        public IActionResult UpdateWidgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpPost("delete")]
        [CanonicalRoute("DELETE", "{id:int}")]
        public IActionResult DeleteWidgetsAsync([FromBody] DeleteWidgetsCommand command, CancellationToken ct) => Ok();

        [HttpPost("archive")]
        public IActionResult ArchiveWidgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpGet("list")]
        [SucceededBy(nameof(ListWidgetsAsync))]
        public IActionResult GetWidgetsAsync([FromQuery] ListWidgetsRequest request) => Ok();

        [CanonicalRoute("GET", "")]
        public IActionResult ListWidgetsAsync([FromQuery] ListWidgetsRequest request) => Ok();
    }

    [ApiController]
    [Route("api/items")]
    [CanonicalRoutes("2026-12-01")]
    public class CanonicalOnlyPrimitivesController : ControllerBase
    {
        [CanonicalRoute("GET", "{id:int}")]
        public IActionResult GetItemByIdAsync([FromRoute] int id, [FromQuery] string filter) => Ok();
    }

    [ApiController]
    [Route("api/gadgets")]
    public class GadgetsController : ControllerBase
    {
        [HttpGet("list")]
        [SucceededBy(typeof(WidgetsController), nameof(WidgetsController.ListWidgetsAsync))]
        public IActionResult GetGadgetsAsync() => Ok();

        [HttpPost("create")]
        [SucceededBy(typeof(WidgetsController), nameof(WidgetsController.CreateWidgetAsync))]
        public IActionResult CreateGadgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpPost("archive")]
        public IActionResult ArchiveGadgetAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/same-controller-successor-without-marker")]
    public class SameControllerSuccessorWithoutMarkerController : ControllerBase
    {
        [HttpGet("list")]
        [SucceededBy("ListAsync")]
        public IActionResult GetAsync() => Ok();
    }

    [ApiController]
    [Route("api/successor-in-unmarked-controller")]
    public class SuccessorInUnmarkedControllerController : ControllerBase
    {
        [HttpGet("list")]
        [SucceededBy(typeof(UntouchedController), nameof(UntouchedController.CreateAsync))]
        public IActionResult GetAsync() => Ok();
    }

    [ApiController]
    [Route("api/unknown-cross-controller-successor")]
    public class UnknownCrossControllerSuccessorController : ControllerBase
    {
        [HttpGet("list")]
        [SucceededBy(typeof(WidgetsController), nameof(WidgetsController.ArchiveWidgetAsync))]
        public IActionResult GetAsync() => Ok();
    }

    [ApiController]
    [Route("api/untouched")]
    public class UntouchedController : ControllerBase
    {
        [HttpPost("create")]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/canonical-without-marker")]
    public class CanonicalWithoutMarkerController : ControllerBase
    {
        [HttpPost("create")]
        [CanonicalRoute("POST", "")]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/unknown-successor")]
    [CanonicalRoutes("2026-11-29")]
    public class UnknownSuccessorController : ControllerBase
    {
        [HttpGet("list")]
        [SucceededBy("NoSuchAction")]
        public IActionResult ListAsync() => Ok();
    }

    [ApiController]
    [Route("api/unbound-route-parameter")]
    [CanonicalRoutes("2026-11-29")]
    public class UnboundRouteParameterController : ControllerBase
    {
        [HttpPost("delete")]
        [CanonicalRoute("DELETE", "{widgetKey}")]
        public IActionResult DeleteAsync([FromBody] WidgetCommand command) => Ok();
    }

    public class Thing
    {
        public int Id { get; set; }
    }

    public class ThingWithoutId
    {
        public string Name { get; set; }
    }

    public class ThingResponse : Squid.Message.Response.SquidResponse<Thing>
    {
    }

    public class ThingWithoutIdResponse : Squid.Message.Response.SquidResponse<ThingWithoutId>
    {
    }

    public class GetThingRequest
    {
        public int Id { get; set; }
    }

    [ApiController]
    [Route("api/things")]
    [CanonicalRoutes("2026-11-29")]
    public class ThingsController : ControllerBase
    {
        [HttpPost("create")]
        [CanonicalRoute("POST", "", CreatedAt = nameof(GetThingAsync))]
        [ProducesResponseType(200, Type = typeof(ThingResponse))]
        public IActionResult CreateThingAsync([FromBody] WidgetCommand command) => Ok();

        [CanonicalRoute("GET", "{id:int}", NotFoundWhenNull = true)]
        public IActionResult GetThingAsync([FromQuery] GetThingRequest request) => Ok();
    }

    [ApiController]
    [Route("api/not-found-when-null-on-delete")]
    [CanonicalRoutes("2026-11-29")]
    public class NotFoundWhenNullOnDeleteController : ControllerBase
    {
        [CanonicalRoute("DELETE", "{id:int}", NotFoundWhenNull = true)]
        public IActionResult DeleteAsync([FromQuery] GetThingRequest request) => Ok();
    }

    [ApiController]
    [Route("api/created-at-on-put")]
    [CanonicalRoutes("2026-11-29")]
    public class CreatedAtOnPutController : ControllerBase
    {
        [CanonicalRoute("PUT", "{id:int}", CreatedAt = nameof(GetAsync))]
        [ProducesResponseType(200, Type = typeof(ThingResponse))]
        public IActionResult UpdateAsync([FromBody] WidgetCommand command) => Ok();

        [CanonicalRoute("GET", "{id:int}")]
        public IActionResult GetAsync([FromQuery] GetThingRequest request) => Ok();
    }

    [ApiController]
    [Route("api/created-at-unknown")]
    [CanonicalRoutes("2026-11-29")]
    public class CreatedAtUnknownController : ControllerBase
    {
        [CanonicalRoute("POST", "", CreatedAt = "NoSuchAction")]
        [ProducesResponseType(200, Type = typeof(ThingResponse))]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/unresolved")]
    [CanonicalRoutes("2026-11-29")]
    public class CreatedAtUnresolvedController : ControllerBase
    {
        [CanonicalRoute("POST", "", CreatedAt = nameof(GetAsync))]
        [ProducesResponseType(200, Type = typeof(ThingWithoutIdResponse))]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();

        [CanonicalRoute("GET", "{id:int}")]
        public IActionResult GetAsync([FromQuery] GetThingRequest request) => Ok();
    }

    [ApiController]
    [Route("api/created-at-untyped")]
    [CanonicalRoutes("2026-11-29")]
    public class CreatedAtUntypedController : ControllerBase
    {
        [CanonicalRoute("POST", "", CreatedAt = nameof(GetAsync))]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();

        [CanonicalRoute("GET", "{id:int}")]
        public IActionResult GetAsync([FromQuery] GetThingRequest request) => Ok();
    }

    [ApiController]
    [Route("api/bad-date")]
    [CanonicalRoutes("29/11/2026")]
    public class BadDateController : ControllerBase
    {
        [CanonicalRoute("GET", "")]
        public IActionResult ListAsync() => Ok();
    }
}
