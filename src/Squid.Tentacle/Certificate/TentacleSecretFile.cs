using Serilog;
using Squid.Tentacle.Platform;

namespace Squid.Tentacle.Certificate;

/// <summary>
/// Hardens a file that holds the agent's identity (PFX, its password file, the subscription id): owner-only on Unix (0600), and on Windows
/// the owner plus SYSTEM and Administrators (the existing <see cref="IFilePermissionManager.RestrictToOwner"/>).
///
/// <para>The same handover rule as <c>register</c> (<see cref="Instance.InstanceOwnershipHandover"/>) keeps the service able to read it: when root
/// touches the file and the dedicated service user exists, the file ends up owned by that user. Without it, a <c>sudo squid-tentacle
/// new-certificate</c> would leave a root-owned 0600 file the service user cannot read. The handover comes FIRST: tightening to 0600 while the
/// file is still root's and then failing to hand it over would lock the service out, so when the handover fails the file is left exactly as it
/// was (logged). Everything is best-effort: a read-only mount or a file we do not own is logged and left as it is, never a crash.</para>
/// </summary>
internal static class TentacleSecretFile
{
    public static void Harden(string path) => Harden(path, FilePermissionManagerFactory.Resolve(), ServiceUserProviderFactory.Resolve());

    internal static void Harden(string path, IFilePermissionManager permissions, IServiceUserProvider serviceUsers)
    {
        if (!File.Exists(path)) return;

        try
        {
            if (!HandToServiceUserIfRoot(path, serviceUsers)) return;

            permissions.RestrictToOwner(path);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not restrict the permissions of {Path}; continuing", path);
        }
    }

    /// <summary>False only when a handover was due (root, service user exists) and failed: the caller must then not tighten the file.</summary>
    private static bool HandToServiceUserIfRoot(string path, IServiceUserProvider serviceUsers)
    {
        if (!serviceUsers.IsRunningElevated()) return true;

        var user = serviceUsers.DefaultServiceUser;

        if (string.IsNullOrEmpty(user) || !serviceUsers.ServiceUserExists(user)) return true;

        if (serviceUsers.TrySetOwnership(path, user)) return true;

        Log.Warning("Could not hand {Path} to service user {User}; leaving its permissions as they are so the service can still read it", path, user);

        return false;
    }
}
