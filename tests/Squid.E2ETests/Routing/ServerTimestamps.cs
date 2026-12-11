using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Squid.E2ETests.Routing;

/// <summary>
/// Puts every ISO timestamp in a JSON document at the precision Postgres stores. A write answers with the value .NET stamped (100 ns ticks on
/// Linux), a later read with the value Postgres kept (microseconds), so the two only compare equal once both are cut to microseconds.
/// </summary>
public static class ServerTimestamps
{
    private const int StoredDigits = 6;

    private static readonly Regex Fraction = new("(?<=T\\d{2}:\\d{2}:\\d{2})\\.(\\d+)", RegexOptions.Compiled);

    public static string AtStoredPrecision(JsonNode node) => Fraction.Replace(node.ToJsonString(), Truncate);

    private static string Truncate(Match match)
    {
        var digits = match.Groups[1].Value.PadRight(StoredDigits, '0')[..StoredDigits].TrimEnd('0');

        return digits.Length == 0 ? string.Empty : "." + digits;
    }
}
