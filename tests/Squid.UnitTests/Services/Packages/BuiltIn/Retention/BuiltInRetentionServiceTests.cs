using System.IO;
using System.Linq;
using FluentValidation.TestHelper;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Validators.BuiltInPackages;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>The retention run: only spaces that turned it on, one failing version never stops the rest, and the job does nothing but dispatch.</summary>
public class BuiltInRetentionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 30, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Mock<IBuiltInFeedLocator> _feeds = new();
    private readonly Mock<IBuiltInPackageRemover> _remover = new();
    private readonly Mock<IBuiltInPackageDeletionService> _deletion = new();
    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();

    private BuiltInRetentionService Service() => new(_feeds.Object, _remover.Object, _deletion.Object, _repository.Object, _unitOfWork.Object, new FixedClock());

    private static BuiltInVersionRow Row(int id, string version, int daysOld) => new() { Id = id, PackageId = "Acme.Web", Version = version, PublishedDate = Now.AddDays(-daysOld), SizeBytes = 10 };

    private void Feeds(params ExternalFeed[] feeds) => _repository.Setup(r => r.QueryNoTracking<ExternalFeed>(It.IsAny<System.Linq.Expressions.Expression<Func<ExternalFeed, bool>>>())).Returns(feeds.AsQueryable().BuildMock());

    private static ExternalFeed Feed(int id, string properties) => new() { Id = id, SpaceId = id * 10, FeedType = BuiltInFeed.FeedType, Properties = properties };

    [Fact]
    public async Task Enforce_OnlyTouchesFeedsWhereRetentionIsTurnedOn()
    {
        Feeds(Feed(1, null), Feed(2, "{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"30\"}"), Feed(3, "{\"RetentionKeepForever\":\"true\"}"));
        _remover.Setup(r => r.ListVersionRowsAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([Row(1, "1.0.0", 100), Row(2, "2.0.0", 100)]);
        _deletion.Setup(d => d.TryDeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().EnforceAllAsync(CancellationToken.None);

        result.SpaceCount.ShouldBe(1);
        result.DeletedCount.ShouldBe(1);
        _remover.Verify(r => r.ListVersionRowsAsync(1, It.IsAny<CancellationToken>()), Times.Never);
        _remover.Verify(r => r.ListVersionRowsAsync(3, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Enforce_WhenOneVersionFails_TheRestAreStillDeleted_AndOnlySuccessesAreCounted()
    {
        Feeds(Feed(2, "{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"30\"}"));
        _remover.Setup(r => r.ListVersionRowsAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([Row(1, "1.0.0", 100), Row(2, "2.0.0", 100), Row(3, "3.0.0", 100), Row(4, "4.0.0", 100)]);
        _deletion.Setup(d => d.TryDeleteAsync(1, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("boom"));
        _deletion.Setup(d => d.TryDeleteAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _deletion.Setup(d => d.TryDeleteAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().EnforceAllAsync(CancellationToken.None);

        result.DeletedCount.ShouldBe(1);
        _deletion.Verify(d => d.TryDeleteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _deletion.Verify(d => d.TryDeleteAsync(2, It.IsAny<CancellationToken>()), Times.Once);
        _deletion.Verify(d => d.TryDeleteAsync(3, It.IsAny<CancellationToken>()), Times.Once);
        _deletion.Verify(d => d.TryDeleteAsync(4, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Enforce_WhenOneSpaceFails_TheOtherSpacesStillRun()
    {
        const string on = "{\"RetentionKeepForever\":\"false\",\"RetentionDays\":\"30\"}";

        Feeds(Feed(1, on), Feed(2, on));
        _remover.Setup(r => r.ListVersionRowsAsync(1, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db"));
        _remover.Setup(r => r.ListVersionRowsAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([Row(7, "1.0.0", 100), Row(8, "2.0.0", 100)]);
        _deletion.Setup(d => d.TryDeleteAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Service().EnforceAllAsync(CancellationToken.None);

        result.DeletedCount.ShouldBe(1);
    }

    [Fact]
    public async Task Preview_CountsWhatARunWouldDelete_WithoutDeletingAnything()
    {
        _feeds.Setup(f => f.GetAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(Feed(2, null));
        _remover.Setup(r => r.ListVersionRowsAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync([Row(1, "1.0.0", 100), Row(2, "2.0.0", 100), Row(3, "3.0.0", 1)]);

        var preview = await Service().PreviewAsync(7, 30, CancellationToken.None);

        preview.VersionCount.ShouldBe(2);
        preview.SizeBytes.ShouldBe(20);
        preview.PackageCount.ShouldBe(1);
        _deletion.Verify(d => d.TryDeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // === validation ===

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, -5, false)]
    [InlineData(false, 3651, false)]
    [InlineData(false, 1, true)]
    [InlineData(false, 3650, true)]
    [InlineData(true, null, true)]
    [InlineData(true, 30, true)]
    public void SetRetention_RequiresDaysBetween1And3650_UnlessKeepForever(bool keepForever, int? days, bool valid)
    {
        var result = new SetBuiltInRepositoryRetentionCommandValidator().TestValidate(new SetBuiltInRepositoryRetentionCommand { SpaceId = 1, KeepForever = keepForever, Days = days });

        result.IsValid.ShouldBe(valid);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(3650, true)]
    [InlineData(3651, false)]
    public void PreviewRetention_RequiresDaysBetween1And3650(int days, bool valid)
    {
        new PreviewBuiltInRepositoryRetentionRequestValidator().TestValidate(new PreviewBuiltInRepositoryRetentionRequest { SpaceId = 1, Days = days }).IsValid.ShouldBe(valid);
    }

    // === job ===

    [Fact]
    public async Task Job_OnlyDispatchesTheCommand_ThroughTheMediator()
    {
        var mediator = new Mock<Mediator.Net.IMediator>();
        mediator.Setup(m => m.SendAsync<EnforceBuiltInPackageRetentionCommand, EnforceBuiltInPackageRetentionResponse>(It.IsAny<EnforceBuiltInPackageRetentionCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(new EnforceBuiltInPackageRetentionResponse());
        var job = new BuiltInPackageRetentionRecurringJob(mediator.Object);

        await job.Execute();

        mediator.Verify(m => m.SendAsync<EnforceBuiltInPackageRetentionCommand, EnforceBuiltInPackageRetentionResponse>(It.IsAny<EnforceBuiltInPackageRetentionCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        job.JobId.ShouldBe("builtin-package-retention-enforcement");
        job.CronExpression.ShouldBe("0 4 * * *");
    }

    [Fact]
    public async Task Handler_DispatchesToTheService_AndReturnsItsCounts()
    {
        var service = new Mock<IBuiltInRetentionService>();
        service.Setup(s => s.EnforceAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new EnforceBuiltInPackageRetentionResponseData { SpaceCount = 2, DeletedCount = 5 });

        var ephemeral = new Mock<Squid.Core.Services.Packages.BuiltIn.Ephemeral.IBuiltInEphemeralPackageService>();
        ephemeral.Setup(e => e.ReleaseUnusedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(3);

        var handler = new Squid.Core.Handlers.CommandHandlers.BuiltInPackages.EnforceBuiltInPackageRetentionCommandHandler(service.Object, ephemeral.Object);
        var response = await handler.Handle(new Mock<Mediator.Net.Context.IReceiveContext<EnforceBuiltInPackageRetentionCommand>>().Object, CancellationToken.None);

        response.Data.DeletedCount.ShouldBe(5);
        response.Data.EphemeralReleasedCount.ShouldBe(3, "the daily run is also the backstop that removes ephemeral files nothing uses");
    }
}
