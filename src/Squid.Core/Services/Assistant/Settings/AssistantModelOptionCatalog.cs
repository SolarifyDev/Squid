using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>What an unset option stands for, after the defaults are applied: every value a run needs, none of them null except where "not set" is itself the meaning.</summary>
/// <param name="MaxRunDuration">Null: a run has no time limit.</param>
/// <param name="MaxOutputTokens">Null: not sent (a format that requires one sends its own).</param>
/// <param name="ExtraRequestFields">Null: nothing is added to the request body.</param>
/// <param name="AllowLocalEngines">Whether people may run the assistant on their own computer; an unset option stands for yes.</param>
public sealed record AssistantRunLimits(TimeSpan? MaxRunDuration, int MaxSteps, int? MaxOutputTokens, int ContextWindowTokens, int MaxConcurrentRuns, JsonObject ExtraRequestFields, bool AllowLocalEngines = true);

/// <summary>One setting: the single place that says what it is called, what it means, what an unset value stands for and what it may be. Validation and the descriptors a screen renders both read it.</summary>
public sealed record AssistantModelOptionDefinition(string Key, string Label, AssistantModelOptionKind Kind, string HelpText, string DefaultText, int? Default, int? Min, int? Max, Func<AssistantModelOptions, int?> Read, int? MaxLength = null, bool? DefaultBoolean = null);

/// <summary>The optional settings of the assistant, defined once. A new setting is a property of <see cref="AssistantModelOptions"/> plus one entry here: nothing is stored or mapped per setting.</summary>
public static class AssistantModelOptionCatalog
{
    public const int DefaultMaxSteps = 200;
    public const int DefaultContextWindowTokens = 128_000;
    public const int DefaultMaxConcurrentRuns = 10;
    public const int MaxExtraRequestFieldsBytes = 8 * 1024;

    /// <summary>The members of a request body the assistant owns: extra fields may not set or remove them.</summary>
    public static readonly IReadOnlyList<string> ForbiddenRequestFields = ["model", "messages", "system", "tools", "stream"];

