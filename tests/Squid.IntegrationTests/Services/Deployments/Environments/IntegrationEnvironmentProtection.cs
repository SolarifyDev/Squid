using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Events;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Deployments.Environment;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Deployments.Environments;

/// <summary>
/// Real Postgres, real DI and the real Mediator pipeline: the is_protected column defaults to false for rows written without it, protection
/// set through UpdateEnvironmentProtectionCommand is stored and read back, survives the whole-environment update (which knows nothing of it),
/// and each change, but not a repeat, is recorded as one EnvironmentProtectionChanged event with the old and new value.
/// </summary>
[Collection("EventsAudit")]
public class IntegrationEnvironmentProtection : IntegrationTestBase<IntegrationEnvironmentProtection>
{
    private const int SpaceId = 1;

    public IntegrationEnvironmentProtection() : base("EnvironmentProtection", "squid_it_environment_protection")
    {
    }

    [Fact]
    public async Task RowWrittenWithoutTheColumn_IsUnprotected()
    {
        var slug = $"raw-{Guid.NewGuid():N}";

        await Run<SquidDbContext>(db => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO environment (space_id, slug, name, sort_order, use_guided_failure, allow_dynamic_infrastructure, created_date, created_by, last_modified_date, last_modified_by) VALUES ({SpaceId}, {slug}, {slug}, 0, false, false, now(), 0, now(), 0)"));

        var stored = await Run<IRepository, DeploymentEnvironment>(repository => repository.QueryNoTracking<DeploymentEnvironment>(e => e.Slug == slug).SingleAsync());

        stored.IsProtected.ShouldBeFalse();
    }

    [Fact]
    public async Task Protection_IsStored_ShownOnReads_AndSurvivesAWholeEnvironmentUpdate()
    {
        var id = await CreateAsync();

        var set = await SetAsync(id, true);
        var updated = await SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(new UpdateEnvironmentCommand { Id = id, SpaceId = SpaceId, Name = "renamed", Slug = $"renamed-{Guid.NewGuid():N}", UseGuidedFailure = true });
        var read = await Run<IMediator, GetEnvironmentResponse>(mediator => mediator.RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(new GetEnvironmentRequest { Id = id, SpaceId = SpaceId }));

        set.Data.Environment.IsProtected.ShouldBeTrue();
        updated.Data.Environment.IsProtected.ShouldBeTrue();
        updated.Data.Environment.Name.ShouldBe("renamed");
        read.Data.IsProtected.ShouldBeTrue();
        (await StoredAsync(id)).IsProtected.ShouldBeTrue();
    }

    [Fact]
    public async Task EachChange_ButNotARepeat_IsRecordedOnceWithTheOldAndNewValue()
    {
        var id = await CreateAsync();

        await SetAsync(id, true);
        await SetAsync(id, true);
        var cleared = await SetAsync(id, false);

        cleared.Data.Environment.IsProtected.ShouldBeFalse();
        (await StoredAsync(id)).IsProtected.ShouldBeFalse();

        var events = await ProtectionEventsAsync(id);

        events.Count.ShouldBe(2);
        events.ShouldAllBe(e => e.SpaceId == SpaceId && e.EnvironmentId == id && e.DocumentId == id);
        events.Select(ChangeOf).ShouldBe([("false", "true"), ("true", "false")]);
    }

    private async Task<int> CreateAsync()
    {
        var name = $"protected-{Guid.NewGuid():N}";

        var created = await SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(new CreateEnvironmentCommand { SpaceId = SpaceId, Name = name, Slug = name });

        created.Data.Environment.IsProtected.ShouldBeFalse();

        return created.Data.Environment.Id;
    }

    private Task<UpdateEnvironmentProtectionResponse> SetAsync(int id, bool isProtected) => SendAsync<UpdateEnvironmentProtectionCommand, UpdateEnvironmentProtectionResponse>(new UpdateEnvironmentProtectionCommand { Id = id, SpaceId = SpaceId, IsProtected = isProtected });

    private Task<TResponse> SendAsync<TCommand, TResponse>(TCommand command) where TCommand : class, Mediator.Net.Contracts.ICommand where TResponse : class, Mediator.Net.Contracts.IResponse => Run<IMediator, TResponse>(mediator => mediator.SendAsync<TCommand, TResponse>(command));

    private Task<DeploymentEnvironment> StoredAsync(int id) => Run<IRepository, DeploymentEnvironment>(repository => repository.QueryNoTracking<DeploymentEnvironment>(e => e.Id == id).SingleAsync());

    private Task<List<Event>> ProtectionEventsAsync(int id) => Run<IRepository, List<Event>>(repository => repository.QueryNoTracking<Event>(e => e.EnvironmentId == id && e.Category == EventCategory.EnvironmentProtectionChanged).OrderBy(e => e.Id).ToListAsync());

    private static (string Old, string New) ChangeOf(Event @event)
    {
        var change = JsonSerializer.Deserialize<DocumentEventReferences>(@event.ReferencesJson).Changes.Single();

        change.Field.ShouldBe("IsProtected");

        return (change.OldValue, change.NewValue);
    }
}
