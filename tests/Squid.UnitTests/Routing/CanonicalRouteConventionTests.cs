using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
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
    [Fact]
    public void CanonicalRoute_IsMarkedWithItsOperationId_AndKeepsItsVerb()
    {
        var create = Single(Build(typeof(WidgetsController)), "POST", "api/widgets");

        Metadata<CanonicalRouteMetadata>(create).OperationId.ShouldBe("Widgets_CreateWidget");
        Metadata<LegacyRouteMetadata>(create).ShouldBeNull();
    }

    [Theory]
    [InlineData("POST", "api/widgets/create", "Widgets_CreateWidget_Legacy", "POST", "api/widgets")]
    [InlineData("POST", "api/widgets/delete", "Widgets_DeleteWidgets_Legacy", "DELETE", "api/widgets/{id:int}")]
    [InlineData("GET", "api/widgets/list", "Widgets_ListWidgetsLegacy_Legacy", "GET", "api/widgets")]
    [InlineData("POST", "legacy-widgets/create", "Widgets_CreateWidget_Legacy2", "POST", "api/widgets")]
    public void LegacyRoute_IsItsOwnSelector_PointingAtItsCanonicalSuccessor(string method, string template, string operationId, string successorMethod, string successorTemplate)
    {
        var legacy = Single(Build(typeof(WidgetsController)), method, template);

        legacy.EndpointMetadata.OfType<HttpMethodMetadata>().Single().HttpMethods.ShouldBe([method]);
        Metadata<CanonicalRouteMetadata>(legacy).ShouldBeNull();
        Metadata<LegacyRouteMetadata>(legacy).ShouldBe(new LegacyRouteMetadata(operationId, successorMethod, successorTemplate, new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void LegacyOnlyAction_HasNoCanonicalRouteOfItsOwn()
    {
        var routes = Build(typeof(WidgetsController)).Where(a => a.MethodInfo.Name == nameof(WidgetsController.ListWidgetsLegacyAsync)).Select(Describe);

        routes.ShouldBe(["GET api/widgets/list"]);
    }

    [Theory]
    [InlineData("POST", "api/widgets/delete", "Body")]
    [InlineData("DELETE", "api/widgets/{id:int}", "Query")]
    [InlineData("PUT", "api/widgets/{id:int}", "Body")]
    [InlineData("POST", "api/widgets/update", "Body")]
    public void BodyParameter_IsBoundFromTheQueryStringOnlyOnABodylessCanonicalRoute(string method, string template, string expectedSource)
    {
        var action = Single(Build(typeof(WidgetsController)), method, template);

        action.Parameters.Single(p => p.ParameterType != typeof(CancellationToken)).BindingInfo!.BindingSource!.Id.ShouldBe(expectedSource);
    }

    [Fact]
    public void LegacyRoute_KeepsTheActionsOtherEndpointMetadata()
    {
        var legacy = Single(Build(typeof(WidgetsController)), "POST", "api/widgets/update");

        legacy.EndpointMetadata.OfType<AllowAnonymousAttribute>().ShouldNotBeEmpty("an action-level attribute such as [AllowAnonymous] must reach the legacy endpoint too");
        legacy.EndpointMetadata.OfType<LegacyRouteAttribute>().ShouldBeEmpty();
        legacy.EndpointMetadata.OfType<HttpPutAttribute>().ShouldBeEmpty("the canonical verb attribute must not leak onto the legacy route");
    }

    [Fact]
    public void ControllerWithoutMarker_IsLeftExactlyAsDeclared()
    {
        var routes = Build(typeof(UntouchedController));

        routes.Select(Describe).ShouldBe(["POST api/untouched/create"]);
        routes.SelectMany(a => a.EndpointMetadata).ShouldNotContain(m => m is CanonicalRouteMetadata || m is LegacyRouteMetadata);
    }

    [Theory]
    [InlineData(typeof(LegacyWithoutMarkerController), "is not marked [CanonicalRoutes]")]
    [InlineData(typeof(UnknownSuccessorController), "has no canonical successor")]
    [InlineData(typeof(UnboundRouteParameterController), "matches no action parameter")]
    [InlineData(typeof(BadDateController), "needs DeprecatedSince as yyyy-MM-dd")]
    [InlineData(typeof(RoutelessActionController), "declares neither an [Http*] route nor a [LegacyRoute]")]
    public void Misconfiguration_FailsAtStartup(Type controller, string expectedMessage)
    {
        var exception = Should.Throw<InvalidOperationException>(() => Build(controller));

        exception.Message.ShouldContain(expectedMessage);
    }

    private static T Metadata<T>(ControllerActionDescriptor action) where T : class => action.EndpointMetadata.OfType<T>().SingleOrDefault();

    private static ControllerActionDescriptor Single(IReadOnlyList<ControllerActionDescriptor> actions, string method, string template) => actions.Single(a => Describe(a) == $"{method} {template}");

    private static string Describe(ControllerActionDescriptor action) => $"{action.ActionConstraints.OfType<HttpMethodActionConstraint>().Single().HttpMethods.Single()} {action.AttributeRouteInfo!.Template}";

    private static IReadOnlyList<ControllerActionDescriptor> Build(params Type[] controllers)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddControllers(o => o.Conventions.Add(new CanonicalRouteConvention())).ConfigureApplicationPartManager(m => ReplaceControllers(m, controllers));

        using var provider = services.BuildServiceProvider();

        return provider.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToList();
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
        [HttpPost]
        [LegacyRoute("POST", "create")]
        [LegacyRoute("POST", "/legacy-widgets/create")]
        public IActionResult CreateWidgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpPut("{id:int}")]
        [LegacyRoute("POST", "update")]
        [AllowAnonymous]
        public IActionResult UpdateWidgetAsync([FromBody] WidgetCommand command) => Ok();

        [HttpDelete("{id:int}")]
        [LegacyRoute("POST", "delete")]
        public IActionResult DeleteWidgetsAsync([FromBody] DeleteWidgetsCommand command, CancellationToken ct) => Ok();

        [HttpGet]
        public IActionResult ListWidgetsAsync([FromQuery] ListWidgetsRequest request) => Ok();

        [LegacyRoute("GET", "list", Successor = nameof(ListWidgetsAsync))]
        public IActionResult ListWidgetsLegacyAsync([FromQuery] ListWidgetsRequest request) => Ok();
    }

    [ApiController]
    [Route("api/untouched")]
    public class UntouchedController : ControllerBase
    {
        [HttpPost("create")]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/legacy-without-marker")]
    public class LegacyWithoutMarkerController : ControllerBase
    {
        [HttpPost]
        [LegacyRoute("POST", "create")]
        public IActionResult CreateAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/unknown-successor")]
    [CanonicalRoutes("2026-11-29")]
    public class UnknownSuccessorController : ControllerBase
    {
        [LegacyRoute("GET", "list", Successor = "NoSuchAction")]
        public IActionResult ListAsync() => Ok();
    }

    [ApiController]
    [Route("api/unbound-route-parameter")]
    [CanonicalRoutes("2026-11-29")]
    public class UnboundRouteParameterController : ControllerBase
    {
        [HttpDelete("{widgetKey}")]
        public IActionResult DeleteAsync([FromBody] WidgetCommand command) => Ok();
    }

    [ApiController]
    [Route("api/bad-date")]
    [CanonicalRoutes("29/11/2026")]
    public class BadDateController : ControllerBase
    {
        [HttpGet]
        public IActionResult ListAsync() => Ok();
    }

    [ApiController]
    [Route("api/routeless-action")]
    [CanonicalRoutes("2026-11-29")]
    public class RoutelessActionController : ControllerBase
    {
        public IActionResult ListAsync() => Ok();
    }
}
