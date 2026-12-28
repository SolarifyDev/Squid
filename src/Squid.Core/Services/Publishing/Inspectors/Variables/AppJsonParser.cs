using System.Text.Json;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>The variables of a Heroku <c>app.json</c>: <c>"env": { "NAME": "value" }</c>, or an object with <c>value</c>, <c>required</c> and <c>generator</c>. Another kind of <c>app.json</c>, or one that is not valid, names none.</summary>
internal static class AppJsonParser
{
    public static IEnumerable<ExampleVariable> Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);

            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object) return [];

            return env.EnumerateObject().Select(p => Read(p, text)).ToList();
        }
        // An invalid UTF-16 surrogate in a string makes reading it throw InvalidOperationException rather than JsonException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static ExampleVariable Read(JsonProperty property, string text)
    {
        var line = LineOf(property.Name, text);

        if (property.Value.ValueKind != JsonValueKind.Object) return new ExampleVariable(property.Name, TextOf(property.Value), line);

        return new ExampleVariable(property.Name, property.Value.TryGetProperty("value", out var value) ? TextOf(value) : null, line)
        {
            Generated = property.Value.TryGetProperty("generator", out var generator) && TextOf(generator) == "secret",
            Optional = property.Value.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.False
        };
    }

    private static string TextOf(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The JSON reader does not say where a name is; its first mention after "env" is it.
    private static int? LineOf(string name, string text)
    {
        var at = text.IndexOf('"' + name + '"', Math.Max(0, text.IndexOf("\"env\"", StringComparison.Ordinal)), StringComparison.Ordinal);

        return at < 0 ? null : text.AsSpan(0, at).Count('\n') + 1;
    }
}
