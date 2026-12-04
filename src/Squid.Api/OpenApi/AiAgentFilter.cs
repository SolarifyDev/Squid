using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-agent</c>: what an AI agent needs to call the operation, the facts <see cref="AgentOperationFacts"/> answers from the gate's own
/// decision table for that message (the same answer the agent catalog gives), so an MCP or CLI generator never guesses and the document cannot
/// drift from what is enforced. A canonical operation an agent can be answered 428 for also documents that response. Absent when the message is
/// unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class AiAgentFilter(OperationMessages messages, IPlannableOperations plannable) : IOperationFilter
{
    public const string Extension = "x-squid-agent";

    public const string PlanAlways = AgentOperationFacts.PlanAlways;

    public const string PlanBySpacePolicy = AgentOperationFacts.PlanBySpacePolicy;

    public const string PlanWhenTouchingProtectedEnvironment = AgentOperationFacts.PlanWhenTouchingProtectedEnvironment;

    public const string PlanNever = AgentOperationFacts.PlanNever;

    public const string PlanNotAvailable = AgentOperationFacts.PlanNotAvailable;

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        var facts = AgentOperationFacts.Of(message.Type, plannable);

        operation.Extensions[Extension] = ToExtension(facts);

        if (context.ApiDescription.IsCanonical() && CanAnswer428(facts)) operation.Responses.TryAdd(StatusCodes.Status428PreconditionRequired.ToString(), PreconditionRequired(context));
    }

    public static OpenApiObject Describe(Type messageType, IPlannableOperations plannable) => ToExtension(AgentOperationFacts.Of(messageType, plannable));

    private static OpenApiObject ToExtension(AgentOperationFactsDto facts) => new()
    {
        ["humanOnly"] = new OpenApiBoolean(facts.HumanOnly),
        ["plannable"] = new OpenApiBoolean(facts.Plannable),
        ["planRequired"] = new OpenApiString(facts.PlanRequired),
        ["idempotencyKeyRequired"] = new OpenApiBoolean(facts.IdempotencyKeyRequired),
        ["allowedWhenReadOnly"] = new OpenApiBoolean(facts.AllowedWhenReadOnly)
    };

    private static bool CanAnswer428(AgentOperationFactsDto facts) => facts.IdempotencyKeyRequired || facts.PlanRequired is PlanAlways or PlanBySpacePolicy or PlanWhenTouchingProtectedEnvironment;

    private static OpenApiResponse PreconditionRequired(OperationFilterContext context) => new()
    {
        Description = $"{ReasonPhrases.GetReasonPhrase(StatusCodes.Status428PreconditionRequired)} (AI agents only: errorKind PlanRequired or IdempotencyKeyRequired, see {Extension})",
        Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = context.SchemaGenerator.GenerateSchema(typeof(SquidResponse), context.SchemaRepository) } }
    };
}
