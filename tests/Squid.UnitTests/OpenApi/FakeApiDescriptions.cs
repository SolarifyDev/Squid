using System.Linq;
using System.Reflection;
using System.Text.Json;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.OpenApi.Models;
using Squid.Api.OpenApi;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Requests;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.UnitTests.OpenApi;

/// <summary>Small hand-built action descriptions and filter contexts, so each OpenAPI filter is exercised without hosting MVC.</summary>
public static class FakeApiDescriptions
{
    public static ApiDescription Of(string method, string path, Type message = null, string action = "List", params object[] metadata)
    {
        var descriptor = new ControllerActionDescriptor
        {
            ControllerName = "Widgets",
            ActionName = action,
            ControllerTypeInfo = typeof(WidgetsController).GetTypeInfo(),
            MethodInfo = typeof(WidgetsController).GetMethod(action),
            EndpointMetadata = metadata.ToList(),
            Parameters = message == null ? [] : [new ParameterDescriptor { Name = "message", ParameterType = message }],
            AttributeRouteInfo = new AttributeRouteInfo { Template = path }
        };

        return new ApiDescription { ActionDescriptor = descriptor, HttpMethod = method, RelativePath = path };
    }

    public static ApiDescription Returning(this ApiDescription description, Type response)
    {
        description.SupportedResponseTypes.Add(new ApiResponseType { StatusCode = 200, Type = response });

        return description;
    }

    public static OperationMessages Messages(params (Type Message, Type Response)[] handled) => new(new MediatorMessageCatalog(handled));

    public static OperationFilterContext Context(ApiDescription description) => new(description, Generator(), new SchemaRepository(), description.Action()?.MethodInfo);

    public static OpenApiOperation Operation() => new() { Responses = new OpenApiResponses() };

    public static IApiDescriptionGroupCollectionProvider Provider(params ApiDescription[] descriptions) => new FixedProvider(new ApiDescriptionGroupCollection([new ApiDescriptionGroup(null, descriptions)], 1));

    public static SchemaGenerator Generator() => new(new SchemaGeneratorOptions(), new JsonSerializerDataContractResolver(new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static ControllerActionDescriptor Action(this ApiDescription description) => description.ActionDescriptor as ControllerActionDescriptor;

    private sealed class FixedProvider(ApiDescriptionGroupCollection groups) : IApiDescriptionGroupCollectionProvider
    {
        public ApiDescriptionGroupCollection ApiDescriptionGroups { get; } = groups;
    }
}

public sealed class WidgetsController
{
    public void List()
    {
    }

    public void Create()
    {
    }
}

[RequiresPermission(Permission.ProjectView)]
[RequiresPermission(Permission.ProjectEdit)]
public sealed class SpaceOnlyMessage : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

[RequiresPermission(Permission.UserView)]
public sealed class SystemOnlyScopedMessage : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public sealed class UnguardedMessage : ICommand
{
}

[RequiresPermission(Permission.UserView, UnlessSelf = true)]
[RequiresPermission(Permission.UserEdit)]
public sealed class SelfOrPermissionMessage : IRequest, IUserScoped
{
    public int? UserId { get; set; }
}

[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ReleaseCreate)]
public sealed class UnlessNamedMessage : ICommand
{
    public int? ProjectId { get; set; }
}

[RequiresPermission(Permission.UserView, UnlessSelf = true)]
public sealed class UnlessSelfWithoutUserScopeMessage : IRequest
{
}

public sealed class PagedMessage : PagedRequest, IRequest
{
}

public sealed class WidgetResponse : IResponse
{
}

public sealed class SharedResponse : IResponse
{
}
