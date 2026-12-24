using System.IO;
using System.Linq;

namespace Squid.UnitTests.Infrastructure;

/// <summary>
/// Integration test classes that use the real Redis must run in the SharedRedis collection: every class has its own database, so entity ids restart
/// at 1 per class, while Redis keys derived from them (squid:health:machine:{id}, squid:upgrade:machine:{id}, the global squid:health:sweep) are shared
/// by the whole run. Two such classes at once contend for each other's locks (a health sweep skipped a machine another class was checking and left it
/// Unknown on CI). A new class that connects to Redis outside the collection fails here instead of flaking there.
/// </summary>
public class SharedRedisCollectionGuardTests
{
    private const string CollectionMarker = "SharedRedisCollection.Name";

    [Fact]
    public void EveryIntegrationClassThatUsesTheRealRedis_RunsInTheSharedRedisCollection()
    {
        var root = FindRepositoryRoot();
        var integration = Path.Combine(root, "tests", "Squid.IntegrationTests");

        var users = Directory.EnumerateFiles(integration, "*.cs", SearchOption.AllDirectories).Where(f => !IsBuildOutput(f)).Select(f => (File: f, Text: File.ReadAllText(f))).Where(x => UsesRealRedis(x.Text)).ToList();
        var outside = users.Where(x => !x.Text.Contains(CollectionMarker)).Select(x => Path.GetRelativePath(root, x.File)).ToList();

        users.ShouldNotBeEmpty("the scan found no class that connects to Redis; the detection patterns no longer match how tests connect");
        outside.ShouldBeEmpty("add [Collection(Squid.IntegrationTests.Helpers.SharedRedisCollection.Name)]: classes sharing the real Redis must not run at once, their id-derived lock keys collide");
    }

    [Theory]
    [InlineData("builder.RegisterInstance(Redis.Value).Keyed<ConnectionMultiplexer>(RedisServer.System)", true)]
    [InlineData("var mux = await ConnectionMultiplexer.ConnectAsync(options);", true)]
    [InlineData("var mux = ConnectionMultiplexer.Connect(\"127.0.0.1\");", true)]
    [InlineData("TestRedis.Register(builder);", true)]
    [InlineData("var redis = new Mock<IRedisSafeRunner>();", false)]
    public void Detector_RecognisesARealRedisConnection(string text, bool expected)
    {
        UsesRealRedis(text).ShouldBe(expected);
    }

    private static bool UsesRealRedis(string text) => text.Contains("Keyed<ConnectionMultiplexer>") || text.Contains("ConnectionMultiplexer.Connect") || text.Contains("TestRedis.Register(");

    private static bool IsBuildOutput(string path) => path.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj");

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Squid.sln"))) dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException($"Squid.sln not found above {AppContext.BaseDirectory}");
    }
}
