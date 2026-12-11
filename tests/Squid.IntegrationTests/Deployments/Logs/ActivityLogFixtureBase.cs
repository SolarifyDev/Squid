namespace Squid.IntegrationTests.Deployments.Logs;

[Collection("ActivityLog Tests")]
public class ActivityLogFixtureBase : IntegrationTestBase<ActivityLogFixtureBase>
{
    protected ActivityLogFixtureBase() : base("_activitylog_", "squid_test_activitylog") { }
}
