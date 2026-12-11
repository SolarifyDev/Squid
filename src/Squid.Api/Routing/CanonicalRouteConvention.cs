using System.Globalization;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Squid.Api.Routing;

/// <summary>
/// Builds the canonical endpoints of every <see cref="CanonicalRoutesAttribute"/> controller. Each <see cref="CanonicalRouteAttribute"/>
/// becomes a route on a COPY of its action, under <see cref="CanonicalRoutesAttribute.Prefix"/>: the copy is marked canonical, and a
/// canonical GET or DELETE binds a former body parameter from the query string since those requests carry no body. The original action
/// model keeps its declared routes, binding and filters exactly; the only thing added to it is the successor metadata of a legacy route
/// that now has a canonical successor (its own action's, or the one <see cref="SucceededByAttribute"/> names, possibly in another controller),
/// which drives the deprecation headers; its date is the legacy controller's <c>DeprecatedSince</c>, or the successor controller's when the
/// legacy controller is not migrated. An action declared with <see cref="CanonicalRouteAttribute"/> only is canonical only. Misconfiguration fails the host at startup.
/// </summary>
public sealed class CanonicalRouteConvention : IApplicationModelConvention
{
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly HashSet<string> BodylessMethods = new(StringComparer.OrdinalIgnoreCase) { HttpMethods.Get, HttpMethods.Delete };

    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers) BuildCanonicalRoutes(controller);

        foreach (var controller in application.Controllers) LinkSuccessors(application, controller);
    }

    private static void BuildCanonicalRoutes(ControllerModel controller)
    {
        var marker = MarkerOf(controller);

        if (marker == null)
        {
            EnsureNothingDeclared(controller);
            return;
        }

        ParseDeprecatedSince(marker, controller);

        var canonicalBase = CanonicalBase(controller, marker);
        var declaring = controller.Actions.Where(HasCanonicalRoutes).ToList();

        foreach (var action in declaring) controller.Actions.Add(BuildCanonicalCopy(controller, action, canonicalBase));

        foreach (var action in declaring.Where(a => !a.Selectors.Any(HasHttpMethod))) controller.Actions.Remove(action);
    }

    private static void LinkSuccessors(ApplicationModel application, ControllerModel controller)
    {
        foreach (var action in controller.Actions.Where(a => !IsCanonical(a)).ToList()) LinkSuccessor(application, controller, action);
    }

    // ── Canonical ────────────────────────────────────────────────────────────

    private static ActionModel BuildCanonicalCopy(ControllerModel controller, ActionModel action, string canonicalBase)
    {
        var copy = new ActionModel(action);
        var template = copy.Selectors.First();
        var routes = action.Attributes.OfType<CanonicalRouteAttribute>().ToList();

        copy.Selectors.Clear();

        for (var i = 0; i < routes.Count; i++) copy.Selectors.Add(BuildCanonicalSelector(template, routes[i], canonicalBase, new CanonicalRouteMetadata(OperationId(action, i), CreatedAtTemplate(controller, action, routes[i], canonicalBase), NotFoundWhenNull(controller, action, routes[i]))));

        if (copy.Selectors.All(IsBodyless)) BindBodyFromQuery(copy);

        AllowEmptyBody(copy);

        BindRouteParametersFromPath(controller, copy);

        EnsureRouteParametersBind(controller, copy);

        return copy;
    }

    private static SelectorModel BuildCanonicalSelector(SelectorModel template, CanonicalRouteAttribute route, string canonicalBase, CanonicalRouteMetadata metadata)
    {
        var selector = new SelectorModel(template) { AttributeRouteModel = new AttributeRouteModel { Template = "/" + AttributeRouteModel.CombineTemplates(canonicalBase, route.Template) } };
        var acceptCorsPreflight = template.EndpointMetadata.OfType<HttpMethodMetadata>().FirstOrDefault()?.AcceptCorsPreflight ?? false;

        RemoveRouteSpecificItems(selector);

        selector.ActionConstraints.Add(new HttpMethodActionConstraint([route.HttpMethod]));
        selector.EndpointMetadata.Add(new HttpMethodMetadata([route.HttpMethod], acceptCorsPreflight));
        selector.EndpointMetadata.Add(metadata);

        return selector;
    }

    // ── Not found when null ──────────────────────────────────────────────────

    private static bool NotFoundWhenNull(ControllerModel controller, ActionModel action, CanonicalRouteAttribute route)
    {
        if (route.NotFoundWhenNull && !string.Equals(route.HttpMethod, HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"NotFoundWhenNull on {controller.ControllerName}.{action.ActionName} belongs on a GET route, not {route.HttpMethod}");

        return route.NotFoundWhenNull;
    }

    // ── Created ──────────────────────────────────────────────────────────────

    private static string CreatedAtTemplate(ControllerModel controller, ActionModel action, CanonicalRouteAttribute route, string canonicalBase)
    {
        if (route.CreatedAt == null) return null;

        if (!string.Equals(route.HttpMethod, HttpMethods.Post, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"CreatedAt on {controller.ControllerName}.{action.ActionName} belongs on a POST route, not {route.HttpMethod}");

        var template = AttributeRouteModel.CombineTemplates(canonicalBase, CanonicalGetOf(controller, action, route.CreatedAt).Template);

        EnsureCreatedAtResolves(controller, action, template);

        return template;
    }

    private static CanonicalRouteAttribute CanonicalGetOf(ControllerModel controller, ActionModel action, string actionMethodName) =>
        controller.Actions.Where(a => a.ActionMethod.Name == actionMethodName && !IsCanonical(a)).SelectMany(a => a.Attributes.OfType<CanonicalRouteAttribute>()).FirstOrDefault(r => string.Equals(r.HttpMethod, HttpMethods.Get, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"CreatedAt = \"{actionMethodName}\" on {controller.ControllerName}.{action.ActionName} names no action of {controller.ControllerName} with a canonical GET route");

    private static void EnsureCreatedAtResolves(ControllerModel controller, ActionModel action, string template)
    {
        var dataType = EnvelopeData.DataTypeOf(Typed200Response(action))
            ?? throw new InvalidOperationException($"CreatedAt on {controller.ControllerName}.{action.ActionName} needs a typed 200 response carrying the created resource's data");

        var unresolved = RoutePatternFactory.Parse(template).Parameters.FirstOrDefault(p => CreatedRule.PathTo(dataType, p.Name) == null);

        if (unresolved != null)
            throw new InvalidOperationException($"CreatedAt on {controller.ControllerName}.{action.ActionName}: route parameter '{unresolved.Name}' of {template} is neither a property of {dataType.Name} nor of exactly one object it wraps (up to {CreatedRule.MaxWrapDepth} deep)");
    }

    private static Type Typed200Response(ActionModel action) => action.Attributes.OfType<ProducesResponseTypeAttribute>().FirstOrDefault(p => p.StatusCode == StatusCodes.Status200OK)?.Type;

    private static void RemoveRouteSpecificItems(SelectorModel selector)
    {
        foreach (var constraint in selector.ActionConstraints.OfType<HttpMethodActionConstraint>().ToList()) selector.ActionConstraints.Remove(constraint);

        foreach (var item in selector.EndpointMetadata.Where(m => m is IRouteTemplateProvider or IActionHttpMethodProvider or IHttpMethodMetadata or CanonicalRouteAttribute or SucceededByAttribute).ToList()) selector.EndpointMetadata.Remove(item);
    }

    private static void BindBodyFromQuery(ActionModel action)
    {
        foreach (var parameter in action.Parameters.Where(p => p.BindingInfo?.BindingSource == BindingSource.Body)) parameter.BindingInfo.BindingSource = BindingSource.Query;
    }

    // A canonical request may carry all its inputs in the route; the merge filter then creates the body message empty.
    private static void AllowEmptyBody(ActionModel action)
    {
        foreach (var parameter in action.Parameters.Where(p => p.BindingInfo?.BindingSource == BindingSource.Body)) parameter.BindingInfo.EmptyBodyBehavior = EmptyBodyBehavior.Allow;
    }

    // [ApiController] infers BindingSource.Query for primitive parameters before this convention adds canonical route templates.
    // Re-bind action parameters whose name matches a canonical route parameter to Path so canonical-only actions bind from the route.
    private static void BindRouteParametersFromPath(ControllerModel controller, ActionModel action)
    {
        var routeNames = action.Selectors
            .SelectMany(s => RoutePatternFactory.Parse(FullTemplate(controller, s)).Parameters)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var parameter in action.Parameters)
        {
            if (!routeNames.Contains(parameter.ParameterName)) continue;
            if (RouteValueBinder.IsMessage(parameter.ParameterType)) continue;
            if (parameter.BindingInfo?.BindingSource == BindingSource.Body) continue;

            parameter.BindingInfo ??= new BindingInfo();
            parameter.BindingInfo.BindingSource = BindingSource.Path;
        }
    }

    private static void EnsureRouteParametersBind(ControllerModel controller, ActionModel action)
    {
        foreach (var name in action.Selectors.SelectMany(s => RoutePatternFactory.Parse(FullTemplate(controller, s)).Parameters).Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!RouteParameterBinds(action, name))
                throw new InvalidOperationException($"Canonical route parameter '{name}' of {controller.ControllerName}.{action.ActionName} matches no action parameter and no property (by name or [FromRouteValue]) of a bound message");
        }
    }

    private static bool RouteParameterBinds(ActionModel action, string name) => action.Parameters.Any(p => string.Equals(p.ParameterName, name, StringComparison.OrdinalIgnoreCase) || RouteValueBinder.FindProperty(p.ParameterType, name) != null);

    // ── Legacy ───────────────────────────────────────────────────────────────

    private static void LinkSuccessor(ApplicationModel application, ControllerModel controller, ActionModel action)
    {
        var successor = ResolveSuccessor(application, controller, action);

        if (successor == null) return;

        var selector = successor.Selectors.First();
        var dated = MarkerOf(controller) != null ? controller : successor.Controller;
        var deprecatedSince = ParseDeprecatedSince(MarkerOf(dated), dated);
        var metadata = new LegacyRouteMetadata(HttpMethodOf(selector), FullTemplate(successor.Controller, selector), deprecatedSince);

        foreach (var legacy in action.Selectors) legacy.EndpointMetadata.Add(metadata);
    }

    private static ActionModel ResolveSuccessor(ApplicationModel application, ControllerModel controller, ActionModel action)
    {
        var named = action.Attributes.OfType<SucceededByAttribute>().SingleOrDefault();
        var name = HasCanonicalRoutes(action) ? action.ActionMethod.Name : named?.ActionMethodName;

        if (name == null) return null;

        var owner = HasCanonicalRoutes(action) || named.ControllerType == null ? controller : SuccessorController(application, controller, action, named.ControllerType);

        return owner.Actions.SingleOrDefault(a => a.ActionMethod.Name == name && IsCanonical(a))
            ?? throw new InvalidOperationException($"[SucceededBy(\"{name}\")] on {controller.ControllerName}.{action.ActionName} names no action that declares a [CanonicalRoute] (looked in {owner.ControllerName})");
    }

    private static ControllerModel SuccessorController(ApplicationModel application, ControllerModel controller, ActionModel action, Type controllerType) =>
        application.Controllers.SingleOrDefault(c => c.ControllerType.AsType() == controllerType && MarkerOf(c) != null)
            ?? throw new InvalidOperationException($"[SucceededBy] on {controller.ControllerName}.{action.ActionName} names {controllerType.Name}, which is not a [CanonicalRoutes] controller");

    private static void EnsureNothingDeclared(ControllerModel controller)
    {
        if (controller.Actions.Any(a => HasCanonicalRoutes(a) || a.Attributes.OfType<SucceededByAttribute>().Any(s => s.ControllerType == null)))
            throw new InvalidOperationException($"{controller.ControllerName} declares [CanonicalRoute] or a same-controller [SucceededBy] but is not marked [CanonicalRoutes]");
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    private static CanonicalRoutesAttribute MarkerOf(ControllerModel controller) => controller.Attributes.OfType<CanonicalRoutesAttribute>().SingleOrDefault();

    private static bool HasCanonicalRoutes(ActionModel action) => action.Attributes.OfType<CanonicalRouteAttribute>().Any();

    private static bool IsCanonical(ActionModel action) => action.Selectors.Any(s => s.EndpointMetadata.OfType<CanonicalRouteMetadata>().Any());

    private static bool HasHttpMethod(SelectorModel selector) => HttpMethodOf(selector) != null;

    private static string HttpMethodOf(SelectorModel selector) => selector.ActionConstraints.OfType<HttpMethodActionConstraint>().SelectMany(c => c.HttpMethods).SingleOrDefault();

    private static bool IsBodyless(SelectorModel selector) => BodylessMethods.Contains(HttpMethodOf(selector));

    private static string FullTemplate(ControllerModel controller, SelectorModel selector) => AttributeRouteModel.CombineTemplates(ControllerRoute(controller), selector.AttributeRouteModel?.Template);

    private static string ControllerRoute(ControllerModel controller) => controller.Selectors.Select(s => s.AttributeRouteModel?.Template).FirstOrDefault(t => t != null);

    private static string OperationId(ActionModel action, int index) => $"{action.Controller.ControllerName}_{action.ActionName}{(index == 0 ? string.Empty : (index + 1).ToString(CultureInfo.InvariantCulture))}";

    public static string CanonicalBase(string controllerRoute, string resource)
    {
        if (!string.IsNullOrEmpty(resource)) return $"{CanonicalRoutesAttribute.Prefix}/{resource}";

        var segments = (controllerRoute ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();

        if (segments.FirstOrDefault() == "api") segments.RemoveAt(0);

        return string.Join("/", new[] { CanonicalRoutesAttribute.Prefix }.Concat(segments));
    }

    private static string CanonicalBase(ControllerModel controller, CanonicalRoutesAttribute marker) => CanonicalBase(ControllerRoute(controller), marker.Resource);

    private static DateTimeOffset ParseDeprecatedSince(CanonicalRoutesAttribute marker, ControllerModel controller)
    {
        if (!DateTimeOffset.TryParseExact(marker.DeprecatedSince, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            throw new InvalidOperationException($"[CanonicalRoutes] on {controller.ControllerName} needs DeprecatedSince as {DateFormat}, got '{marker.DeprecatedSince}'");

        return date;
    }
}
