using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Assistant;
using Squid.Message.Response;

namespace Squid.Message.Commands.Assistant;

/// <summary>
/// Saves the assistant's model connection. <see cref="ApiKey"/> left out or empty keeps the stored key, but only while <see cref="Endpoint"/> still has
/// the origin it was stored for. <see cref="Enabled"/> needs the last successful connection test to match the endpoint, format, model and key being saved.
/// </summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Save the assistant's model connection settings.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateAssistantModelSettingsCommand : ICommand
{
    public bool Enabled { get; set; }

    public string Format { get; set; }

    public string Endpoint { get; set; }

    [SecretField] public string ApiKey { get; set; }

    public string Model { get; set; }

    /// <summary>Replaces all optional settings: one left out is unset, which means its default.</summary>
    public AssistantModelOptions Options { get; set; } = new();
}

public class UpdateAssistantModelSettingsResponse : SquidResponse<AssistantModelSettingsDto>
{
}

/// <summary>Tests connection settings that need not be saved yet: nothing in the settings changes, only the fingerprint of a fully passing test is remembered.</summary>
[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Test the assistant's model connection.")]
[ChangeRisk(ChangeRisk.Medium)]
[HumanOnly]
public class TestAssistantModelConnectionCommand : ICommand
{
    public string Format { get; set; }

    public string Endpoint { get; set; }

    /// <summary>Left out or empty means the stored key, only while <see cref="Endpoint"/> still has the origin it was stored for.</summary>
    [SecretField] public string ApiKey { get; set; }

    public string Model { get; set; }

    /// <summary>The optional settings to test with (the extra request fields and the output limit are sent to the model). Left out means the saved ones.</summary>
    public AssistantModelOptions Options { get; set; }
}

public class TestAssistantModelConnectionResponse : SquidResponse<AssistantModelConnectionTestResult>
{
}
