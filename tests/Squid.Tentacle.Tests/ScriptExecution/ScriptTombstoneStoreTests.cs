using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>Fidelity tier: HIGH — real files in a real temp directory; only the clock is injected.</summary>
public class ScriptTombstoneStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"squid-tombstone-test-{Guid.NewGuid():N}");
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    [Fact]
    public void WriteThenRead_RoundTrips_AndSurvivesANewStoreInstance()
    {
        NewStore().Write(Tombstone("t1", -1));

        var read = NewStore().TryRead("t1");

        read.ShouldNotBeNull();
        read.State.ShouldBe(ScriptStateV2.Completed);
        read.ExitCode.ShouldBe(-1);
    }

    [Fact]
    public void Write_Twice_ReplacesAtomically()
    {
        var store = NewStore();

        store.Write(Tombstone("t1", 1));
        store.Write(Tombstone("t1", 2));

        store.TryRead("t1")!.ExitCode.ShouldBe(2);
        Directory.GetFiles(_dir).Length.ShouldBe(1, "no temp files may be left behind");
    }

    [Fact]
    public void TryRead_AfterRetention_IsAbsent()
    {
        var store = NewStore(retention: TimeSpan.FromHours(1));
        store.Write(Tombstone("t1", 0));

        _now += TimeSpan.FromMinutes(59);
        store.TryRead("t1").ShouldNotBeNull();

        _now += TimeSpan.FromMinutes(2);
        store.TryRead("t1").ShouldBeNull();
    }

    [Fact]
    public void Prune_RemovesExpiredFiles_AndKeepsFreshOnes()
    {
        var store = NewStore(retention: TimeSpan.FromHours(1));
        store.Write(Tombstone("old", 0));
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "old.json"), _now.UtcDateTime - TimeSpan.FromHours(2));
        store.Write(Tombstone("fresh", 0));

        var removed = store.Prune();

        removed.ShouldBe(1);
        File.Exists(Path.Combine(_dir, "old.json")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir, "fresh.json")).ShouldBeTrue();
    }

    [Fact]
    public void Prune_BeyondMaxEntries_EvictsOldestFirst()
    {
        var store = NewStore(maxEntries: 3);

        for (var i = 0; i < 5; i++)
        {
            store.Write(Tombstone($"t{i}", i));
            File.SetLastWriteTimeUtc(Path.Combine(_dir, $"t{i}.json"), _now.UtcDateTime - TimeSpan.FromMinutes(10 - i));
        }

        store.Prune().ShouldBe(2);

        Directory.GetFiles(_dir, "*.json").Select(Path.GetFileNameWithoutExtension).OrderBy(n => n).ShouldBe(new[] { "t2", "t3", "t4" });
    }

    [Fact]
    public void WriteAfterPruneInterval_PrunesWithoutAnExplicitCall()
    {
        var store = NewStore(retention: TimeSpan.FromHours(1));
        store.Write(Tombstone("old", 0));
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "old.json"), _now.UtcDateTime - TimeSpan.FromHours(2));

        _now += ScriptTombstoneStore.PruneInterval + TimeSpan.FromSeconds(1);
        store.Write(Tombstone("new", 0));

        File.Exists(Path.Combine(_dir, "old.json")).ShouldBeFalse("a write past the prune interval must trigger cleanup so the directory stays bounded");
    }

    [Fact]
    public void PrunePodStopEvidence_RetainsLiveAndUnprovenPodReceipts()
    {
        var store = NewStore();
        store.RecordPodObservation("live", new PodStopObservation("pod-live", "uid-live", "1"));
        store.RecordPodExit("live", "uid-live");
        store.RecordPodObservation("unproven", new PodStopObservation("pod-unproven", "uid-unproven", "1"));
        store.RecordPodObservation("finished", new PodStopObservation("pod-finished", "uid-finished", "1"));
        store.RecordPodExit("finished", "uid-finished");
        _now += ScriptTombstoneStore.PodStopRetention + TimeSpan.FromMinutes(1);

        store.PrunePodStopEvidence(new HashSet<string> { "live" }).ShouldBe(2);

        store.ReadPodStopObservations("live").ShouldHaveSingleItem();
        store.HasPodExit("live", "uid-live").ShouldBeTrue();
        store.ReadPodStopObservations("unproven").ShouldHaveSingleItem();
        store.ReadPodStopObservations("finished").ShouldBeEmpty();
        store.HasPodExit("finished", "uid-finished").ShouldBeFalse();
    }

    [Fact]
    public void RepeatedPrune_CleansLegacyStopReceiptWithoutDeletingStartFence()
    {
        var store = NewStore();
        store.RecordPodObservation("finished", new PodStopObservation("pod-finished", "uid-finished", "1"));
        store.RecordPodExit("finished", "uid-finished");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "finished.pod-stop"), "[]");
        store.FenceStart("finished", knownTicket: true);
        _now += ScriptTombstoneStore.PodStopRetention + TimeSpan.FromMinutes(1);

        store.PrunePodStopEvidence(new HashSet<string>()).ShouldBe(3);
        store.PrunePodStopEvidence(new HashSet<string>()).ShouldBe(0);
        store.IsStartFenced("finished").ShouldBeTrue();
        store.HasKnownTicketStop("finished").ShouldBeTrue();
        File.Exists(Path.Combine(_dir, "finished.pod-stop")).ShouldBeFalse();
    }

    [Fact]
    public void DailyPrune_ReclaimsSettledBatchesButPreservesRecoveryEvidence()
    {
        var store = NewStore(maxEntries: 1);
        store.RecordLaunchIntent("launching");
        RecordStoppedPod("launching");
        store.RecordPendingPodTimeout("timeout", new PendingPodTimeout("uid", -1, "pending"));
        RecordStoppedPod("timeout");

        for (var day = 0; day < 10; day++)
        {
            for (var ticket = 0; ticket < 20; ticket++) RecordStoppedPod($"day-{day}-ticket-{ticket}");
            store.PrunePodStopEvidence(new HashSet<string>()).ShouldBe(day == 0 ? 0 : 40);
            Directory.GetFiles(_dir, "*.pod-observed-*").Length.ShouldBe(22);
            Directory.GetFiles(_dir, "*.pod-exited-*").Length.ShouldBe(22);
            _now += ScriptTombstoneStore.PodStopRetention + TimeSpan.FromSeconds(1);
        }

        store.PrunePodStopEvidence(new HashSet<string>()).ShouldBe(40);
        store.HasPodExit("launching", "uid").ShouldBeTrue();
        store.HasPodExit("timeout", "uid").ShouldBeTrue();

        void RecordStoppedPod(string ticketId)
        {
            store.RecordPodObservation(ticketId, new PodStopObservation("pod", "uid", "1"));
            store.RecordPodExit(ticketId, "uid");
            foreach (var path in Directory.GetFiles(_dir, $"{ticketId}.pod-*-uid"))
                File.SetLastWriteTimeUtc(path, _now.UtcDateTime);
        }
    }

    [Fact]
    public void Prune_RemovesExpiredLocalMarkers_AndPreservesFreshActiveAndProtectedTickets()
    {
        var store = NewStore();
        WriteAllLocalMarkers(store, "expired");
        WriteAllLocalMarkers(store, "active");
        store.RecordLaunchIntent("active");
        WriteAllLocalMarkers(store, "protected");

        _now += ScriptTombstoneStore.DefaultMarkerRetention + TimeSpan.FromMinutes(1);

        WriteAllLocalMarkers(store, "fresh");
        SetLastWriteTimeUtcForTicket("fresh", _now.UtcDateTime);

        var removed = store.Prune(new HashSet<string> { "protected" });

        removed.ShouldBe(8);
        foreach (var suffix in new[] { ".local-tree-exited", ".local-exited", ".stopped", ".stopped-known", ".local-tree-stopped", ".local-group-stopped", ".start-fenced", ".windows-job-owner" })
        {
            File.Exists(Path.Combine(_dir, "expired" + suffix)).ShouldBeFalse($"expired{suffix} must be pruned after TTL");
            File.Exists(Path.Combine(_dir, "active" + suffix)).ShouldBeTrue($"active{suffix} must be preserved while .active exists");
            File.Exists(Path.Combine(_dir, "protected" + suffix)).ShouldBeTrue($"protected{suffix} must be preserved while ticket is live");
            File.Exists(Path.Combine(_dir, "fresh" + suffix)).ShouldBeTrue($"fresh{suffix} must be preserved before TTL");
        }

        File.Exists(Path.Combine(_dir, "active.active")).ShouldBeTrue();
    }

    [Fact]
    public void PrunePodStopEvidence_RemovesExpiredPodLifecycleAndFenceMarkers_AndPreservesLiveActiveTimeoutUnprovenAndFresh()
    {
        var store = NewStore();
        WriteAllPodMarkers(store, "expired", includeSettledEvidence: true);
        WriteAllPodMarkers(store, "live", includeSettledEvidence: true);
        WriteAllPodMarkers(store, "active", includeSettledEvidence: true);
        store.RecordLaunchIntent("active");
        WriteAllPodMarkers(store, "timeout", includeSettledEvidence: true);
        store.RecordPendingPodTimeout("timeout", new PendingPodTimeout("uid-timeout", -1, "pending"));
        WriteAllPodMarkers(store, "unproven", includeSettledEvidence: false);
        store.RecordPodObservation("unproven", new PodStopObservation("pod-unproven", "uid-unproven", "1"));
        File.Delete(Path.Combine(_dir, "unproven.stopped-known"));

        _now += ScriptTombstoneStore.DefaultMarkerRetention + TimeSpan.FromMinutes(1);

        WriteAllPodMarkers(store, "fresh", includeSettledEvidence: true);
        SetLastWriteTimeUtcForTicket("fresh", _now.UtcDateTime);

        var removed = store.PrunePodStopEvidence(new HashSet<string> { "live" });

        // expired had 2 pod stop evidence files + 6 lifecycle/fence markers = 8 files.
        removed.ShouldBe(8);
        foreach (var suffix in new[] { ".pod-activation-name", ".pod-activate", ".pod-blocked", ".stopped", ".stopped-known", ".start-fenced" })
        {
            File.Exists(Path.Combine(_dir, "expired" + suffix)).ShouldBeFalse($"expired{suffix} must be pruned after marker TTL");
            File.Exists(Path.Combine(_dir, "live" + suffix)).ShouldBeTrue($"live{suffix} must be preserved for live tickets");
            File.Exists(Path.Combine(_dir, "active" + suffix)).ShouldBeTrue($"active{suffix} must be preserved while .active exists");
            File.Exists(Path.Combine(_dir, "timeout" + suffix)).ShouldBeTrue($"timeout{suffix} must be preserved while .pod-timeout exists");
            File.Exists(Path.Combine(_dir, "fresh" + suffix)).ShouldBeTrue($"fresh{suffix} must be preserved before marker TTL");
        }

        File.Exists(Path.Combine(_dir, "unproven.pod-activation-name")).ShouldBeTrue("tickets with unproven pod observations must keep their markers");
        File.Exists(Path.Combine(_dir, "unproven.stopped")).ShouldBeTrue();
    }

    private void WriteAllLocalMarkers(ScriptTombstoneStore store, string ticketId)
    {
        store.RecordLocalProcessGroupExit(ticketId);
        File.WriteAllText(Path.Combine(_dir, ticketId + ".local-exited"), string.Empty);
        store.FenceLocalStart(ticketId, knownStop: true);
        store.FenceLocalStart(ticketId, knownStop: false, unverifiedGroupStop: true);
        store.FenceStart(ticketId, knownTicket: true);
        store.ConfirmStartFence(ticketId);
        store.RecordWindowsJobOwner(ticketId, Guid.NewGuid().ToString("N"), 12345, _now);
    }

    private void WriteAllPodMarkers(ScriptTombstoneStore store, string ticketId, bool includeSettledEvidence)
    {
        store.RecordPodActivationName(ticketId, $"pod-{ticketId}");
        store.RecordPodActivationIntent(ticketId);
        store.BlockPodActivation(ticketId);
        store.FenceStart(ticketId, knownTicket: true);
        store.ConfirmStartFence(ticketId);
        if (includeSettledEvidence)
        {
            store.RecordPodObservation(ticketId, new PodStopObservation($"pod-{ticketId}", $"uid-{ticketId}", "1"));
            store.RecordPodExit(ticketId, $"uid-{ticketId}");
        }
    }

    private void SetLastWriteTimeUtcForTicket(string ticketId, DateTime utc)
    {
        foreach (var path in Directory.GetFiles(_dir, ticketId + ".*"))
            File.SetLastWriteTimeUtc(path, utc);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -1)]
    public void InvalidRetentionOrMaxEntries_FallBackToDefaults(int retentionHours, int maxEntries)
    {
        var store = new ScriptTombstoneStore(_dir, TimeSpan.FromHours(retentionHours), maxEntries, () => _now);
        store.Write(Tombstone("t1", 0));

        _now += ScriptTombstoneStore.DefaultRetention - TimeSpan.FromMinutes(1);

        store.TryRead("t1").ShouldNotBeNull("a non-positive retention must not make every tombstone instantly expire");
        ScriptTombstoneStore.DefaultRetention.ShouldBe(TimeSpan.FromHours(24));
        ScriptTombstoneStore.DefaultMaxEntries.ShouldBe(10_000);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("")]
    public void InvalidTicketId_IsNeverWrittenOrRead(string ticketId)
    {
        var store = NewStore();

        store.Write(Tombstone(ticketId, 0));

        store.TryRead(ticketId).ShouldBeNull();
        Directory.Exists(_dir).ShouldBeFalse();
    }

    [Fact]
    public void CorruptFile_IsTreatedAsAbsent()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "t1.json"), "{not json");

        NewStore().TryRead("t1").ShouldBeNull();
    }

    [Fact]
    public void DirectoryNames_ArePinned_AndLocalOneEscapesTheOrphanWorkspaceGlob()
    {
        ScriptTombstoneStore.LocalDirectoryName.ShouldBe("squid-script-tombstones");
        ScriptTombstoneStore.WorkspaceDirectoryName.ShouldBe(".squid-script-tombstones");
        ScriptTombstoneStore.LocalDirectoryName.StartsWith("squid-tentacle-", StringComparison.Ordinal).ShouldBeFalse("the orphan-workspace sweep deletes squid-tentacle-* directories by age");
    }

    private ScriptTombstoneStore NewStore(TimeSpan? retention = null, int? maxEntries = null) => new(_dir, retention, maxEntries, () => _now);

    private ScriptTombstone Tombstone(string ticketId, int exitCode) => new(ticketId, ScriptStateV2.Completed, exitCode, _now);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }
}
