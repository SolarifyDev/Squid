using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Variables;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Variable;

/// <summary>
/// Pins the legacy paging SQL against real Postgres with and without a role-scope frame, including the exclusion of Runbook-owned sets.
/// </summary>
public class VariableSetDataProviderListTests : IntegrationTestBase<VariableSetDataProviderListTests>
{
    public VariableSetDataProviderListTests() : base("VariableSetDataProviderList", "squid_it_variable_set_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM variable_set AS v
            WHERE v.owner_type <> 4 AND v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2
            ---
            SELECT v.id, v.created_by, v.created_date, v.description, v.last_modified_by, v.last_modified_date, v.name, v.owner_id, v.owner_type, v.related_document_ids, v.space_id, v.version
            FROM variable_set AS v
            WHERE v.owner_type <> 4 AND v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2
            LIMIT @__p_3 OFFSET @__p_3
            """
        },
        {
            true,
            """
            -- resource-scope-visibility

            SELECT p.id AS "Id", p.project_group_id AS "ProjectGroupId"
            FROM project AS p
            WHERE p.id = ANY (@__projectIds_0) OR p.project_group_id = ANY (@__groupIds_1)
            ---
            SELECT count(*)::int
            FROM variable_set AS v
            WHERE v.owner_type <> 4 AND v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2 AND (CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END IS NULL OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END <= 0 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END = 301)
            ---
            SELECT v.id, v.created_by, v.created_date, v.description, v.last_modified_by, v.last_modified_date, v.name, v.owner_id, v.owner_type, v.related_document_ids, v.space_id, v.version
            FROM variable_set AS v
            WHERE v.owner_type <> 4 AND v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2 AND (CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END IS NULL OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END <= 0 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
                WHEN v.owner_type = 4 THEN 2147483647
            END = 301)
            LIMIT @__p_3 OFFSET @__p_3
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_PreservesTheSqlContract(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.VariableView, new RoleScopeGrant(new HashSet<int> { 301 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IVariableDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetVariableSetPagingAsync(VariableSetOwnerType.Project, 7, 1, "kw", 2, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, null, null, 0, 30, false, new[] { "p11", "p12", "library" }, 3)]
    [InlineData(1, null, null, 1, 1, false, new[] { "p12" }, 3)]
    [InlineData(1, VariableSetOwnerType.Project, 12, 0, 30, false, new[] { "p12" }, 1)]
    [InlineData(1, VariableSetOwnerType.LibraryVariableSet, null, 0, 30, false, new[] { "library" }, 1)]
    [InlineData(2, null, null, 0, 30, false, new[] { "other" }, 1)]
    [InlineData(3, null, null, 0, 30, false, new string[0], 0)]
    [InlineData(1, null, null, 0, 30, true, new[] { "p11", "library" }, 2)]
    public async Task CanonicalPage_IsTheSpacesSets_FilteredByOwnerAndRoleScope_OrderedById_AndCountedWholly(int spaceId, VariableSetOwnerType? ownerType, int? ownerId, int skip, int take, bool scopedToProject11, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("p11", VariableSetOwnerType.Project, 11, 1), ("p12", VariableSetOwnerType.Project, 12, 1), ("library", VariableSetOwnerType.LibraryVariableSet, 5, 1), ("other", VariableSetOwnerType.Project, 13, 2));
        var frame = scopedToProject11 ? SqlCapture.Restricted(Permission.VariableView, new RoleScopeGrant(new HashSet<int> { 11 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IVariableDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetVariableSetPageAsync(ownerType, ownerId, spaceId, skip, take)).ConfigureAwait(false);

            page.Items.Select(v => v.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    private async Task SeedAsync(params (string Name, VariableSetOwnerType OwnerType, int OwnerId, int SpaceId)[] sets)
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, ownerType, ownerId, spaceId) in sets)
            {
                await repository.InsertAsync(new VariableSet { Name = name, OwnerType = ownerType, OwnerId = ownerId, SpaceId = spaceId }).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            }
        });
    }
}
