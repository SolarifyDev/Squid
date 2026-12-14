using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Transport;

public interface ITargetScriptRunner : IScopedDependency
{
    Task<ScriptExecutionResult> RunAsync(Machine machine, string scriptBody, ScriptSyntax syntax, CancellationToken ct);
}

public class TargetScriptRunner : ITargetScriptRunner
{
    private readonly Lazy<ITransportRegistry> _transportRegistry;
    private readonly IEndpointContextBuilder _endpointContextBuilder;

    public TargetScriptRunner(Lazy<ITransportRegistry> transportRegistry, IEndpointContextBuilder endpointContextBuilder)
    {
        _transportRegistry = transportRegistry;
        _endpointContextBuilder = endpointContextBuilder;
    }

    public async Task<ScriptExecutionResult> RunAsync(Machine machine, string scriptBody, ScriptSyntax syntax, CancellationToken ct)
    {
        var style = CommunicationStyleParser.Parse(machine.Endpoint);
        var transport = _transportRegistry.Value.Resolve(style);

        if (transport == null)
            return Fail($"No transport for communication style {style}");

        var endpointContext = await _endpointContextBuilder.BuildAsync(machine, transport.Variables, ct).ConfigureAwait(false);
        var variables = transport.Variables.ContributeVariables(endpointContext);

        var request = new ScriptExecutionRequest
        {
            Machine = machine,
            ScriptBody = scriptBody,
            ExecutionMode = ExecutionMode.DirectScript,
            ContextPreparationPolicy = ContextPreparationPolicy.Apply,
            Syntax = syntax,
            Variables = variables,
            EndpointContext = endpointContext,
            Masker = BuildSensitiveMasker(variables)
        };

        var result = await transport.Strategy.ExecuteScriptAsync(request, ct).ConfigureAwait(false);

        return MaskOutput(result, request.Masker);
    }

    // Health-check output is persisted and shown in the UI; mask account secrets like the deploy path does.
    private static SensitiveValueMasker BuildSensitiveMasker(List<VariableDto> variables)
    {
        var masker = new SensitiveValueMasker(variables.Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value)).Select(v => v.Value));

        return masker.ValueCount > 0 ? masker : null;
    }

    private static ScriptExecutionResult MaskOutput(ScriptExecutionResult result, SensitiveValueMasker masker)
    {
        if (masker == null || result == null) return result;

        result.LogLines = result.LogLines?.Select(masker.Mask).ToList();
        result.StderrLines = result.StderrLines?.Select(masker.Mask).ToList();
        if (result.UnacknowledgedOutput != null)
            result.UnacknowledgedOutput = result.UnacknowledgedOutput
                .Select(line => new ScriptOutputLine(masker.Mask(line.Text), line.IsStdErr) { Committed = line.Committed })
                .ToList();

        return result;
    }

    private static ScriptExecutionResult Fail(string message) => new()
    {
        Success = false,
        ExitCode = 1,
        LogLines = new List<string> { message }
    };
}
