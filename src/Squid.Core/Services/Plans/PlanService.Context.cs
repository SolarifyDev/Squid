using System.Text.Json.Nodes;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    private PlanContext _ctx;

    // Set while this scope applies a plan: an operation of it that applies a plan again would overwrite _ctx, so it is refused instead.
    private bool _applying;

    private sealed class PlanContext
    {
        public int SpaceId { get; init; }
        public IReadOnlyList<PlanOperationDto> Operations { get; init; }
        public DateTimeOffset Now { get; init; }

        public List<PlanOperationPreviewDto> Previews { get; } = [];
        public List<(ResourceKind Kind, int Id)> Named { get; } = [];
        public string StateFingerprint { get; set; }
        public List<StampedResource> Stamped { get; set; } = [];

        // Applying only
        public PlanTokenPayload Token { get; set; }
        public AppliedPlan Earlier { get; set; }
        public bool Resuming => Earlier != null;
        public DateTime? HeldLock { get; set; }
        public bool Superseded { get; set; }
        public List<BoundOperation> Previewed { get; } = [];
        public ChangeRisk Risk { get; set; }
        public List<PlanOperationSummaryDto> Summaries { get; set; }
        public Dictionary<string, JsonNode> Results { get; } = new(StringComparer.Ordinal);
        public List<PlanOperationResultDto> OperationResults { get; } = [];
    }

    /// <summary>One operation while it is previewed: its preview, its bound message and what it refers to.</summary>
    private sealed class OperationContext
    {
        public PlanOperationDto Operation { get; init; }
        public PlanOperationPreviewDto Preview { get; init; }
        public BoundOperation Bound { get; set; }

        /// <summary>The dry-run step stopped the message right before its handler: every check of the pipeline passed.</summary>
        public bool Halted { get; set; }

        /// <summary>Environments the operation touches that its targets do not name (found by its previewer).</summary>
        public List<int> EnvironmentIds { get; } = [];
    }
}
