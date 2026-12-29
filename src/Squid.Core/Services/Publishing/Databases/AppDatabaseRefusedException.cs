namespace Squid.Core.Services.Publishing.Databases;

/// <summary>The database is not backed up, restored or deleted now; the message says why in plain words.</summary>
public sealed class AppDatabaseRefusedException(string reason) : InvalidOperationException(reason);
