using System.Globalization;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>
/// The port and the page of the public part are the app's own: the environment has one of each, and what is stored there wins over the list, because Squid corrects a wrong port there. So a list that names them has to say them there as well,
/// or a port changed in the list would change nothing.
/// </summary>
internal static class PartInputs
{
    /// <summary>Adds what the given list says of its public part. What was given by its own name stays.</summary>
    public static void AddTo(Dictionary<string, string> inputs, IReadOnlyList<AppPart> given)
    {
        var part = given?.FirstOrDefault(p => p is { Public: true });

        Add(PlanInputNames.ContainerPort, part?.Port?.ToString(CultureInfo.InvariantCulture));
        Add(PlanInputNames.HealthPath, part?.HealthPath);

        void Add(string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && !inputs.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)) inputs[name] = value;
        }
    }

    /// <summary>
    /// Whether a list was given, so that it alone says the port and the page: what is stored may be of a part that was public before, or of the parts an app had that is one program again. An empty list for an app without parts says nothing.
    /// </summary>
    public static bool SaysAll(IReadOnlyList<AppPart> given, IReadOnlyList<AppPart> before) => given != null && (given.Count > 0 || before != null);

    /// <summary>The parts with the port and the page that are used now.</summary>
    public static List<AppPart> AsUsed(IReadOnlyList<AppPart> parts, int? port, string healthPath) => parts.Select(p => p.Public ? p with { Port = port ?? p.Port, HealthPath = healthPath ?? p.HealthPath } : p).ToList();
}
