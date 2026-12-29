using System.Threading.Channels;
using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>
/// Streams a local process's output through one reader in arrival order. The caller retains
/// the same line objects so completion can backfill any lines the sink did not commit.
/// </summary>
internal sealed class LiveScriptOutput : IDisposable
{
    private readonly Channel<ScriptOutputLine> _lines = Channel.CreateUnbounded<ScriptOutputLine>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task<bool> _handingOn;

    public LiveScriptOutput(ScriptOutputSink sink, CancellationToken ct)
    {
        if (sink == null) _lines.Writer.TryComplete();
        _handingOn = sink == null ? Task.FromResult(false) : Task.Run(() => HandOnAsync(sink, ct), CancellationToken.None);
    }

    public void Add(ScriptOutputLine line) => _lines.Writer.TryWrite(line);

    /// <summary>After the last line: whether every line was handed on, so that nobody stores them again.</summary>
    public Task<bool> EndAsync()
    {
        _lines.Writer.TryComplete();

        return _handingOn;
    }

    public void Dispose() => _lines.Writer.TryComplete();

    private async Task<bool> HandOnAsync(ScriptOutputSink sink, CancellationToken ct)
    {
        List<ScriptOutputLine> pending = null;
        try
        {
            while (await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var batch = pending ?? new List<ScriptOutputLine>();

                while (_lines.Reader.TryRead(out var line)) batch.Add(line);

                try
                {
                    await sink(batch, ct).ConfigureAwait(false);
                    pending = null;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return false;
                    Log.Warning(ex, "[Deploy] Live log streaming failed for a process on this server");
                    if (pending != null) return false;
                    pending = batch;
                }
            }

            return pending == null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _lines.Writer.TryComplete();
        }
    }
}
