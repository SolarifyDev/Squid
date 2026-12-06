using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Certificates;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Deployments.Certificates;

/// <summary>
/// The certificate list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends; and the canonical page: one space,
/// name then id, the space's total, archived certificates included as on the legacy list.
/// </summary>
public class CertificateDataProviderListTests : IntegrationTestBase<CertificateDataProviderListTests>
{
    private const string LegacySql =
        """
        SELECT count(*)::int
        FROM certificate AS c
        WHERE c.space_id = @__spaceId_Value_0
        ---
        SELECT c.id, c.archived, c.certificate_data, c.certificate_data_format, c.created_by, c.created_date, c.environment_ids, c.has_private_key, c.issuer_common_name, c.issuer_distinguished_name, c.last_modified_by, c.last_modified_date, c.name, c.not_after, c.not_before, c.notes, c.password, c.replaced_by, c.self_signed, c.serial_number, c.signature_algorithm_name, c.space_id, c.subject_alternative_names, c.subject_common_name, c.subject_distinguished_name, c.thumbprint, c.version
        FROM certificate AS c
        WHERE c.space_id = @__spaceId_Value_0
        LIMIT @__p_2 OFFSET @__p_1
        """;

    public CertificateDataProviderListTests() : base("CertificateDataProviderList", "squid_it_certificate_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<ICertificateDataProvider>(provider => provider.GetCertificatePagingAsync(1, 3, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }

    [Theory]
    [InlineData(1, 0, 30, new[] { 1, 2, 0 }, 3)]
    [InlineData(1, 1, 1, new[] { 2 }, 3)]
    [InlineData(2, 0, 30, new[] { 3 }, 1)]
    [InlineData(3, 0, 30, new int[0], 0)]
    public async Task SpacePage_ReturnsOnlyTheSpacesCertificates_InNameThenIdOrder_AndCountsThemAll(int spaceId, int skip, int take, int[] expectedSeedIndexes, int expectedTotal)
    {
        var ids = await SeedAsync(("b", 1, false), ("a", 1, true), ("a", 1, false), ("other-space", 2, false));

        var page = await Run<ICertificateDataProvider, PagedResult<Certificate>>(provider => provider.GetCertificatePageAsync(spaceId, skip, take));

        page.Items.Select(c => c.Id).ShouldBe(expectedSeedIndexes.Select(i => ids[i]));
        page.TotalCount.ShouldBe(expectedTotal);
    }

    private async Task<List<int>> SeedAsync(params (string Name, int SpaceId, bool Archived)[] certificates)
    {
        var ids = new List<int>();

        await Run<ICertificateDataProvider>(async provider =>
        {
            foreach (var (name, spaceId, archived) in certificates)
            {
                var certificate = new Certificate { Name = name, SpaceId = spaceId, Thumbprint = Guid.NewGuid().ToString("N"), CertificateData = "data", Password = "secret", Archived = archived ? DateTimeOffset.UtcNow : null };

                await provider.AddCertificateAsync(certificate).ConfigureAwait(false);
                ids.Add(certificate.Id);
            }
        }).ConfigureAwait(false);

        return ids;
    }
}
