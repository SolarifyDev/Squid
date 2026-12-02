using Squid.Core.Services.Machines.Connectivity;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Handlers.CommandHandlers.Machine;

public class TestKubernetesApiConnectionCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestKubernetesApiConnectionCommand, TestKubernetesApiConnectionResponse>
{
    public async Task<TestKubernetesApiConnectionResponse> Handle(IReceiveContext<TestKubernetesApiConnectionCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestDraftKubernetesApiAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestKubernetesApiConnectionResponse { Data = result };
    }
}

public class TestMachineConnectionDraftCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestMachineConnectionDraftCommand, TestMachineConnectionDraftResponse>
{
    public async Task<TestMachineConnectionDraftResponse> Handle(IReceiveContext<TestMachineConnectionDraftCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestDraftOfSavedAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestMachineConnectionDraftResponse { Data = result };
    }
}

public class TestMachineConnectionCommandHandler(ITargetConnectionTester tester) : ICommandHandler<TestMachineConnectionCommand, TestMachineConnectionResponse>
{
    public async Task<TestMachineConnectionResponse> Handle(IReceiveContext<TestMachineConnectionCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestSavedAsync(context.Message.MachineId, context.Message.SpaceId, cancellationToken).ConfigureAwait(false);

        return new TestMachineConnectionResponse { Data = result };
    }
}
