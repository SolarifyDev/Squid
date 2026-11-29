using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

namespace Squid.Api.Routing;

/// <summary>
/// The headers a legacy route answers with: <c>Deprecation</c> (RFC 9745, the date as a structured-field date) and
/// <c>Link: &lt;successor&gt;; rel="successor-version"</c> (RFC 8288). The successor path is filled from the request's route values and
/// stops before the first parameter the request does not carry (e.g. an id the legacy route took in its body), so it is always a valid URI.
/// </summary>
public static class LegacyRouteHeaders
{
    public const string Deprecation = "Deprecation";

    public const string Link = "Link";

    public static string DeprecationValue(LegacyRouteMetadata metadata) => $"@{metadata.DeprecatedSince.ToUnixTimeSeconds()}";

    public static string LinkValue(LegacyRouteMetadata metadata, string pathBase, RouteValueDictionary routeValues) => $"<{pathBase}{SuccessorPath(metadata.SuccessorTemplate, routeValues)}>; rel=\"successor-version\"";

    public static string SuccessorPath(string template, RouteValueDictionary routeValues)
    {
        var segments = RoutePatternFactory.Parse(template).PathSegments.Select(s => ResolveSegment(s, routeValues)).TakeWhile(s => s != null);

        return "/" + string.Join("/", segments);
    }

    private static string ResolveSegment(RoutePatternPathSegment segment, RouteValueDictionary routeValues)
    {
        var parts = segment.Parts.Select(p => ResolvePart(p, routeValues)).ToList();

        return parts.Contains(null) ? null : string.Concat(parts);
    }

    private static string ResolvePart(RoutePatternPart part, RouteValueDictionary routeValues) => part switch
    {
        RoutePatternLiteralPart literal => literal.Content,
        RoutePatternSeparatorPart separator => separator.Content,
        RoutePatternParameterPart parameter => routeValues.TryGetValue(parameter.Name, out var value) && value != null ? Uri.EscapeDataString(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!) : null,
        _ => null
    };
}
