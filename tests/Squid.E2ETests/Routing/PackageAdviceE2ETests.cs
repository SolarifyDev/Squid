using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mediator.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.LiveEvents;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Publishing;
using Xunit;
using SettingsRow = Squid.Core.Persistence.Entities.Assistant.AssistantModelSettings;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: questions about a stored package over HTTP through the production API host, a real isolated Postgres and a real package file, answered by a real Kestrel server that speaks a provider's wire format, so what is
/// asserted to be sent is what went over the wire. The queued job runs in a scope of that same host, without a request around it.
/// </summary>
[Trait("Category", "E2E")]
public partial class PackageAdviceE2ETests(PackageAdviceE2ETests.Host fixture) : IClassFixture<PackageAdviceE2ETests.Host>
{
    private readonly DeliveryApi _api = new(fixture.Client);

    public sealed class Host : ApiHostE2EFixture<PackageAdviceE2ETests>, IAsyncLifetime
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-advice-{Guid.NewGuid():N}");

        public Provider Model { get; private set; }

        async Task IAsyncLifetime.InitializeAsync()
        {
            await InitializeAsync();
            Model = await Provider.StartAsync();
            await PackageFiles.UseSeededStoreAtAsync(this, _root);
            await Run<IAssistantModelDataProvider>(async settings =>
            {
                await settings.SaveAsync(new SettingsRow { Enabled = true, Format = "openai-chat", Endpoint = $"http://{Model.Address}/v1", Model = "m1", ApiKey = Provider.Key, Options = "{}" }, CancellationToken.None);
                await settings.RecordTestPassedAsync("tested", CancellationToken.None);
            });
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            await Model.DisposeAsync();
            await DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task APersonAsks_FollowsIt_AndReadsTheSuggestions_WhileNoSecretLeaves(Credential credential)
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var (path, sha) = await PushAsync();

        var before = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path);
        before.Status.ShouldBe(HttpStatusCode.OK, before.Raw);
        (before.Data!["available"]!.GetValue<bool>(), before.Data["provider"]!.GetValue<string>(), before.Data["model"]!.GetValue<string>()).ShouldBe((true, fixture.Model.Address, "m1"));
        (await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, $"{path}/events")).Status.ShouldBe(HttpStatusCode.NotFound);

        var asked = await _api.SendAsync(publisher, credential, 1, HttpMethod.Post, path, Question(sha));
        asked.Status.ShouldBe(HttpStatusCode.OK, asked.Raw);
        asked.Data!["status"]!.GetValue<string>().ShouldBe("Waiting");

        await using var stream = await LiveHttpStream.OpenAsync(fixture.Client, LiveHttpStream.Request(new RoutingCaller(publisher.Jwt, publisher.ApiKey), $"{path}/events", credential));
        await stream.Reader.UntilAsync(r => r.Frames.Count == 1, "the first snapshot");
        await AnswerAsync(asked);
        await stream.Reader.UntilAsync(r => r.Frames.Any(f => f.Data["state"]?["status"]?.GetValue<string>() == "Done"), "the end", TimeSpan.FromSeconds(2));

        var advice = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path);
        var proposal = advice.Data!["proposals"]!.AsArray().ShouldHaveSingleItem()!;
        (proposal["kind"]!.GetValue<string>(), proposal["value"]!.GetValue<string>(), proposal["file"]!.GetValue<string>(), proposal["line"]!.GetValue<int>()).ShouldBe(("port", "3000", "src/server.js", 1));

        var sent = fixture.Model.Sent();
        sent.ShouldContain("DB_PASSWORD");
        sent.ShouldNotContain("correct-horse-staple");
        sent.ShouldNotContain("only-in-the-env-file");
        (advice.Raw + asked.Raw + before.Raw).ShouldNotContain(Provider.Key);
    }

    [Fact]
    public async Task WhatWasNotAgreedTo_Is409_AndNothingIsAsked()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var (path, sha) = await PushAsync();

        foreach (var question in new[] { Question(sha) with { Provider = "other.example" }, Question(sha) with { Model = "m2" }, Question(new string('a', 64)) })
        {
            var refused = await _api.PostAsync(publisher, path, question);

            refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        }

        (await _api.GetAsync(publisher, path)).Data!["id"].ShouldBeNull();
    }

    [Fact]
    public async Task ACancelledQuestion_IsNeverSent()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var (path, sha) = await PushAsync();
        var asked = await _api.PostAsync(publisher, path, Question(sha));
        var requests = fixture.Model.Count;

        var cancelled = await _api.PostAsync(publisher, $"{path}/cancellation", new { });
        cancelled.Status.ShouldBe(HttpStatusCode.OK, cancelled.Raw);
        (cancelled.Data!["status"]!.GetValue<string>(), cancelled.Data["resultCode"]!.GetValue<string>()).ShouldBe(("Failed", "cancelled"));

        await AnswerAsync(asked);

        fixture.Model.Count.ShouldBe(requests);
    }

    // Only a person's click sends files of a project to a model.
    [Fact]
    public async Task AnAiAgent_NeitherAsksNorCancels_ButMayRead()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var (path, sha) = await PushAsync();
        var key = await _api.PostAsync(publisher, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)Squid.Message.Enums.Account.ApiKeyKind.AiAgent });
        var agent = new DeliveryCaller(null, key.Data!["apiKey"]!.GetValue<string>());

        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, path, Question(sha))).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, $"{path}/cancellation", new { })).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Get, path)).Status.ShouldBe(HttpStatusCode.OK);
    }

    // In the space of the caller's header, whatever another space holds under the same name.
    [Fact]
    public async Task TheStream_IsForWhoeverMaySeeThePackage()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.AgentPublisher, 1);
        var elsewhere = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2);
        var (path, sha) = await PushAsync();

        await _api.PostAsync(publisher, path, Question(sha));

        (await _api.GetAsync(new DeliveryCaller("none", "none"), $"{path}/events")).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await _api.GetAsync(elsewhere, $"{path}/events")).Status.ShouldBe((await _api.GetAsync(elsewhere, path)).Status);
        (await _api.GetAsync(elsewhere, path)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.GetAsync(elsewhere, $"{path}/events", 2)).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("who may only look")]
    [InlineData("of another space")]
    public async Task WhoMayNotPublishHere_AsksNothing(string who)
    {
        var (path, sha) = await PushAsync();
        var caller = who switch
        {
            "nobody" => new DeliveryCaller("none", "none"),
            "who may only look" => await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1),
            _ => await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2)
        };

        var asked = await _api.PostAsync(caller, path, Question(sha));
        var cancelled = await _api.PostAsync(caller, $"{path}/cancellation", new { });

        asked.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        cancelled.Status.ShouldBe(asked.Status);
        await fixture.Run<IRepository>(async r => (await r.QueryNoTracking<PackageAdvice>().CountAsync(a => a.PackageSha256 == sha)).ShouldBe(0));
    }

    private sealed record QuestionBody(string PackageSha256, string Provider, string Model);

    private QuestionBody Question(string sha) => new(sha, fixture.Model.Address, "m1");

    private async Task<(string Path, string Sha256)> PushAsync()
    {
        var packageId = $"Advice-{Guid.NewGuid():N}"[..20];
        var bytes = Zip(("package.json", "{ \"name\": \"" + packageId + "\", \"scripts\": { \"start\": \"node src/server.js\" } }"), ("src/server.js", "const port = env.PORT || 3000;"), ("docker-compose.yml", "services:\n  db:\n    environment:\n      DB_PASSWORD: correct-horse-staple\n"), (".env", "TOKEN=only-in-the-env-file"));
        string sha = null;

        await fixture.Run<IBuiltInPackagePushService>(push => push.PushAsync(new PushBuiltInPackageCommand { SpaceId = 1, FileName = $"{packageId}.1.0.0.zip", Version = "1.0.0", Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length }, CancellationToken.None));
        await fixture.Run<IRepository>(async r => sha = await r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == packageId).Select(p => p.Sha256).SingleAsync());

        return ($"/api/v2/packages/{packageId}/versions/1.0.0/advice", sha);
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file.Name).Open());

                writer.Write(file.Content);
            }
        }

        return buffer.ToArray();
    }

    // As the queued job: no request, so the server itself.
    private async Task AnswerAsync(DeliveryResponse asked)
    {
        await using var scope = fixture.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IMediator>().SendAsync<AnswerPackageAdviceCommand, AnswerPackageAdviceResponse>(new AnswerPackageAdviceCommand { AdviceId = asked.Data!["id"]!.GetValue<int>() });
    }

    /// <summary>A provider on a loopback port: asks for the start file, suggests the port that stands in it, and is done. Keeps every body as it came.</summary>
    public sealed class Provider(WebApplication app) : IAsyncDisposable
    {
        public const string Key = "sk-blue-horse-battery-0123456789";

        private readonly List<string> _bodies = [];

        public string Address => new Uri(app.Urls.Single()).Authority;

        public int Count { get { lock (_bodies) return _bodies.Count; } }

        public string Sent() { lock (_bodies) return string.Join("\n", _bodies); }

        public static async Task<Provider> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();

            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();

            var app = builder.Build();
            var provider = new Provider(app);

            app.MapPost("/v1/chat/completions", provider.AnswerAsync);
            await app.StartAsync();

            return provider;
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();

        private async Task AnswerAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);

            var body = await reader.ReadToEndAsync();

            lock (_bodies) _bodies.Add(body);

            var said = JsonNode.Parse(body)!["messages"]!.AsArray().Count(m => m!["role"]!.GetValue<string>() == "assistant");

            object delta = said switch
            {
                0 => Call("read_file", """{"path":"src/server.js"}"""),
                1 => Call("propose", """{"kind":"port","value":"3000","file":"src/server.js","line":1,"quote":"|| 3000","reason":"It listens there."}"""),
                _ => new { content = "done" }
            };

            context.Response.ContentType = "text/event-stream";

            foreach (var part in new object[] { new { choices = new[] { new { index = 0, delta, finish_reason = said < 2 ? "tool_calls" : "stop" } } }, new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 10, completion_tokens = 5 } } })
                await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(part)}\n\n");

            await context.Response.WriteAsync("data: [DONE]\n\n");
        }

        private static object Call(string name, string arguments) => new { tool_calls = new[] { new { index = 0, id = $"call-{name}", type = "function", function = new { name, arguments } } } };
    }
}
