using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Runtime;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Tentacle.ScriptExecution;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

[Trait("Category", "E2E")]
public class TentacleListeningE2ETests
    : IClassFixture<TentacleListeningE2EFixture<TentacleListeningE2ETests>>
{
    private readonly TentacleListeningE2EFixture<TentacleListeningE2ETests> _fixture;

    public TentacleListeningE2ETests(TentacleListeningE2EFixture<TentacleListeningE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Listening_EchoScript_Success()
    {
        var serverTaskId = await SeedRunScriptAsync("echo 'hello-from-tentacle-listening'");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("hello-from-tentacle-listening").ShouldBeTrue(
            "Expected script output in logs");
    }

    [Fact]
    public async Task Listening_NonZeroExitCode_TaskFails()
    {
        var serverTaskId = await SeedRunScriptAsync("exit 1");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Failed);
    }

    [Fact]
    public async Task Listening_MultiLineOutput_AllCaptured()
    {
        var script = """
            echo 'listen-one'
            echo 'listen-two'
            echo 'listen-three'
            """;

        var serverTaskId = await SeedRunScriptAsync(script);

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("listen-one").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("listen-two").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("listen-three").ShouldBeTrue();
    }

    [Fact]
    public async Task Listening_StderrOutput_CapturedInLogs()
    {
        var serverTaskId = await SeedRunScriptAsync("echo 'listening-stderr' >&2");

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("listening-stderr").ShouldBeTrue();
    }

    [Fact]
    public async Task Listening_ASecretOverTwoLinesThatTheScriptPrints_IsInNoLogLine()
    {
        const string secret = "first-half-of-it\nsecond-half-of-it";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));

        var serverTaskId = await SeedRunScriptAsync("""
            printf 'the app says %s.\n' "#{AppKey}"
            printf 'encoded %s.\n' "$(printf %s "#{AppKey}" | base64 | tr -d '\n')"
            """, variables: [("AppKey", secret, VariableType.Password, true)]);

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("the app says ********").ShouldBeTrue("the first line of the value is masked, and the text before it is not");
        _fixture.LogSink.ContainsMessage("encoded ********.").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("first-half-of-it").ShouldBeFalse();
        _fixture.LogSink.ContainsMessage("second-half-of-it").ShouldBeFalse();
        _fixture.LogSink.ContainsMessage(encoded).ShouldBeFalse();
    }

    [Fact]
    public async Task Listening_ASecretHandedOnToTheNextStep_ArrivesWhole_AndIsInNoLog()
    {
        const string secret = "handed-on-secret";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));

        // A Tentacle is not given the helpers, so the script brings the one the other targets get.
        var handOn = RuntimeHelperPreamble.Prepend("set_squidvariable Token \"#{AppKey}\" True", ScriptSyntax.Bash);

        var serverTaskId = await SeedRunScriptAsync(handOn, variables: [("AppKey", secret, VariableType.Password, true)], nextScriptBody: """
            printf 'the next step got %s.\n' "$(printf %s "#{Squid.Action[Tentacle Listening Step].Output.Token}" | sed 's/./&_/g')"
            """);

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage("the next step got h_a_n_d_e_d_-_o_n_-_s_e_c_r_e_t_.").ShouldBeTrue("the next step gets the value itself; spread out, so that no mask hides the proof");
        _fixture.LogSink.ContainsMessage(secret).ShouldBeFalse();
        _fixture.LogSink.ContainsMessage(encoded).ShouldBeFalse("the line that hands it on is masked like any other");

        var taskLog = await TaskLogAsync(serverTaskId);

        taskLog.ShouldContain("the next step got h_a_n_d_e_d_-_o_n_-_s_e_c_r_e_t_.");
        taskLog.ShouldNotContain(secret);
        taskLog.ShouldNotContain(encoded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]    // the script service every installed agent runs
    public async Task Listening_VariablesFile_BringsASensitiveValueToTheScript_AndToNoLog(bool realAgent)
    {
        await using var agent = realAgent ? await UseRealAgentAsync() : null;

        const string secret = "s3cret-of-the-app\nsecond line";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(secret));

        var serverTaskId = await SeedRunScriptAsync("""
            while read -r name value; do echo "got $name with $(printf %s "$value" | base64 -d | wc -c | tr -d ' ') bytes"; done < squid-variables.txt
            """, "Env.", [("Env.TOKEN", secret, VariableType.Password, true), ("Env.MODE", "production", VariableType.String, false), ("Other", "not-asked-for", VariableType.String, false)]);

        await ExecutePipelineAsync(serverTaskId);

        await AssertTaskStateAsync(serverTaskId, TaskState.Success);
        _fixture.LogSink.ContainsMessage($"got TOKEN with {Encoding.UTF8.GetByteCount(secret)} bytes").ShouldBeTrue("the script reads the whole value from the file");
        _fixture.LogSink.ContainsMessage("got MODE with 10 bytes").ShouldBeTrue();
        _fixture.LogSink.ContainsMessage("got Other").ShouldBeFalse("only the variables the step asked for are sent");
        _fixture.LogSink.ContainsMessage("s3cret-of-the-app").ShouldBeFalse("the value is in no log line");
        _fixture.LogSink.ContainsMessage(encoded).ShouldBeFalse("nor is its Base64 form");
    }

    private async Task<IAsyncDisposable> UseRealAgentAsync()
    {
        var agent = _fixture.StartListeningAgent(new LocalScriptService());
        var before = await PointMachineAtAsync(JsonSerializer.Serialize(new { CommunicationStyle = "TentacleListening", Uri = $"https://localhost:{agent.ListeningPort}/", agent.Thumbprint }));

        return new RealAgent(agent, () => PointMachineAtAsync(before));
    }

    private async Task<string> PointMachineAtAsync(string endpoint)
    {
        var before = string.Empty;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var machine = await repository.GetByIdAsync<Machine>(_fixture.TentacleMachineId).ConfigureAwait(false);

            before = machine.Endpoint;
            machine.Endpoint = endpoint;

            await repository.UpdateAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        return before;
    }

    private sealed class RealAgent(TentacleStub agent, Func<Task> restore) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await restore().ConfigureAwait(false);
            await agent.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ========================================================================
    // Seeder
    // ========================================================================

    private async Task<int> SeedRunScriptAsync(string scriptBody, string variablesFilePrefix = null, (string Name, string Value, VariableType Type, bool IsSensitive)[] variables = null, string nextScriptBody = null)
    {
        _fixture.LogSink.Clear();

        var serverTaskId = 0;

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);

            var variableSet = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            await builder.CreateVariablesAsync(variableSet.Id, variables ?? []).ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variableSet.Id).ConfigureAwait(false);
            await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id).ConfigureAwait(false);

            var process = await builder.CreateDeploymentProcessAsync().ConfigureAwait(false);
            await builder.UpdateProjectProcessIdAsync(project, process.Id).ConfigureAwait(false);

            var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Tentacle Listening Step").ConfigureAwait(false);
            await builder.CreateStepPropertiesAsync(step.Id, ("Squid.Action.TargetRoles", "linux-server")).ConfigureAwait(false);

            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Run Script", actionType: "Squid.Script").ConfigureAwait(false);
            await builder.CreateActionMachineRolesAsync(action.Id, "linux-server").ConfigureAwait(false);
            await builder.CreateActionPropertiesAsync(action.Id,
                ("Squid.Action.Script.ScriptBody", scriptBody),
                ("Squid.Action.Script.Syntax", "Bash")).ConfigureAwait(false);

            if (variablesFilePrefix != null)
                await builder.CreateActionPropertiesAsync(action.Id, ("Squid.Action.Script.VariablesFilePrefix", variablesFilePrefix)).ConfigureAwait(false);

            if (nextScriptBody != null)
            {
                var nextStep = await builder.CreateDeploymentStepAsync(process.Id, 2, "Next Step").ConfigureAwait(false);
                await builder.CreateStepPropertiesAsync(nextStep.Id, ("Squid.Action.TargetRoles", "linux-server")).ConfigureAwait(false);

                var nextAction = await builder.CreateDeploymentActionAsync(nextStep.Id, 1, "Run Next Script", actionType: "Squid.Script").ConfigureAwait(false);
                await builder.CreateActionMachineRolesAsync(nextAction.Id, "linux-server").ConfigureAwait(false);
                await builder.CreateActionPropertiesAsync(nextAction.Id, ("Squid.Action.Script.ScriptBody", nextScriptBody), ("Squid.Action.Script.Syntax", "Bash")).ConfigureAwait(false);
            }

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId).ConfigureAwait(false);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0").ConfigureAwait(false);

            var deployment = new Deployment
            {
                Name = $"Tentacle Listening Deployment {Guid.NewGuid().ToString("N")[..6]}",
                SpaceId = 1,
                ChannelId = channel.Id,
                ProjectId = project.Id,
                ReleaseId = release.Id,
                EnvironmentId = _fixture.EnvironmentId,
                DeployedBy = 1,
                CreatedDate = DateTimeOffset.UtcNow,
                Json = string.Empty
            };

            await repository.InsertAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            var serverTask = new ServerTask
            {
                Name = $"Tentacle Listening Task {Guid.NewGuid().ToString("N")[..6]}",
                Description = "Tentacle Listening E2E",
                QueueTime = DateTimeOffset.UtcNow,
                State = TaskState.Pending,
                ServerTaskType = "Deploy",
                ProjectId = project.Id,
                EnvironmentId = _fixture.EnvironmentId,
                SpaceId = 1,
                LastModifiedDate = DateTimeOffset.UtcNow,
                BusinessProcessState = "Queued",
                StateOrder = 1,
                Weight = 1,
                BatchId = 0,
                JSON = string.Empty,
                HasWarningsOrErrors = false,
                ServerNodeId = Guid.NewGuid(),
                DurationSeconds = 0,
                DataVersion = Array.Empty<byte>()
            };

            await repository.InsertAsync(serverTask).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            deployment.TaskId = serverTask.Id;
            await repository.UpdateAsync(deployment).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            serverTaskId = serverTask.Id;
        }).ConfigureAwait(false);

        return serverTaskId;
    }

    // ========================================================================
    // Execution + Assertion
    // ========================================================================

    private async Task ExecutePipelineAsync(int serverTaskId)
    {
        await _fixture.Run<IDeploymentTaskExecutor>(async executor =>
        {
            try
            {
                await executor.ProcessAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (DeploymentScriptException)
            {
                // Controlled script failure
            }
        }).ConfigureAwait(false);
    }

    private Task<string> TaskLogAsync(int serverTaskId)
        => _fixture.Run<IRepository, string>(async repository => string.Join("\n", await repository.QueryNoTracking<ServerTaskLog>(l => l.ServerTaskId == serverTaskId).Select(l => l.MessageText).ToListAsync().ConfigureAwait(false)));

    private async Task AssertTaskStateAsync(int serverTaskId, string expectedState)
    {
        await _fixture.Run<IServerTaskDataProvider>(async provider =>
        {
            var task = await provider.GetServerTaskByIdAsync(serverTaskId, CancellationToken.None).ConfigureAwait(false);

            task.ShouldNotBeNull($"ServerTask {serverTaskId} not found");
            task.State.ShouldBe(expectedState, $"Expected '{expectedState}' but got '{task.State}'");
        }).ConfigureAwait(false);
    }
}
