using System.Diagnostics;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

public interface IPackageUploadStatusService : IScopedDependency
{
    /// <summary>The status of the ticket with this public id, when it was issued to <paramref name="userId"/>; null otherwise.</summary>
    Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct);

    /// <summary>
    /// Waits, up to the request's seconds, until the ticket's file is stored, its upload starts, fails or it expires (anything that changes its
    /// status), then answers its status; null when no ticket of <paramref name="userId"/> has the id.
    /// </summary>
    Task<PackageUploadTicketStatusDto> WaitAsync(WaitPackageUploadRequest request, int userId, CancellationToken ct);
}

/// <summary>
/// Polls the ticket's record, so a wait on any pod sees an upload on every pod: each poll is one short query and nothing is held open while it
/// sleeps (as the task progress wait).
/// </summary>
public sealed class PackageUploadStatusService(IPackageUploadTicketRecords records, PackageUploadStatusSetting setting) : IPackageUploadStatusService
{
    public Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct) => records.GetAsync(ticketId, userId, ct);

    public async Task<PackageUploadTicketStatusDto> WaitAsync(WaitPackageUploadRequest request, int userId, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(WaitSecondsOf(request));

        var baseline = await records.GetAsync(request.TicketId, userId, ct).ConfigureAwait(false);
        var latest = baseline;

        while (latest != null && !HasNews(baseline, latest) && clock.Elapsed < limit)
        {
            await Task.Delay(NextSleep(clock.Elapsed, limit), ct).ConfigureAwait(false);

            latest = await records.GetAsync(request.TicketId, userId, ct).ConfigureAwait(false);
        }

        return latest;
    }

    /// <summary>An outcome that will not change by waiting (stored, expired) is news at once; otherwise any change of state or of whether an upload runs.</summary>
    internal static bool HasNews(PackageUploadTicketStatusDto baseline, PackageUploadTicketStatusDto latest) => latest.State == PackageUploadTicketState.Uploaded || latest.IsExpired || latest.State != baseline.State || latest.IsUploading != baseline.IsUploading || !string.Equals(latest.Error, baseline.Error, StringComparison.Ordinal);

    internal static int WaitSecondsOf(WaitPackageUploadRequest request) => Math.Clamp(request.WaitSeconds, WaitPackageUploadRequest.MinWaitSeconds, WaitPackageUploadRequest.MaxWaitSeconds);

    private TimeSpan NextSleep(TimeSpan elapsed, TimeSpan limit) => TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(setting.PollIntervalMilliseconds, (limit - elapsed).TotalMilliseconds)));
}
