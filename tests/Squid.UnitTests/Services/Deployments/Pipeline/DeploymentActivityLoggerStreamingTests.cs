using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

/// <summary>
/// Live log tail (server side): <see cref="DeploymentActivityLogger"/> persists each incremental
/// script-output chunk to the task log as it streams in (correct category, source, masking, monotonic
/// sequence), and SKIPS the bulk post-completion persist when the result is marked OutputStreamed so
/// those lines are not duplicated. When not streamed, the legacy bulk persist is unchanged.
/// </summary>
public class DeploymentActivityLoggerStreamingTests
{
    private static (DeploymentActivityLogger logger, Mock<IDeploymentLogWriter> writer, List<ServerTaskLogWriteEntry> captured) Build(IEnumerable<VariableDto> variables = null)
    {
        var writer = new Mock<IDeploymentLogWriter>();
        var captured = new List<ServerTaskLogWriteEntry>();

        writer.Setup(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) => captured.AddRange(entries))
            .Returns(Task.CompletedTask);
        writer.Setup(w => w.GetLastLogSequenceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        writer.Setup(w => w.AddActivityNodeAsync(It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<string>(), It.IsAny<DeploymentActivityLogNodeType>(), It.IsAny<DeploymentActivityLogNodeStatus>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityLog { Id = 1 });
        writer.Setup(w => w.AddLogAsync(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<ServerTaskLogCategory>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var logger = new DeploymentActivityLogger(writer.Object);
        logger.Initialize(new DeploymentTaskContext { ServerTaskId = 1, Variables = variables?.ToList() });
        return (logger, writer, captured);
    }

    // Masker is initialized on DeploymentStarting (as in production, before any action streams).
    private static Task StartAsync(DeploymentActivityLogger logger)
        => logger.HandleAsync(new DeploymentStartingEvent(new DeploymentEventContext()), CancellationToken.None);

    [Fact]
    public async Task ScriptProgress_PersistsChunkLive_WithSourceCategoryMaskingAndSequence()
    {
        var (logger, _, captured) = Build(new[] { new VariableDto { Value = "topsecret", IsSensitive = true } });
        await StartAsync(logger);

        var chunk = new List<ScriptOutputLine>
        {
            new("deploying app", IsStdErr: false),
            new("warning: topsecret leaked", IsStdErr: true)
        };

        await logger.HandleAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "agent-x", ActionSortOrder = 0, ScriptOutputChunk = chunk
        }), CancellationToken.None);

        captured.Count.ShouldBe(2);

        captured[0].MessageText.ShouldBe("deploying app");
        captured[0].Category.ShouldBe(ServerTaskLogCategory.Info);
        captured[0].Source.ShouldBe("agent-x");

        captured[1].Category.ShouldBe(ServerTaskLogCategory.Error);          // stderr → Error
        captured[1].MessageText.ShouldNotContain("topsecret");               // sensitive value masked
        captured[1].MessageText.ShouldContain("********");
        captured[1].SequenceNumber.ShouldBeGreaterThan(captured[0].SequenceNumber);   // monotonic
    }

