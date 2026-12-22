using System.Text.Json.Nodes;

namespace Squid.Core.Services.ResourceTypes;

/// <summary>
/// The stored side of an edit of a catalog's kind, for the kinds whose resources may hold what their catalog does not describe (a feed imported or
/// made before the catalog, the built-in feed): the resource the edit names, as the edit message's JSON shows it (its discriminator and its shaped
/// objects). An AI agent sending such a resource back is then only refused for the issues it brings, not for those the resource already had.
/// </summary>
public interface IResourceTypeStore : IScopedDependency
{
    /// <summary>The edit message type it reads the stored side of.</summary>
    Type EditType { get; }

    /// <summary>The stored resource <paramref name="edit"/> names, as JSON; null when there is none.</summary>
    Task<JsonObject> StoredBodyAsync(object edit, CancellationToken ct);
}
