using Renci.SshNet;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

/// <summary>
/// Orders the algorithms offered to the server so modern ones are negotiated first (the client's order wins). Nothing is removed:
/// a legacy server that only speaks an old algorithm still connects, it is just the last choice.
/// </summary>
public static class SshAlgorithmPreference
{
    internal static readonly string[] KeyExchange =
    {
        "mlkem768x25519-sha256", "sntrup761x25519-sha512", "sntrup761x25519-sha512@openssh.com", "curve25519-sha256", "curve25519-sha256@libssh.org",
        "ecdh-sha2-nistp256", "ecdh-sha2-nistp384", "ecdh-sha2-nistp521", "diffie-hellman-group-exchange-sha256", "diffie-hellman-group16-sha512",
        "diffie-hellman-group18-sha512", "diffie-hellman-group14-sha256"
    };

    internal static readonly string[] Encryption = { "chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes128-gcm@openssh.com", "aes256-ctr", "aes192-ctr", "aes128-ctr" };

    internal static readonly string[] Mac = { "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256-etm@openssh.com", "hmac-sha2-512", "hmac-sha2-256" };

    // Pinned to SSH.NET's current order on purpose: which key type a host presents follows this order, and a recorded fingerprint is of ONE key,
    // so a library upgrade that reordered it would make a legitimate host present another key and look changed.
    internal static readonly string[] HostKey =
    {
        "ssh-ed25519-cert-v01@openssh.com", "ecdsa-sha2-nistp256-cert-v01@openssh.com", "ecdsa-sha2-nistp384-cert-v01@openssh.com", "ecdsa-sha2-nistp521-cert-v01@openssh.com",
        "rsa-sha2-512-cert-v01@openssh.com", "rsa-sha2-256-cert-v01@openssh.com", "ssh-rsa-cert-v01@openssh.com", "ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521", "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"
    };

    public static void PreferModern(ConnectionInfo connectionInfo)
    {
        MoveToFront(connectionInfo.KeyExchangeAlgorithms, KeyExchange);
        MoveToFront(connectionInfo.Encryptions, Encryption);
        MoveToFront(connectionInfo.HmacAlgorithms, Mac);
        MoveToFront(connectionInfo.HostKeyAlgorithms, HostKey);
    }

    /// <summary>The preferred names present in the dictionary first, in preference order; every other entry after them in its existing order.</summary>
    internal static void MoveToFront<T>(IDictionary<string, T> algorithms, IReadOnlyList<string> preferred)
    {
        var existing = algorithms.ToList();
        var first = preferred.Where(algorithms.ContainsKey).Select(name => existing.First(e => e.Key == name)).ToList();
        var ordered = first.Concat(existing.Where(e => !preferred.Contains(e.Key))).ToList();

        if (ordered.SequenceEqual(existing)) return;

        algorithms.Clear();

        foreach (var entry in ordered) algorithms.Add(entry);
    }
}
