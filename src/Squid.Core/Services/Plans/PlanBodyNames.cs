using System.Text.Json;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Property names of a plan operation must be unambiguous: the body binds case-insensitively and the last of two spellings wins, while a check
/// that reads the JSON may find the first. An operation that names a property twice, by spellings that differ only by case (or exactly), at any
/// depth of its body or among its route values, is refused before anything reads it.
/// </summary>
public static class PlanBodyNames
{
    /// <summary>The JSON pointer of the first property named twice in the operation; null when every name is unambiguous.</summary>
    public static string FirstAmbiguous(PlanOperationDto operation)
    {
        if (Duplicate(operation.RouteValues?.Keys ?? Enumerable.Empty<string>()) is { } route) return $"/routeValues/{route}";

        return operation.Body is { } body ? FirstAmbiguous(body, "/body") : null;
    }

    private static string FirstAmbiguous(JsonElement element, string pointer) => element.ValueKind switch
    {
        JsonValueKind.Object => Duplicate(element.EnumerateObject().Select(p => p.Name)) is { } name ? $"{pointer}/{name}" : element.EnumerateObject().Select(p => FirstAmbiguous(p.Value, $"{pointer}/{p.Name}")).FirstOrDefault(found => found != null),
        JsonValueKind.Array => element.EnumerateArray().Select((item, i) => FirstAmbiguous(item, $"{pointer}/{i}")).FirstOrDefault(found => found != null),
        _ => null
    };

    private static string Duplicate(IEnumerable<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return names.FirstOrDefault(name => !seen.Add(name));
    }
}
