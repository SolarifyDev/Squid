using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Platform;

namespace Squid.Tentacle.ScriptExecution.V2;

/// <summary>What the agent remembers about a ticket after its workspace was released.</summary>
public sealed record ScriptTombstone(string TicketId, ScriptStateV2 State, int ExitCode, DateTimeOffset CompletedAt);

internal sealed record PodStopObservation(string Name, string Uid, string ResourceVersion);

internal sealed record WindowsJobOwner(string Epoch, int ProcessId, DateTimeOffset? ProcessStartedAt);

/// <summary>
/// Durable, bounded memory of tickets that <c>CompleteScript</c> already released, so a repeated V2
/// Complete answers <c>AlreadyCompleted</c> instead of looking like an unknown ticket.
///
/// <para><b>Storage</b>: one tiny JSON file (~150 bytes) per ticket in a dedicated directory next to the
/// workspaces it supplements (the temp root for the local backend, the workspace volume for the pod backend),
/// so it survives an agent restart exactly as long as the workspace state it replaces would have. The
/// directory name deliberately does not match the <c>squid-tentacle-*</c> orphan-workspace glob, and the pod
/// monitor skips it by name.</para>
///
/// <para><b>Bounds</b>: entries expire after <see cref="DefaultRetention"/> and the directory never holds
/// more than <see cref="DefaultMaxEntries"/> files (oldest evicted first), so worst case is about 1.5 MB.
/// Pruning runs on writes at most every <see cref="PruneInterval"/>, never on the hot read path.</para>
/// </summary>
public sealed class ScriptTombstoneStore
{
    public const string LocalDirectoryName = "squid-script-tombstones";
    public const string WorkspaceDirectoryName = ".squid-script-tombstones";

    public static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(24);
    public static readonly TimeSpan DefaultMarkerRetention = TimeSpan.FromDays(7);
    public const int DefaultMaxEntries = 10_000;
    public static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PodStopRetention = TimeSpan.FromHours(24);

