using System.Globalization;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Squid.Api.Routing;

/// <summary>
/// Turns every <see cref="CanonicalRoutesAttribute"/> controller into canonical + legacy endpoints. The routes an action declares with
/// <c>[HttpGet]</c>/<c>[HttpPost]</c>/<c>[HttpPut]</c>/<c>[HttpDelete]</c> stay on the action and are marked canonical; a canonical GET or
/// DELETE binds a former body parameter from the query string, since those requests carry no body. Each <see cref="LegacyRouteAttribute"/>
/// becomes a route on a copy of the action taken before any change, so the legacy route keeps the action's original binding, filters and
/// endpoint metadata exactly. Misconfiguration fails the host at startup.
/// </summary>
public sealed class CanonicalRouteConvention : IApplicationModelConvention
{
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly HashSet<string> BodylessMethods = new(StringComparer.OrdinalIgnoreCase) { HttpMethods.Get, HttpMethods.Delete };

    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers) Apply(controller);
    }

    private static void Apply(ControllerModel controller)
    {
        var marker = controller.Attributes.OfType<CanonicalRoutesAttribute>().SingleOrDefault();

        if (marker == null)
        {
            EnsureNoLegacyRoutes(controller);
            return;
        }

        var deprecatedSince = ParseDeprecatedSince(marker, controller);
        var legacyCopies = controller.Actions.Where(HasLegacyRoutes).Select(a => (Copy: new ActionModel(a), Source: a)).ToList();

        foreach (var action in controller.Actions.ToList()) Canonicalize(controller, action);

        foreach (var (copy, source) in legacyCopies) AddLegacyRoutes(controller, copy, source, deprecatedSince);
    }

    // ── Canonical ────────────────────────────────────────────────────────────

    private static void Canonicalize(ControllerModel controller, ActionModel action)
    {
        RemoveVerblessSelectors(action);

        if (action.Selectors.Count == 0 && !HasLegacyRoutes(action))
            throw new InvalidOperationException($"{controller.ControllerName}.{action.ActionName} declares neither an [Http*] route nor a [LegacyRoute]");

        if (action.Selectors.Count == 0)
        {
            controller.Actions.Remove(action);
            return;
        }

        if (action.Selectors.All(IsBodyless)) BindBodyFromQuery(action);

        EnsureRouteParametersBind(controller, action);

        for (var i = 0; i < action.Selectors.Count; i++) action.Selectors[i].EndpointMetadata.Add(new CanonicalRouteMetadata(OperationId(action, i, string.Empty)));
    }

    private static void RemoveVerblessSelectors(ActionModel action)
    {
        foreach (var selector in action.Selectors.Where(s => HttpMethodOf(s) == null).ToList()) action.Selectors.Remove(selector);
    }

    private static void BindBodyFromQuery(ActionModel action)
    {
        foreach (var parameter in action.Parameters.Where(p => p.BindingInfo?.BindingSource == BindingSource.Body)) parameter.BindingInfo.BindingSource = BindingSource.Query;
    }

    private static void EnsureRouteParametersBind(ControllerModel controller, ActionModel action)
    {
        foreach (var name in action.Selectors.SelectMany(s => RouteParameterNames(controller, s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!RouteParameterBinds(action, name))
                throw new InvalidOperationException($"Canonical route parameter '{name}' of {controller.ControllerName}.{action.ActionName} matches no action parameter and no property (by name or [FromRouteValue]) of a bound message");
        }
    }

    private static bool RouteParameterBinds(ActionModel action, string name) => action.Parameters.Any(p => string.Equals(p.ParameterName, name, StringComparison.OrdinalIgnoreCase) || RouteValueBinder.FindProperty(p.ParameterType, name) != null);

    private static IEnumerable<string> RouteParameterNames(ControllerModel controller, SelectorModel selector) => RoutePatternFactory.Parse(FullTemplate(controller, selector)).Parameters.Select(p => p.Name);

    // ── Legacy ───────────────────────────────────────────────────────────────

    private static void AddLegacyRoutes(ControllerModel controller, ActionModel copy, ActionModel source, DateTimeOffset deprecatedSince)
    {
        var template = copy.Selectors.First();
        var legacyRoutes = source.Attributes.OfType<LegacyRouteAttribute>().ToList();

        copy.Selectors.Clear();

        for (var i = 0; i < legacyRoutes.Count; i++) copy.Selectors.Add(BuildLegacySelector(template, legacyRoutes[i], BuildLegacyMetadata(controller, source, legacyRoutes[i], OperationId(source, i, "_Legacy"), deprecatedSince)));

        controller.Actions.Add(copy);
    }

    private static SelectorModel BuildLegacySelector(SelectorModel template, LegacyRouteAttribute route, LegacyRouteMetadata metadata)
    {
        var selector = new SelectorModel(template) { AttributeRouteModel = new AttributeRouteModel { Template = route.Template } };
        var acceptCorsPreflight = template.EndpointMetadata.OfType<HttpMethodMetadata>().FirstOrDefault()?.AcceptCorsPreflight ?? false;

        RemoveRouteSpecificItems(selector);

        selector.ActionConstraints.Add(new HttpMethodActionConstraint([route.HttpMethod]));
        selector.EndpointMetadata.Add(new HttpMethodMetadata([route.HttpMethod], acceptCorsPreflight));
        selector.EndpointMetadata.Add(metadata);

        return selector;
    }

    private static void RemoveRouteSpecificItems(SelectorModel selector)
    {
        foreach (var constraint in selector.ActionConstraints.OfType<HttpMethodActionConstraint>().ToList()) selector.ActionConstraints.Remove(constraint);

        foreach (var item in selector.EndpointMetadata.Where(m => m is IRouteTemplateProvider or IActionHttpMethodProvider or IHttpMethodMetadata or LegacyRouteAttribute).ToList()) selector.EndpointMetadata.Remove(item);
    }

    private static LegacyRouteMetadata BuildLegacyMetadata(ControllerModel controller, ActionModel source, LegacyRouteAttribute route, string operationId, DateTimeOffset deprecatedSince)
    {
        var successor = ResolveSuccessor(controller, source, route);
        var selector = successor.Selectors.First();

        return new LegacyRouteMetadata(operationId, HttpMethodOf(selector), FullTemplate(controller, selector), deprecatedSince);
    }

    private static ActionModel ResolveSuccessor(ControllerModel controller, ActionModel source, LegacyRouteAttribute route)
    {
        var name = string.IsNullOrEmpty(route.Successor) ? source.ActionMethod.Name : route.Successor;

        return controller.Actions.SingleOrDefault(a => a.ActionMethod.Name == name && IsCanonical(a))
            ?? throw new InvalidOperationException($"Legacy route {route.HttpMethod} {route.Template} of {controller.ControllerName}.{source.ActionName} has no canonical successor: action '{name}' declares no [Http*] route");
    }

    private static void EnsureNoLegacyRoutes(ControllerModel controller)
    {
        if (controller.Actions.Any(HasLegacyRoutes))
            throw new InvalidOperationException($"{controller.ControllerName} declares [LegacyRoute] but is not marked [CanonicalRoutes]");
    }

    // ── Shared ───────────────────────────────────────────────────────────────

    private static bool HasLegacyRoutes(ActionModel action) => action.Attributes.OfType<LegacyRouteAttribute>().Any();

    private static bool IsCanonical(ActionModel action) => action.Selectors.Any(s => s.EndpointMetadata.OfType<CanonicalRouteMetadata>().Any());

    private static string HttpMethodOf(SelectorModel selector) => selector.ActionConstraints.OfType<HttpMethodActionConstraint>().SelectMany(c => c.HttpMethods).SingleOrDefault();

    private static bool IsBodyless(SelectorModel selector) => BodylessMethods.Contains(HttpMethodOf(selector));

    private static string FullTemplate(ControllerModel controller, SelectorModel selector) => AttributeRouteModel.CombineTemplates(controller.Selectors.FirstOrDefault()?.AttributeRouteModel?.Template, selector.AttributeRouteModel?.Template);

    private static string OperationId(ActionModel action, int index, string suffix) => $"{action.Controller.ControllerName}_{action.ActionName}{suffix}{(index == 0 ? string.Empty : (index + 1).ToString(CultureInfo.InvariantCulture))}";

    private static DateTimeOffset ParseDeprecatedSince(CanonicalRoutesAttribute marker, ControllerModel controller)
    {
        if (!DateTimeOffset.TryParseExact(marker.DeprecatedSince, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            throw new InvalidOperationException($"[CanonicalRoutes] on {controller.ControllerName} needs DeprecatedSince as {DateFormat}, got '{marker.DeprecatedSince}'");

        return date;
    }
}
