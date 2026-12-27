using Squid.Core.Persistence.Db;
using Squid.Core.Services.Events;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Events;
using SpaceEntity = Squid.Core.Persistence.Entities.Deployments.Space;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppRunRetentionService : IScopedDependency
{
    /// <summary>What the space chose; <see cref="RunbookRunRetentionMode.Default"/> when nobody did.</summary>
    Task<RunbookRunRetentionPolicy> GetAsync(int spaceId, CancellationToken ct);

    /// <summary>A shorter period deletes runs at the next clean-up, so a change is kept in the space's history, with who made it. Choosing what was chosen already changes nothing.</summary>
    Task<RunbookRunRetentionPolicy> SetAsync(int spaceId, RunbookRunRetentionPolicy policy, CancellationToken ct);
}

public sealed class AppRunRetentionService(IRepository repository, IUnitOfWork unitOfWork, IEventService events) : IAppRunRetentionService
{
    private static readonly RunbookRunRetentionPolicy NotChosen = new(RunbookRunRetentionMode.Default);

    public async Task<RunbookRunRetentionPolicy> GetAsync(int spaceId, CancellationToken ct)
    {
        var space = await repository.QueryNoTracking<SpaceEntity>(s => s.Id == spaceId).Select(s => new { s.AppRunRetentionPolicy }).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new SpaceNotFoundException(spaceId);

        return space.AppRunRetentionPolicy ?? NotChosen;
    }

    // Only this column: whoever saves the rest of the space at the same moment keeps what they wrote. The change and its trace are saved together, or neither is.
    public async Task<RunbookRunRetentionPolicy> SetAsync(int spaceId, RunbookRunRetentionPolicy policy, CancellationToken ct)
    {
        var space = await repository.Query<SpaceEntity>(s => s.Id == spaceId).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new SpaceNotFoundException(spaceId);
        var before = space.AppRunRetentionPolicy ?? NotChosen;

        if (before == policy) return policy;

        space.AppRunRetentionPolicy = policy;

        await events.RecordAsync(ChangedEvent(space, before, policy), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return policy;
    }

    // An ordinary change of the space, which every server version and page can show.
    private static RecordEventRequest ChangedEvent(SpaceEntity space, RunbookRunRetentionPolicy before, RunbookRunRetentionPolicy after) => new()
    {
        Category = EventCategory.DocumentModified,
        SpaceId = space.Id,
        DocumentId = space.Id,
        References = new DocumentEventReferences
        {
            DocumentType = "Space",
            Name = space.Name,
            DocumentId = space.Id,
            Changes = [new DocumentFieldChange { Field = nameof(SpaceEntity.AppRunRetentionPolicy), OldValue = Describe(before), NewValue = Describe(after) }]
        }
    };

    private static string Describe(RunbookRunRetentionPolicy policy) => policy.Quantity is { } quantity ? $"{policy.Mode}: {quantity}" : policy.Mode.ToString();
}
