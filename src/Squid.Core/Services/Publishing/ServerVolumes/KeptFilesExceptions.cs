namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>The server did not say what became of the files; they may or may not be there.</summary>
public sealed class KeptFilesServerException(string serverName, string reason, bool mayBeDeleted = false) : InvalidOperationException($"{serverName} did not answer about the kept files: {reason.TrimEnd('.')}.{(mayBeDeleted ? " It is not known whether the files were deleted: look again." : string.Empty)}")
{
    public string ServerName { get; } = serverName;
}

/// <summary>The files are not deleted; the message says why in plain words.</summary>
public sealed class KeptFilesNotDeletableException(string reason) : InvalidOperationException($"The files were not deleted: {reason}")
{
    public string Reason { get; } = reason;
}
