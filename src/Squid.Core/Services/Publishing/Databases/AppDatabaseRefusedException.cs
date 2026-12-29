namespace Squid.Core.Services.Publishing.Databases;

/// <summary>The database is neither backed up nor restored now; the message says why in plain words.</summary>
public sealed class AppDatabaseRefusedException(string reason) : InvalidOperationException(reason);
