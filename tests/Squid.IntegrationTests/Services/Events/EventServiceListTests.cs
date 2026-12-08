using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Events;
using Squid.Message.Response;
using EventEntity = Squid.Core.Persistence.Entities.Events.Event;

namespace Squid.IntegrationTests.Services.Events;

/// <summary>
/// The event feed queries against real Postgres: the legacy keyset query's SQL, captured from the unmodified service on main and pinned
/// here with and without a role-scope frame and with every filter set, so a canonical list built beside it can never change what the legacy
/// feed sends; and the canonical page built beside it from the same filters: paging, count, newest-first ordering, the space and
/// document filters, the older-than cursor and role scope.
/// </summary>
public class EventServiceListTests : IntegrationTestBase<EventServiceListTests>
{
    public EventServiceListTests() : base("EventServiceList", "squid_it_event_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT e.id, e.api_key_id, e.category, e.deployment_id, e.document_id, e.environment_id, e.established_with, e.machine_id, e.occurred, e.origin, e.project_id, e.references_json, e.release_id, e.server_task_id, e.space_id, e.user_agent, e.user_id, e.username
            FROM event AS e
            WHERE e.space_id = @__request_SpaceId_Value_0 AND e.project_id = @__request_ProjectId_1 AND e.release_id = @__request_ReleaseId_2 AND e.deployment_id = @__request_DeploymentId_3 AND e.environment_id = @__request_EnvironmentId_4 AND e.machine_id = @__request_MachineId_5 AND e.document_id = @__request_DocumentId_6 AND e.references_json @> @__DocumentTypeFilter_8 AND e.id < @__request_BeforeId_Value_9
            ORDER BY e.id DESC
            LIMIT @__p_10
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
            SELECT e.id, e.api_key_id, e.category, e.deployment_id, e.document_id, e.environment_id, e.established_with, e.machine_id, e.occurred, e.origin, e.project_id, e.references_json, e.release_id, e.server_task_id, e.space_id, e.user_agent, e.user_id, e.username
            FROM event AS e
            WHERE e.space_id = @__request_SpaceId_Value_0 AND e.project_id = @__request_ProjectId_1 AND e.release_id = @__request_ReleaseId_2 AND e.deployment_id = @__request_DeploymentId_3 AND e.environment_id = @__request_EnvironmentId_4 AND e.machine_id = @__request_MachineId_5 AND e.document_id = @__request_DocumentId_6 AND e.references_json @> @__DocumentTypeFilter_8 AND e.id < @__request_BeforeId_Value_9 AND (e.project_id IS NULL OR e.project_id <= 0 OR e.project_id = 101)
            ORDER BY e.id DESC
            LIMIT @__p_10
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyKeysetQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;
        var request = new GetEventsRequest { SpaceId = 1, ProjectId = 2, ReleaseId = 3, DeploymentId = 4, EnvironmentId = 5, MachineId = 6, DocumentType = "Channel", DocumentId = 7, BeforeId = 8, Take = 9 };

        await Run<IEventService, IResourceScopeContext>((service, context) => SqlCapture.InFrameAsync(context, frame, () => service.GetEventsAsync(request)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(0, 2, new[] { 4, 3 })]
    [InlineData(2, 2, new[] { 2, 1 })]
    [InlineData(4, 2, new int[0])]
    public async Task Page_IsNewestFirst_AndCountsEveryMatch(int skip, int take, int[] expectedOrdinals)
    {
        var ids = await SeedEventsAsync(spaceId: 1, projectId: 7, count: 4);

        var page = await PageAsync(new ListEventsRequest { SpaceId = 1, ProjectId = 7, Skip = skip, Take = take });

        page.TotalCount.ShouldBe(4);
        page.Items.Select(e => e.Id).ShouldBe(expectedOrdinals.Select(o => ids[o - 1]).ToList());
    }

    [Fact]
    public async Task Page_KeepsOnlyTheRequestSpace_TheFilteredDocument_AndOlderThanTheCursor()
    {
        var own = await SeedEventsAsync(spaceId: 1, projectId: 7, count: 3);
        await SeedEventsAsync(spaceId: 2, projectId: 7, count: 1);
        await SeedEventsAsync(spaceId: 1, projectId: 8, count: 1);

        var page = await PageAsync(new ListEventsRequest { SpaceId = 1, ProjectId = 7, BeforeId = own[2], Take = 50 });

        page.Items.Select(e => e.Id).ShouldBe([own[1], own[0]]);
        page.TotalCount.ShouldBe(2);
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(99, 0)]
    public async Task Page_IsNarrowedToTheCallersProjectScope(int scopedProjectId, int expectedCount)
    {
        await SeedEventsAsync(spaceId: 1, projectId: 7, count: 2);
        var frame = SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int> { scopedProjectId }, new HashSet<int>(), new HashSet<int>()));
        PagedResult<EventDto> page = null;

        await Run<IEventService, IResourceScopeContext>(async (service, context) => page = await SqlCapture.InFrameAsync(context, frame, () => service.ListEventsAsync(new ListEventsRequest { SpaceId = 1, ProjectId = 7, Take = 50 })));

        page.TotalCount.ShouldBe(expectedCount);
        page.Items.Count.ShouldBe(expectedCount);
    }

    private Task<PagedResult<EventDto>> PageAsync(ListEventsRequest request) => Run<IEventService, PagedResult<EventDto>>(service => service.ListEventsAsync(request));

    private async Task<List<long>> SeedEventsAsync(int spaceId, int projectId, int count)
    {
        var events = Enumerable.Range(1, count).Select(_ => new EventEntity { Category = EventCategory.DocumentModified, ReferencesJson = "{}", SpaceId = spaceId, ProjectId = projectId, Occurred = DateTimeOffset.UtcNow }).ToList();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var e in events) await repository.InsertAsync(e);

            await unitOfWork.SaveChangesAsync();
        });

        return events.Select(e => e.Id).ToList();
    }
}
