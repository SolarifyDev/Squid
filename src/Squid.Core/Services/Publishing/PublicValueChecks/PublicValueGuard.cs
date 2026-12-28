using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>
/// Lets nothing that looks private become public before a person has said so. A build writes the public values of a project into files everybody can read, and the damage of a private one among them cannot be undone.
/// What a person confirms is kept as a keyed hash over the space, the package, the name and the value, so any of them changed asks again.
/// </summary>
public interface IPublicValueGuard : IScopedDependency
{
    /// <summary>Looks at the version as it was loaded: whoever publishes it has to hold it from there on.</summary>
    Task<PublicValueReview> ReviewAsync(BuiltInPackage package, CancellationToken ct);

    /// <summary>Why this file cannot be published whatever a person confirms; null when it can.</summary>
    string ProblemOf(PublicValueReview review);

    /// <summary>Refuses as <see cref="Confirm"/> does, except that it does not ask who is calling: for a preview, which a person still has to approve or publish.</summary>
    void EnsureNamed(PublicValueReview review, IReadOnlyCollection<string> names);

    /// <summary>Refuses as <see cref="EnsureNamed"/> does, where nobody can name any: only what was confirmed before counts.</summary>
    void EnsureConfirmed(PublicValueReview review);

    /// <summary>
    /// The confirmations that are new with these names, to be stored in the transaction of what they are for. Throws when a value that looks private is neither confirmed nor named, or when it is named and no person is
    /// behind the call. Names that were not asked about are left out.
    /// </summary>
    IReadOnlyList<PublicValueConfirmation> Confirm(PublicValueReview review, IReadOnlyCollection<string> names);

    /// <summary>Stores them in the caller's open transaction, with an event for each.</summary>
    Task StoreAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct);

    /// <summary>Only the events, for confirmations that <see cref="PublicValueConfirmations.InsertAsync"/> stored on another connection.</summary>
    Task RecordAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct);
}

internal sealed class PublicValueGuard(IPublicValueConfirmations store, IUnitOfWork unitOfWork, IPublicValueHasher hasher, IPersonBehindCall person, ICurrentUser currentUser, IEventService events) : IPublicValueGuard
{
    private const string PackageField = "package";

    public async Task<PublicValueReview> ReviewAsync(BuiltInPackage package, CancellationToken ct)
    {
        var record = PublicValueRecord.Read(package);

        if (record == null) return new PublicValueReview(package, null, []);

        var values = record.Values.Select(v => AsJudgedNow(record, v)).ToList();
        var confirmed = await ConfirmedAsync(package.FeedId, values, ct).ConfigureAwait(false);

        return new PublicValueReview(package, record, values.Select(v => (v, v.Hash != null && confirmed.Contains(v.Hash))).ToList());
    }

    // Judged by other rules than today's, nothing is taken for harmless; hashed with another key, nothing is taken for confirmed.
    private RecordedPublicValue AsJudgedNow(PublicValueRecord record, RecordedPublicValue value) => value with
    {
        LooksPrivate = value.LooksPrivate || record.Rules != PublicValueRecord.CurrentRules,
        Hash = hasher.KeyMark != null && record.KeyMark == hasher.KeyMark ? value.Hash : null
    };

    private async Task<HashSet<string>> ConfirmedAsync(int feedId, IReadOnlyCollection<RecordedPublicValue> values, CancellationToken ct)
    {
        var hashes = values.Where(v => v.LooksPrivate && v.Hash != null).Select(v => v.Hash).ToList();

        if (hashes.Count == 0) return [];

        return [.. await store.FindAsync(feedId, hashes, ct).ConfigureAwait(false)];
    }

    public void EnsureNamed(PublicValueReview review, IReadOnlyCollection<string> names) => Ensure(review, names, PublicValuesNotConfirmedException.ByName);

    public void EnsureConfirmed(PublicValueReview review) => Ensure(review, [], PublicValuesNotConfirmedException.InApps);

    private void Ensure(PublicValueReview review, IReadOnlyCollection<string> names, string what)
    {
        if (ProblemOf(review) is { } problem)
            throw new RecipeInputInvalidException(PackageField, problem);

        var open = Open(review).Where(v => names?.Contains(v.Name, StringComparer.Ordinal) != true).ToList();

        if (open.Count > 0)
            throw Unconfirmed(review, open, what);
    }

    public IReadOnlyList<PublicValueConfirmation> Confirm(PublicValueReview review, IReadOnlyCollection<string> names)
    {
        EnsureNamed(review, names);

        var open = Open(review);

        if (open.Count == 0) return [];

        if (!person.IsThere || currentUser.Id is not { } userId)
            throw Unconfirmed(review, open, PublicValuesNotConfirmedException.OnlyAPerson);

        return open.Select(v => new PublicValueConfirmation(review.Package, v, userId)).ToList();
    }

    private static List<RecordedPublicValue> Open(PublicValueReview review) => review.Values.Where(v => v.Value.LooksPrivate && !v.Confirmed).Select(v => v.Value).ToList();

    private static PublicValuesNotConfirmedException Unconfirmed(PublicValueReview review, IEnumerable<RecordedPublicValue> open, string what)
    {
        var places = open.Select(v => (v.Name, v.File)).ToHashSet();

        return new PublicValuesNotConfirmedException(review.Shown.Where(s => places.Contains((s.Name, s.File))).ToList(), what);
    }

    public string ProblemOf(PublicValueReview review)
    {
        if (review.Record == null) return "Squid does not know which values of this version a build would make public. Upload the same files again, then publish";

        return review.Record.NotRead.Count == 0 ? null : $"Squid cannot look through {string.Join(", ", review.Record.NotRead)}, so it cannot tell whether something private would become public. Keep only the lines the build needs in it, at most {FoundPublicValues.MaxPerFile}, and upload the project again";
    }

    public async Task StoreAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct)
    {
        if (confirmations.Count == 0) return;

        await store.AddAsync(confirmations, ct).ConfigureAwait(false);
        await RecordAsync(confirmations, ct).ConfigureAwait(false);
    }

    public async Task RecordAsync(IReadOnlyList<PublicValueConfirmation> confirmations, CancellationToken ct)
    {
        if (confirmations.Count == 0) return;

        foreach (var confirmation in confirmations.DistinctBy(c => c.Name)) await events.RecordAsync(EventOf(confirmation), ct).ConfigureAwait(false);

        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static RecordEventRequest EventOf(PublicValueConfirmation confirmation) => new()
    {
        Category = EventCategory.DocumentCreated,
        SpaceId = confirmation.SpaceId,
        References = new DocumentEventReferences { DocumentType = "PublicValueConfirmation", Name = $"{confirmation.Name} ({confirmation.PackageId})" }
    };
}
