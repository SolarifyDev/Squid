using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.AiAgents;
using Squid.Core.Services.AiAgents;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.AiAgents;

public sealed class AiAgentEntryTests
{
    public enum Endpoint
    {
        NoneMatched,
        WithoutMetadata,
        Mcp,
        Assistant,
        AiAgentKey,
        NoneOrigin
    }

    // Runs the real UseAiAgentEntry() pipeline for a request whose matched endpoint is the given one, then reads the feature it left.
    [Theory]
    [InlineData(Endpoint.NoneMatched, null)]
    [InlineData(Endpoint.WithoutMetadata, null)]
    [InlineData(Endpoint.Mcp, CallerOrigin.Mcp)]
    [InlineData(Endpoint.Assistant, CallerOrigin.Assistant)]
    [InlineData(Endpoint.AiAgentKey, CallerOrigin.AiAgentKey)]
    [InlineData(Endpoint.NoneOrigin, CallerOrigin.None)]
    public async Task UseAiAgentEntry_SetsTheFeature_OnlyWhenTheMatchedEndpointCarriesTheMetadata(Endpoint endpoint, CallerOrigin? expected)
    {
        var context = await RunAsync(endpoint);

        (context.Features.Get<IAiAgentEntryFeature>()?.Origin).ShouldBe(expected);
    }

    // Without credentials, the caller origin is exactly the entry's: an AI agent's for an agent-only endpoint, and None everywhere else.
    [Theory]
    [InlineData(Endpoint.NoneMatched, CallerOrigin.None)]
    [InlineData(Endpoint.WithoutMetadata, CallerOrigin.None)]
    [InlineData(Endpoint.Mcp, CallerOrigin.Mcp)]
    [InlineData(Endpoint.Assistant, CallerOrigin.Assistant)]
    [InlineData(Endpoint.NoneOrigin, CallerOrigin.None)]
    public async Task TheCallerOrigin_FollowsTheEntry(Endpoint endpoint, CallerOrigin expected)
    {
        var context = await RunAsync(endpoint);

        HttpCallerOriginAccessor.Resolve(context).ShouldBe(expected);
    }

    [Fact]
    public async Task UseAiAgentEntry_CallsTheRestOfThePipeline()
    {
        var reached = false;
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());

        app.UseAiAgentEntry().Run(_ => { reached = true; return Task.CompletedTask; });

        await app.Build()(ContextFor(Endpoint.Mcp));

        reached.ShouldBeTrue();
    }

    private static async Task<HttpContext> RunAsync(Endpoint endpoint)
    {
        var context = ContextFor(endpoint);
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());

        await app.UseAiAgentEntry().Build()(context);

        return context;
    }

    private static HttpContext ContextFor(Endpoint endpoint)
    {
        var context = new DefaultHttpContext();
        var metadata = MetadataOf(endpoint);

        if (endpoint != Endpoint.NoneMatched) context.SetEndpoint(new Microsoft.AspNetCore.Http.Endpoint(null, new EndpointMetadataCollection(metadata), endpoint.ToString()));

        return context;
    }

    private static object[] MetadataOf(Endpoint endpoint) => endpoint switch
    {
        Endpoint.Mcp => [new AiAgentEntryMetadata(CallerOrigin.Mcp)],
        Endpoint.Assistant => [new AiAgentEntryMetadata(CallerOrigin.Assistant)],
        Endpoint.AiAgentKey => [new AiAgentEntryMetadata(CallerOrigin.AiAgentKey)],
        Endpoint.NoneOrigin => [new AiAgentEntryMetadata(CallerOrigin.None)],
        _ => []
    };
}
