using System.Threading.Channels;
using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>
/// Hands the output of a process on this server to the task log while the process runs. The process's reader threads only put a line in a queue; one
/// reader hands on, in order, whatever has gathered since it last did. Best effort, as for agents: when handing on fails, <see cref="EndAsync"/>
/// says so and the caller stores the whole output at the end (a line may then be there twice). A sink that keeps its own failure to itself
/// is taken at its word: what it could not store is missing.
/// </summary>
internal sealed class LiveScriptOutput : IDisposable
{
    private readonly Channel<ScriptOutputLine> _lines = Channel.CreateUnbounded<ScriptOutputLine>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task<bool> _handingOn;

    public LiveScriptOutput(ScriptOutputSink sink, CancellationToken ct)
    {
        _handingOn = sink == null ? Task.FromResult(false) : Task.Run(() => HandOnAsync(sink, ct), CancellationToken.None);
    }

    public void Add(string text, bool isStdErr) => _lines.Writer.TryWrite(new ScriptOutputLine(text, isStdErr));

    /// <summary>After the last line: whether every line was handed on, so that nobody stores them again.</summary>
    public Task<bool> EndAsync()
    {
        _lines.Writer.TryComplete();

        return _handingOn;
    }

    public void Dispose() => _lines.Writer.TryComplete();

    private async Task<bool> HandOnAsync(ScriptOutputSink sink, CancellationToken ct)
    {
        try
        {
            while (await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var batch = new List<ScriptOutputLine>();

                while (_lines.Reader.TryRead(out var line)) batch.Add(line);

                await sink(batch, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Deploy] Live log streaming failed for a process on this server");

            return false;
        }
    }
}
