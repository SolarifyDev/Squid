using Mediator.Net;
using Mediator.Net.Binding;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.AgentGate;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Middlewares;

/// <summary>
/// A plan driver sends the caller's operations from inside its own handler. On a real Mediator.Net pipe holding the AI-agent gate and the
/// dry-run step (in production order) with an AI-agent caller: an operation the driver declares submitted is gated like a top-level call (a
/// human-only command is refused), while the same command sent without the declaration counts as nested and passes the gate.
/// </summary>
public class SubmittedOperationGatingTests
{
    [Theory]
    [InlineData(true, typeof(HumanOnlyOperationException))]
    [InlineData(false, typeof(DryRunHaltException))]
    public async Task OperationDeclaredSubmitted_IsGated_OneSentAsNestedIsNot(bool declareSubmitted, Type outcome)
    {
        var callContext = new HttpAgentCallContext();
        var dryRun = new DryRunScope();
        var origin = new Mock<ICallerOriginAccessor>();
        origin.SetupGet(o => o.IsAiAgent).Returns(true);
        DriverHandler.Setup(callContext, dryRun, declareSubmitted);

        var builder = new MediatorBuilder();
        builder.RegisterHandlers(new List<MessageBinding> { new(typeof(DriverRequest), typeof(DriverHandler)), new(typeof(HumanOnlyCommand), typeof(HumanOnlyHandler)) });
        builder.ConfigureGlobalReceivePipe(c =>
        {
            c.AddPipeSpecification(new AgentGateSpecification<IReceiveContext<IMessage>>(callContext, origin.Object, Mock.Of<IAgentRiskGate>()));
            c.AddPipeSpecification(new DryRunSpecification<IReceiveContext<IMessage>>(dryRun));
        });

        var response = await builder.Build().RequestAsync<DriverRequest, DriverResponse>(new DriverRequest());

        response.Failure.ShouldBeOfType(outcome);
    }

    public sealed class DriverRequest : IRequest
    {
    }

    public sealed class DriverResponse : IResponse
    {
        public Exception Failure { get; set; }
    }

    [HumanOnly]
    public sealed class HumanOnlyCommand : ICommand
    {
    }

    public sealed class HumanOnlyHandler : ICommandHandler<HumanOnlyCommand>
    {
        public Task Handle(IReceiveContext<HumanOnlyCommand> context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class DriverHandler : IRequestHandler<DriverRequest, DriverResponse>
    {
        private static IAgentCallContext _callContext;
        private static IDryRunScope _dryRun;
        private static bool _declare;

        public static void Setup(IAgentCallContext callContext, IDryRunScope dryRun, bool declare) => (_callContext, _dryRun, _declare) = (callContext, dryRun, declare);

        public async Task<DriverResponse> Handle(IReceiveContext<DriverRequest> context, CancellationToken cancellationToken)
        {
            context.TryGetService<IMediator>(out var mediator);

            var operation = new HumanOnlyCommand();
            _dryRun.Mark(operation);

            if (_declare) _callContext.Submit(operation);

            try
            {
                await mediator.SendAsync(operation, cancellationToken);

                return new DriverResponse();
            }
            catch (Exception ex)
            {
                return new DriverResponse { Failure = ex };
            }
        }
    }
}
