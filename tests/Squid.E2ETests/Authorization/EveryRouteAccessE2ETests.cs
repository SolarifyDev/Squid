using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Contracts;
using Xunit;

namespace Squid.E2ETests.Authorization;

/// <summary>
/// High fidelity: every route of the real API host (Program host builder + Startup on a TestServer, real authentication, MVC binding and
/// Mediator pipeline, real Postgres), called by people who hold different roles and naming things in projects, environments and spaces they
/// may and may not use. The routes and messages are found by reflection, and what is expected comes from the frozen decisions.
/// </summary>
[Trait("Category", "E2E")]
public class EveryRouteAccessE2ETests(FrozenWorldHost host) : IClassFixture<FrozenWorldHost>
{
    private const int Workers = 6;
    private const int ShownDifferences = 40;

    private static readonly string[] CallerNames =
    [
        "Space Owner on the space",
        "Space Owner on Shop",
        "Space Owner on Test",
        "Project Viewer on the space",
        "Project Deployer on Shop in Test",
        "System Administrator on every space",
        "Nobody: in no team",
        "Owner of the other space",
        "Everywhere on Shop"
    ];

    // Before anybody signs in.
    private static readonly string[] ForAnybody =
    [
        "GET api/setup/status",
        "POST api/v2/mfa-challenges/enrollment/confirm",
        "POST api/v2/mfa-challenges/enrollment/start",
        "POST api/v2/mfa-challenges/password/complete",
        "POST api/v2/mfa-challenges/verify",
        "POST auth/login"
    ];

    // What Squid says of itself before and after signing in, and the streams, which their own tests read as people who may and may not (LiveTaskStreamE2ETests follows a task, MachineUpgradeStreamE2ETests an upgrade, PackageAdviceE2ETests a question about a package or a failed publish).
    private static readonly string[] CalledElsewhere = ["GET api/server-configuration", "GET api/setup/status", "GET api/v2/apps/setups/{setupId}/events", "GET api/v2/apps/{projectId}/failures/{taskId}/advice/events", "GET api/v2/assistant-conversations/{conversationId}/runs/{runId}/events", "GET api/v2/machines/{machineId}/upgrade-progress", "GET api/v2/packages/{packageId}/versions/{version}/advice/events", "GET api/v2/tasks/{taskId}/events"];

    private readonly FrozenDecisions _decisions = new();

    [Fact]
    public async Task EveryRoute_DecidesAsTheFrozenFileSaysOfItsMessage()
    {
        host.Halt.IsOn = true;

        var wrong = new ConcurrentBag<string>();
        var calls = Calls().ToList();

        await Parallel.ForEachAsync(calls, new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (call, _) =>
        {
            var (status, body) = await AnswerAsync(call);

            if (!call.Matches(status, body)) wrong.Add($"{call.Route.Name} | {call.Message.Name} | {call.Caller.Name}: {(int)status} {body}");
        });

        ShouldBeNone(wrong, "routes that do not decide as their message does");
    }

    /// <summary>The same requests with production's handlers behind them: whoever is refused leaves every table as it was.</summary>
    [Fact]
    public async Task EveryRefusedRequest_ChangesNoRow()
    {
        host.Halt.IsOn = false;

        var changes = new List<string>();
        var before = await host.FingerprintAsync();

        foreach (var route in Calls().Where(call => call.ShouldBeRefused).GroupBy(call => call.Route.Name))
        {
            foreach (var call in route)
            {
                var (status, body) = await AnswerAsync(call);
                if (!call.Matches(status, body)) changes.Add($"{route.Key} | {call.Message.Name} | {call.Caller.Name}: {(int)status} {body}");
            }

            var after = await host.FingerprintAsync();

            changes.AddRange(after.Where(table => before[table.Key] != table.Value).Select(table => $"{route.Key} changed {table.Key}: {before[table.Key]} -> {table.Value}"));
            before = after;
        }

        ShouldBeNone(changes, "tables changed by a request that is refused");
    }

