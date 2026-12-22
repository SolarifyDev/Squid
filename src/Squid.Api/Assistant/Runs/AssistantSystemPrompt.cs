using System.Reflection;

namespace Squid.Api.Assistant.Runs;

/// <summary>The assistant's system prompt: a text compiled into the server (<c>SystemPrompt.txt</c>), with the name of the space it works in filled in.</summary>
public static class AssistantSystemPrompt
{
    public const string ResourceName = "Squid.Api.Assistant.SystemPrompt.txt";

    public const string SpacePlaceholder = "{space}";

    private static readonly Lazy<string> Template = new(ReadTemplate);

    public static string For(string spaceName) => Template.Value.Replace(SpacePlaceholder, spaceName, StringComparison.Ordinal);

    private static string ReadTemplate()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName) ?? throw new InvalidOperationException($"The assistant's system prompt ({ResourceName}) is not compiled into the server");
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }
}