    public static readonly IReadOnlyList<AssistantModelOptionDefinition> All =
    [
        new("maxRunMinutes", "Max run time (minutes)", AssistantModelOptionKind.Integer, "The longest one run may take. A run that is still going then stops with a limit error. Leave empty for no limit: a run ends only when it finishes, a person stops it, or the connection to the model breaks.", "No limit", null, 1, 1440, o => o.MaxRunMinutes),
        new("maxSteps", "Max model calls per run", AssistantModelOptionKind.Integer, "The most times one run may call the model (each answer, and each answer after tool results, is one call).", "200", DefaultMaxSteps, 1, 1000, o => o.MaxSteps),
        new("maxOutputTokens", "Max output tokens per call", AssistantModelOptionKind.Integer, "The most tokens the model may answer with in one call, sent as max_tokens (the field DeepSeek and Ollama take). OpenAI's reasoning models refuse max_tokens and want max_completion_tokens: for them put {\"max_tokens\": null, \"max_completion_tokens\": <the same number>} in Extra request fields. Leave empty to send none (the OpenAI format) or the format's own value (Anthropic, which requires one: 16000).", "Not sent (Anthropic: 16000)", null, 256, 200_000, o => o.MaxOutputTokens),
        new("contextWindowTokens", "Context window (tokens)", AssistantModelOptionKind.Integer, "The model's context window. The conversation sent with each call is cut down (oldest first) to fit it, leaving room for the answer and the tool definitions.", "128000", DefaultContextWindowTokens, 8_000, 2_000_000, o => o.ContextWindowTokens),
        new("maxConcurrentRuns", "Max concurrent runs (per replica)", AssistantModelOptionKind.Integer, "The most runs one server replica works on at the same time.", "10", DefaultMaxConcurrentRuns, 1, 100, o => o.MaxConcurrentRuns),
        new("extraRequestFields", "Extra request fields", AssistantModelOptionKind.JsonObject, $"A JSON object merged into every request body sent to the model, for provider features such as reasoning effort. An object inside it is merged into the one of the body; a null value removes a field. It may not contain {string.Join(", ", ForbiddenRequestFields.Select(f => $"\"{f}\""))}. At most {MaxExtraRequestFieldsBytes / 1024} KB.", "Nothing added", null, null, null, null, MaxExtraRequestFieldsBytes),
        new("allowLocalEngines", "Allow \"My computer\"", AssistantModelOptionKind.Boolean, "Whether people may run the assistant on their own computer, with a harness they installed there (Claude Code, Antigravity ...). It needs no model connection here. Switched off: nobody can pair a computer or start a conversation on one, and no work is handed to the computers already paired.", "On", null, null, null, null, null, true)
    ];

    public static List<AssistantModelOptionDescriptor> Describe() => All.Select(d => new AssistantModelOptionDescriptor { Key = d.Key, Label = d.Label, Kind = d.Kind, HelpText = d.HelpText, DefaultText = d.DefaultText, DefaultValue = d.Default, Min = d.Min, Max = d.Max, MaxLength = d.MaxLength, DefaultBoolean = d.DefaultBoolean }).ToList();

    /// <summary>What is wrong with <paramref name="options"/>, empty when they are fine. Null options are all unset.</summary>
    public static List<string> Validate(AssistantModelOptions options)
    {
        options ??= new AssistantModelOptions();

        return All.Where(d => d.Read != null).SelectMany(d => CheckRange(d, d.Read(options))).Concat(CheckExtraRequestFields(options.ExtraRequestFields)).ToList();
    }

    /// <summary>The options with every default applied. Assumes they are valid.</summary>
    public static AssistantRunLimits Resolve(AssistantModelOptions options)
    {
        options ??= new AssistantModelOptions();

        TimeSpan? maxRun = options.MaxRunMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;

        return new AssistantRunLimits(maxRun, options.MaxSteps ?? DefaultMaxSteps, options.MaxOutputTokens, options.ContextWindowTokens ?? DefaultContextWindowTokens, options.MaxConcurrentRuns ?? DefaultMaxConcurrentRuns, ToObject(options.ExtraRequestFields), options.AllowLocalEngines ?? true);
    }

    /// <summary>The options as they are stored and fingerprinted: an empty object of extra fields is "none", and the JSON text is compact.</summary>
    public static AssistantModelOptions Normalize(AssistantModelOptions options)
    {
        options ??= new AssistantModelOptions();

        var extra = ToObject(options.ExtraRequestFields);

        return new AssistantModelOptions
        {
            MaxRunMinutes = options.MaxRunMinutes,
            MaxSteps = options.MaxSteps,
            MaxOutputTokens = options.MaxOutputTokens,
            ContextWindowTokens = options.ContextWindowTokens,
            MaxConcurrentRuns = options.MaxConcurrentRuns,
            AllowLocalEngines = options.AllowLocalEngines,
            ExtraRequestFields = extra == null || extra.Count == 0 ? null : JsonDocument.Parse(extra.ToJsonString()).RootElement.Clone()
        };
    }

    /// <summary>The extra fields as a JSON object, or null when there are none (or they are not an object).</summary>
    public static JsonObject ToObject(JsonElement? extra) => extra is { ValueKind: JsonValueKind.Object } value ? JsonNode.Parse(value.GetRawText()) as JsonObject : null;

    private static IEnumerable<string> CheckRange(AssistantModelOptionDefinition definition, int? value)
    {
        if (value == null || value >= definition.Min && value <= definition.Max) return [];

        return [$"\"{definition.Label}\" must be between {definition.Min} and {definition.Max}"];
    }

    private static IEnumerable<string> CheckExtraRequestFields(JsonElement? extra)
    {
        var label = All.Single(d => d.Kind == AssistantModelOptionKind.JsonObject).Label;

        if (extra is not { } value || value.ValueKind == JsonValueKind.Null) return [];

        if (value.ValueKind != JsonValueKind.Object) return [$"\"{label}\" must be a JSON object"];

        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > MaxExtraRequestFieldsBytes) return [$"\"{label}\" must be at most {MaxExtraRequestFieldsBytes / 1024} KB"];

        var forbidden = value.EnumerateObject().Select(p => p.Name).Where(IsForbidden).ToList();

        return forbidden.Count == 0 ? [] : [$"\"{label}\" may not contain {string.Join(", ", forbidden.Select(f => $"\"{f}\""))}"];
    }

    public static bool IsForbidden(string field) => ForbiddenRequestFields.Contains(field, StringComparer.OrdinalIgnoreCase);
}
