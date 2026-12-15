namespace Squid.Api.Assistant.Runs;

/// <summary>How much of a tool's answer goes to the model and to a person's screen: a long answer is cut at a limit and says so, so the model knows it is not seeing all of it.</summary>
public static class AssistantToolResultLimits
{
    public const int MaxResultChars = 16000;

    public const int PreviewChars = 300;

    public static string Cap(string text)
    {
        if (text == null || text.Length <= MaxResultChars) return text;

        return $"{text[..MaxResultChars]}\n[truncated: {text.Length - MaxResultChars} more characters not shown. Ask for less (a smaller page, a narrower question) to see the rest]";
    }

    public static string Preview(string text) => text == null || text.Length <= PreviewChars ? text : text[..PreviewChars] + "…";
}
