using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Secrets.Exceptions;

/// <summary>No secret slot has the id for this caller: it does not exist, was purged, or belongs to someone else (never told apart).</summary>
public sealed class SecretSlotNotFoundException(string slotId) : InvalidOperationException("No secret slot of yours has that id"), IResourceNotFoundException
{
    public string SlotId { get; } = slotId;
}
