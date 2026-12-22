namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>An install command needs an address of Squid that neither the request nor the server's configuration gives; no ticket was issued.</summary>
public sealed class TargetEnrollmentServerUrlMissingException(string field, string setting) : InvalidOperationException($"Give {field}, the address the target reaches Squid at, or ask the operator to set {setting}")
{
    public const string ErrorKind = "EnrollmentServerUrlMissing";

    public string Field { get; } = field;
}
