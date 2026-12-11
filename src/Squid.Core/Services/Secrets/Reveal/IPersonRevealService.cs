using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Core.Settings.Server;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Contracts;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Secrets.Reveal;

/// <summary>
/// For an AI agent's call: each <see cref="RevealedToPersonAttribute"/> value of the answer (a new API key) is kept in a reveal slot for the person
/// who owns the agent's key, and the link to view it once is written into its link property. The value stays on the answer for the server's own
/// use; every answer to an AI agent masks it as a secret. The change that made the value and the slot that keeps it are one transaction, so
/// there is never a key nobody can see; a call whose person cannot sign in to view it is refused before anything is made. Any other caller's
/// call is left exactly as it is.
/// </summary>
public interface IPersonRevealService : IScopedDependency
{
    /// <summary>Before the handler: refuses a call nobody could view the value of, and opens the transaction the change and its slot share.</summary>
    Task BeginAsync(object message, CancellationToken ct);

    /// <summary>After the handler: keeps each value for the person, writes its link, and commits what <see cref="BeginAsync"/> opened.</summary>
    Task RevealToPersonAsync(object message, object answer, CancellationToken ct);

    /// <summary>The call failed: what <see cref="BeginAsync"/> opened is rolled back, the change with it.</summary>
    Task AbandonAsync(object message);
}

// The slot service (and the at-rest protector under it) is lazy: this step is in every message's pipe, and a server without a master key must
// never build the protector unless an AI agent's call really keeps a value.
public sealed class PersonRevealService(ICallerOriginAccessor origin, Lazy<ISecretSlotService> slots, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, ServerUrlSetting serverUrl, IRepository repository, IUnitOfWork unitOfWork, IEventService events, IDryRunScope dryRun) : IPersonRevealService
{
    /// <summary>A reveal slot is bound to no body: its target is the answer field, so the digest is a constant that never matches a plan's.</summary>
    public static readonly string NoBodyDigest = new('0', 64);

    private (object Message, IDbContextTransaction Transaction)? _open;

    public async Task BeginAsync(object message, CancellationToken ct)
    {
        if (!origin.IsAiAgent || !RevealedFields.CanBeAnsweredWithOne(message.GetType())) return;

        await EnsureAPersonCanViewAsync(message, ct).ConfigureAwait(false);

        if (dryRun.IsMarked(message) || repository.Database.CurrentTransaction != null || _open != null) return;

        _open = (message, await repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false));
    }

    public async Task RevealToPersonAsync(object message, object answer, CancellationToken ct)
    {
        if (origin.IsAiAgent && currentUser.Id is { } userId)
            foreach (var field in RevealedFields.Of(answer)) await KeepAsync(message, field, new SecretSlotCaller(userId, provenance.Current.ApiKeyId ?? 0), ct).ConfigureAwait(false);

        await CommitAsync(message, ct).ConfigureAwait(false);
    }

    public async Task AbandonAsync(object message)
    {
        if (_open is not { } open || !ReferenceEquals(open.Message, message)) return;

        _open = null;

        await using var transaction = open.Transaction;

        await transaction.RollbackAsync().ConfigureAwait(false);
    }

    // A service account, a disabled or a system account never signs in, so a value kept for it could never be viewed.
    private async Task EnsureAPersonCanViewAsync(object message, CancellationToken ct)
    {
        var userId = currentUser.Id;
        var person = userId == null ? null : await repository.QueryNoTracking<UserAccount>(u => u.Id == userId).Select(u => new { u.IsService, u.IsSystem, u.IsDisabled }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (person == null || person.IsService || person.IsSystem || person.IsDisabled)
            throw new RevealNeedsAPersonException(message.GetType().Name);
    }

    private async Task KeepAsync(object message, RevealedField field, SecretSlotCaller caller, CancellationToken ct)
    {
        var slot = await slots.Value.KeepForRevealAsync(caller, AskFor(message, field), (string)field.Value.GetValue(field.Owner), ct).ConfigureAwait(false);

        field.Link.SetValue(field.Owner, SecretSlotPages.FillUrl(serverUrl.ExternalUrl, slot.Id));

        await events.RecordAsync(KeptEvent(slot), ct).ConfigureAwait(false);
    }

    private async Task CommitAsync(object message, CancellationToken ct)
    {
        if (_open is not { } open || !ReferenceEquals(open.Message, message)) return;

        _open = null;

        await using var transaction = open.Transaction;

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static SecretSlotAsk AskFor(object message, RevealedField field)
    {
        var summary = MessageMetadata.SummaryOf(message.GetType()) ?? message.GetType().Name;
        var target = new SecretSlotTarget(message.GetType().Name, field.Path, "{}", NoBodyDigest, $"Shown to you once: the {field.Label} your AI agent's call made ({summary}). The agent never saw it.");

        return new SecretSlotAsk((message as ISpaceScoped)?.SpaceId ?? 0, field.Label, "Your AI agent made this; only you can view it, once.", target);
    }

    private static RecordEventRequest KeptEvent(SecretSlotDto slot) => new() { Category = EventCategory.SecretKeptForPerson, SpaceId = slot.SpaceId, References = new DocumentEventReferences { DocumentType = "SecretSlot", Name = $"{slot.Label} ({slot.Target})" } };
}
