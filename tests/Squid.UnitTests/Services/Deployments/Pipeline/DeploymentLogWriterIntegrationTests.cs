using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Settings.Halibut;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Enums.Deployments;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

/// <summary>
/// Integration tests: real DeploymentLogWriter (InMemory DB) + real DeploymentActivityLogger +
/// real lifecycle publisher. Verifies persisted task logs and activity node associations.
///
/// Note: ActivityLog status update assertions are excluded because InMemory provider
/// does not reliably support ExecuteUpdateAsync. Status updates are covered by mock-based tests.
/// </summary>
public class DeploymentLogWriterIntegrationTests : IAsyncDisposable
{
    private readonly DbContextOptions<SquidDbContext> _dbOptions;
    private readonly DeploymentLogWriter _logWriter;
    private readonly IDeploymentLifecycle _lifecycle;

    public DeploymentLogWriterIntegrationTests()
    {
        _dbOptions = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        _logWriter = new DeploymentLogWriter(_dbOptions);

        var logger = new DeploymentActivityLogger(_logWriter);
        _lifecycle = new DeploymentLifecyclePublisher(new IDeploymentLifecycleHandler[] { logger });
    }

    public async ValueTask DisposeAsync() => await _logWriter.DisposeAsync();

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("Run Runbook Backup", false, false)]
    [InlineData("Run Runbook Backup", true, false)]
    [InlineData(null, false, true)]
    [InlineData("Run Runbook Backup", true, true)]
    public async Task StreamFailure_BackfillsInOrderWithoutReplayingCommittedLines(string displayName, bool loseAcknowledgement, bool recoversLive)
    {
        var failure = new FailSecondScriptBatch(loseAcknowledgement) { KeepFailing = !recoversLive };
        var options = new DbContextOptionsBuilder<SquidDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(failure).Options;
        await using var writer = new DeploymentLogWriter(options);
        var lifecycle = new DeploymentLifecyclePublisher(new[] { new DeploymentActivityLogger(writer) });
        lifecycle.Initialize(CreateContext(taskId: 42, displayName: displayName));
        await lifecycle.EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()), default);

        var ticket = new ScriptTicket("ticket");
        var client = new Mock<IAsyncScriptService>();
        var timestamp = DateTimeOffset.UtcNow;
        var initial = new ScriptStatusResponse(ticket, ProcessState.Running, 0,
            new List<ProcessOutput> { new(ProcessOutputSource.StdOut, "identical", timestamp) }, 1);
        client.SetupSequence(c => c.GetStatusAsync(It.IsAny<ScriptStatusRequest>()))
            .ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Running, 0,
                new List<ProcessOutput> { new(ProcessOutputSource.StdErr, "identical", timestamp.AddSeconds(-1)) }, 2))
            .ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Complete, 0,
                new List<ProcessOutput> { new(ProcessOutputSource.StdOut, "later", timestamp) }, 3));
        client.Setup(c => c.CompleteScriptAsync(It.IsAny<CompleteScriptCommand>()))
            .ReturnsAsync(new ScriptStatusResponse(ticket, ProcessState.Complete, 0,
                new List<ProcessOutput> { new(ProcessOutputSource.StdErr, "final", timestamp) }, 4));

        var observer = new HalibutScriptObserver(new ObserverSettings { InitialPollIntervalMs = 1 });
        var result = await observer.ObserveAndCompleteAsync(new Machine { Name = "agent" }, client.Object, ticket,
            TimeSpan.FromSeconds(30), default, initialStartResponse: initial, outputSink: (chunk, ct) => lifecycle.EmitAsync(
                new ScriptProgressReceivedEvent(new DeploymentEventContext { MachineName = "agent", ScriptOutputChunk = chunk }), ct));

        result.Success.ShouldBeTrue();
        result.OutputStreamed.ShouldBe(recoversLive);
        var liveAttempts = failure.Attempts;
        if (recoversLive) liveAttempts.ShouldBe(4);
        else liveAttempts.ShouldBeGreaterThanOrEqualTo(3);
        client.Verify(c => c.GetStatusAsync(It.Is<ScriptStatusRequest>(request => request.LastLogSequence == 2)), Times.Once);

        var cursor = await writer.GetLastLogSequenceAsync(42);
        cursor.ShouldBe(recoversLive ? 5 : loseAcknowledgement ? 3 : 2);
        failure.KeepFailing = false;
        var completed = new ScriptOutputReceivedEvent(new DeploymentEventContext { MachineName = "agent", ScriptResult = result });
        await lifecycle.EmitAsync(completed, default);
        await lifecycle.EmitAsync(completed, default);

        await using var db = new SquidDbContext(options);
        var all = await db.Set<ServerTaskLog>().OrderBy(log => log.SequenceNumber).ToListAsync();
        all.Select(log => log.SequenceNumber).ShouldBe(new long[] { 1, 2, 3, 4, 5 });
        all.Skip(1).Select(log => log.MessageText).ShouldBe(new[] { "identical", "identical", "later", "final" });
        all.Skip(1).Select(log => log.Category).ShouldBe(new[]
        {
            ServerTaskLogCategory.Info, ServerTaskLogCategory.Error, ServerTaskLogCategory.Info, ServerTaskLogCategory.Error
        });
        var provider = new ServerTaskLogDataProvider(new EfRepository(db), db);
        var tail = await provider.GetLogsByTaskIdAfterSequenceAsync(42, cursor, take: 10);
        if (recoversLive) tail.ShouldBeEmpty();
        else tail.Select(log => log.MessageText)
            .ShouldBe(loseAcknowledgement ? new[] { "later", "final" } : new[] { "identical", "later", "final" });
        failure.Attempts.ShouldBe(liveAttempts + (recoversLive ? 0 : 1));
    }

    private sealed class FailSecondScriptBatch(bool loseAcknowledgement) : SaveChangesInterceptor
    {
        public int Attempts { get; private set; }
        public bool KeepFailing { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ServerTaskLog>().Any(entry => entry.Entity.Source == "agent")
                && (++Attempts == 2 ? !loseAcknowledgement : Attempts > 2 && KeepFailing))
                throw new DbUpdateException("Temporary write failure");

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (loseAcknowledgement && Attempts == 2) throw new DbUpdateException("Commit acknowledgement lost");

            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    // === Successful deployment: full lifecycle → all logs flushed ===

    [Fact]
    public async Task SuccessfulDeployment_AllLogsPersistedAfterCompletion()
    {
        var ctx = CreateContext(taskId: 1);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));

        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Deploy Web", StepDisplayOrder = 1 }));
        await EmitAsync(new StepExecutingOnTargetEvent(new DeploymentEventContext { StepName = "Deploy Web", StepDisplayOrder = 1, MachineName = "k8s-node-1" }));

        await EmitAsync(new ActionExecutingEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "k8s-node-1", ActionSortOrder = 1 }));
        await EmitAsync(new ActionRunningEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "k8s-node-1", ActionName = "Run Script", ActionSortOrder = 1 }));

        var scriptResult = new ScriptExecutionResult
        {
            Success = true,
            ExitCode = 0,
            LogLines = new List<string> { "Deploying...", "Done!" }
        };
        await EmitAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "k8s-node-1", ActionSortOrder = 1, ScriptResult = scriptResult }));

        await EmitAsync(new ActionSucceededEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "k8s-node-1", ActionName = "Run Script", ActionSortOrder = 1, ExitCode = 0 }));
        await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = "Deploy Web", StepDisplayOrder = 1 }));

        // Succeeded — triggers FlushAsync internally
        await EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()));

        // Verify activity tree (node creation is synchronous — always persisted immediately)
        await using var db = new SquidDbContext(_dbOptions);
        var nodes = await db.Set<ActivityLog>().OrderBy(n => n.Id).ToListAsync();
        nodes.Count.ShouldBeGreaterThanOrEqualTo(3);

        var taskNode = nodes.First(n => n.NodeType == DeploymentActivityLogNodeType.Task);
        taskNode.Name.ShouldContain("Deploy");

        var stepNode = nodes.First(n => n.NodeType == DeploymentActivityLogNodeType.Step);
        stepNode.ParentId.ShouldBe(taskNode.Id);
        stepNode.Name.ShouldContain("Deploy Web");

        var actionNode = nodes.First(n => n.NodeType == DeploymentActivityLogNodeType.Action);
        actionNode.ParentId.ShouldBe(stepNode.Id);

        // Verify logs: all buffered entries flushed after DeploymentSucceededEvent
        var logs = await db.Set<ServerTaskLog>().OrderBy(l => l.SequenceNumber).ToListAsync();
        logs.Count.ShouldBeGreaterThanOrEqualTo(5);

        logs.First().Category.ShouldBe(ServerTaskLogCategory.Info);
        logs.First().MessageText.ShouldContain("Deploying");

        // Script output lines persisted
        var scriptLogs = logs.Where(l => l.MessageText.Contains("Deploying...") || l.MessageText.Contains("Done!")).ToList();
        scriptLogs.Count.ShouldBe(2);

        // Final success log present
        logs.ShouldContain(l => l.MessageText.Contains("completed successfully"));

        // All logs have correct taskId
        logs.ShouldAllBe(l => l.ServerTaskId == 1);

        // Sequence numbers unique and increasing
        var sequences = logs.Select(l => l.SequenceNumber).ToList();
        sequences.ShouldBe(sequences.Distinct().OrderBy(s => s).ToList());
    }

    // === Failed deployment: error logs flushed ===

    [Fact]
    public async Task FailedDeployment_ErrorLogPersistedAfterFlush()
    {
        var ctx = CreateContext(taskId: 2);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Deploy DB", StepDisplayOrder = 1 }));
        await EmitAsync(new ActionExecutingEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "db-node", ActionSortOrder = 1 }));
        await EmitAsync(new ActionFailedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "db-node", ActionName = "Migrate", ActionSortOrder = 1, Error = "Connection refused" }));
        await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = "Deploy DB", StepDisplayOrder = 1, Failed = true }));

        // Failed — triggers FlushAsync internally
        await EmitAsync(new DeploymentFailedEvent(new DeploymentEventContext { Error = "Deployment failed: Connection refused" }));

        await using var db = new SquidDbContext(_dbOptions);

        // Error logs persisted
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 2).ToListAsync();
        var errorLogs = logs.Where(l => l.Category == ServerTaskLogCategory.Error).ToList();
        errorLogs.Count.ShouldBeGreaterThanOrEqualTo(2); // action error + deployment error
        errorLogs.ShouldContain(l => l.MessageText.Contains("Connection refused"));

        // Starting log also persisted (buffered earlier, flushed on failure)
        logs.ShouldContain(l => l.MessageText.Contains("Deploying"));

        // All logs under correct taskId
        logs.ShouldAllBe(l => l.ServerTaskId == 2);
    }

    // === Cancelled deployment: warning log flushed ===

    [Fact]
    public async Task CancelledDeployment_WarningLogPersistedAfterFlush()
    {
        var ctx = CreateContext(taskId: 3);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Long step", StepDisplayOrder = 1 }));

        // Cancelled — triggers FlushAsync internally
        await EmitAsync(new DeploymentCancelledEvent(new DeploymentEventContext()));

        await using var db = new SquidDbContext(_dbOptions);

        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 3).ToListAsync();

        // Warning log persisted
        logs.ShouldContain(l => l.Category == ServerTaskLogCategory.Warning && l.MessageText.Contains("cancelled"));

        // Starting log also persisted
        logs.ShouldContain(l => l.MessageText.Contains("Deploying"));
    }

    // === Activity node → log association ===

    [Fact]
    public async Task LogEntries_AssociatedWithCorrectActivityNodes()
    {
        var ctx = CreateContext(taskId: 4);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Step A", StepDisplayOrder = 1 }));
        await EmitAsync(new StepExecutingOnTargetEvent(new DeploymentEventContext { StepName = "Step A", StepDisplayOrder = 1, MachineName = "node-1" }));
        await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = "Step A", StepDisplayOrder = 1 }));
        await EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()));

        await using var db = new SquidDbContext(_dbOptions);
        var nodes = await db.Set<ActivityLog>().Where(n => n.ServerTaskId == 4).ToListAsync();
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 4).OrderBy(l => l.SequenceNumber).ToListAsync();

        var taskNode = nodes.First(n => n.NodeType == DeploymentActivityLogNodeType.Task);
        var stepNode = nodes.First(n => n.NodeType == DeploymentActivityLogNodeType.Step);

        // Starting log → task node
        var startingLog = logs.First(l => l.MessageText.Contains("Deploying"));
        startingLog.ActivityNodeId.ShouldBe(taskNode.Id);

        // Step executing log → step node
        var executingLog = logs.First(l => l.MessageText.Contains("Executing step"));
        executingLog.ActivityNodeId.ShouldBe(stepNode.Id);

        // Step completed log → step node
        var completedStepLog = logs.First(l => l.MessageText.Contains("completed successfully") && l.ActivityNodeId == stepNode.Id);
        completedStepLog.ShouldNotBeNull();
    }

    // === Multi-step: sequence ordering ===

    [Fact]
    public async Task MultiStep_LogSequenceMonotonicallyIncreasing()
    {
        var ctx = CreateContext(taskId: 5);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));

        for (var i = 1; i <= 3; i++)
        {
            await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = $"Step {i}", StepDisplayOrder = i }));
            await EmitAsync(new StepExecutingOnTargetEvent(new DeploymentEventContext { StepName = $"Step {i}", StepDisplayOrder = i, MachineName = "node" }));
            await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = $"Step {i}", StepDisplayOrder = i }));
        }

        await EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()));

        await using var db = new SquidDbContext(_dbOptions);
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 5).OrderBy(l => l.SequenceNumber).ToListAsync();

        logs.Count.ShouldBeGreaterThanOrEqualTo(7);

        // Strictly increasing sequence numbers
        for (var i = 1; i < logs.Count; i++)
            logs[i].SequenceNumber.ShouldBeGreaterThan(logs[i - 1].SequenceNumber);

        // Activity tree: 1 task + 3 steps
        var nodes = await db.Set<ActivityLog>().Where(n => n.ServerTaskId == 5).ToListAsync();
        nodes.Count(n => n.NodeType == DeploymentActivityLogNodeType.Task).ShouldBe(1);
        nodes.Count(n => n.NodeType == DeploymentActivityLogNodeType.Step).ShouldBe(3);
    }

    // === Script output with stderr → correct category mapping ===

    [Fact]
    public async Task ScriptOutput_StderrLines_PersistedAsErrorCategory()
    {
        var ctx = CreateContext(taskId: 6);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Script", StepDisplayOrder = 1 }));
        await EmitAsync(new ActionExecutingEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "node", ActionSortOrder = 1 }));

        var scriptResult = new ScriptExecutionResult
        {
            Success = false,
            ExitCode = 1,
            LogLines = new List<string> { "stdout line", "error line" },
            StderrLines = new List<string> { "error line" }
        };
        await EmitAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "node", ActionSortOrder = 1, ScriptResult = scriptResult }));

        await EmitAsync(new ActionFailedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "node", ActionName = "Script", ActionSortOrder = 1, Error = "exit code 1" }));
        await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = "Script", StepDisplayOrder = 1, Failed = true }));
        await EmitAsync(new DeploymentFailedEvent(new DeploymentEventContext { Error = "Script failed" }));

        await using var db = new SquidDbContext(_dbOptions);
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 6).ToListAsync();

        // stdout line → Info category
        logs.ShouldContain(l => l.Category == ServerTaskLogCategory.Info && l.MessageText.Contains("stdout line"));

        // stderr line → Error category
        logs.ShouldContain(l => l.Category == ServerTaskLogCategory.Error && l.MessageText.Contains("error line"));
    }

    // === Live log tail: streamed chunks persist incrementally, final bulk skipped (no dup) ===

    [Fact]
    public async Task LiveStreaming_ChunksPersistIncrementally_FinalBulkSkipped_NoDuplication()
    {
        var ctx = CreateContext(taskId: 50);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Deploy", StepDisplayOrder = 1 }));
        await EmitAsync(new ActionExecutingEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1 }));

        // Two live chunks arrive WHILE the script runs.
        await EmitAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1, ScriptOutputChunk = new List<ScriptOutputLine> { new("step 1 of 3", false) } }));
        await EmitAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1, ScriptOutputChunk = new List<ScriptOutputLine> { new("step 2 of 3", false), new("a warning", true) } }));

        // Completion: result is marked OutputStreamed → the bulk persist MUST be skipped (no dup),
        // even though the result still carries every line (for the failure summary / output capture).
        await EmitAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1, ScriptResult = new ScriptExecutionResult { Success = true, ExitCode = 0, LogLines = new List<string> { "step 1 of 3", "step 2 of 3", "a warning" }, OutputStreamed = true } }));

        await EmitAsync(new ActionSucceededEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1, ExitCode = 0 }));
        await EmitAsync(new StepCompletedEvent(new DeploymentEventContext { StepName = "Deploy", StepDisplayOrder = 1 }));
        await EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()));

        await using var db = new SquidDbContext(_dbOptions);
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 50).ToListAsync();

        // Each streamed line appears EXACTLY ONCE — final bulk persist did not duplicate them.
        logs.Count(l => l.MessageText == "step 1 of 3").ShouldBe(1);
        logs.Count(l => l.MessageText == "step 2 of 3").ShouldBe(1);

        var warning = logs.Single(l => l.MessageText == "a warning");
        warning.Category.ShouldBe(ServerTaskLogCategory.Error);   // stderr chunk line
        warning.Source.ShouldBe("agent-1");

        // Streamed lines are attributed to the action node, just like the bulk path.
        var actionNode = await db.Set<ActivityLog>().FirstAsync(n => n.ServerTaskId == 50 && n.NodeType == DeploymentActivityLogNodeType.Action);
        logs.Single(l => l.MessageText == "step 1 of 3").ActivityNodeId.ShouldBe(actionNode.Id);

        // Sequence numbers remain unique + increasing across the whole task.
        var seqs = logs.Select(l => l.SequenceNumber).ToList();
        seqs.ShouldBe(seqs.Distinct().ToList());
    }

    [Fact]
    public async Task NotStreamed_FinalBulkPersistsScriptOutput_LegacyPathUnchanged()
    {
        var ctx = CreateContext(taskId: 51);
        _lifecycle.Initialize(ctx);

        await EmitAsync(new DeploymentStartingEvent(new DeploymentEventContext()));
        await EmitAsync(new StepStartingEvent(new DeploymentEventContext { StepName = "Deploy", StepDisplayOrder = 1 }));
        await EmitAsync(new ActionExecutingEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1 }));

        // No live chunks; OutputStreamed=false → final bulk persist writes the output (legacy path).
        await EmitAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = "agent-1", ActionSortOrder = 1, ScriptResult = new ScriptExecutionResult { Success = true, ExitCode = 0, LogLines = new List<string> { "only-at-end" }, OutputStreamed = false } }));

        await EmitAsync(new DeploymentSucceededEvent(new DeploymentEventContext()));

        await using var db = new SquidDbContext(_dbOptions);
        var logs = await db.Set<ServerTaskLog>().Where(l => l.ServerTaskId == 51).ToListAsync();

        logs.Count(l => l.MessageText == "only-at-end").ShouldBe(1);
    }

    // === Helpers ===

    private Task EmitAsync(DeploymentLifecycleEvent @event)
        => _lifecycle.EmitAsync(@event, CancellationToken.None);

    private static DeploymentTaskContext CreateContext(int taskId, string displayName = null)
    {
        return new DeploymentTaskContext
        {
            ServerTaskId = taskId,
            TaskDisplayName = displayName,
            Project = new Project { Name = "WebApp" },
            Release = new Squid.Core.Persistence.Entities.Deployments.Release { Version = "1.0.0" },
            Environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Name = "Production" },
            Deployment = new Deployment { ProjectId = 1, EnvironmentId = 1 },
            AllTargets = new List<Machine>()
        };
    }
}
