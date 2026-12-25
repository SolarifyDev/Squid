using System.Text;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Plans;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    private sealed class RunContext : IDisposable
    {
        public RunContext(ClaimedRun claim, CancellationToken workerToken)
        {
            Claim = claim;
            WorkerToken = workerToken;
            Duration = new CancellationTokenSource();
            Run = CancellationTokenSource.CreateLinkedTokenSource(workerToken, Duration.Token);
            Heartbeat = CancellationTokenSource.CreateLinkedTokenSource(workerToken);
        }

        // The claim and how the run is stopped.
        public ClaimedRun Claim { get; }
        public CancellationToken WorkerToken { get; }
        public CancellationTokenSource Duration { get; }
        public CancellationTokenSource Run { get; }
        public CancellationTokenSource Heartbeat { get; }
        public Task HeartbeatTask { get; set; }
        public bool Lost { get; set; }
        public bool Cancelling { get; set; }
        public CancellationToken Token => Run.Token;

        // What the run works from.
        public AssistantModelSettings Settings { get; set; }
        public AssistantRunLimits Limits { get; set; }
        public IModelClient Client { get; set; }
        public ModelConnection Connection { get; set; }
        public RunOwner Owner { get; set; }
        public string SpaceName { get; set; }
        public string SystemPrompt { get; set; }
        public int FixedTokens { get; set; }
        public IReadOnlyList<ModelToolDefinition> Tools { get; set; }
        public List<ModelMessage> Messages { get; set; }

        // The apply this turn is waiting for a person to approve, once a call of it asked for one.
        public AwaitingApproval Awaiting { get; set; }
        public PlanConfirmationDto AwaitedConfirmation { get; set; }

        // The text of the turn that has not reached the stream yet.
        public StringBuilder PendingText { get; } = new();
        public DateTime LastFlush { get; set; } = DateTime.UtcNow;

        // Whether text of the model call being streamed reached the stream: a retry of that call has to tell the client to drop it.
        public bool TextShown { get; set; }

        // An answer the output limit cut off, carried until the model has finished it: its text so far, what its calls cost, whether the next request asks to continue, and how many cut-offs in a row added no text.
        public StringBuilder Carry { get; } = new();
        public ModelUsage CarryUsage { get; set; }
        public ModelProviderState CarryState { get; set; }
        public bool Continuing { get; set; }
        public int FruitlessContinuations { get; set; }

        public TimeSpan? ArmedRunDuration { get; set; }
        public bool TimedOut => Duration.IsCancellationRequested;

        public void ClearCarry()
        {
            Carry.Clear();
            CarryUsage = null;
            CarryState = null;
            FruitlessContinuations = 0;
        }

        public void Dispose()
        {
            Heartbeat.Dispose();
            Run.Dispose();
            Duration.Dispose();
        }
    }
}
