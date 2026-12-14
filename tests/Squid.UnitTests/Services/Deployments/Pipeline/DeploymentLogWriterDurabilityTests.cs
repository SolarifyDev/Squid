using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums.Deployments;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

public class DeploymentLogWriterDurabilityTests
{
    private static DbContextOptions<SquidDbContext> CreateOptions(params IInterceptor[] interceptors)
        => new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(interceptors)
            .Options;

    [Fact]
    public async Task SingleWrite_IsVisibleAfterTheCallReturns()
    {
        var options = CreateOptions();
        var writer = new DeploymentLogWriter(options);
        var timestamp = DateTimeOffset.UtcNow;
        await writer.AddLogAsync(42, 7, ServerTaskLogCategory.Warning, "log", "local", 99, timestamp);

        await using var db = new SquidDbContext(options);
        var log = await db.Set<ServerTaskLog>().SingleAsync();
        log.ServerTaskId.ShouldBe(42);
        log.SequenceNumber.ShouldBe(7);
        log.Category.ShouldBe(ServerTaskLogCategory.Warning);
        log.MessageText.ShouldBe("log");
        log.Source.ShouldBe("local");
        log.ActivityNodeId.ShouldBe(99);
        log.OccurredAt.ShouldBe(timestamp);
    }

    [Fact]
    public async Task ConcurrentBatches_AllAcknowledgedEntriesAreVisible()
    {
        const int batchSize = 300;
        const int batches = 30;
        var options = CreateOptions();
        var writer = new DeploymentLogWriter(options);
        await Task.WhenAll(Enumerable.Range(0, batches).Select(b => writer.AddLogsAsync(42,
            Enumerable.Range(b * batchSize, batchSize).Select(i => new ServerTaskLogWriteEntry
            {
                SequenceNumber = i,
                Category = ServerTaskLogCategory.Info,
                MessageText = $"line {i}",
                Source = "agent",
                Detail = "detail"
            }).ToArray())));

        await using var db = new SquidDbContext(options);
        var logs = await db.Set<ServerTaskLog>().OrderBy(l => l.SequenceNumber).ToListAsync();
        logs.Select(l => l.SequenceNumber).ShouldBe(Enumerable.Range(0, batchSize * batches).Select(i => (long)i));
        logs[0].Detail.ShouldBe("detail");
    }

    [Fact]
    public async Task FailedCommit_IsReportedToTheCaller()
    {
        var options = CreateOptions(new FailingSave());
        var writer = new DeploymentLogWriter(options);

        await Should.ThrowAsync<DbUpdateException>(() => writer.AddLogAsync(1, 1, ServerTaskLogCategory.Info, "log", "test"));

        await using var db = new SquidDbContext(options);
        (await db.Set<ServerTaskLog>().CountAsync()).ShouldBe(0);
    }

    private sealed class FailingSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => throw new DbUpdateException("Database write failed.");
    }
}
