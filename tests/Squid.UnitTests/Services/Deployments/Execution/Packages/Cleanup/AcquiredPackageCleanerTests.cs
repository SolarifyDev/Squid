using System.IO;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Packages.Cleanup;

namespace Squid.UnitTests.Services.Deployments.Execution.Packages.Cleanup;

/// <summary>The file side of removing a deployment's working copies, on a real folder. Which folders a sweep picks is covered by the integration tests (it reads task states).</summary>
public sealed class AcquiredPackageCleanerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-unit-acquired-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private AcquiredPackageCleaner Cleaner() => new(Mock.Of<IRepository>(), _root);

    private PackageAcquisitionResult Copy(int deploymentId, string hash, string fileName = "Acme.Web.1.0.0.zip")
    {
        var folder = Path.Combine(_root, deploymentId.ToString(), hash);

        Directory.CreateDirectory(folder);

        var path = Path.Combine(folder, fileName);

        File.WriteAllText(path, "bytes");

        return new PackageAcquisitionResult(path, "Acme.Web", "1.0.0", 5, hash);
    }

    [Fact]
    public void RemoveCopies_DeletesTheCopiesAndTheEmptyDeploymentFolder()
    {
        var first = Copy(1, "aaa");
        var second = Copy(1, "bbb");

        Cleaner().RemoveCopies(1, [first, second]);

        Directory.Exists(Path.Combine(_root, "1")).ShouldBeFalse();
    }

    [Fact]
    public void RemoveCopies_KeepsACopyThisRunDidNotAcquire_AndTheFolderHoldingIt()
    {
        var mine = Copy(1, "aaa");
        var other = Copy(1, "ccc");

        Cleaner().RemoveCopies(1, [mine]);

        File.Exists(mine.LocalPath).ShouldBeFalse();
        File.Exists(other.LocalPath).ShouldBeTrue("a copy that another run with the same deployment id made must survive");
    }

    [Fact]
    public void RemoveCopies_NeverDeletesAPathOutsideTheDeploymentsFolder()
    {
        var foreign = Copy(2, "ddd");

        Cleaner().RemoveCopies(1, [foreign]);

        File.Exists(foreign.LocalPath).ShouldBeTrue();
    }

    [Fact]
    public void RemoveCopies_WithNothingAcquiredAndNoFolder_DoesNothing()
    {
        Should.NotThrow(() => Cleaner().RemoveCopies(3, []));
    }

    [Fact]
    public async Task SweepEnded_WithNoFolders_ReadsNothingAndRemovesNothing()
    {
        var repository = new Mock<IRepository>(MockBehavior.Strict);

        (await new AcquiredPackageCleaner(repository.Object, _root).SweepEndedAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public void StorageRoot_IsTheParentOfEveryDeploymentFolder()
    {
        Path.GetDirectoryName(PackageAcquisitionServiceExtensions.BuildPackageStoragePath(42)).ShouldBe(PackageAcquisitionServiceExtensions.BuildPackageStorageRoot());
        PackageAcquisitionServiceExtensions.BuildPackageStorageRoot().ShouldBe(Path.Combine(Path.GetTempPath(), "squid-packages"));
    }
}
