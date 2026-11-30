using Squid.Core.Services.Machines.Connectivity;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class TestKubernetesApiConnectionCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestKubernetesApiConnectionCommand, TestConnectionResponse>
{
    public async Task<TestConnectionResponse> Handle(IReceiveContext<TestKubernetesApiConnectionCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestDraftKubernetesApiAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestConnectionResponse { Data = result };
    }
}

public class TestMachineConnectionDraftCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestMachineConnectionDraftCommand, TestConnectionResponse>
{
    public async Task<TestConnectionResponse> Handle(IReceiveContext<TestMachineConnectionDraftCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestDraftOfSavedAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestConnectionResponse { Data = result };
    }
}

public class TestMachineConnectionCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestMachineConnectionCommand, TestConnectionResponse>
{
    public async Task<TestConnectionResponse> Handle(IReceiveContext<TestMachineConnectionCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestSavedAsync(context.Message.MachineId, context.Message.SpaceId, cancellationToken).ConfigureAwait(false);

        return new TestConnectionResponse { Data = result };
    }
}
