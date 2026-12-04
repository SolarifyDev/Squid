using System.Text.RegularExpressions;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Squid.Api.OpenApi;
using Squid.Api.Routing;

namespace Squid.Api.Plans;

/// <summary>
/// A canonical operation as a plan can name it: its operation id (the one the OpenAPI document publishes), method, route template, route
/// parameters and the message it sends (null when unknown). <see cref="Derived"/> is true when the action builds its message itself, so the
/// message cannot be bound from a request, unless the action is marked <see cref="BindsAsMessageAttribute"/>.
/// </summary>
public sealed record CanonicalOperation(string OperationId, string HttpMethod, string Template, IReadOnlyList<string> RouteParameters, Type MessageType, bool Derived);

/// <summary>
/// Every canonical operation of the hosted route table, by operation id, read once from the API explorer (the source the OpenAPI document is
/// generated from, so an id an agent reads there is an id it can plan). Also answers the canonical read on the same route as an operation.
/// </summary>
public sealed partial class CanonicalOperations(IApiDescriptionGroupCollectionProvider descriptions, OperationMessages messages)
{
    private readonly Lazy<IReadOnlyList<CanonicalOperation>> _all = new(() => Read(descriptions, messages));

    public CanonicalOperation Find(string operationId) => _all.Value.FirstOrDefault(o => string.Equals(o.OperationId, operationId, StringComparison.Ordinal));

    /// <summary>Every canonical operation of the route table.</summary>
    public IReadOnlyList<CanonicalOperation> All => _all.Value;

    /// <summary>A canonical operation that binds <paramref name="messageType"/> from a request, as the operation binder needs; null when there is none.</summary>
    public CanonicalOperation BindableFrom(Type messageType) => _all.Value.FirstOrDefault(o => o.MessageType == messageType && !o.Derived);

    /// <summary>The canonical GET of the same template that binds a read message; null when there is none.</summary>
    public CanonicalOperation ReadOf(CanonicalOperation operation) => _all.Value.FirstOrDefault(o => o.HttpMethod == HttpMethods.Get && o.Template == operation.Template && o.MessageType is { } type && !o.Derived && typeof(IRequest).IsAssignableFrom(type));

    private static IReadOnlyList<CanonicalOperation> Read(IApiDescriptionGroupCollectionProvider descriptions, OperationMessages messages)
    {
        var canonical = descriptions.ApiDescriptionGroups.Items.SelectMany(g => g.Items).Where(d => d.IsCanonical());

        return canonical.Select(d => Describe(d, messages.Resolve(d))).ToList();
    }

    private static CanonicalOperation Describe(ApiDescription description, OperationMessage message) => new(description.Metadata<CanonicalRouteMetadata>().OperationId, description.HttpMethod?.ToUpperInvariant(), description.RelativePath, RouteParameters(description.RelativePath), message?.Type, IsDerived(description, message));

    // An action that builds its message itself is bindable when it declares it builds it as the binder would ([BindsAsMessage]).
    private static bool IsDerived(ApiDescription description, OperationMessage message) => message is { Derived: true } && description.Metadata<BindsAsMessageAttribute>() == null;

    private static IReadOnlyList<string> RouteParameters(string template) => RouteParameter().Matches(template ?? string.Empty).Select(m => m.Groups[1].Value).ToList();

    [GeneratedRegex(@"\{\*?([^}:?=]+)")]
    private static partial Regex RouteParameter();
}
