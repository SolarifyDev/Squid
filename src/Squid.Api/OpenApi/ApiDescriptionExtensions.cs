using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Squid.Api.Routing;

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

    /// <summary>The type of the first declared success response that carries a body, in status code order.</summary>
    public static Type SuccessResponseType(this ApiDescription description) => description.SupportedResponseTypes
        .Where(r => r.StatusCode is >= 200 and < 300 && r.Type != null && r.Type != typeof(void))
        .OrderBy(r => r.StatusCode)
        .Select(r => r.Type)
        .FirstOrDefault();
}
