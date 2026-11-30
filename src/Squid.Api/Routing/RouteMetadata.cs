namespace Squid.Api.Routing;

/// <summary>
/// Endpoint metadata of a canonical route: it answers with the envelope's status code and binds route values over the body and query string.
/// <see cref="CreatedAtTemplate"/> is the full template of the canonical GET of the resource the route creates; null when it creates none.
/// </summary>
public sealed record CanonicalRouteMetadata(string OperationId, string CreatedAtTemplate = null);

/// <summary>Endpoint metadata of a legacy route that has a canonical successor: it answers exactly as before and advertises <see cref="SuccessorTemplate"/>.</summary>
public sealed record LegacyRouteMetadata(string SuccessorHttpMethod, string SuccessorTemplate, DateTimeOffset DeprecatedSince);
