using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Certificates;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Certificates;

/// <summary>
/// The certificate list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class CertificateDataProviderListTests : TestBase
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
}
