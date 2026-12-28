namespace Squid.Message.Contracts;

/// <summary>A shared deployment-process message with an explicit Runbook context.</summary>
public interface IRunbookProcessScoped : ISpaceScoped
{
    int? RunbookId { get; }
}
