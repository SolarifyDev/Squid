using System.Collections;
using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Squid.Api.Routing;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Contracts;

namespace Squid.E2ETests.Authorization;

/// <summary>One route as a client calls it. Turns a message into the request that would carry it: ids in the path, the query string or the body, wherever the route reads them.</summary>
public sealed partial record HttpRoute(string Method, string Template, Type MessageType, IReadOnlyList<ApiParameterDescription> Parameters, JsonSerializerOptions Json)
{
    private const string EmptyGuid = "00000000-0000-0000-0000-000000000000";

    // What older actions call a property of the message they build.
    private static readonly Dictionary<string, string> OtherNames = new() { ["taskId"] = "ServerTaskId", ["scopedRoleId"] = "ScopedUserRoleId", ["apiKeyId"] = "Id" };

    // Route values that no message holds.
    private static readonly Dictionary<string, string> PlainValues = new();

    public string Name => $"{Method} {Template}";

    /// <summary>The route puts the caller into the message, whoever the message would name.</summary>
    public bool IsAboutTheCaller => Template.Contains("/me/", StringComparison.Ordinal);

    /// <summary>The request, or null when the route has no way to say what the message says (a path always names something).</summary>
    public HttpRequestMessage RequestFor(FrozenMessage message)
    {
        var sent = message.Create();
        // Supply valid HTTP inputs without changing the shared frozen authorization cases.
        if (sent is CreateRunbookCommand create) create.Runbook.Name = "Maintenance";
        if (sent is UpdateDeploymentStepOrderCommand { StepOrders: [var step] }) step.StepOrder = 1;

        var path = PathOf(sent);

        if (path == null || HoldsWhatNoBodyCarries(sent)) return null;

        var request = new HttpRequestMessage(new HttpMethod(Method), $"/{path}{QueryOf(sent)}");

        if (SpaceOf(sent) is { } space) request.Headers.Add("X-Space-Id", space.ToString(CultureInfo.InvariantCulture));
        request.Content = ContentOf(sent);

        return request;
    }

    /// <summary>A request that fits the route and says nothing.</summary>
    public HttpRequestMessage BareRequest()
    {
        var path = RouteParameter().Replace(Template, match => AnyValueFor(Parameters.FirstOrDefault(parameter => parameter.Source == BindingSource.Path && parameter.Name.Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))?.Type ?? typeof(int)));

        return new HttpRequestMessage(new HttpMethod(Method), $"/{path}");
    }

    /// <summary>The space the request says it is in: Squid reads it from a header, and a message of no space sends none.</summary>
    public static int? SpaceOf(object message) => message is ISpaceScoped { SpaceId: > 0 } scoped ? scoped.SpaceId : null;

    private HttpContent ContentOf(object message)
    {
        if (Parameters.Any(parameter => parameter.Source == BindingSource.Body)) return new StringContent(JsonSerializer.Serialize(message, message.GetType(), Json), Encoding.UTF8, "application/json");
        if (Parameters.Any(parameter => parameter.Source == BindingSource.FormFile)) return new MultipartFormDataContent { { new ByteArrayContent([1]), Parameters.First(parameter => parameter.Source == BindingSource.FormFile).Name, "file.zip" } };

        return null;
    }

    // A writable ignored id needs a path. Read-only scope ids are derived from the body, e.g. Runbook.ProjectId.
    private bool HoldsWhatNoBodyCarries(object message) => !Template.Contains('{') && message.GetType().GetProperties().Any(property =>
        property.CanWrite && property.GetCustomAttribute<ResourceScopeAttribute>() != null &&
        property.GetCustomAttribute<JsonIgnoreAttribute>() != null && property.GetValue(message) != null);

    // ── Path ────────────────────────────────────────────────────────────────────────────

    private string PathOf(object message)
    {
        var missing = false;

        var path = RouteParameter().Replace(Template, match =>
        {
            var value = RouteValue(message, match.Groups[1].Value);
            missing |= value == null;

            return Uri.EscapeDataString(value ?? "");
        });

        return missing ? null : path;
    }

    private string RouteValue(object message, string name)
    {
        var property = PropertyFor(message.GetType(), name);

        if (property == null) return PlainValues.TryGetValue(name, out var plain) ? plain : throw new InvalidOperationException($"{Name} takes {name}, which {message.GetType().Name} does not hold: say here which property it is");

        var value = property.GetValue(message);

        if (value is ICollection { Count: > 1 }) return null;

        if (TextOf(value) is { } text && text is not ("" or "0" or EmptyGuid)) return text;

        return property.GetCustomAttribute<ResourceScopeAttribute>() != null ? null : AnyValueFor(property.PropertyType);
    }

    private static PropertyInfo PropertyFor(Type type, string name)
    {
        var named = type.GetProperties().FirstOrDefault(property => property.GetCustomAttribute<ResourceScopeAttribute>() != null || property.GetCustomAttribute<LocatesSpaceAttribute>() != null);

        return RouteValueBinder.FindProperty(type, name)
            ?? type.GetProperty(OtherNames.GetValueOrDefault(name, name), BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?? (name == "id" ? named : null);
    }

    private static string AnyValueFor(Type type) => (Nullable.GetUnderlyingType(type) ?? type) switch
    {
        var guid when guid == typeof(Guid) => "00000000-0000-0000-0000-000000000001",
        var text when text == typeof(string) => "anything",
        _ => "1"
    };

    // ── Query string ────────────────────────────────────────────────────────────────────

    private string QueryOf(object message)
    {
        var values = Parameters.Where(parameter => parameter.Source == BindingSource.Query).SelectMany(parameter => QueryValues(parameter.Name, ValueAt(message, parameter.Name))).ToList();

        return values.Count == 0 ? "" : $"?{string.Join("&", values.Select(value => $"{Uri.EscapeDataString(value.Name)}={Uri.EscapeDataString(value.Text)}"))}";
    }

    // A list of models is written as Packages[0].FeedId=1.
    private static IEnumerable<(string Name, string Text)> QueryValues(string name, object value)
    {
        if (value is not IEnumerable many || value is string) return TextOf(value) is { } text ? [(name, text)] : [];

        return many.Cast<object>().SelectMany((item, i) => item is string or ValueType ? [(name, TextOf(item))] : item.GetType().GetProperties().SelectMany(property => QueryValues($"{name}[{i}].{property.Name}", property.GetValue(item))));
    }

    private static object ValueAt(object message, string path)
    {
        var value = message;

        foreach (var name in path.Split('.')) value = value?.GetType().GetProperties().FirstOrDefault(property => property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.GetValue(value);

        return value;
    }

    private static string TextOf(object value) => value switch
    {
        null => null,
        string text => text,
        IEnumerable many => many.Cast<object>().Select(TextOf).FirstOrDefault(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    [GeneratedRegex(@"\{\*?([^}:?=]+)[^}]*\}")]
    private static partial Regex RouteParameter();
}
