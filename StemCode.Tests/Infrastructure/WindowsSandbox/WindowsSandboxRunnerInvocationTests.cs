using FluentAssertions;
using StemCode.Infrastructure.WindowsSandbox;

namespace StemCode.Tests.Infrastructure.WindowsSandbox;

public sealed class WindowsSandboxRunnerInvocationTests
{
    [Fact]
    public void TryHandle_Should_ReturnFalse_ForRegularHostArguments()
    {
        bool handled = WindowsSandboxRunnerInvocation.TryHandle(
            ["--health-check"],
            out int exitCode);

        handled.Should().BeFalse();
        exitCode.Should().Be(0);
    }

    [Fact]
    public void TryHandle_Should_ReturnUsageError_WhenPipeArgumentsAreMissing()
    {
        bool handled = WindowsSandboxRunnerInvocation.TryHandle(
            ["--stemcode-windows-sandbox-runner"],
            out int exitCode);

        handled.Should().BeTrue();
        exitCode.Should().Be(2);
    }
}
