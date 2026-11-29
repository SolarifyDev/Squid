namespace Squid.Api.Routing;

/// <summary>Endpoint metadata of a canonical route: it answers with the envelope's status code and binds route values over the body and query string.</summary>
public sealed record CanonicalRouteMetadata(string OperationId);

/// <summary>Endpoint metadata of a legacy route: it answers exactly as before and advertises <see cref="SuccessorTemplate"/> as its successor.</summary>
public sealed record LegacyRouteMetadata(string OperationId, string SuccessorHttpMethod, string SuccessorTemplate, DateTimeOffset DeprecatedSince);