    public enum Key { None, Unknown, Disabled, OfDisabledOwner, SignInOfDisabledOwner }

    [Theory]
    [InlineData(Key.None)]
    [InlineData(Key.Unknown)]
    [InlineData(Key.Disabled)]
    [InlineData(Key.OfDisabledOwner)]
    [InlineData(Key.SignInOfDisabledOwner)]
    public async Task EveryRoute_TurnsAwayACallerItDoesNotKnow(Key key)
    {
        host.Halt.IsOn = true;

        var letIn = new List<string>();

        foreach (var route in host.Routes().Where(route => !ForAnybody.Contains(route.Name)))
        {
            using var request = route.BareRequest();

            if (TextOf(key) is { } text) request.Headers.Add("X-API-KEY", text);
            if (key == Key.SignInOfDisabledOwner) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SignInOfDisabledOwner);

            using var response = await host.Client.SendAsync(request);

            if (response.StatusCode != HttpStatusCode.Unauthorized) letIn.Add($"{route.Name}: {(int)response.StatusCode}");
        }

        ShouldBeNone(letIn, "routes that answer a caller they do not know");
    }

    private string TextOf(Key key) => key switch
    {
        Key.Unknown => host.Credentials.UnknownApiKey,
        Key.Disabled => host.Credentials.DisabledApiKey,
        Key.OfDisabledOwner => host.KeyOfDisabledOwner,
        _ => null
    };

    [Fact]
    public void EveryRoute_IsCalled()
    {
        var called = Calls().Select(call => call.Route.Name).ToHashSet();
        var routes = host.Routes().Select(route => route.Name).ToList();

        ShouldBeNone(routes.Except(called).Except(CalledElsewhere).ToList(), "routes the sweep does not call: each needs a test of its own, named here");
        ShouldBeNone(CalledElsewhere.Where(route => called.Contains(route) || !routes.Contains(route)).ToList(), "routes that are called by the sweep after all, or gone");
        host.Routes().Count.ShouldBe(host.ControllerEndpoints().Count, "the API description must hold every route");
    }

    [Fact]
    public async Task CreateRunbook_CarriesEachProjectInTheBody()
    {
        var route = host.Routes().Single(r => r.Name == "POST api/v2/runbooks");
        route.MessageType.ShouldBe(typeof(CreateRunbookCommand));
        foreach (var message in FrozenMessages.CasesOf(route.MessageType))
        {
            using var request = route.RequestFor(message);
            request.ShouldNotBeNull(message.Name);
            var body = JsonNode.Parse(await request.Content.ReadAsStringAsync());
            body["runbook"]["projectId"].GetValue<int>().ShouldBe(((CreateRunbookCommand)message.Create()).Runbook.ProjectId, message.Name);
            body.AsObject().ContainsKey("projectId").ShouldBeFalse();
        }
    }

    // Saying a space the caller is in no team of is refused before anything else is looked at.
    private static bool IsInTheSpace(FrozenMessage message, FrozenCaller caller) => HttpRoute.SpaceOf(message.Create()) is not { } space || caller.Grants.Any(grant => grant.Space == null || grant.Space == space);

    private IEnumerable<Call> Calls() =>
        from route in host.Routes()
        where route.MessageType != null
        from message in FrozenMessages.CasesOf(route.MessageType)
        where route.RequestFor(message) != null
        from name in CallerNames
        let caller = FrozenCallers.All.Single(caller => caller.Name == name)
        let authorized = IsInTheSpace(message, caller) && (route.IsAboutTheCaller || _decisions.IsAllowed(message, caller))
        select new Call(route, message, caller, authorized, authorized && IsProcessWrite(route)
            ? ProcessRefusal.For(host, message.Create(), caller) : null);

    private static bool IsProcessWrite(HttpRoute route) =>
        (route.Method == "DELETE" && route.MessageType == typeof(DeleteDeploymentStepCommand)) ||
        (route.Method == "PUT" && route.MessageType == typeof(UpdateDeploymentStepOrderCommand));

    private async Task<(HttpStatusCode Status, string Body)> AnswerAsync(Call call)
    {
        using var request = call.Route.RequestFor(call.Message);
        using var response = await host.SendAsync(call.Caller, request);

        if (IsProcessWrite(call.Route) || call.Route.MessageType == typeof(CreateRunbookCommand))
        {
            var authorized = response.Headers.TryGetValues(FrozenWorldHost.AuthorizedMessageHeader, out var names)
                && names.Contains(call.Message.Type.Name);
            authorized.ShouldBe(call.Authorized, $"Message authorization: {call.Route.Name} | {call.Message.Name} | {call.Caller.Name}");
        }

        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    // Older routes always answer 200 and say what happened in the body: there, not being in the space is a 500 with this text.
    private static bool IsRefusal(HttpStatusCode status, string body) => (CodeIn(body) ?? (int)status) is 401 or 403 or 404 || (status == HttpStatusCode.OK && body.Contains("has no team membership in that space"));

    private static int? CodeIn(string body) => body.StartsWith('{') ? JsonNode.Parse(body)!["code"]?.GetValue<int>() : null;

    private static void ShouldBeNone(IReadOnlyCollection<string> found, string what)
    {
        if (found.Count > 0) throw new ShouldAssertException($"{found.Count} {what}:\n{string.Join("\n", found.Order(StringComparer.Ordinal).Take(ShownDifferences))}");
    }

    private sealed record Call(HttpRoute Route, FrozenMessage Message, FrozenCaller Caller, bool Authorized, ProcessRefusal ProcessCheck)
    {
        public bool ShouldBeRefused => !Authorized || ProcessCheck != null;

        public bool Matches(HttpStatusCode status, string body) =>
            ProcessCheck?.Matches(status, body) ?? (IsRefusal(status, body) == !Authorized);
    }

    // decisions.txt records the authorization middleware alone. These writes also check process ownership
    // and environment coverage before the dry-run halt. Require the specific refusal, including in live calls.
    private sealed record ProcessRefusal(HttpStatusCode Status, string Reason, string Permission = null)
    {
        public static ProcessRefusal For(FrozenWorldHost host, object command, FrozenCaller caller)
        {
            var process = command switch
            {
                DeleteDeploymentStepCommand delete => delete.ProcessId,
                UpdateDeploymentStepOrderCommand order => order.ProcessId,
                _ => throw new ArgumentException("Expected a step deletion or reorder.", nameof(command))
            };
            if (process is int id && !host.ProcessIds.Contains(id))
                return new(HttpStatusCode.NotFound, $"DeploymentProcess {id} not found");

            if (command is DeleteDeploymentStepCommand { Ids: [var step] } &&
                host.StepProcesses.TryGetValue(step, out var owner) && owner != process)
                return new(HttpStatusCode.NotFound, $"DeploymentStep {step} not found");

            // The seeded Runbooks allow every environment. A grant confined to Test cannot edit them.
            if (command is IRunbookProcessScoped { RunbookId: > 0 } && caller.Grants.All(grant => grant.Environments is { Length: > 0 }))
                return new(HttpStatusCode.Forbidden, "Runbook edit permission does not cover all environments allowed by this Runbook.", "RunbookEdit");

            return null;
        }

        public bool Matches(HttpStatusCode status, string body)
        {
            if (status != Status || CodeIn(body) != (int)Status) return false;
            var error = JsonNode.Parse(body);
            var message = error["msg"]?.GetValue<string>();
            return error["missingPermission"]?.GetValue<string>() == Permission &&
                (Permission == null ? message == Reason : message?.Contains(Reason, StringComparison.Ordinal) == true);
        }
    }
}
