namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>The repository a package is fetched from, and the access token for it. Read with EF; written through <c>IAppSourceStore</c> and by the runs themselves.</summary>
public class AppSource : IEntity<int>
{
    public int Id { get; set; }

    public int SpaceId { get; set; }
    public string PackageId { get; set; }

    // Null until the package is an app. Until then the token is only for the person who gave it.
    public int? ProjectId { get; set; }

    // The page address as given, null until something was fetched from it, and the repository in it, which the token is for.
    public string Address { get; set; }
    public string Repository { get; set; }

    public string ProtectedAccessToken { get; set; }
    public int UserId { get; set; }
    public DateTimeOffset? AccessTokenDate { get; set; }
    public DateTimeOffset? AccessTokenRefusedDate { get; set; }

    public DateTimeOffset UpdatedDate { get; set; }
}