    [Fact]
    public async Task ScriptProgress_EmptyChunk_DoesNotPersist()
    {
        var (logger, writer, _) = Build();

        await logger.HandleAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "agent-x", ScriptOutputChunk = new List<ScriptOutputLine>()
        }), CancellationToken.None);

        writer.Verify(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ScriptOutputReceived_OutputStreamed_SkipsBulkPersist_NoDuplication()
    {
        var (logger, writer, _) = Build();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "agent-x", ActionSortOrder = 0,
            ScriptResult = new ScriptExecutionResult { LogLines = new List<string> { "a", "b" }, OutputStreamed = true }
        }), CancellationToken.None);

        writer.Verify(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ScriptOutputReceived_NotStreamed_PersistsBulk_LegacyBehavior()
    {
        var (logger, _, captured) = Build();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "agent-x", ActionSortOrder = 0,
            ScriptResult = new ScriptExecutionResult { LogLines = new List<string> { "a", "b" }, OutputStreamed = false }
        }), CancellationToken.None);

        captured.Select(e => e.MessageText).ShouldBe(new[] { "a", "b" });
        captured.Select(e => e.SequenceNumber).ShouldBe(new long[] { 1, 2 });
    }

    [Fact]
    public async Task ScriptOutputReceived_DisjointStderrLines_PersistsBothStdoutAndStderr()
    {
        var (logger, _, captured) = Build();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "ssh-host", ActionSortOrder = 1,
            ScriptResult = new ScriptExecutionResult
            {
                LogLines = ["stdout line"],
                StderrLines = ["stderr error"],
                OutputStreamed = false
            }
        }), CancellationToken.None);

        captured.Count.ShouldBe(2);
        captured[0].MessageText.ShouldBe("stdout line");
        captured[0].Category.ShouldBe(ServerTaskLogCategory.Info);
        captured[1].MessageText.ShouldBe("stderr error");
        captured[1].Category.ShouldBe(ServerTaskLogCategory.Error);
    }

    [Fact]
    public async Task ScriptOutputReceived_StderrOnly_PersistsStderrAsError()
    {
        var (logger, _, captured) = Build();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "ssh-host", ActionSortOrder = 1,
            ScriptResult = new ScriptExecutionResult
            {
                LogLines = [],
                StderrLines = ["permission denied"],
                OutputStreamed = false
            }
        }), CancellationToken.None);

        captured.ShouldHaveSingleItem().Category.ShouldBe(ServerTaskLogCategory.Error);
        captured[0].MessageText.ShouldBe("permission denied");
    }

    [Fact]
    public async Task ScriptOutputReceived_IdenticalBlankLineInStdoutAndStderr_DoesNotMisclassifyStdoutAsError()
    {
        var (logger, _, captured) = Build();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1, MachineName = "ssh-host", ActionSortOrder = 1,
            ScriptResult = new ScriptExecutionResult
            {
                LogLines = ["", "normal", "", "boom"],
                StderrLines = ["", "boom"],
                OutputStreamed = false
            }
        }), CancellationToken.None);

        captured.Count.ShouldBe(4);
        captured[0].Category.ShouldBe(ServerTaskLogCategory.Info);
        captured[1].Category.ShouldBe(ServerTaskLogCategory.Info);
        captured[2].Category.ShouldBe(ServerTaskLogCategory.Error);
        captured[3].Category.ShouldBe(ServerTaskLogCategory.Error);
    }

    [Fact]
    public async Task Masker_MasksUnprotectedSecretActionProperties_AndMidRunSensitiveOutputVariables()
    {
        var writer = new Mock<IDeploymentLogWriter>();
        var captured = new List<ServerTaskLogWriteEntry>();
        writer.Setup(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) => captured.AddRange(entries))
            .Returns(Task.CompletedTask);
        writer.Setup(w => w.GetLastLogSequenceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);
        writer.Setup(w => w.AddActivityNodeAsync(It.IsAny<int>(), It.IsAny<long?>(), It.IsAny<string>(), It.IsAny<DeploymentActivityLogNodeType>(), It.IsAny<DeploymentActivityLogNodeStatus>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActivityLog { Id = 1 });
        writer.Setup(w => w.AddLogAsync(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<ServerTaskLogCategory>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var ctx = new DeploymentTaskContext
        {
            ServerTaskId = 1,
            Variables = [],
            Steps =
            [
                new DeploymentStepDto
                {
                    Id = 1,
                    Name = "Step 1",
                    Actions =
                    [
                        new DeploymentActionDto
                        {
                            Id = 10,
                            Name = "Secret Action",
                            ActionType = SpecialVariables.ActionTypes.KubernetesDeploySecret,
                            Properties =
                            [
                                new DeploymentActionPropertyDto
                                {
                                    PropertyName = "Squid.Action.KubernetesContainers.SecretValues",
                                    PropertyValue = "{\"API_TOKEN\":\"super-secret-prop\"}"
                                }
                            ]
                        }
                    ]
                }
            ]
        };

        var logger = new DeploymentActivityLogger(writer.Object);
        logger.Initialize(ctx);
        await StartAsync(logger);

        await logger.HandleAsync(new OutputVariablesCapturedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1,
            MachineName = "agent-x",
            ActionSortOrder = 1,
            OutputVariableNames = ["Step1.Token"],
            SensitiveOutputValues = ["captured-mid-run-secret"]
        }), CancellationToken.None);

        await logger.HandleAsync(new ScriptProgressReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1,
            MachineName = "agent-x",
            ActionSortOrder = 1,
            ScriptOutputChunk = [new ScriptOutputLine("leak super-secret-prop and captured-mid-run-secret", IsStdErr: false)]
        }), CancellationToken.None);

        var line = captured.ShouldHaveSingleItem().MessageText;
        line.ShouldNotContain("super-secret-prop");
        line.ShouldNotContain("captured-mid-run-secret");
        line.ShouldBe("leak ******** and ********");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(37)]
    [InlineData(DeploymentActivityLogger.MaxLogWriteBatchSize)]
    public async Task BulkOutput_RetriesOnlyTheUncommittedSuffixAndWritesLaterBatches(int committedBeforeTimeout)
    {
        var (logger, writer, captured) = Build();
        var size = DeploymentActivityLogger.MaxLogWriteBatchSize;
        var lines = Enumerable.Range(1, size * 2 + 1).Select(i => $"line-{i}").ToList();
        var attempts = 0;
        writer.Setup(w => w.GetLastLogSequenceAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => captured.LastOrDefault()?.SequenceNumber ?? 0);
        writer.Setup(w => w.AddLogsAsync(1, It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) =>
            {
                if (++attempts == 2)
                {
                    captured.AddRange(entries.Take(committedBeforeTimeout));
                    throw new TimeoutException();
                }
                captured.AddRange(entries);
            }).Returns(Task.CompletedTask);

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            MachineName = "ssh-host", ScriptResult = new ScriptExecutionResult { LogLines = lines }
        }), CancellationToken.None);

        captured.Count.ShouldBe(lines.Count);
        captured.Select(e => e.MessageText).ShouldBe(lines);
        captured.Select(e => e.SequenceNumber).ShouldBe(Enumerable.Range(1, lines.Count).Select(i => (long)i));
        attempts.ShouldBe(committedBeforeTimeout == size ? 3 : 4);
    }

    [Fact]
    public async Task BulkOutput_PersistentFailureInOneBatchStillAllowsTheTailToBeSaved()
    {
        var (logger, writer, captured) = Build();
        var size = DeploymentActivityLogger.MaxLogWriteBatchSize;
        var lines = Enumerable.Range(1, size * 2 + 1).Select(i => $"line-{i}").ToList();
        var failures = 0;
        writer.Setup(w => w.GetLastLogSequenceAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => captured.LastOrDefault()?.SequenceNumber ?? 0);
        writer.Setup(w => w.AddLogsAsync(1, It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) =>
            {
                if (entries.First().MessageText == lines[size])
                {
                    failures++;
                    throw new InvalidOperationException("rejected batch");
                }
                captured.AddRange(entries);
            }).Returns(Task.CompletedTask);

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            MachineName = "k8s", ScriptResult = new ScriptExecutionResult { LogLines = lines }
        }), CancellationToken.None);

        failures.ShouldBe(2);
        captured.Count.ShouldBe(size + 1);
        captured.Last().MessageText.ShouldBe(lines.Last());
        captured.Last().SequenceNumber.ShouldBe(size + 1L);
    }

    [Fact]
    public async Task ScriptOutputReceived_LargeBulkOutput_WritesInSequentialBatchesWithContiguousSequenceNumbers()
    {
        var batchSizes = new List<int>();
        var captured = new List<ServerTaskLogWriteEntry>();
        var writer = new Mock<IDeploymentLogWriter>();
        writer.Setup(w => w.AddLogsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<ServerTaskLogWriteEntry>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyCollection<ServerTaskLogWriteEntry>, CancellationToken>((_, entries, _) =>
            {
                batchSizes.Add(entries.Count);
                captured.AddRange(entries);
            })
            .Returns(Task.CompletedTask);
        writer.Setup(w => w.GetLastLogSequenceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var logger = new DeploymentActivityLogger(writer.Object);
        logger.Initialize(new DeploymentTaskContext { ServerTaskId = 1 });

        var totalLines = DeploymentActivityLogger.MaxLogWriteBatchSize * 2 + 123;
        var lines = Enumerable.Range(1, totalLines).Select(i => $"line-{i}").ToList();

        await logger.HandleAsync(new ScriptOutputReceivedEvent(new DeploymentEventContext
        {
            StepDisplayOrder = 1,
            MachineName = "ssh-host",
            ActionSortOrder = 1,
            ScriptResult = new ScriptExecutionResult { LogLines = lines, OutputStreamed = false }
        }), CancellationToken.None);

        batchSizes.ShouldBe([DeploymentActivityLogger.MaxLogWriteBatchSize, DeploymentActivityLogger.MaxLogWriteBatchSize, 123]);
        captured.Count.ShouldBe(totalLines);
        captured.Select(e => e.SequenceNumber).ShouldBe(Enumerable.Range(1, totalLines).Select(i => (long)i));
    }
}
