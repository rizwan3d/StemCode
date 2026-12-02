using FluentAssertions;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerBackgroundTargetTests
{
    [Fact]
    public void RejectsExpiredAndOtherSessionTargetsBeforeProcessLookup()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ComputerBackgroundTarget target = new("session-a", "123:456", "Editor", "Sample", 100, 100, 1, now, []);
        ComputerDesktopRequest request = new("background_press", WindowId: "123:456", SessionId: "session-a");
        Action expired = () => target.Resolve(request, now);
        expired.Should().Throw<InvalidOperationException>();
        Action other = () => target.Resolve(request with { SessionId = "session-b" }, now.AddSeconds(-1));
        other.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData("Button", true)]
    [InlineData("AXButton", true)]
    [InlineData("push button", true)]
    [InlineData("Edit", false)]
    [InlineData("AXSecureTextField", false)]
    [InlineData("MenuItem", false)]
    public void OnlyAllowsNativeButtonRoles(string role, bool expected)
        => ComputerBackgroundTarget.IsButton(role).Should().Be(expected);
}
