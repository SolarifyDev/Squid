using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Squid.Tentacle.Platform;

/// <summary>Gives a local script its own POSIX process group before it can spawn children.</summary>
internal sealed class UnixScriptProcessGroup(int id)
{
    private const int NoSuchProcess = 3;
    private const int SigKill = 9;

    private const string LaunchInGroup = """
        set -m
        /bin/bash -p -c '
            control=$1
            shift
            printf "%s\n" "$$" > "$control/pid" || exit 125
            while [[ ! -f "$control/run" ]]; do
                [[ -d "$control" ]] || exit 125
                sleep 0.02
            done
            rm -f "$control/run"
            exec "$@"
        ' squid-script "$@" <&0 &
        leader=$!
        set +m
        wait "$leader"
        """;

    internal static (Process Process, UnixScriptProcessGroup? Group) Start(ProcessStartInfo startInfo)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return (StartProcess(startInfo), null);

        var control = Directory.CreateTempSubdirectory("squid-process-").FullName;
        var pidPath = Path.Combine(control, "pid");
        var runPath = Path.Combine(control, "run");
        var executable = startInfo.FileName;
        var arguments = startInfo.ArgumentList.ToArray();
        startInfo.FileName = "/bin/bash";
        startInfo.ArgumentList.Clear();
        foreach (var argument in new[] { "-p", "-c", LaunchInGroup, "squid-launch", control, executable }.Concat(arguments))
            startInfo.ArgumentList.Add(argument);

        Process? process = null;
        UnixScriptProcessGroup? group = null;
        var runPathCreated = false;
        try
        {
            process = StartProcess(startInfo);
            var started = Stopwatch.StartNew();
            while (started.Elapsed < TimeSpan.FromSeconds(5) && !process.HasExited)
            {
                if (File.Exists(pidPath) && int.TryParse(File.ReadAllText(pidPath), out var pid)
                    && pid > 1 && GetProcessGroup(pid) == pid)
                {
                    group = new UnixScriptProcessGroup(pid);
                    break;
                }
                Thread.Sleep(10);
            }
            if (group == null) throw new IOException("Could not start a separate script process group.");

            runPathCreated = true;
            using (File.Create(runPath)) { }
            var accepted = Stopwatch.StartNew();
            while (File.Exists(runPath) && !process.HasExited && accepted.Elapsed < TimeSpan.FromSeconds(5))
                Thread.Sleep(10);
            if (File.Exists(runPath)) throw new IOException("The script process group did not accept the launch.");

            return (process, group);
        }
        catch (Exception ex)
        {
            try { group?.Kill(); }
            catch { /* Best-effort cleanup of process group before killing outer launcher */ }

            try
            {
                if (process is { HasExited: false })
                    process.Kill(entireProcessTree: true);
            }
            catch { /* Best-effort cleanup if process already exited */ }
            finally
            {
                process?.Dispose();
            }

            if (!runPathCreated) throw new NotStartedException(ex);
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(control))
                    Directory.Delete(control, recursive: true);
            }
            catch { /* Best-effort cleanup of temporary control directory */ }
        }
    }

    internal void Kill()
    {
        if (Signal(-id, SigKill) != 0 && Marshal.GetLastPInvokeError() != NoSuchProcess)
            throw new IOException($"Could not stop script process group {id}.");
    }

    internal bool HasExited()
    {
        if (Signal(-id, 0) != 0)
            return Marshal.GetLastPInvokeError() == NoSuchProcess;

        // A killed orphan can remain a zombie until the system reaps it. It
        // can no longer run code, even though kill(group, 0) still finds it.
        var members = OperatingSystem.IsLinux() ? ReadLinuxGroupMembers() : ReadMacGroupMembers();
        if (members == null) return false;
        if (members.Any(state => state != 'Z')) return false;
        return members.Count > 0 || Signal(-id, 0) != 0 && Marshal.GetLastPInvokeError() == NoSuchProcess;
    }

    private List<char> ReadLinuxGroupMembers()
    {
        // The Linux Tentacle image omits procps.
        var members = new List<char>();
        foreach (var processDirectory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(processDirectory), out _)) continue;
            string stat;
            try
            {
                stat = File.ReadAllText(Path.Combine(processDirectory, "stat"));
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }

            // The process name is parenthesized and can itself contain spaces
            // and parentheses. The following fields are state, PPID and PGID.
            var endOfName = stat.LastIndexOf(')');
            if (endOfName < 0) throw new IOException("Malformed process status.");
            var fields = stat[(endOfName + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !int.TryParse(fields[2], out var groupId))
                throw new IOException("Malformed process group status.");
            if (groupId == id) members.Add(fields[0][0]);
        }
        return members;
    }

    private List<char>? ReadMacGroupMembers()
    {
        var info = new ProcessStartInfo("/bin/ps") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var argument in new[] { "-A", "-o", "pgid=", "-o", "stat=" })
            info.ArgumentList.Add(argument);

        using var ps = Process.Start(info)!;
        var output = ps.StandardOutput.ReadToEndAsync();
        if (!ps.WaitForExit(TimeSpan.FromSeconds(1)))
        {
            try { ps.Kill(); } catch { }
            return null;
        }
        if (ps.ExitCode != 0) return null;

        var members = new List<char>();
        foreach (var row in output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2 || !int.TryParse(fields[0], out var groupId)) return null;
            if (groupId == id) members.Add(fields[1][0]);
        }
        return members;
    }

    internal sealed class NotStartedException(Exception cause) : Exception(cause.Message, cause);

    private static Process StartProcess(ProcessStartInfo startInfo)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();
        return process;
    }

    [DllImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static extern int GetProcessGroup(int processId);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Signal(int processId, int signal);
}