    private static readonly Regex TicketIdWhitelist = new(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly HashSet<string> LocalMarkerSuffixes = new(StringComparer.Ordinal)
    {
        LocalExitReceiptSuffix,
        ".local-exited",
        ".stopped",
        ".stopped-known",
        ".local-tree-stopped",
        ".local-group-stopped",
        ".start-fenced",
        WindowsJobOwnerSuffix
    };

    private static readonly HashSet<string> PodMarkerSuffixes = new(StringComparer.Ordinal)
    {
        ".pod-activation-name",
        ".pod-activate",
        ".pod-blocked",
        ".stopped",
        ".stopped-known",
        ".start-fenced"
    };

    private readonly string _directory;
    private readonly TimeSpan _retention;
    private readonly TimeSpan _markerRetention;
    private readonly int _maxEntries;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _pruneLock = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public ScriptTombstoneStore(string directory, TimeSpan? retention = null, int? maxEntries = null, Func<DateTimeOffset>? clock = null, TimeSpan? markerRetention = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _retention = retention is { } r && r > TimeSpan.Zero ? r : DefaultRetention;
        _markerRetention = markerRetention is { } mr && mr > TimeSpan.Zero ? mr : DefaultMarkerRetention;
        _maxEntries = maxEntries is { } m && m > 0 ? m : DefaultMaxEntries;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static ScriptTombstoneStore ForTempRoot() => new(Path.Combine(Path.GetTempPath(), LocalDirectoryName));

    public static ScriptTombstoneStore ForWorkspace(string workspacePath) => new(Path.Combine(workspacePath, WorkspaceDirectoryName));

    internal static bool IsValidTicketId(string? ticketId) => ticketId != null && TicketIdWhitelist.IsMatch(ticketId);

    public void Write(ScriptTombstone tombstone) => TryWrite(tombstone);

    // A stop acknowledgement fences a Start independently of the result cache's
    // eviction policy. V1 and V2 share the durable markers.
    public bool IsStartFenced(string ticketId) => HasMarker(ticketId, ".stopped") || HasKnownTicketStop(ticketId);

    public bool HasKnownTicketStop(string ticketId) => HasMarker(ticketId, ".stopped-known");

    internal bool HasKnownLocalTicketStop(string ticketId)
        => HasMarker(ticketId, ".local-tree-stopped")
            || (OperatingSystem.IsWindows() && HasKnownTicketStop(ticketId));

    internal bool HasUnverifiedLocalGroupStop(string ticketId)
        => HasMarker(ticketId, ".local-group-stopped");

    internal void FenceLocalStart(string ticketId, bool knownStop, bool unverifiedGroupStop = false)
    {
        FenceStart(ticketId);
        if (knownStop) WriteMarker(ticketId, ".local-tree-stopped");
        else if (unverifiedGroupStop) WriteMarker(ticketId, ".local-group-stopped");
    }

    // Process-scoped: a fresh Agent after an upgrade/replacement cannot attest
    // that its predecessor never launched a ticket.
    internal static string StopFenceEpoch { get; } = Guid.NewGuid().ToString("N");

    internal string? ReadConfirmedStartFence(string ticketId)
    {
        if (!HasMarker(ticketId, ".start-fenced")) return null;

        try
        {
            var epoch = File.ReadAllText(Path.Combine(_directory, ticketId + ".start-fenced"));
            return Guid.TryParseExact(epoch, "N", out _) ? epoch : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void ConfirmStartFence(string ticketId)
    {
        // A legacy .stopped marker may have come from a root-only check.
        FenceStart(ticketId);
        AtomicFileWriter.WriteAllText(Path.Combine(_directory, ticketId + ".start-fenced"), StopFenceEpoch);
    }

    public bool HasLaunchIntent(string ticketId) => HasMarker(ticketId, ".active");

    public void RecordLaunchIntent(string ticketId) => WriteMarker(ticketId, ".active");

    internal void RecordPodActivationName(string ticketId, string name)
    {
        if (!IsValidTicketId(ticketId)) throw new ArgumentException("Invalid script ticket.", nameof(ticketId));
        var path = Path.Combine(_directory, ticketId + ".pod-activation-name");
        Directory.CreateDirectory(_directory);
        using var receipt = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        receipt.Write(System.Text.Encoding.ASCII.GetBytes(name));
        receipt.Flush(flushToDisk: true);
    }

    internal string? ReadPodActivationName(string ticketId)
    {
        if (!HasMarker(ticketId, ".pod-activation-name")) return null;
        try
        {
            var name = File.ReadAllText(Path.Combine(_directory, ticketId + ".pod-activation-name"));
            return IsValidTicketId(name) ? name : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal bool HasPodActivationIntent(string ticketId) => HasMarker(ticketId, ".pod-activate");
    internal bool IsPodActivationBlocked(string ticketId) => HasMarker(ticketId, ".pod-blocked");

    internal void RecordPodActivationIntent(string ticketId) => WriteMarker(ticketId, ".pod-activate");
    internal void BlockPodActivation(string ticketId) => WriteMarker(ticketId, ".pod-blocked");

    internal PendingPodTimeout? ReadPendingPodTimeout(string ticketId)
    {
        if (!HasMarker(ticketId, ".pod-timeout")) return null;

        try
        {
            return JsonSerializer.Deserialize<PendingPodTimeout>(File.ReadAllText(Path.Combine(_directory, ticketId + ".pod-timeout")), JsonOptions)
                ?? throw new IOException("Missing pending pod timeout.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RecordPendingPodTimeout(string ticketId, PendingPodTimeout timeout)
    {
        if (!IsValidTicketId(ticketId)) throw new ArgumentException("Invalid script ticket.", nameof(ticketId));
        AtomicFileWriter.WriteAllText(Path.Combine(_directory, ticketId + ".pod-timeout"), JsonSerializer.Serialize(timeout, JsonOptions));
    }

    internal void ClearPendingPodTimeout(string ticketId)
    {
        if (!IsValidTicketId(ticketId) || !Directory.Exists(_directory)) return;

        var path = Path.Combine(_directory, ticketId + ".pod-timeout");
        if (File.Exists(path)) File.Delete(path);
    }

    private const string LocalExitReceiptSuffix = ".local-tree-exited";
    private const string WindowsJobOwnerSuffix = ".windows-job-owner";

    internal string LocalExitReceiptPath(string ticketId) => IsValidTicketId(ticketId)
        ? Path.Combine(_directory, ticketId + LocalExitReceiptSuffix)
        : throw new ArgumentException("Invalid script ticket.", nameof(ticketId));

    internal void RecordLocalProcessGroupExit(string ticketId) => WriteMarker(ticketId, LocalExitReceiptSuffix);

    internal bool HasLocalProcessGroupExit(string ticketId)
        => HasMarker(ticketId, LocalExitReceiptSuffix)
            || (OperatingSystem.IsWindows() && HasMarker(ticketId, ".local-exited"));

    internal void ClearLocalProcessGroupExit(string ticketId)
    {
        if (IsValidTicketId(ticketId) && Directory.Exists(_directory))
        {
            File.Delete(LocalExitReceiptPath(ticketId));
            if (OperatingSystem.IsWindows()) File.Delete(Path.Combine(_directory, ticketId + ".local-exited"));
        }
    }

    internal void RecordWindowsJobOwner(string ticketId, string epoch, int processId, DateTimeOffset? processStartedAt)
    {
        if (!IsValidTicketId(ticketId)) throw new ArgumentException("Invalid script ticket.", nameof(ticketId));
        var path = Path.Combine(_directory, ticketId + WindowsJobOwnerSuffix);
        AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(new WindowsJobOwner(epoch, processId, processStartedAt), JsonOptions));
    }

    internal WindowsJobOwner? ReadWindowsJobOwner(string ticketId)
    {
        if (!HasMarker(ticketId, WindowsJobOwnerSuffix)) return null;

        try
        {
            var owner = JsonSerializer.Deserialize<WindowsJobOwner>(
                File.ReadAllText(Path.Combine(_directory, ticketId + WindowsJobOwnerSuffix)), JsonOptions);
            return owner != null && Guid.TryParseExact(owner.Epoch, "N", out _) && owner.ProcessId > 0 ? owner : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal void ClearWindowsJobOwner(string ticketId)
    {
        if (IsValidTicketId(ticketId) && Directory.Exists(_directory))
            File.Delete(Path.Combine(_directory, ticketId + WindowsJobOwnerSuffix));
    }

    public void ClearLaunchIntent(string ticketId, bool preserveLocalExitProof = false)
    {
        if (TicketIdWhitelist.IsMatch(ticketId) && Directory.Exists(_directory))
        {
            File.Delete(Path.Combine(_directory, ticketId + ".active"));
            ClearWindowsJobOwner(ticketId);
            if (!preserveLocalExitProof) ClearLocalProcessGroupExit(ticketId);
        }
    }

    internal PodStopObservation[] ReadPodStopObservations(string ticketId)
    {
        var path = PodStopPath(ticketId);
        PodStopObservation[] legacy = [];
        if (File.Exists(path))
        {
            try
            {
                legacy = JsonSerializer.Deserialize<PodStopObservation[]>(File.ReadAllText(path), JsonOptions)
                    ?? throw new IOException("Missing pod stop observations.");
            }
            catch (FileNotFoundException)
            {
                legacy = [];
            }
        }

        if (!Directory.Exists(_directory)) return legacy;

        var observed = new List<PodStopObservation>();
        foreach (var file in Directory.EnumerateFiles(_directory, ticketId + ".pod-observed-*")
                     .Where(file => !file.EndsWith(".tmp", StringComparison.Ordinal)))
        {
            try
            {
                observed.Add(JsonSerializer.Deserialize<PodStopObservation>(File.ReadAllText(file), JsonOptions)
                    ?? throw new IOException("Missing pod stop observation."));
            }
            catch (FileNotFoundException)
            {
                // Pruned concurrently between enumeration and read.
            }
        }

        return observed.Concat(legacy).DistinctBy(observation => observation.Uid).ToArray();
    }

    internal void RecordPodObservation(string ticketId, PodStopObservation observation)
    {
        var path = PodEvidencePath(ticketId, observation.Uid, ".pod-observed-");
        AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(observation, JsonOptions));
    }

    // A separate, monotonic receipt, shared by Complete, the monitor and Cancel.
    internal void RecordPodExit(string ticketId, string uid) => WriteMarker(ticketId, PodExitSuffix(uid));
    internal bool HasPodExit(string ticketId, string uid) => HasMarker(ticketId, PodExitSuffix(uid));

    private static string PodExitSuffix(string uid) => IsValidTicketId(uid)
        ? ".pod-exited-" + uid
        : throw new ArgumentException("Invalid Pod UID.", nameof(uid));

    private string PodEvidencePath(string ticketId, string uid, string suffix)
        => IsValidTicketId(ticketId) && IsValidTicketId(uid)
            ? Path.Combine(_directory, ticketId + suffix + uid)
            : throw new ArgumentException("Invalid script ticket or Pod UID.");

    /// <summary>
    /// Prunes only settled Pod stop evidence, after a separate late-request window. A live Pod,
    /// launch intent or pending timeout still needs its UID receipts regardless of age or count.
    /// Observations are removed before exit receipts so an interrupted sweep leaves usable proof.
    /// </summary>
    internal int PrunePodStopEvidence(IReadOnlySet<string> protectedTickets)
    {
        if (!Directory.Exists(_directory)) return 0;

        var cutoff = (_clock() - PodStopRetention).UtcDateTime;
        var removed = 0;
        var groups = new DirectoryInfo(_directory).EnumerateFiles("*.pod-*")
            .Where(file => IsPodEvidenceFile(file.Name))
            .GroupBy(file => file.Name[..file.Name.IndexOf('.')]);

        foreach (var group in groups)
        {
            var ticketId = group.Key;
            if (protectedTickets.Contains(ticketId) || HasLaunchIntent(ticketId) || HasMarker(ticketId, ".pod-timeout")
                || group.Any(file => file.LastWriteTimeUtc >= cutoff)) continue;

            try
            {
                if (!HasKnownTicketStop(ticketId)
                    && ReadPodStopObservations(ticketId).Any(observation => !HasPodExit(ticketId, observation.Uid))) continue;

                var files = group.ToArray();
                var allObservationsRemoved = true;
                foreach (var file in files.Where(file => !IsPodExitFile(file.Name)))
                {
                    if (TryDelete(file)) removed++;
                    else allObservationsRemoved = false;
                }

                if (allObservationsRemoved) removed += files.Where(file => IsPodExitFile(file.Name)).Count(TryDelete);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Could not prune Pod stop evidence for ticket {TicketId}", ticketId);
            }
        }

        removed += PruneSettledMarkers(PodMarkerSuffixes, protectedTickets);

        return removed;
    }

    private static bool IsPodExitFile(string name) => name.Contains(".pod-exited-", StringComparison.Ordinal);

    private static bool IsPodEvidenceFile(string name)
    {
        var separator = name.IndexOf('.');
        if (separator < 0 || !IsValidTicketId(name[..separator])) return false;

        var suffix = name[separator..];
        return suffix == ".pod-stop"
            || (suffix.StartsWith(".pod-observed-", StringComparison.Ordinal) && IsValidTicketId(suffix[14..]))
            || (suffix.StartsWith(".pod-exited-", StringComparison.Ordinal) && IsValidTicketId(suffix[12..]));
    }

    private string PodStopPath(string ticketId) => TicketIdWhitelist.IsMatch(ticketId)
        ? Path.Combine(_directory, ticketId + ".pod-stop")
        : throw new ArgumentException("Invalid script ticket.", nameof(ticketId));

    private bool HasMarker(string ticketId, string suffix)
    {
        if (!TicketIdWhitelist.IsMatch(ticketId)) return false;

        try
        {
            File.GetAttributes(Path.Combine(_directory, ticketId + suffix));
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public void FenceStart(string ticketId, bool knownTicket = false)
    {
        // Keep the original marker so the start fence also survives an agent rollback.
        WriteMarker(ticketId, ".stopped");
        if (knownTicket) WriteMarker(ticketId, ".stopped-known");
    }

    private void WriteMarker(string ticketId, string suffix)
    {
        if (!TicketIdWhitelist.IsMatch(ticketId))
            throw new ArgumentException("Invalid script ticket.", nameof(ticketId));

        Directory.CreateDirectory(_directory);
        using var marker = new FileStream(Path.Combine(_directory, ticketId + suffix), FileMode.OpenOrCreate, FileAccess.Write);
        marker.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Writes the tombstone and reports whether it is durably on disk. Callers that are about to release the
    /// workspace state it replaces must keep that state when this returns false, otherwise a crash leaves nothing
    /// that records the result and a resume re-runs the script.
    /// </summary>
    public bool TryWrite(ScriptTombstone tombstone)
    {
        if (!TicketIdValidator.IsValid(tombstone.TicketId)) return false;

        try
        {
            Directory.CreateDirectory(_directory);
            WriteAtomically(tombstone);
            PruneIfDue();

            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to write completion tombstone for ticket {TicketId}; keeping its recorded state so the result is not lost", tombstone.TicketId);

            return false;
        }
    }

    public ScriptTombstone? TryRead(string ticketId)
    {
        if (!TicketIdValidator.IsValid(ticketId)) return null;

        var path = PathFor(ticketId);

        try
        {
            if (!File.Exists(path)) return null;

            var tombstone = JsonSerializer.Deserialize<ScriptTombstone>(File.ReadAllText(path), JsonOptions);

            return tombstone != null && !IsExpired(tombstone) ? tombstone : null;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Unreadable completion tombstone for ticket {TicketId}; treating as absent", ticketId);
            return null;
        }
    }

    /// <summary>Removes expired entries, then the oldest beyond the cap, plus expired settled local markers. Returns how many files were deleted.</summary>
    public int Prune() => Prune(protectedTickets: null);

    /// <summary>Removes expired entries, the oldest beyond the cap, and expired settled local markers for tickets not in <paramref name="protectedTickets"/>.</summary>
    public int Prune(IReadOnlySet<string>? protectedTickets)
    {
        if (!Directory.Exists(_directory)) return 0;

        var removed = PruneTombstonesOnly();
        removed += PruneSettledMarkers(LocalMarkerSuffixes, protectedTickets);

        return removed;
    }

    private int PruneTombstonesOnly()
    {
        if (!Directory.Exists(_directory)) return 0;

        var files = new DirectoryInfo(_directory).GetFiles("*.json").OrderBy(f => f.LastWriteTimeUtc).ToList();
        var cutoff = _clock() - _retention;
        var doomed = files.Where(f => f.LastWriteTimeUtc < cutoff.UtcDateTime).ToList();
        var survivors = files.Except(doomed).ToList();

        doomed.AddRange(survivors.Take(Math.Max(0, survivors.Count - _maxEntries)));

        return doomed.Count(TryDelete);
    }

    private int PruneSettledMarkers(HashSet<string> targetSuffixes, IReadOnlySet<string>? protectedTickets)
    {
        if (!Directory.Exists(_directory)) return 0;

        var cutoff = (_clock() - _markerRetention).UtcDateTime;
        var allFiles = new DirectoryInfo(_directory).EnumerateFiles().ToList();

        var ticketsWithPodEvidence = new HashSet<string>(StringComparer.Ordinal);
        var candidateGroups = new Dictionary<string, List<FileInfo>>(StringComparer.Ordinal);

        foreach (var file in allFiles)
        {
            if (!TryParseMarkerFile(file.Name, out var ticketId, out var suffix)) continue;

            if (IsPodEvidenceFile(file.Name))
            {
                ticketsWithPodEvidence.Add(ticketId);
                continue;
            }

            if (!targetSuffixes.Contains(suffix)) continue;

            if (!candidateGroups.TryGetValue(ticketId, out var list))
            {
                list = new List<FileInfo>();
                candidateGroups[ticketId] = list;
            }

            list.Add(file);
        }

        var removed = 0;
        foreach (var (ticketId, files) in candidateGroups)
        {
            if ((protectedTickets != null && protectedTickets.Contains(ticketId))
                || HasLaunchIntent(ticketId)
                || HasMarker(ticketId, ".pod-timeout")
                || ticketsWithPodEvidence.Contains(ticketId)
                || files.Any(file => file.LastWriteTimeUtc >= cutoff))
                continue;

            foreach (var file in files)
            {
                if (TryDelete(file)) removed++;
            }
        }

        return removed;
    }

    private static bool TryParseMarkerFile(string fileName, out string ticketId, out string suffix)
    {
        ticketId = string.Empty;
        suffix = string.Empty;

        var separator = fileName.IndexOf('.');
        if (separator <= 0) return false;

        var candidate = fileName[..separator];
        if (!IsValidTicketId(candidate)) return false;

        ticketId = candidate;
        suffix = fileName[separator..];
        return true;
    }

    private void WriteAtomically(ScriptTombstone tombstone)
    {
        var path = PathFor(tombstone.TicketId);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";

        File.WriteAllText(temp, JsonSerializer.Serialize(tombstone, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private void PruneIfDue()
    {
        lock (_pruneLock)
        {
            if (_clock() - _lastPrune < PruneInterval) return;

            _lastPrune = _clock();
        }

        PruneTombstonesOnly();
    }

    private string PathFor(string ticketId) => Path.Combine(_directory, ticketId + ".json");

    private bool IsExpired(ScriptTombstone tombstone) => _clock() - tombstone.CompletedAt > _retention;

    private static bool TryDelete(FileInfo file)
    {
        try { file.Delete(); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
