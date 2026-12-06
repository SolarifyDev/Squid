namespace Squid.Message.Constants;

/// <summary>
/// The page a person enters a secret slot's value on: <c>/secrets/&lt;slotId&gt;</c> on Squid's own origin (the web app's route). It is a
/// contract with the web app and with the links agents hand to people, so it never changes. The link carries the slot id only, never a value
/// and never a credential: the page needs the person's own sign-in.
/// </summary>
public static class SecretSlotPages
{
    public const string FillPathTemplate = "/secrets/{0}";

    public static string FillPath(string slotId) => string.Format(FillPathTemplate, Uri.EscapeDataString(slotId ?? string.Empty));

    /// <summary>The page's absolute link under <paramref name="externalUrl"/>; the path alone when no external URL is configured.</summary>
    public static string FillUrl(string externalUrl, string slotId) => string.IsNullOrWhiteSpace(externalUrl) ? FillPath(slotId) : externalUrl.TrimEnd('/') + FillPath(slotId);
}
