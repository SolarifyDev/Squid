using System.Text.Json;
using Squid.Message.Enums.Assistant;

namespace Squid.Message.Models.Assistant;

/// <summary>
/// The optional settings of the assistant's runs and of how it talks to the model. A value left out (null) means "use the default": what that default is, and each
/// setting's label, help and range, is defined once by the server and listed in <see cref="AssistantModelFormatDescriptor.Options"/>. The property names are the settings' keys.
/// </summary>
public class AssistantModelOptions : IBaseModel
{
    /// <summary>The longest one run may take, in minutes. Unset: a run has no time limit.</summary>
    public int? MaxRunMinutes { get; set; }

    /// <summary>The most model calls one run may make.</summary>
    public int? MaxSteps { get; set; }

    /// <summary>The most tokens the model may answer with in one call. Unset: not sent for the OpenAI format; a format that requires one sends its own.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>The model's context window, from which the part of the conversation sent to it is sized.</summary>
    public int? ContextWindowTokens { get; set; }

    /// <summary>The most runs one server replica works on at once.</summary>
    public int? MaxConcurrentRuns { get; set; }

    /// <summary>A JSON object merged into every request body (a null value removes a field of the body).</summary>
    public JsonElement? ExtraRequestFields { get; set; }

    /// <summary>Whether people may run the assistant on their own computer (pair a runner, start conversations on it, be handed its work). Unset: on.</summary>
    public bool? AllowLocalEngines { get; set; }
}

/// <summary>The assistant's model connection as saved. The API key is never part of it: <see cref="ApiKeyConfigured"/> says whether one is stored.</summary>
public class AssistantModelSettingsDto : IBaseModel
{
    public bool Enabled { get; set; }

    public string Format { get; set; }

    public string Endpoint { get; set; }

    public bool ApiKeyConfigured { get; set; }

    public string Model { get; set; }

    public AssistantModelOptions Options { get; set; } = new();

    /// <summary>Whether the saved endpoint, format, model and key are exactly what the last successful connection test checked. Enabling needs it.</summary>
    public bool TestedSuccessfully { get; set; }

    public DateTimeOffset? LastTestedDate { get; set; }
}

/// <summary>A setting a wire format takes, so a screen can render the form without knowing the format.</summary>
public class AssistantModelFieldDescriptor : IBaseModel
{
    /// <summary>The name of the property in the settings and the commands (<c>endpoint</c>, <c>apiKey</c>, <c>model</c>).</summary>
    public string Key { get; set; }

    public string Label { get; set; }

    public AssistantModelFieldKind Kind { get; set; }

    public bool Required { get; set; }

    public string Default { get; set; }

    public string Placeholder { get; set; }

    public string HelpText { get; set; }
}

/// <summary>A setting of <see cref="AssistantModelOptions"/>, so a screen can render the form without hard-coding the settings.</summary>
public class AssistantModelOptionDescriptor : IBaseModel
{
    /// <summary>The name of the property in <see cref="AssistantModelOptions"/> (<c>maxSteps</c>).</summary>
    public string Key { get; set; }

    public string Label { get; set; }

    public AssistantModelOptionKind Kind { get; set; }

    public string HelpText { get; set; }

    /// <summary>What an unset value means, in words (for example "No limit").</summary>
    public string DefaultText { get; set; }

    /// <summary>The number an unset value stands for; null when it is not a plain number.</summary>
    public int? DefaultValue { get; set; }

    /// <summary>What an unset <see cref="AssistantModelOptionKind.Boolean"/> setting stands for.</summary>
    public bool? DefaultBoolean { get; set; }

    /// <summary>The range of an <see cref="AssistantModelOptionKind.Integer"/> setting, both ends allowed.</summary>
    public int? Min { get; set; }

    public int? Max { get; set; }

    /// <summary>The longest a <see cref="AssistantModelOptionKind.JsonObject"/> setting may be, in bytes of its JSON text.</summary>
    public int? MaxLength { get; set; }
}

/// <summary>A wire format the server can speak to a model, and the settings it takes.</summary>
public class AssistantModelFormatDescriptor : IBaseModel
{
    /// <summary>The value saved in the settings. Saved settings refer to it: never change it.</summary>
    public string Kind { get; set; }

    public string DisplayName { get; set; }

    public string Description { get; set; }

    public List<AssistantModelFieldDescriptor> Fields { get; set; } = new();

    /// <summary>The optional run settings. The same list for every format; it is carried here so a screen needs one request for the whole form.</summary>
    public List<AssistantModelOptionDescriptor> Options { get; set; } = new();
}

public class AssistantModelCheckResult : IBaseModel
{
    public string Name { get; set; }

    public bool Passed { get; set; }

    /// <summary>What happened, in words. Never contains the API key or anything the provider answered.</summary>
    public string Reason { get; set; }

    /// <summary>What to change when the check failed; null when it passed.</summary>
    public string Suggestion { get; set; }
}

public class AssistantModelConnectionTestResult : IBaseModel
{
    public bool Passed { get; set; }

    public List<AssistantModelCheckResult> Checks { get; set; } = new();
}
