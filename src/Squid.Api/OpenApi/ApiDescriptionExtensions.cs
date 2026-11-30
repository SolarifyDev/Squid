using System.Reflection;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Squid.Api.Routing;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Api.OpenApi;

/// <summary>What the OpenAPI filters read off an action: its endpoint metadata and the Mediator messages it binds from the request.</summary>
public static class ApiDescriptionExtensions
{
    public static T Metadata<T>(this ApiDescription description) where T : class => description.ActionDescriptor.EndpointMetadata.OfType<T>().FirstOrDefault();

    public static bool IsCanonical(this ApiDescription description) => description.Metadata<CanonicalRouteMetadata>() != null;

    public static bool IsAnonymous(this ApiDescription description) => description.Metadata<IAllowAnonymous>() != null;

    public static string RouteKey(this ApiDescription description) => $"{description.HttpMethod} {description.RelativePath}";

    public static string RouteTemplate(this ApiDescription description) => description.ActionDescriptor.AttributeRouteInfo?.Template;

    public static ControllerActionDescriptor Action(this ApiDescription description) => description.ActionDescriptor as ControllerActionDescriptor;

    public static bool IsSameAction(this ApiDescription description, ApiDescription other) => description.Action()?.ControllerTypeInfo == other.Action()?.ControllerTypeInfo && description.Action()?.MethodInfo == other.Action()?.MethodInfo;

    /// <summary>The Mediator messages the action binds from the request (body, query or route); empty when the action builds its message itself.</summary>
    public static IReadOnlyList<Type> BoundMessageTypes(this ApiDescription description) => description.ActionDescriptor.Parameters.Select(p => p.ParameterType).Where(t => typeof(IMessage).IsAssignableFrom(t)).Distinct().ToList();

    /// <summary>Every permission the Mediator pipe demands of the bound messages, in declaration order.</summary>
    public static IReadOnlyList<Permission> RequiredPermissions(this ApiDescription description) => description.BoundMessageTypes().SelectMany(t => t.GetCustomAttributes<RequiresPermissionAttribute>(true)).Select(a => a.Permission).Distinct().ToList();
}
