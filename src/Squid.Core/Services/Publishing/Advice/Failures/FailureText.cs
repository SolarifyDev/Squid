using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>What is known about a failed publish, every value of it cleaned already.</summary>
internal sealed record FailureParts(string Code, string Detail, string Port, string Page, IReadOnlyList<string> Variables, IReadOnlyList<string> Facts, IReadOnlyList<string> Output);

/// <summary>All that is sent about a failed publish, in the very characters a person is shown.</summary>
internal sealed class FailureText
{
    public FailureText(FailureParts parts)
    {
        Parts = parts;
        Text = Write(parts);
        Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Text))).ToLowerInvariant();
    }

    public FailureParts Parts { get; }

    public string Text { get; }

    public string Sha256 { get; }

    // Only the lines of the output have numbers, so a quote can name no other.
    private static string Write(FailureParts parts)
    {
        var text = new StringBuilder();

        text.Append("Why it failed: ").Append(parts.Code).Append(parts.Detail == null ? string.Empty : $" ({parts.Detail})").Append('\n');
        text.Append("Port of the app: ").Append(parts.Port ?? "not set").Append('\n');
        text.Append("Page that is checked: ").Append(parts.Page == null ? "not set" : JsonSerializer.Serialize(parts.Page)).Append('\n');
        text.Append("Variables, by name only: ").Append(parts.Variables.Count == 0 ? "none" : string.Join(", ", parts.Variables)).Append('\n');

        if (parts.Facts.Count > 0) text.Append("\nFound in the project before:\n").AppendJoin('\n', parts.Facts.Select(f => $"- {f}")).Append('\n');

        text.Append("\nThe last lines the app or its build wrote:\n");

        for (var i = 0; i < parts.Output.Count; i++) text.Append(i + 1).Append("| ").Append(parts.Output[i]).Append('\n');

        return text.ToString();
    }
}
