using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    private PlanContext _ctx;

    private sealed class PlanContext
    {
        public int SpaceId { get; init; }
        public IReadOnlyList<PlanOperationDto> Operations { get; init; }
        public DateTimeOffset Now { get; init; }

        public List<PlanOperationPreviewDto> Previews { get; } = [];
        public List<(ResourceKind Kind, int Id)> Named { get; } = [];
        public string StateFingerprint { get; set; }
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
