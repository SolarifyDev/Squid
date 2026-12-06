namespace Squid.Message.Constants;

/// <summary>
/// The page a person uploads a package file on when their AI tool has no shell: <c>/uploads/&lt;ticket&gt;</c> on Squid's own origin (the web
/// app's route). It is a contract with the web app and with the links agents hand to people, so it never changes. The page sends the file to
/// the ticket's upload URL; the ticket in the link is the only credential it needs, so the link is as sensitive as the upload URL.
/// </summary>
public static class PackageUploadPages
{
    /// <summary>The page's path, followed by the ticket.</summary>
    public const string Prefix = "/uploads/";

    public static string PagePath(string ticket) => Prefix + Uri.EscapeDataString(ticket ?? string.Empty);
}
