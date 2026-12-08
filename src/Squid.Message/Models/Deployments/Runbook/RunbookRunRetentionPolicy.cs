namespace Squid.Message.Models.Deployments.Runbook;

public enum RunbookRunRetentionMode
{
    Default,
    Forever,
    Runs,
    Days
}

public sealed record RunbookRunRetentionPolicy(RunbookRunRetentionMode Mode, int? Quantity = null);
