using System.Diagnostics;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// The upload wait polls the ticket's record: it answers at once for an outcome waiting cannot change (stored, expired), as soon as the status
/// changes (an upload starts, fails, or fails again with another reason), and otherwise when its seconds are up. A ticket of someone else is null.
/// </summary>
public class PackageUploadStatusServiceTests
{
    [Theory]
    [InlineData(PackageUploadTicketState.Pending, false, false, PackageUploadTicketState.Uploaded, false, false, true)]
    [InlineData(PackageUploadTicketState.Pending, false, false, PackageUploadTicketState.Pending, false, true, true)]
    [InlineData(PackageUploadTicketState.Pending, false, false, PackageUploadTicketState.Pending, true, false, true)]
    [InlineData(PackageUploadTicketState.Pending, true, false, PackageUploadTicketState.Failed, false, false, true)]
    [InlineData(PackageUploadTicketState.Pending, false, false, PackageUploadTicketState.Pending, false, false, false)]
    [InlineData(PackageUploadTicketState.Failed, false, false, PackageUploadTicketState.Failed, false, false, false)]
    public void WhatCountsAsNews(PackageUploadTicketState was, bool wasUploading, bool wasExpired, PackageUploadTicketState now, bool nowUploading, bool nowExpired, bool news)
    {
        var baseline = new PackageUploadTicketStatusDto { State = was, IsUploading = wasUploading, IsExpired = wasExpired };
        var latest = new PackageUploadTicketStatusDto { State = now, IsUploading = nowUploading, IsExpired = nowExpired };

        PackageUploadStatusService.HasNews(baseline, latest).ShouldBe(news);
    }

    [Fact]
    public void AnotherFailureReason_IsNews()
    {
        var baseline = new PackageUploadTicketStatusDto { State = PackageUploadTicketState.Failed, Error = "a" };

        PackageUploadStatusService.HasNews(baseline, new PackageUploadTicketStatusDto { State = PackageUploadTicketState.Failed, Error = "b" }).ShouldBeTrue();
    }

    [Fact]
    public async Task TheWait_AnswersAsSoonAsTheFileIsStored()
    {
        var records = new ScriptedRecords(Status(PackageUploadTicketState.Pending), Status(PackageUploadTicketState.Pending), Status(PackageUploadTicketState.Uploaded));

        var answered = await Service(records).WaitAsync(new WaitPackageUploadRequest { TicketId = "t1", WaitSeconds = 20 }, 7, CancellationToken.None);

        answered.State.ShouldBe(PackageUploadTicketState.Uploaded);
        records.Reads.ShouldBe(3);
    }

    [Fact]
    public async Task TheWait_EndsWhenItsSecondsAreUp_WithTheStatusAsItIs()
    {
        var clock = Stopwatch.StartNew();

        var answered = await Service(new ScriptedRecords(Status(PackageUploadTicketState.Pending))).WaitAsync(new WaitPackageUploadRequest { TicketId = "t1", WaitSeconds = 1 }, 7, CancellationToken.None);

        answered.State.ShouldBe(PackageUploadTicketState.Pending);
        clock.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnExpiredOrStoredTicket_IsAnsweredAtOnce()
    {
        var records = new ScriptedRecords(new PackageUploadTicketStatusDto { State = PackageUploadTicketState.Pending, IsExpired = true });

        await Service(records).WaitAsync(new WaitPackageUploadRequest { TicketId = "t1", WaitSeconds = 20 }, 7, CancellationToken.None);

        records.Reads.ShouldBe(1);
    }

    [Fact]
    public async Task SomeoneElsesTicket_IsNull() => (await Service(new ScriptedRecords()).WaitAsync(new WaitPackageUploadRequest { TicketId = "t1" }, 7, CancellationToken.None)).ShouldBeNull();

    [Theory]
    [InlineData(0, 1)]
    [InlineData(20, 20)]
    [InlineData(99, 25)]
    public void TheWaitSeconds_AreClamped(int asked, int used) => PackageUploadStatusService.WaitSecondsOf(new WaitPackageUploadRequest { WaitSeconds = asked }).ShouldBe(used);

    [Fact]
    public void TheDefaults_AreOneSecondPolls_AndFifteenMinutesPastExpiry() => (new PackageUploadStatusSetting().PollIntervalMilliseconds, new PackageUploadStatusSetting().InterruptedAfterExpiryMinutes).ShouldBe((1000, 15));

    private static PackageUploadStatusService Service(IPackageUploadTicketRecords records) => new(records, new PackageUploadStatusSetting { PollIntervalMilliseconds = 10 });

    private static PackageUploadTicketStatusDto Status(PackageUploadTicketState state) => new() { TicketId = "t1", State = state };

    // Answers each scripted status once, then the last one again; none at all when no status is scripted (not the caller's ticket).
    private sealed class ScriptedRecords(params PackageUploadTicketStatusDto[] statuses) : IPackageUploadTicketRecords
    {
        public int Reads { get; private set; }

        public Task RecordIssuedAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => Task.CompletedTask;

        public Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct)
        {
            Reads++;

            return Task.FromResult(statuses.Length == 0 ? null : statuses[Math.Min(Reads, statuses.Length) - 1]);
        }
    }
}
