using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.OpenApi;
using Xunit;

namespace Squid.E2ETests.Mcp;

/// <summary>
/// High fidelity, on the production API host and its published OpenAPI documents. The actions marked <see cref="BindsAsMessageAttribute"/> (so the
/// curated MCP reads can bind their messages) keep their own binding: each is documented byte for byte as on main in both documents
/// (<c>documented-operations-pinned.json</c>, captured from main), and each takes only arguments that are its message's properties, which is
/// what the marker claims. An input-less message bound from the query string is no longer listed as a parameter named after the argument.
/// </summary>
[Trait("Category", "McpE2E")]
public class McpBindableOperationsE2ETests : IClassFixture<ApiHostE2EFixture<McpBindableOperationsE2ETests>>
{
    private const string PinFile = "Mcp/documented-operations-pinned.json";

    private readonly ApiHostE2EFixture<McpBindableOperationsE2ETests> _fixture;

    public McpBindableOperationsE2ETests(ApiHostE2EFixture<McpBindableOperationsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task TheMarkedOperations_AreDocumentedExactlyAsOnMain_InBothDocuments()
    {
        var pinned = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, PinFile)))!.AsObject();
        var documents = new Dictionary<string, JsonNode>();

        foreach (var (key, expected) in pinned)
        {
            var (document, method, path) = Split(key);

            if (!documents.TryGetValue(document, out var published)) documents[document] = published = JsonNode.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, document))!;

            JsonNode.DeepEquals(published["paths"]![path]![method], expected).ShouldBeTrue($"{key} is documented differently from main:\n{published["paths"]![path]![method]!.ToJsonString()}");
        }

        pinned.Count.ShouldBe(8);
    }

    [Theory]
    [InlineData("/api/package-stores/list")]
    [InlineData("/api/package-stores/providers")]
    public async Task AnInputLessMessage_IsNotListedAsAQueryParameter(string path)
    {
        var published = JsonNode.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Full))!;

        (published["paths"]![path]!["get"]!["parameters"]?.AsArray().Select(p => p!["name"]!.GetValue<string>()) ?? []).ShouldNotContain("request");
    }

    [Fact]
    public void EveryMarkedAction_TakesOnlyItsMessagesProperties_AndItsOperationIsBindable()
    {
        var operations = _fixture.Services.GetRequiredService<CanonicalOperations>();
        var marked = _fixture.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(g => g.Items).Where(d => d.IsCanonical() && d.Metadata<BindsAsMessageAttribute>() != null).ToList();

        marked.Select(d => d.Metadata<CanonicalRouteMetadata>().OperationId).Order(StringComparer.Ordinal).ShouldBe(["Agent_GetAgentContext", "DeploymentProcess_GetPackageReferences", "ServerTask_GetTask", "ServerTask_GetTaskLogs"]);

        foreach (var description in marked)
        {
            var operation = operations.Find(description.Metadata<CanonicalRouteMetadata>().OperationId);
            var action = ((ControllerActionDescriptor)description.ActionDescriptor).MethodInfo;

            operation.Derived.ShouldBeFalse(operation.OperationId);
            operations.BindableFrom(operation.MessageType).ShouldBe(operation);
            action.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)).ShouldAllBe(p => IsPropertyOf(operation.MessageType, p), operation.OperationId);
        }
    }

    private static bool IsPropertyOf(Type message, ParameterInfo parameter) => message.GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) is { CanWrite: true } property && property.PropertyType == parameter.ParameterType;

    private static (string Document, string Method, string Path) Split(string key)
    {
        var parts = key.Split(' ');

        return (parts[0], parts[1].ToLowerInvariant(), parts[2]);
    }
}
