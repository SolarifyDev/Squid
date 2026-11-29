using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.E2ETests.Infrastructure;

public class CapturingExecutionStrategy : IExecutionStrategy
{
    private readonly object _lock = new();
    private readonly List<ScriptExecutionRequest> _capturedRequests = new();
    private readonly Dictionary<string, byte[]> _packageFiles = new(StringComparer.Ordinal);

    public List<ScriptExecutionRequest> CapturedRequests => _capturedRequests;

    /// <summary>
    /// The bytes of every package file a captured request referenced, read while the script "runs", keyed by the file's path. The server removes its copies of the
    /// acquired packages once the deployment ends, so a test that checks what was delivered reads it here, not from disk afterwards.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]> PackageFiles
    {
        get { lock (_lock) return new Dictionary<string, byte[]>(_packageFiles, StringComparer.Ordinal); }
    }

    public Func<ScriptExecutionRequest, ScriptExecutionResult> ResultFactory { get; set; }

    public Task<ScriptExecutionResult> ExecuteScriptAsync(
        ScriptExecutionRequest request, CancellationToken ct)
    {
        lock (_lock)
        {
            _capturedRequests.Add(request);

            foreach (var package in request.PackageReferences ?? [])
                if (!string.IsNullOrEmpty(package?.LocalPath) && File.Exists(package.LocalPath))
                    _packageFiles[package.LocalPath] = File.ReadAllBytes(package.LocalPath);
        }

        // ResultFactory may Thread.Sleep to simulate a long-running script. The
        // pipeline's ct fires during that sleep but Thread.Sleep can't observe it.
        // After the factory returns, honour cancellation here so the pipeline sees
        // OperationCanceledException and transitions the task to TaskState.Cancelled
        // (production behaviour: a real strategy checks ct between poll/complete
        // round-trips).
        var result = ResultFactory != null
            ? ResultFactory(request)
            : new ScriptExecutionResult { Success = true, ExitCode = 0 };

        ct.ThrowIfCancellationRequested();

        return Task.FromResult(result);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _capturedRequests.Clear();
            _packageFiles.Clear();
        }

        ResultFactory = null;
    }
}
