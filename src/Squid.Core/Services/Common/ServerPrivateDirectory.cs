using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Squid.Core.Services.Common;

/// <summary>A server-private directory that cannot be used because something else owns it or planted it: the reason is in <see cref="Reason"/>.</summary>
public sealed class PrivateDirectoryException(string path, string reason) : InvalidOperationException($"'{path}' is not a private directory of this server: {reason}")
{
    public string Path { get; } = path;

    public string Reason { get; } = reason;
}

/// <summary>
/// The one place server-private temp directories are made. Scripts that run on the server share the unprivileged squid-runner account, and the temp folder is shared with
/// it, so a directory the server (root) later writes into must not be one the runner could have created first or swapped for a symlink. A directory made here is owned by the
/// server's own user, is not a link, and has no access for anyone else (a requested mode wider than owner-only, such as the script work root that scripts must traverse, is
/// the only exception). One that already exists is accepted when it passes the same checks (and tightened to the mode if it is wider), so a folder an earlier version made
/// keeps being used; one that does not pass (something else made it) is not used and the next candidate name is.
/// </summary>
public static class ServerPrivateDirectory
{
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode AccessBits = (UnixFileMode)0xFFF;

    private static readonly ConcurrentDictionary<(string Parent, string Name, UnixFileMode Mode), string> Resolved = new();

    /// <summary>The private folder <paramref name="name"/> in the temp directory (created on first use, remembered for the life of the process). Never throws: when nothing can be created it returns the plain path and the caller fails where it always did.</summary>
    public static string Resolve(string name, UnixFileMode mode = OwnerOnly)
        => Resolved.GetOrAdd((Path.GetTempPath(), name, mode), key => ResolveIn(key.Parent, key.Name, key.Mode, UnixFacts.Current));

    /// <summary>Creates (or validates) <paramref name="segments"/> one level at a time under <paramref name="root"/>, each owner-only, and returns the full path.</summary>
    public static string EnsureTree(string root, params string[] segments)
        => EnsureTree(root, UnixFacts.Current, segments);

    /// <summary>Refuses to write through a link: a file the server (root) is about to create or overwrite must not be a symlink to somewhere else.</summary>
    public static void EnsureNotLink(string file)
    {
        if (new FileInfo(file).LinkTarget != null)
            throw new PrivateDirectoryException(file, "it is a symbolic link");
    }

    internal static string EnsureTree(string root, UnixFacts facts, params string[] segments)
    {
        var path = root;

        foreach (var segment in segments)
        {
            path = Path.Combine(path, segment);

            Ensure(path, OwnerOnly, facts);
        }

        return path;
    }

    // Candidates in order: the plain name (what earlier versions used, so existing data and sweeps still find it), a name for this user, then a random one nobody can have predicted.
    internal static string ResolveIn(string parent, string name, UnixFileMode mode, UnixFacts facts)
    {
        var preferred = Path.Combine(parent, name);

        if (OperatingSystem.IsWindows()) return CreateOnWindows(preferred);

        WarnIfParentIsShared(parent);

        foreach (var candidate in new[] { preferred, Path.Combine(parent, $"{name}-{facts.Euid}"), Path.Combine(parent, $"{name}-{Guid.NewGuid():N}") })
        {
            if (TryEnsure(candidate, mode, facts)) return candidate == preferred ? candidate : UsedInstead(preferred, candidate);
        }

        return preferred;
    }

    private static string UsedInstead(string preferred, string candidate)
    {
        Log.Warning("{Preferred} was not usable as a private folder (something other than this server made it, or it is a link); using {Candidate} instead", preferred, candidate);

        return candidate;
    }

    private static string CreateOnWindows(string path)
    {
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "Could not create {Path}", path); }

        return path;
    }

    private static bool TryEnsure(string path, UnixFileMode mode, UnixFacts facts)
    {
        try
        {
            Ensure(path, mode, facts);

            return true;
        }
        catch (Exception ex) when (ex is PrivateDirectoryException or IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "Private folder candidate {Path} rejected", path);

            return false;
        }
    }

    private static void Ensure(string path, UnixFileMode mode, UnixFacts facts)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);

            return;
        }

        Directory.CreateDirectory(path, mode);

        Validate(path, mode, facts);
    }

    private static void Validate(string path, UnixFileMode mode, UnixFacts facts)
    {
        if (new DirectoryInfo(path).LinkTarget != null)
            throw new PrivateDirectoryException(path, "it is a symbolic link");

        var owner = facts.OwnerOf(path);

        if (owner != null && owner != facts.Euid)
            throw new PrivateDirectoryException(path, $"it is owned by uid {owner}, not by this server (uid {facts.Euid})");

        Tighten(path, mode);
    }

    private static void Tighten(string path, UnixFileMode mode)
    {
        var current = File.GetUnixFileMode(path);

        if ((current & AccessBits & ~mode) == 0) return;

        try { File.SetUnixFileMode(path, mode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PrivateDirectoryException(path, $"it allows access to others (mode {current}) and cannot be restricted: {ex.Message}");
        }
    }

    // An ancestor others can write to (and rename in) lets them swap our folder for theirs. The sticky bit (/tmp) forbids exactly that. Some deployments mount an emptyDir as /tmp
    // without it; refusing to run there would break a setup that works today, so this only warns.
    private static void WarnIfParentIsShared(string parent)
    {
        for (var dir = new DirectoryInfo(parent); dir != null; dir = dir.Parent)
        {
            if (!dir.Exists || IsSafeAncestor(dir.FullName)) continue;

            Log.Warning("{Directory} can be written to by other users and has no sticky bit, so they can replace the server's private folders under it; point TMPDIR at a directory only the server can write", dir.FullName);

            return;
        }
    }

    private static bool IsSafeAncestor(string path)
    {
        try
        {
            var mode = File.GetUnixFileMode(path);

            return (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0 || (mode & UnixFileMode.StickyBit) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return true;
        }
    }

    /// <summary>What the checks need to know about the system, so a directory made by another user can be simulated without being root.</summary>
    internal sealed record UnixFacts(uint Euid, Func<string, uint?> OwnerOf)
    {
        public static UnixFacts Current { get; } = new(CurrentEuid(), Libc.OwnerOf);

        private static uint CurrentEuid()
        {
            try { return OperatingSystem.IsWindows() ? 0 : Libc.geteuid(); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
        }
    }

    private static class Libc
    {
        private const int AtFdcwd = -100;
        private const int AtSymlinkNofollow = 0x100;
        private const uint StatxUid = 0x8;
        private const int StatxUidOffset = 20;

        [DllImport("libc", SetLastError = true)]
        public static extern uint geteuid();

        [DllImport("libc", SetLastError = true, EntryPoint = "statx")]
        private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte[] buffer);

        /// <summary>The owner of <paramref name="path"/> (the link itself, never what it points at), or null when the system cannot say: not Linux, or a libc without statx. The checks that need no owner still apply.</summary>
        public static uint? OwnerOf(string path)
        {
            if (!OperatingSystem.IsLinux()) return null;

            try
            {
                var buffer = new byte[256];

                if (Statx(AtFdcwd, path, AtSymlinkNofollow, StatxUid, buffer) != 0) return null;

                // stx_mask (offset 0) says which fields the kernel filled in; a uid it did not fill is not an owner.
                return (BitConverter.ToUInt32(buffer, 0) & StatxUid) != 0 ? BitConverter.ToUInt32(buffer, StatxUidOffset) : null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }
    }
}
