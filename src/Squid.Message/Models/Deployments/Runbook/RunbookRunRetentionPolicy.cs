using System.Text.Json.Serialization;

namespace Squid.Message.Models.Deployments.Runbook;

[JsonConverter(typeof(JsonStringEnumConverter<RunbookRunRetentionMode>))]
public enum RunbookRunRetentionMode
{
    Default = 0,
    Forever = 1,
    Runs = 2,
    Days = 3
}

public sealed record RunbookRunRetentionPolicy(RunbookRunRetentionMode Mode, int? Quantity = null);
