namespace Squid.Core.Services.Packages.Storage.Exceptions;

/// <summary>The blob is there, but Squid has no right to read it. Where it is is in the inner exception alone.</summary>
public sealed class PackageBlobUnreadableException(string key, Exception inner) : InvalidOperationException("The file of this package is stored, but Squid has no right to read it. Squid's log says where it is.", inner)
{
    public string Key { get; } = key;
}
