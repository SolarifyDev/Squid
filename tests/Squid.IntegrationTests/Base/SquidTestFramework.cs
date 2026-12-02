using System.Reflection;
using Squid.IntegrationTests.Helpers;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Squid.IntegrationTests.Base.SquidTestFramework", "Squid.IntegrationTests")]

namespace Squid.IntegrationTests.Base;

/// <summary>
/// The default xUnit framework plus one assembly-level teardown: every database this process claimed is dropped before the assembly reports
/// finished. The runner waits for that report, so the drop completes inside the run; a ProcessExit handler instead races the test host being
/// ended by the runner. Also used by Squid.E2ETests through its own <c>TestFramework</c> attribute.
/// </summary>
public sealed class SquidTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) => new SquidTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
}

public sealed class SquidTestFrameworkExecutor(AssemblyName assemblyName, ISourceInformationProvider sourceInformationProvider, IMessageSink diagnosticMessageSink) : XunitTestFrameworkExecutor(assemblyName, sourceInformationProvider, diagnosticMessageSink)
{
    protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
    {
        using var runner = new SquidTestAssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);

        await runner.RunAsync().ConfigureAwait(false);
    }
}

public sealed class SquidTestAssemblyRunner(ITestAssembly testAssembly, IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions) : XunitTestAssemblyRunner(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
{
    protected override async Task BeforeTestAssemblyFinishedAsync()
    {
        TestDatabaseLifetime.DropOwned();

        await base.BeforeTestAssemblyFinishedAsync().ConfigureAwait(false);
    }
}
