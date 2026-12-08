using Squid.Core.Persistence.Db;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Deployments.Certificates;

/// <summary>A certificate may only be scoped to environments of its own space, so every test starts with environments 1, 2 and 3 in space 1.</summary>
public class CertificateFixtureBase : IntegrationTestBase<CertificateFixtureBase>, IAsyncLifetime
{
    protected const int SeededEnvironmentCount = 3;

    protected CertificateFixtureBase() : base("_certificate_", "squid_test_certificate") { }

    public new Task InitializeAsync() => Run<IRepository, IUnitOfWork>(SeedEnvironmentsAsync);

    private static async Task SeedEnvironmentsAsync(IRepository repository, IUnitOfWork unitOfWork)
    {
        var environments = Enumerable.Range(1, SeededEnvironmentCount).Select(i => new Environment { Name = $"env-{i}", Slug = $"env-{i}", SpaceId = 1, SortOrder = i }).ToList();

        await repository.InsertAllAsync(environments);
        await unitOfWork.SaveChangesAsync();

        environments.Select(e => e.Id).ShouldBe(Enumerable.Range(1, SeededEnvironmentCount), "the tests scope certificates to environments 1-3; the database must start empty");
    }
}
