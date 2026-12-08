using System.Net.Security;
using System.Net.Sockets;

namespace Squid.Tentacle.Certificate;

/// <summary>
/// Asks a Halibut polling endpoint which certificate it is presenting RIGHT NOW, so the agent can choose which of its
/// trusted thumbprints to pin (Halibut's <c>ServiceEndPoint</c> pins exactly one). The probe is a TLS handshake that
/// sends no application data and is abandoned right after the certificate is seen.
///
/// <para>It deliberately accepts any certificate in the handshake: its result is only a HINT for choosing among
/// thumbprints the agent already trusts. The pin it leads to is validated strictly by Halibut on the real connection, and
/// <see cref="SelectPin"/> never returns a thumbprint outside the trusted set — an unknown certificate changes nothing.</para>
/// </summary>
public static class ServerCertificateProbe
{
    public static async Task<string> TryGetThumbprintAsync(Uri endpoint, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutSource.CancelAfter(timeout);

        string presented = null;

        try
        {
            using var client = new TcpClient();

            await client.ConnectAsync(endpoint.Host, endpoint.Port, timeoutSource.Token).ConfigureAwait(false);

            await using var ssl = new SslStream(client.GetStream(), false);

            var options = new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.Host,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    presented = certificate?.GetCertHashString();

                    return true;
                }
            };

            await ssl.AuthenticateAsClientAsync(options, timeoutSource.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The server rejects a client without a certificate right after the handshake's certificate exchange, so a
            // failure after the certificate was seen is expected; before it, there is simply nothing to report.
        }

        return presented;
    }

    /// <summary>The thumbprint to pin: the presented one when the agent trusts it, else the current pin while still trusted, else the first trusted one.</summary>
    public static string SelectPin(string presented, string currentPin, IReadOnlyList<string> trusted)
    {
        var match = presented == null ? null : trusted.FirstOrDefault(t => string.Equals(t, presented, StringComparison.OrdinalIgnoreCase));

        if (match != null) return match;

        if (currentPin != null && trusted.Contains(currentPin, StringComparer.OrdinalIgnoreCase)) return currentPin;

        return trusted.Count > 0 ? trusted[0] : currentPin;
    }
}
