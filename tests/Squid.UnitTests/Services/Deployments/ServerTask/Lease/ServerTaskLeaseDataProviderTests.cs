using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Query;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask.Lease;

public class ServerTaskLeaseDataProviderTests
{
    [Fact]
    public async Task ReleaseStaleClaimAsync_MatchesOnlyOwnedRunningTask_AndBackdatesLeaseRenewedAtByStaleWindow()
    {
        var repository = new Mock<IRepository>();
        Expression<Func<ServerTaskEntity, bool>> capturedPredicate = null;
        Expression<Func<SetPropertyCalls<ServerTaskEntity>, SetPropertyCalls<ServerTaskEntity>>> capturedUpdate = null;

        repository.Setup(r => r.ExecuteUpdateAsync(
                It.IsAny<Expression<Func<ServerTaskEntity, bool>>>(),
                It.IsAny<Expression<Func<SetPropertyCalls<ServerTaskEntity>, SetPropertyCalls<ServerTaskEntity>>>>(),
                It.IsAny<CancellationToken>()))
            .Callback<Expression<Func<ServerTaskEntity, bool>>, Expression<Func<SetPropertyCalls<ServerTaskEntity>, SetPropertyCalls<ServerTaskEntity>>>, CancellationToken>(
                (predicate, update, _) =>
                {
                    capturedPredicate = predicate;
                    capturedUpdate = update;
                })
            .ReturnsAsync(1);

        var staleAfter = TimeSpan.FromMinutes(5);
        var provider = new ServerTaskLeaseDataProvider(repository.Object);

        var rows = await provider.ReleaseStaleClaimAsync(42, "reaper-owner", staleAfter, CancellationToken.None);

        rows.ShouldBe(1);
        capturedPredicate.ShouldNotBeNull();
        capturedUpdate.ShouldNotBeNull();

        var matches = capturedPredicate.Compile();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Executing }).ShouldBeTrue();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Cancelling }).ShouldBeTrue();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "other-node", State = TaskState.Executing }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = null, State = TaskState.Executing }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 99, LeaseOwner = "reaper-owner", State = TaskState.Executing }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Paused }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Cancelled }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Failed }).ShouldBeFalse();
        matches(new ServerTaskEntity { Id = 42, LeaseOwner = "reaper-owner", State = TaskState.Success }).ShouldBeFalse();

        // Verify the SetProperty call backdates LeaseRenewedAt by staleAfter so the row is immediately takeable.
        var setCall = capturedUpdate.Body.ShouldBeAssignableTo<MethodCallExpression>();
        setCall.ShouldNotBeNull();
        setCall.Method.Name.ShouldBe(nameof(SetPropertyCalls<ServerTaskEntity>.SetProperty));
        var valueLambda = (LambdaExpression)setCall.Arguments[1];
        var computeRenewedAt = (Func<ServerTaskEntity, DateTimeOffset?>)valueLambda.Compile();
        var before = DateTimeOffset.UtcNow;
        var backdated = computeRenewedAt(new ServerTaskEntity());
        var after = DateTimeOffset.UtcNow;

        backdated.ShouldNotBeNull();
        backdated.Value.ShouldBeGreaterThanOrEqualTo(before - staleAfter - TimeSpan.FromSeconds(1));
        backdated.Value.ShouldBeLessThanOrEqualTo(after - staleAfter + TimeSpan.FromSeconds(1));

        var takeable = ServerTaskLeaseDataProvider.Takeable(42, "next-reaper", staleAfter, includeOwn: false).Compile();
        takeable(new ServerTaskEntity
        {
            Id = 42,
            State = TaskState.Cancelling,
            LeaseOwner = "reaper-owner",
            LeaseRenewedAt = backdated
        }).ShouldBeTrue();
    }
}
