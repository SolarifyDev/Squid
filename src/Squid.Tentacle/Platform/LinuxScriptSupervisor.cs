using System.Diagnostics;
using System.Runtime.InteropServices;
using Squid.Tentacle.ScriptExecution;

namespace Squid.Tentacle.Platform;

/// <summary>
/// An isolated Linux subreaper per script. Orphaned descendants return to this
/// process even after setsid, setpgid, or a double fork.
/// </summary>
internal sealed class LinuxScriptSupervisor(string exitReceipt)
{
    internal const string Command = "--supervise-local-script";
    private const int SetChildSubreaper = 36;
    private const int NoChildren = 10;
    private const int Interrupted = 4;
    private const int NoHang = 1;
    private const int KillSignal = 9;

    internal bool HasExited() => File.Exists(exitReceipt);

    internal static Process Start(ProcessStartInfo startInfo, string receipt, bool allowDrainExemption)
    {
        var executable = startInfo.FileName;
        var arguments = startInfo.ArgumentList.ToArray();
        var assembly = typeof(LinuxScriptSupervisor).Assembly.Location;
        var (fileName, prefixArguments) = ResolveSupervisorInvocation(
            Environment.ProcessPath,
            assembly,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));

        startInfo.FileName = fileName;
        startInfo.ArgumentList.Clear();
        foreach (var prefix in prefixArguments)
            startInfo.ArgumentList.Add(prefix);

        foreach (var argument in new[] { Command, receipt, allowDrainExemption ? "1" : "0", executable }.Concat(arguments))
            startInfo.ArgumentList.Add(argument);

        startInfo.RedirectStandardInput = true;
        return Process.Start(startInfo) ?? throw new IOException("Could not start the Linux script supervisor.");
    }

    internal static (string FileName, string[] PrefixArguments) ResolveSupervisorInvocation(
        string? processPath,
        string assemblyLocation,
        string? dotnetHostPath)
    {
        if (string.IsNullOrEmpty(assemblyLocation))
            return (processPath!, Array.Empty<string>());

        var appHost = Path.ChangeExtension(assemblyLocation, null);
        if (IsAppHostProcess(processPath, appHost))
            return (appHost, Array.Empty<string>());

        var dotnet = !string.IsNullOrEmpty(dotnetHostPath)
            ? dotnetHostPath
            : (Path.GetFileName(processPath) == "dotnet" ? processPath! : "dotnet");
        return (dotnet, new[] { assemblyLocation });
    }

    internal static bool IsAppHostProcess(string? processPath, string appHost)
    {
        if (string.IsNullOrEmpty(processPath) || string.IsNullOrEmpty(appHost)) return false;
        if (string.Equals(processPath, appHost, StringComparison.Ordinal)) return true;

        try
        {
            var resolvedProcess = File.ResolveLinkTarget(processPath, returnFinalTarget: true)?.FullName ?? processPath;
            var resolvedAppHost = File.ResolveLinkTarget(appHost, returnFinalTarget: true)?.FullName ?? appHost;
            return string.Equals(resolvedProcess, resolvedAppHost, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static int Run(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args.Length < 4) return 125;

        var receipt = args[1];
        var allowDrainExemption = args[2] == "1";
        if (Prctl(SetChildSubreaper, 1, 0, 0, 0) != 0 || SetSession() < 0)
        {
            Console.Error.WriteLine("Could not establish Linux script supervision.");
            return SaveExitReceipt(receipt, 125);
        }

        // The Agent writes one byte to cancel, or the pipe reaches EOF if the
        // Agent dies. The existing self-upgrade handoff may continue after EOF.
        using var control = Console.OpenStandardInput();
        var signal = new byte[1];
        var stop = control.ReadAsync(signal.AsMemory()).AsTask();
        if (stop.IsCompleted) return SaveExitReceipt(receipt, 125);

        var startError = Spawn(args[3..], out var root);
        if (startError != 0)
        {
            Console.Error.WriteLine($"Could not launch the supervised script (errno {startError}).");
            return SaveExitReceipt(receipt, 125);
        }

        var rootExitCode = 125;
        var stopping = false;
        var stoppingPasses = 0;
        while (true)
        {
            var pid = WaitPid(-1, out var status, NoHang);
            if (pid == root) rootExitCode = (status & 127) == 0 ? status >> 8 : 128 + (status & 127);
            if (pid > 0) continue;
            if (pid < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == NoChildren) return SaveExitReceipt(receipt, rootExitCode);
                if (error == Interrupted) continue;
                Console.Error.WriteLine($"Could not reap the supervised script (errno {error}).");
                return 125;
            }

            if (stop.IsCompleted && (!allowDrainExemption || !stop.IsCompletedSuccessfully || stop.Result > 0
                    || !File.Exists(LocalScriptService.DrainExemptMarkerFileName)))
                stopping = true;

            if (stopping)
            {
                stoppingPasses = Math.Min(stoppingPasses + 1, 10);
                KillChildren();
            }

            Thread.Sleep(stopping ? 15 * stoppingPasses : 50);
        }
    }

    private static int SaveExitReceipt(string receipt, int exitCode)
    {
        AtomicFileWriter.WriteAllText(receipt, string.Empty);
        return exitCode;
    }

    private static void KillChildren()
    {
        // Only this supervisor calls waitpid for its children. Once identified
        // as ours, a PID cannot be recycled before the next waitpid. Killing
        // direct children reparents their survivors here for the next pass.
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 1 && int.TryParse(fields[1], out var parent) && parent == Environment.ProcessId)
                    Signal(pid, KillSignal);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
    }

    private static int Spawn(string[] command, out int pid)
    {
        // Keep the supervisor's cancellation pipe private. The script still
        // inherits the working directory, environment, stdout and stderr.
        using var argv = new NativeStrings(["/bin/sh", "-c", "exec \"$@\" </dev/null", "squid-script", .. command]);
        using var env = new NativeStrings(Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(pair => $"{pair.Key}={pair.Value}"));
        return PosixSpawn(out pid, "/bin/sh", IntPtr.Zero, IntPtr.Zero, argv.Pointer, env.Pointer);
    }

    private sealed class NativeStrings : IDisposable
    {
        private readonly IntPtr[] _strings;
        internal IntPtr Pointer { get; }

        internal NativeStrings(IEnumerable<string> strings)
        {
            _strings = strings.Select(Marshal.StringToCoTaskMemUTF8).Append(IntPtr.Zero).ToArray();
            Pointer = Marshal.AllocHGlobal(_strings.Length * IntPtr.Size);
            Marshal.Copy(_strings, 0, Pointer, _strings.Length);
        }

        public void Dispose()
        {
            foreach (var address in _strings) Marshal.FreeCoTaskMem(address);
            Marshal.FreeHGlobal(Pointer);
        }
    }

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, nuint value, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static extern int SetSession();

    [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static extern int WaitPid(int pid, out int status, int options);

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int signal);

    [DllImport("libc", EntryPoint = "posix_spawn")]
    private static extern int PosixSpawn(out int pid, string path, IntPtr actions, IntPtr attributes, IntPtr argv, IntPtr env);
}
