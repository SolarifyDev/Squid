using System.Text;
using System.Text.Json;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>
/// Turns the arguments text a model wrote for a tool call into a <see cref="ModelToolCall"/>. Arguments that are not one JSON object, or that name a key twice (which the tool run cannot
/// take), no longer end the run: the call keeps <c>{}</c>, so the stored conversation always holds arguments both request builders can parse, and carries the error the model is told so it can correct itself.
/// </summary>
public static class ModelToolArguments
{
    private const int MaxEchoedChars = 64;

    public static ModelToolCall ToCall(string id, string name, string rawArguments)
    {
        if (string.IsNullOrWhiteSpace(rawArguments)) return new ModelToolCall(id, name, "{}");

        var problem = FindProblem(rawArguments);

        return problem == null ? new ModelToolCall(id, name, rawArguments) : new ModelToolCall(id, name, "{}") { ArgumentsError = BuildError(name, problem) };
    }

    private static string BuildError(string name, string problem) => $"The arguments of {Shorten(name)} were not valid JSON ({problem}). Nothing was run. Send the call again with its arguments as one valid JSON object.";

    /// <summary>What is wrong with the arguments text (null when nothing is): one pass over the tokens for valid JSON, one object at the root and no object that names a key twice.</summary>
    public static string FindProblem(string raw)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw));
            var keys = new Stack<HashSet<string>>();
            var first = true;

            while (reader.Read())
            {
                if (first && reader.TokenType != JsonTokenType.StartObject) return "the value is not an object";

                first = false;

                if (reader.TokenType == JsonTokenType.StartObject) keys.Push(new HashSet<string>(StringComparer.Ordinal));
                else if (reader.TokenType == JsonTokenType.EndObject) keys.Pop();
                else if (reader.TokenType == JsonTokenType.String) reader.GetString();
                else if (reader.TokenType == JsonTokenType.PropertyName && !keys.Peek().Add(reader.GetString())) return $"the key \"{Shorten(reader.GetString())}\" appears twice in one object";
            }

            return null;
        }
        catch (JsonException)
        {
            return "the text could not be read as JSON";
        }
        catch (InvalidOperationException)
        {
            // Such as "\ud83d" alone: whoever reads it later, or sends it back to the model, would fail on it.
            return "a text in it holds half a character";
        }
    }

    private static string Shorten(string text) => text == null || text.Length <= MaxEchoedChars ? text : text[..MaxEchoedChars] + "...";
}
