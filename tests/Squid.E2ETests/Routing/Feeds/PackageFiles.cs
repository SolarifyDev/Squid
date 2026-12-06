using System.IO.Compression;
using System.Text;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Packages.Storage;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.Deployments;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>Package bytes for push tests, the same bytes on every run and machine, the store they are pushed into, and somewhere to publish them to.</summary>
public static class PackageFiles
{
    /// <summary>The store the database seeds as the default ("Local disk"), whose folder is otherwise decided at runtime.</summary>
    public const int SeededStoreId = 1;

    private static readonly DateTimeOffset EntryTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>A static site (one page) zipped so its bytes depend only on <paramref name="marker"/>: fixed entry time and no compression.</summary>
    public static byte[] Zip(string marker)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("site/dist/index.html", CompressionLevel.NoCompression);

            entry.LastWriteTime = EntryTime;

            using var stream = entry.Open();

            stream.Write(Encoding.UTF8.GetBytes($"<h1>{marker}</h1>"));
        }

        return buffer.ToArray();
    }

    /// <summary>Points the seeded default store at <paramref name="root"/>, emptied first, so what it reports (its location) is the same on every run.</summary>
    public static Task UseSeededStoreAtAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);

        Directory.CreateDirectory(root);

        return fixture.Run<IPackageStoreService>(s => s.UpdateAsync(new UpdatePackageStoreCommand { Id = SeededStoreId, Name = "Local disk", Properties = new Dictionary<string, string> { ["Root"] = root } }, CancellationToken.None));
    }

    /// <summary>What a publish to space 1 needs: a project group, an environment in a lifecycle and a target holding <paramref name="role"/> in it. Returns the environment id.</summary>
    public static async Task<int> SeedPublishTargetAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string role)
    {
        var environmentId = 0;

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new ProjectGroup { Name = "Apps", Slug = "apps", Description = "Apps", SpaceId = 1 });

            var environment = new DeploymentEnvironment { Name = "Prod", Slug = "prod", SpaceId = 1, SortOrder = 0 };
            var lifecycle = new Lifecycle { Name = "Default", Slug = "default", SpaceId = 1 };

            await repository.InsertAsync(environment);
            await repository.InsertAsync(lifecycle);
            await unitOfWork.SaveChangesAsync();

            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "Prod", SortOrder = 0 };

            await repository.InsertAsync(phase);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
            await repository.InsertAsync(new Machine { Name = "web", Slug = "web", Roles = DeploymentTargetFinder.SerializeRoles([role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environment.Id]), SpaceId = 1, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-packages-e2e","Thumbprint":"PACKAGES-E2E"}""" });
            await unitOfWork.SaveChangesAsync();

            environmentId = environment.Id;
        });

        return environmentId;
    }
}
