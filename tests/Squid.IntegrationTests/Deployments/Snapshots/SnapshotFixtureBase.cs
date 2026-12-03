namespace Squid.IntegrationTests.Deployments.Snapshots;

[Collection("Snapshot Tests")]
public class SnapshotFixtureBase : IntegrationTestBase<SnapshotFixtureBase>
{
    protected SnapshotFixtureBase() : base("_snapshot_", "squid_test_snapshot") { }
}
