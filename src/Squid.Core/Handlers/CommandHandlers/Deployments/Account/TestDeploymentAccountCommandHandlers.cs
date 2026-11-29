using Squid.Core.Services.Deployments.Account.Testing;
using Squid.Message.Commands.Deployments.Account;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.Account;

public class TestDeploymentAccountCommandHandler(IAccountConnectionTester tester) : ICommandHandler<TestDeploymentAccountCommand, TestDeploymentAccountResponse>
{
    public async Task<TestDeploymentAccountResponse> Handle(IReceiveContext<TestDeploymentAccountCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestDraftAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestDeploymentAccountResponse { Data = result };
    }
}

public class TestSavedDeploymentAccountCommandHandler(IAccountConnectionTester tester) : ICommandHandler<TestSavedDeploymentAccountCommand, TestDeploymentAccountResponse>
{
    public async Task<TestDeploymentAccountResponse> Handle(IReceiveContext<TestSavedDeploymentAccountCommand> context, CancellationToken cancellationToken)
    {
        var result = await tester.TestSavedAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestDeploymentAccountResponse { Data = result };
    }
}

public class TestDeploymentAccountTargetsCommandHandler(IAccountConnectionTester tester) : ICommandHandler<TestDeploymentAccountTargetsCommand, TestDeploymentAccountTargetsResponse>
{
    public async Task<TestDeploymentAccountTargetsResponse> Handle(IReceiveContext<TestDeploymentAccountTargetsCommand> context, CancellationToken cancellationToken)
    {
        var results = await tester.TestTargetsAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new TestDeploymentAccountTargetsResponse { Data = results };
    }
}
