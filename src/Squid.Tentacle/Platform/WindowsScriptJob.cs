using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Squid.Tentacle.Platform;

/// <summary>A private Windows job that contains a script before any script code can run.</summary>
internal sealed class WindowsScriptJob : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int BasicAccountingInformation = 1;
    private const int BasicProcessIdList = 3;
    private const int ExtendedLimitInformation = 9;
    private const int HandleListAttribute = 0x00020002;
    private const int JobListAttribute = 0x0002000D;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const int ErrorAccessDenied = 5;
    private const int ErrorMoreData = 234;
    private const int ErrorInvalidParameter = 87;
    private const uint ProcessStopAccess = 0x00100000 | 0x1000 | 0x0001; // Synchronize, query limited information, terminate.
    private const uint WaitTimeout = 258;
    private readonly SafeFileHandle _job;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly CancellationTokenSource _outputCancellation = new();
    private readonly object _gate = new();
    private readonly Dictionary<uint, SafeFileHandle> _terminating = new();
    private bool _disposed;

    private WindowsScriptJob(SafeFileHandle job, StreamReader stdout, StreamReader stderr)
    {
        _job = job;
        _stdout = stdout;
        _stderr = stderr;
    }

    internal static (Process Process, WindowsScriptJob Job) Start(ProcessStartInfo info)
    {
        var processMayHaveRun = false;
        try
        {
            return StartCore(info, ref processMayHaveRun);
        }
        catch (Exception ex) when (!processMayHaveRun)
        {
            throw new NotStartedException(ex);
        }
    }

    internal sealed class NotStartedException(Exception cause) : Exception(cause.Message, cause);

    private static (Process Process, WindowsScriptJob Job) StartCore(ProcessStartInfo info, ref bool processMayHaveRun)
    {
        var job = CreateJobObjectW(0, null);
        try
        {
            if (job.IsInvalid) throw NativeError("CreateJobObject");
            // No BREAKAWAY/SILENT_BREAKAWAY and no inheritable job handle.
            var limit = new JobExtendedLimit { Basic = new JobBasicLimit { LimitFlags = KillOnJobClose } };
            if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limit, Marshal.SizeOf<JobExtendedLimit>()))
                throw NativeError("SetInformationJobObject");

            var stdout = OpenOutputPipe(info.StandardOutputEncoding ?? Console.OutputEncoding, out var childStdout);
            try
            {
                using var outputHandleOwner = childStdout;
                var stderr = OpenOutputPipe(info.StandardErrorEncoding ?? Console.OutputEncoding, out var childStderr);
                try
                {
                    using var errorHandleOwner = childStderr;
                    using var childStdin = OpenInputHandle();
                    var process = StartInJob(info, job, childStdin, childStdout.SafePipeHandle, childStderr.SafePipeHandle,
                        ref processMayHaveRun);
                    return (process, new WindowsScriptJob(job, stdout, stderr));
                }
                catch
                {
                    stderr.Dispose();
                    throw;
                }
            }
            catch
            {
                stdout.Dispose();
                throw;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    private static Process StartInJob(ProcessStartInfo info, SafeFileHandle job, SafeFileHandle input,
        SafePipeHandle output, SafePipeHandle error, ref bool processMayHaveRun)
    {
        var size = (nuint)0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        if (size == 0) throw NativeError("InitializeProcThreadAttributeList");

        var attributes = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size))
                throw NativeError("InitializeProcThreadAttributeList");

            nint values = 0;
            try
            {
                values = Marshal.AllocHGlobal(4 * IntPtr.Size);
                return StartWithAttributes(info, job, input, output, error, attributes, values, ref processMayHaveRun);
            }
            finally
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(values);
            }
        }
        finally { Marshal.FreeHGlobal(attributes); }
    }

    private static Process StartWithAttributes(ProcessStartInfo info, SafeFileHandle job, SafeFileHandle input,
        SafePipeHandle output, SafePipeHandle error, nint attributes, nint values, ref bool processMayHaveRun)
    {
        nint environment = 0;
        try
        {
            Marshal.WriteIntPtr(values, job.DangerousGetHandle());
            Marshal.WriteIntPtr(values, IntPtr.Size, input.DangerousGetHandle());
            Marshal.WriteIntPtr(values, 2 * IntPtr.Size, output.DangerousGetHandle());
            Marshal.WriteIntPtr(values, 3 * IntPtr.Size, error.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attributes, 0, JobListAttribute, values, (nuint)IntPtr.Size, 0, 0)
                || !UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, values + IntPtr.Size, (nuint)(3 * IntPtr.Size), 0, 0))
                throw NativeError("UpdateProcThreadAttribute");

            var startup = new StartupInfoEx
            {
                Info = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = 0x100, // STARTF_USESTDHANDLES
                    Input = input.DangerousGetHandle(),
                    Output = output.DangerousGetHandle(),
                    Error = error.DangerousGetHandle()
                },
                Attributes = attributes
            };

            environment = Marshal.StringToHGlobalUni(string.Join('\0', info.Environment
                .Where(pair => pair.Value != null)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0");
            var command = new StringBuilder(QuoteArgument(info.FileName));
            foreach (var argument in info.ArgumentList)
                command.Append(' ').Append(QuoteArgument(argument));

            var flags = CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent;
            if (info.CreateNoWindow) flags |= CreateNoWindow;
            var workingDirectory = string.IsNullOrEmpty(info.WorkingDirectory) ? null : info.WorkingDirectory;
            if (!CreateProcessW(null, command, 0, 0, true, flags, environment, workingDirectory, ref startup, out var native))
            {
                throw NativeError("CreateProcess (script job)");
            }

            using var processHandle = new SafeFileHandle(native.Process, ownsHandle: true);
            using var threadHandle = new SafeFileHandle(native.Thread, ownsHandle: true);
            var process = Process.GetProcessById(checked((int)native.ProcessId));
            try
            {
                // Open the managed process handle while the original is still suspended and pinned.
                // Any failure before ResumeThread leaves the child suspended in a KillOnJobClose job,
                // which StartCore disposes to guarantee no script code ever runs.
                _ = process.SafeHandle;
                processMayHaveRun = true;
                if (ResumeThread(threadHandle) == uint.MaxValue)
                {
                    processMayHaveRun = false;
                    throw NativeError("ResumeThread");
                }
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(environment);
        }
    }

    private static StreamReader OpenOutputPipe(Encoding encoding, out NamedPipeClientStream child)
    {
        var name = $"squid-script-{Guid.NewGuid():N}";
        var parent = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            child = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.None,
                TokenImpersonationLevel.Anonymous, HandleInheritability.Inheritable);
            try
            {
                child.Connect(5000);
                parent.WaitForConnection();
                return new StreamReader(parent, encoding);
            }
            catch
            {
                child.Dispose();
                throw;
            }
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenInputHandle()
    {
        var current = GetCurrentProcess();
        var input = GetStdHandle(-10);
        if (input != 0 && input != -1 && DuplicateHandle(current, input, current, out var copy, 0, true, 2))
            return copy;

        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        var nul = CreateFileW("NUL", 0x80000000, 3, ref security, 3, 0, 0);
        if (!nul.IsInvalid) return nul;
        var error = NativeError("Open script stdin");
        nul.Dispose();
        throw error;
    }

    // Windows argv quoting: backslashes before a quote (including the closing quote) must be doubled.
    private static string QuoteArgument(string value)
    {
        var result = new StringBuilder().Append('"');
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }

    internal bool HasExited()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            return HasExitedUnderLock();
        }
    }

    private bool HasExitedUnderLock()
    {
        foreach (var (pid, process) in _terminating)
        {
            if (!IsSignaled(process)) continue;
            _terminating.Remove(pid);
            process.Dispose();
        }

        return _terminating.Count == 0 && GetActiveProcessCount() == 0;
    }

    // Keep handles across retries. A successful termination request is not itself evidence of exit.
    internal bool StopAndVerify(TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            lock (_gate)
            {
                if (_disposed) return false;
                if (HasExitedUnderLock()) return true;
                foreach (var pid in ReadMemberIds())
                {
                    if (elapsed.Elapsed >= timeout) return false;
                    RequestStop(pid);
                }
            }

            Thread.Sleep(25);
        } while (elapsed.Elapsed < timeout);

        return HasExited();
    }

    private uint GetActiveProcessCount()
    {
        if (!QueryInformationJobObject(_job, BasicAccountingInformation, out var info, Marshal.SizeOf<JobAccounting>(), 0))
            throw NativeError("QueryInformationJobObject (accounting)");
        return info.ActiveProcesses;
    }

    private uint[] ReadMemberIds()
    {
        const int headerSize = 2 * sizeof(uint);
        var capacity = Math.Max(16, checked((int)GetActiveProcessCount()));
        var size = checked(headerSize + capacity * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryJobBuffer(_job, BasicProcessIdList, buffer, size, 0)
                && Marshal.GetLastPInvokeError() != ErrorMoreData)
                throw NativeError("QueryInformationJobObject (members)");

            // A growing job can return a partial list. Stop the observed members and re-query.
            var count = Marshal.ReadInt32(buffer, sizeof(uint));
            if (count < 0 || count > capacity) throw new IOException("Invalid script job process list.");

            var pids = new uint[count];
            for (var i = 0; i < count; i++)
                pids[i] = checked((uint)Marshal.ReadIntPtr(buffer, headerSize + i * IntPtr.Size).ToInt64());
            return pids;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private void RequestStop(uint pid)
    {
        if (_terminating.ContainsKey(pid)) return;

        var process = OpenProcess(ProcessStopAccess, false, pid);
        try
        {
            if (process.IsInvalid)
            {
                // The member may have left the job while the list was being read.
                if (Marshal.GetLastPInvokeError() == ErrorInvalidParameter) return;
                throw NativeError("Open script job member");
            }

            // A PID can be recycled between the list and OpenProcess.
            if (!IsProcessInJob(process, _job, out var inJob)) throw NativeError("IsProcessInJob");
            if (!inJob || IsSignaled(process)) return;

            if (!TerminateProcess(process, 1))
            {
                var error = NativeError("Terminate script job member");
                if (IsSignaled(process)) return;
                if (error.NativeErrorCode != ErrorAccessDenied) throw error;
            }

            _terminating.Add(pid, process);
            process = null;
        }
        finally { process?.Dispose(); }
    }

    private static bool IsSignaled(SafeFileHandle process) => WaitForSingleObject(process, 0) switch
    {
        0 => true,
        WaitTimeout => false,
        _ => throw NativeError("Wait for script job member")
    };

    internal void BeginReadOutput(Action<string?, bool> line, Action<IOException> logReadError)
    {
        _ = ReadLinesAsync(_stdout, line, logReadError, isError: false, _outputCancellation.Token);
        _ = ReadLinesAsync(_stderr, line, logReadError, isError: true, _outputCancellation.Token);
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string?, bool> line,
        Action<IOException> logReadError, bool isError, CancellationToken ct)
    {
        try
        {
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } text)
                line(text, isError);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
        catch (IOException ex) { if (!ct.IsCancellationRequested) logReadError(ex); }
        finally { line(null, isError); }
    }

    internal void StopReadingOutput()
    {
        lock (_gate)
            if (!_disposed) _outputCancellation.Cancel();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _job.Dispose();
            foreach (var process in _terminating.Values) process.Dispose();
            _terminating.Clear();
            _outputCancellation.Cancel();
            _stdout.Dispose();
            _stderr.Dispose();
            _outputCancellation.Dispose();
        }
    }

    private static Win32Exception NativeError(string operation) => new(Marshal.GetLastPInvokeError(), operation);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long ProcessUserTime, JobUserTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, FillAttribute, Flags;
        public ushort ShowWindow, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public nint Descriptor;
        public int Inherit;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref JobExtendedLimit info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out JobAccounting info, int length, nint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool result);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryInformationJobObject")]
    private static extern bool QueryJobBuffer(SafeFileHandle job, int type, nint info, int length, nint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string directory,
        ref StartupInfoEx startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int kind);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out SafeFileHandle target,
        uint access, bool inherit, uint options);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes attributes,
        uint creation, uint flags, nint template);
}
