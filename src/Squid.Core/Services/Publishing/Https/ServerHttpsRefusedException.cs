namespace Squid.Core.Services.Publishing.Https;

/// <summary>Nothing was changed; the message says why in plain words.</summary>
public sealed class ServerHttpsRefusedException(string reason) : InvalidOperationException($"Https was not changed: {reason}")
{
    public string Reason { get; } = reason;
}
