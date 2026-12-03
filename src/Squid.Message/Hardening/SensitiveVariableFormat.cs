namespace Squid.Message.Hardening;

/// <summary>Wire envelope of a sensitive-variable payload: legacy <c>IV__</c> (AES-128-CBC, no MAC) or <c>V2__</c> (AES-256-GCM).</summary>
public enum SensitiveVariableFormat
{
    V1,
    V2
}
