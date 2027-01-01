using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("Cubebuilder.Tests.OperatorTestFramework", "Cubebuilder.Tests")]

namespace Cubebuilder.Tests;

// xUnit v2 collection fixtures serialize their tests. Keep the standard runner and
// dispose the shared feed before the test host receives the assembly completion message.
public sealed class OperatorTestFramework(IMessageSink diagnostics) : XunitTestFramework(diagnostics)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName name, ISourceInformationProvider source, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(name, source, diagnostics)
    {
        protected override void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink sink,
            ITestFrameworkExecutionOptions options) =>
            base.RunTestCases(testCases, new DelegatingMessageSink(sink, message =>
            {
                if (message is ITestAssemblyFinished) LocalNuGetFeedFixture.DisposeShared();
            }), options);
    }
}
