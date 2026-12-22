using System.IO;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Env = System.Environment;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Http;
using Squid.Core.Services.OctopusImport;
using Squid.UnitTests.Support;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Common;

/// <summary>
/// Seams: every server-private temp root goes through <see cref="ServerPrivateDirectory"/>. A script running as squid-runner can create things in the shared temp folder before
/// the server does, so each test plants what such a script would (a symlink where the server expects its folder, or a folder inside it) and proves the server neither writes
/// through it nor reads from it. The temp folder is redirected with TMPDIR so the tests plant in their own folder.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class ServerPrivateTempRootsWiringTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "squid-wiring-" + Guid.NewGuid().ToString("N"));
    private readonly string _attacker;
    private readonly string _originalTmpDir = Env.GetEnvironmentVariable("TMPDIR");

    public ServerPrivateTempRootsWiringTests()
    {
        Directory.CreateDirectory(_tmp);

        _attacker = Path.Combine(_tmp, "attacker-controlled");
        Directory.CreateDirectory(_attacker);

        Env.SetEnvironmentVariable("TMPDIR", _tmp);
    }

    public void Dispose()
    {
        Env.SetEnvironmentVariable("TMPDIR", _originalTmpDir);
        Directory.Delete(_tmp, recursive: true);
    }

    private void PlantSymlink(string name) => Directory.CreateSymbolicLink(Path.Combine(_tmp, name), _attacker);

    private static byte[] Sample => [1, 2, 3, 4, 5, 6, 7];

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static PackageAcquisitionService Acquirer()
    {
        var fetcher = new Mock<IPackageContentFetcher>();

        fetcher.Setup(f => f.FetchAsync(It.IsAny<ExternalFeed>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new PackageFetchResult(new Dictionary<string, byte[]>(), new List<string>(), Sample));

        return new PackageAcquisitionService(fetcher.Object);
    }

    private static readonly ExternalFeed Feed = new() { Id = 1, FeedType = "Generic", FeedUri = "https://packages.example.com" };

    // === Acquired packages: /tmp/squid-packages ===

    [Fact]
    public async Task Acquire_SquidPackagesRootPlantedAsASymlink_WritesNothingThroughIt()
    {
        PlantSymlink("squid-packages");

        var result = await Acquirer().AcquireAsync(Feed, "app", "1.0.0", 42, CancellationToken.None);

        Directory.GetFileSystemEntries(_attacker).ShouldBeEmpty("root must never write into a tree a script controls");
        File.Exists(result.LocalPath).ShouldBeTrue();
        new FileInfo(result.LocalPath).FullName.ShouldNotStartWith(_attacker);
    }

    [Fact]
    public async Task Acquire_NextDeploymentFolderPlantedAsASymlink_Throws_AndWritesNothingThroughIt()
    {
        var root = PackageAcquisitionServiceExtensions.BuildPackageStorageRoot();
        Directory.CreateSymbolicLink(Path.Combine(root, "42"), _attacker);

        await Should.ThrowAsync<PrivateDirectoryException>(() => Acquirer().AcquireAsync(Feed, "app", "1.0.0", 42, CancellationToken.None));

        Directory.GetFileSystemEntries(_attacker).ShouldBeEmpty();
    }

    [Fact]
    public async Task Acquire_FinalFilePlantedAsASymlinkToAVictim_Throws_AndTheVictimIsUntouched()
    {
        var victim = Path.Combine(_attacker, "victim.txt");
        File.WriteAllText(victim, "original");

        var hashDir = Path.Combine(PackageAcquisitionServiceExtensions.BuildPackageStorageRoot(), "42", Sha(Sample));
        Directory.CreateDirectory(hashDir);
        File.CreateSymbolicLink(Path.Combine(hashDir, "app.1.0.0.zip"), victim);

        await Should.ThrowAsync<PrivateDirectoryException>(() => Acquirer().AcquireAsync(Feed, "app", "1.0.0", 42, CancellationToken.None));

        File.ReadAllText(victim).ShouldBe("original");
    }

    [Fact]
    public async Task Acquire_ExistingFolderFromAnEarlierVersion_IsStillUsed_SoAnInFlightDeploymentKeepsItsCopies()
    {
        var legacy = Path.Combine(_tmp, "squid-packages", "42", Sha(Sample));
        Directory.CreateDirectory(legacy);

        var result = await Acquirer().AcquireAsync(Feed, "app", "1.0.0", 42, CancellationToken.None);

        result.LocalPath.ShouldBe(Path.Combine(legacy, "app.1.0.0.zip"));
        PackageAcquisitionServiceExtensions.BuildPackageStorageRoot().ShouldBe(Path.Combine(_tmp, "squid-packages"));
    }

    // === Script work root: /tmp/squid-exec ===

    [Fact]
    public async Task LocalExecution_SquidExecPlantedAsASymlink_WorkDirectoryIsNotCreatedThroughIt()
    {
        PlantSymlink("squid-exec");

        string workDir = null;
        var runner = new Mock<ILocalProcessRunner>();

        runner
            .Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<SensitiveValueMasker>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<ScriptOutputSink>()))
            .Callback<string, string, string, CancellationToken, TimeSpan?, SensitiveValueMasker, Dictionary<string, string>, ScriptOutputSink>((_, _, dir, _, _, _, _, _) => workDir = dir)
            .ReturnsAsync(new ScriptExecutionResult { Success = true });

        var request = new ScriptExecutionRequest { Machine = new Machine { Name = "local" }, ScriptBody = "echo", ExecutionMode = ExecutionMode.DirectScript, Syntax = ScriptSyntax.Bash, ReleaseVersion = "1.0.0", Variables = [] };

        await new LocalProcessExecutionStrategy(Mock.Of<ICalamariPayloadBuilder>(), runner.Object).ExecuteScriptAsync(request, CancellationToken.None);

        workDir.ShouldNotBeNull();
        Directory.GetFileSystemEntries(_attacker).ShouldBeEmpty();
        Path.GetDirectoryName(workDir).ShouldNotBe(Path.Combine(_tmp, "squid-exec"));
    }

    [Fact]
    public async Task LocalExecution_WorkRoot_IsTraversableByTheRunnerButNotListableOrWritable()
    {
        string workDir = null;
        var runner = new Mock<ILocalProcessRunner>();

        runner
            .Setup(r => r.RunAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<SensitiveValueMasker>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<ScriptOutputSink>()))
            .Callback<string, string, string, CancellationToken, TimeSpan?, SensitiveValueMasker, Dictionary<string, string>, ScriptOutputSink>((_, _, dir, _, _, _, _, _) => workDir = dir)
            .ReturnsAsync(new ScriptExecutionResult { Success = true });

        var request = new ScriptExecutionRequest { Machine = new Machine { Name = "local" }, ScriptBody = "echo", ExecutionMode = ExecutionMode.DirectScript, Syntax = ScriptSyntax.Bash, ReleaseVersion = "1.0.0", Variables = [] };

        await new LocalProcessExecutionStrategy(Mock.Of<ICalamariPayloadBuilder>(), runner.Object).ExecuteScriptAsync(request, CancellationToken.None);

        File.GetUnixFileMode(Path.GetDirectoryName(workDir)!).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute, "the runner has to pass through it to reach its own work directory");
    }

    // === Octopus import uploads ===

    [Fact]
    public void OctopusUploadRoot_DefaultPlantedAsASymlink_IsNotTheRoot()
    {
        PlantSymlink("squid-octopus-import-uploads");

        var settings = new OctopusImportTemporaryUploadSettings(new ConfigurationBuilder().Build());

        settings.RootPath.ShouldNotBe(Path.Combine(_tmp, "squid-octopus-import-uploads"));
        Directory.Exists(settings.RootPath).ShouldBeTrue();
        File.GetUnixFileMode(settings.RootPath).ShouldBe(ServerPrivateDirectory.OwnerOnly);
    }

    [Fact]
    public void OctopusUploadRoot_ConfiguredByTheOperator_IsExactlyWhatTheyConfigured()
    {
        var configured = Path.Combine(_tmp, "operator-chosen");

        var settings = new OctopusImportTemporaryUploadSettings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["OctopusImport:TemporaryUploads:RootPath"] = configured }).Build());

        settings.RootPath.ShouldBe(configured, "an operator's own path is never replaced or re-moded");
    }

    // === Pushed package staging ===

    [Fact]
    public async Task UploadStaging_FolderPlantedAsASymlink_StagesInAPrivateFolderInstead()
    {
        PlantSymlink("squid-builtin-push");

        var staged = (await Squid.Core.Services.Packages.BuiltIn.UploadStager.StageAsync(new MemoryStream(Sample), 1 << 20, null, CancellationToken.None)).Path;

        try
        {
            Directory.GetFileSystemEntries(_attacker).ShouldBeEmpty();
            File.Exists(staged).ShouldBeTrue();
            Path.GetDirectoryName(staged).ShouldBe(ServerPrivateDirectory.Resolve("squid-builtin-push"), "a pushed file is staged in the server-private folder, not loose in the shared temp folder");
            File.GetUnixFileMode(Path.GetDirectoryName(staged)!).ShouldBe(ServerPrivateDirectory.OwnerOnly);
        }
        finally
        {
            File.Delete(staged);
        }
    }
}
