using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Packages.Storage.Providers.Database;
using Squid.Core.Settings.System;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Constants;
using Squid.Message.Models.PackageStorage;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// The wiring seam, high fidelity: a "Database" store created and made the default through <see cref="IPackageStoreService"/> (so the provider must be registered
/// in the container, found by kind and built from the saved record), a package pushed through the built-in feed's push service, and read back through the same
/// stream source a deployment acquires packages with. Deleting the provider's registration turns every test here red.
/// </summary>
public class DatabasePackageStoreSeamIntegrationTests : IntegrationTestBase<DatabasePackageStoreSeamIntegrationTests>
{
    private const string DatabaseName = "squid_it_db_blob_seam";

    public DatabasePackageStoreSeamIntegrationTests() : base("DatabaseBlobSeam", DatabaseName, builder => builder.Register(c => new SquidConnectionString(c.Resolve<IConfiguration>()) { Value = DatabasePackageBlobStoreIntegrationTests.IsolatedConnectionString(c.Resolve<IConfiguration>(), DatabaseName) }).AsSelf().SingleInstance())
    {
    }

    private sealed record Setup(int SpaceId, int FeedId, int StoreId);

    private static byte[] Zip(int entryBytes, int seed)
    {
        var payload = new byte[entryBytes];

        new Random(seed).NextBytes(payload);

        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("payload.bin", CompressionLevel.NoCompression);

            entry.LastWriteTime = new DateTimeOffset(2024, 1, 2, 3, 4, 6, TimeSpan.Zero);

            using var stream = entry.Open();

            stream.Write(payload);
        }

        return buffer.ToArray();
    }

    private async Task<Setup> SetUpAsync()
    {
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = $"Database {Guid.NewGuid():N}", Kind = DatabasePackageBlobStore.StoreKind }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        var slug = $"s{Guid.NewGuid():N}"[..12];
        var spaceId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var space = new Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;
        });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));

        var feed = await Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(spaceId, CancellationToken.None));

        return new Setup(spaceId, feed.Id, store.Id);
    }

    private Task<PushBuiltInPackageResponseData> PushAsync(Setup setup, string package, string version, byte[] bytes)
    {
        var command = new PushBuiltInPackageCommand { SpaceId = setup.SpaceId, FileName = "package.zip", PackageId = package, Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private async Task<byte[]> AcquireAsync(Setup setup, string package, string version)
    {
        byte[] bytes = null;

        await Run<IEnumerable<IPackageFileStreamSource>, IBuiltInFeedLocator>(async (sources, locator) =>
        {
            var feed = await locator.GetAsync(setup.SpaceId, CancellationToken.None);

            await using var opened = await sources.Single(s => s.CanHandle(BuiltInFeed.FeedType)).OpenAsync(feed, package, version, CancellationToken.None);
            using var buffer = new MemoryStream();

            await opened.Content.CopyToAsync(buffer);

            bytes = buffer.ToArray();
        });

        return bytes;
    }

    [Fact]
    public async Task APackagePushedIntoTheDatabaseStore_IsReadBackByteForByte_ThroughTheDeploymentStreamSource()
    {
        var setup = await SetUpAsync();
        var bytes = Zip(5 * 1024 * 1024 + 321, seed: 1);

        var pushed = await PushAsync(setup, "acme.web", "1.0.0", bytes);

        var row = await Run<IRepository, BuiltInPackage>(r => r.QueryNoTracking<BuiltInPackage>(p => p.FeedId == setup.FeedId && p.PackageId == "acme.web").SingleAsync());
        var read = await AcquireAsync(setup, "acme.web", "1.0.0");

        row.StoreId.ShouldBe(setup.StoreId, "the package was kept in the database store, not the seeded local disk one");
        Convert.ToHexStringLower(SHA256.HashData(read)).ShouldBe(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        pushed.Package.Sha256.ShouldBe(row.Sha256, StringCompareShould.IgnoreCase);
        read.Length.ShouldBe(bytes.Length);
    }

    [Fact]
    public async Task TheSameFilePushedUnderTwoPackages_ReadsBackForBoth()
    {
        var setup = await SetUpAsync();
        var bytes = Zip(3 * 1024 * 1024, seed: 2);

        await PushAsync(setup, "acme.web", "1.0.0", bytes);
        await PushAsync(setup, "acme.worker", "1.0.0", bytes);

        (await AcquireAsync(setup, "acme.web", "1.0.0")).ShouldBe(bytes);
        (await AcquireAsync(setup, "acme.worker", "1.0.0")).ShouldBe(bytes);
    }

    [Fact]
    public async Task ASavedDatabaseStore_PassesItsTest_AndIsListedAmongTheProviders()
    {
        var setup = await SetUpAsync();
        var result = await Run<IPackageStoreService, PackageBlobStoreTestResult>(s => s.TestAsync(setup.StoreId, CancellationToken.None));

        result.Success.ShouldBeTrue(result.Message);

        var kinds = await Run<IPackageStoreService, List<string>>(s => Task.FromResult(s.DescribeProviders().Select(p => p.Kind).ToList()));

        kinds.ShouldContain(DatabasePackageBlobStore.StoreKind);
    }
}
