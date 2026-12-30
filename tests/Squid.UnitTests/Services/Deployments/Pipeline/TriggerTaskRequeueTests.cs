using System;
using System.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Squid.Core.Services.DeploymentExecution;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

public class TriggerTaskRequeueTests
{
    [Fact]
    public void LegacyTwoArgumentSignature_IsPreservedForExistingHangfireJobs()
    {
        var job = Job.FromExpression<IDeploymentTaskExecutor>(e => e.ProcessAsync(1, CancellationToken.None));
        var filters = new JobFilterAttributeFilterProvider().GetFilters(job);
        var retry = filters.Select(f => f.Instance).OfType<DeploymentRequeueRetryAttribute>().Single();

        job.Args.Count.ShouldBe(2);
        retry.Attempts.ShouldBe(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Consumer_RetriesOnlyRequeueUnavailableFailuresWithABoundedHangfireFilter(bool resume)
    {
        var job = Job.FromExpression<IDeploymentTaskExecutor>(e => e.ProcessAsync(1, CancellationToken.None, resume));
        var filters = new JobFilterAttributeFilterProvider().GetFilters(job);
        var retry = filters.Select(f => f.Instance).OfType<DeploymentRequeueRetryAttribute>().Single();

        retry.Attempts.ShouldBe(3);

        var requeueContext = CreateElectContext(job, new DeploymentRequeueUnavailableException("queue down"), retryCount: 0);
        retry.OnStateElection(requeueContext);
        requeueContext.CandidateState.ShouldBeOfType<ScheduledState>();

        var exhaustedContext = CreateElectContext(job, new DeploymentRequeueUnavailableException("queue down"), retryCount: 3);
        retry.OnStateElection(exhaustedContext);
        exhaustedContext.CandidateState.ShouldBeOfType<FailedState>();

        var terminalFailureContext = CreateElectContext(job, new InvalidOperationException("step failed"), retryCount: 0);
        retry.OnStateElection(terminalFailureContext);
        terminalFailureContext.CandidateState.ShouldBeOfType<FailedState>();
    }

    private static ElectStateContext CreateElectContext(Job job, Exception exception, int retryCount)
    {
        var connection = new Mock<IStorageConnection>();
        connection.Setup(c => c.GetJobParameter("job-1", "RetryCount")).Returns(retryCount.ToString());
        var transaction = new Mock<IWriteOnlyTransaction>();
        var storage = new Mock<JobStorage>();
        var bgJob = new BackgroundJob("job-1", job, DateTime.UtcNow);
        var applyContext = new ApplyStateContext(storage.Object, connection.Object, transaction.Object, bgJob, new FailedState(exception), "Processing");

        return new ElectStateContext(applyContext);
    }
}
