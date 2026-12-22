using FluentValidation;
using FluentValidation.Results;
using Squid.Core.Services.AiAgents;
using Squid.Message.Attributes;
using Squid.Message.Models.ResourceTypes;
using Squid.Message.Response;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// The resource type catalogs (<see cref="ResourceTypeCatalogs"/>) as a read, and applied to the messages that create or edit a resource of a
/// catalog's kind by who calls. An AI agent's own call is refused on any issue it brings (<see cref="ResourceTypeIssues"/>), before anything is
/// written: an edit of a kind that has an <see cref="IResourceTypeStore"/> is not refused for an issue the stored resource already had (an
/// imported feed's type, the built-in feed's properties), so an agent may send such a resource back unchanged. An agent's type name is matched
/// ignoring case and stored in the catalog's spelling. Anyone else's call, and every message a handler sends in turn (an Octopus import's feed and
/// account writes), is saved exactly as before, its issues logged and answered as warnings.
/// </summary>
public interface IResourceTypeService : IScopedDependency
{
    /// <summary>The catalog of <paramref name="kind"/>, narrowed to <paramref name="type"/> (its name or an alias, ignoring case) when given; null when either is unknown.</summary>
    ResourceTypeCatalogDto Get(string kind, string type);

    /// <summary>
    /// For an AI agent's own <paramref name="message"/>, every issue as a field error; for anything else, none. An edit checked against what is
    /// stored answers none here: <see cref="AgentErrorsAsync"/> checks it.
    /// </summary>
    IReadOnlyList<SquidFieldError> AgentErrors(object message);

    /// <summary>
    /// For an AI agent's <paramref name="message"/>, every issue it brings (not one the stored resource already had) as a field error; for anyone
    /// else, none. For a plan's previewer: a plan's operations are the agent's own calls, so the caller's origin alone decides.
    /// </summary>
    Task<IReadOnlyList<SquidFieldError>> AgentErrorsAsync(object message, CancellationToken ct);

    /// <summary>
    /// Right before <paramref name="message"/> is saved: an AI agent's own call is refused on any issue it brings, and its type name is put in the
    /// catalog's spelling; anyone else's issues are logged and answered as warnings (null when none).
    /// </summary>
    Task<IReadOnlyList<SquidWarning>> PrepareForSaveAsync(object message, CancellationToken ct);
}

public sealed class ResourceTypeService(ICallerOriginAccessor origin, IAgentCallContext callContext, IEnumerable<IResourceTypeStore> stores) : IResourceTypeService
{
    public ResourceTypeCatalogDto Get(string kind, string type)
    {
        if (ResourceTypeCatalogs.Find(kind) is not { } catalog) return null;

        var types = string.IsNullOrWhiteSpace(type) ? catalog.Types.ToList() : [ResourceTypeCatalogs.FindType(catalog, type.Trim())];

        return types.Contains(null) ? null : new ResourceTypeCatalogDto { Kind = catalog.Kind, Summary = catalog.Summary, Discriminator = catalog.Discriminator, Types = types };
    }

    public IReadOnlyList<SquidFieldError> AgentErrors(object message)
    {
        if (!IsAgentCall(message) || StoreOf(message) != null) return [];

        return ToErrors(ResourceTypeIssues.Of(ResourceTypeSubject.Of(message)));
    }

    public async Task<IReadOnlyList<SquidFieldError>> AgentErrorsAsync(object message, CancellationToken ct) => origin.IsAiAgent ? await IssuesBroughtAsync(message, ct).ConfigureAwait(false) : [];

    public async Task<IReadOnlyList<SquidWarning>> PrepareForSaveAsync(object message, CancellationToken ct)
    {
        if (!IsAgentCall(message)) return Warnings(message);

        await EnsureNoAgentErrorsAsync(message, ct).ConfigureAwait(false);

        CanonicalizeTypeName(message);

        return null;
    }

    // ── Agents ──────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<SquidFieldError>> IssuesBroughtAsync(object message, CancellationToken ct)
    {
        var subject = ResourceTypeSubject.Of(message);
        var tolerated = await StoredIssuesAsync(message, subject, ct).ConfigureAwait(false);

        return ToErrors(ResourceTypeIssues.Of(subject).Where(i => !tolerated.Contains((i.Field, i.Message))));
    }

    private async Task EnsureNoAgentErrorsAsync(object message, CancellationToken ct)
    {
        var errors = await IssuesBroughtAsync(message, ct).ConfigureAwait(false);

        if (errors.Count > 0)
            throw new ValidationException(errors.Select(e => new ValidationFailure(e.Field, e.Message)));
    }

    private async Task<HashSet<(string Field, string Message)>> StoredIssuesAsync(object message, ResourceTypeSubject subject, CancellationToken ct)
    {
        if (subject == null || StoreOf(message) is not { } store) return [];

        var stored = await store.StoredBodyAsync(message, ct).ConfigureAwait(false);

        return stored == null ? [] : ResourceTypeIssues.Of(subject.AsStored(stored)).Select(i => (i.Field, i.Message)).ToHashSet();
    }

    // A text discriminator (a feed type) takes the catalog's spelling of the name it matched; an enum one is spelled by its binding already.
    private static void CanonicalizeTypeName(object message)
    {
        var discriminator = ResourceTypeSubject.DiscriminatorOf(message?.GetType());

        if (discriminator?.PropertyType != typeof(string) || discriminator.GetValue(message) is not string name) return;

        var catalog = ResourceTypeCatalogs.Find(discriminator.GetCustomAttribute<ResourceTypeDiscriminatorAttribute>()!.Kind);

        if (ResourceTypeCatalogs.CanonicalSpelling(catalog, name.Trim()) is { } spelling) discriminator.SetValue(message, spelling);
    }

    // ── Everyone else ───────────────────────────────────────────────────────

    private static IReadOnlyList<SquidWarning> Warnings(object message)
    {
        var warnings = ResourceTypeIssues.Of(ResourceTypeSubject.Of(message));

        foreach (var warning in warnings)
            Log.Information("Saving {Message} with a resource type warning on {Field}: {Warning}", message.GetType().Name, warning.Field, warning.Message);

        return warnings.Count == 0 ? null : warnings;
    }

    private IResourceTypeStore StoreOf(object message) => message == null ? null : stores.FirstOrDefault(s => s.EditType == message.GetType());

    private static IReadOnlyList<SquidFieldError> ToErrors(IEnumerable<SquidWarning> issues) => issues.Select(i => new SquidFieldError(i.Field, i.Message)).ToList();

    private bool IsAgentCall(object message) => origin.IsAiAgent && message != null && callContext.IsSubmitted(message);
}
