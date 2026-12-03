using Squid.Message.Enums;

namespace Squid.Core.Services.Plans;

/// <summary>
/// A short text per resource that changes whenever the resource changes, read in one query per kind: the <c>Version</c> column where a kind
/// keeps one (variable sets, deployment processes, library variable sets, certificates), the concurrency token of a server task, the name of a
/// target tag (its only editable field), and otherwise the <c>LastModifiedDate</c> stamped on every save. An id that matches nothing is <see cref="Absent"/>.
/// </summary>
public interface IResourceStateStamps : IScopedDependency
{
    const string Absent = "absent";

    /// <summary>Every kind a stamp can be read for; a <see cref="ResourceKind"/> left out of it fails <see cref="StampAsync"/>.</summary>
    IReadOnlyCollection<ResourceKind> Kinds { get; }

    Task<IReadOnlyDictionary<int, string>> StampAsync(ResourceKind kind, IReadOnlyCollection<int> ids, CancellationToken ct);
}
