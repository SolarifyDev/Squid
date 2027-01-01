using System.Globalization;
using System.Text.Json;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>Reads what a model gave with a call. Models write a number as text and the other way round; what is of no use reads as missing, and the checks refuse that.</summary>
internal static class AdviceToolArguments
{
    public static string PathOf(ModelToolCall call)
    {
        using var arguments = Parse(call);

        return TextOf(arguments, "path");
    }

    public static PackageProposal ProposalOf(ModelToolCall call)
    {
        using var arguments = Parse(call);

        return new PackageProposal
        {
            Kind = TextOf(arguments, "kind"),
            Value = TextOf(arguments, "value"),
            Name = TextOf(arguments, "name"),
            IsSecret = string.Equals(TextOf(arguments, "isSecret"), "true", StringComparison.OrdinalIgnoreCase),
            Reason = TextOf(arguments, "reason"),
            File = TextOf(arguments, "file"),
            Line = LineOf(arguments),
            Quote = TextOf(arguments, "quote")
        };
    }

    public static FailureExplanation ExplanationOf(ModelToolCall call)
    {
        using var arguments = Parse(call);

        return new FailureExplanation { Text = TextOf(arguments, "text"), Line = LineOf(arguments) ?? 0, Quote = TextOf(arguments, "quote") };
    }

    private static int? LineOf(JsonDocument arguments) => int.TryParse(TextOf(arguments, "line"), NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : null;

    private static JsonDocument Parse(ModelToolCall call) => JsonDocument.Parse(call.ArgumentsJson);

    private static string TextOf(JsonDocument arguments, string name)
    {
        if (!arguments.RootElement.TryGetProperty(name, out var value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null
        };
    }
}
