using Squid.Message.Enums.Assistant;

namespace Squid.Message.Models.Assistant;

/// <summary>The limits of one assistant run. The defaults here are the code defaults a new instance starts with.</summary>
public class AssistantModelLimits : IBaseModel
{
    public const int DefaultMaxConcurrentConversations = 3;
    public const int DefaultMaxTurnsPerRun = 25;
    public const int DefaultMaxOutputTokensPerTurn = 4096;
    public const int DefaultMaxRunDurationSeconds = 300;

    public int MaxConcurrentConversations { get; set; } = DefaultMaxConcurrentConversations;

    public int MaxTurnsPerRun { get; set; } = DefaultMaxTurnsPerRun;

    public int MaxOutputTokensPerTurn { get; set; } = DefaultMaxOutputTokensPerTurn;

    public int MaxRunDurationSeconds { get; set; } = DefaultMaxRunDurationSeconds;
}

/// <summary>The assistant's model connection as saved. The API key is never part of it: <see cref="ApiKeyConfigured"/> says whether one is stored.</summary>
public class AssistantModelSettingsDto : IBaseModel
{
    public bool Enabled { get; set; }

    public string Format { get; set; }

    public string Endpoint { get; set; }

    public bool ApiKeyConfigured { get; set; }

    public string Model { get; set; }

    public AssistantModelLimits Limits { get; set; } = new();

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

/// <summary>A wire format the server can speak to a model, and the settings it takes.</summary>
public class AssistantModelFormatDescriptor : IBaseModel
{
    /// <summary>The value saved in the settings. Saved settings refer to it: never change it.</summary>
    public string Kind { get; set; }

    public string DisplayName { get; set; }

    public string Description { get; set; }

    public List<AssistantModelFieldDescriptor> Fields { get; set; } = new();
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
