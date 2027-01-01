namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>The publish waited while a newer one of the same app went online, so it is left out: it would put the older version back over it. Nothing of it was started.</summary>
/// <param name="version">The version that went online.</param>
public sealed class PublishOvertakenException(string version) : InvalidOperationException($"Left out: version {version} was published later and is online already. Publish this version again to go back to it.")
{
    public string Version { get; } = version;
}
