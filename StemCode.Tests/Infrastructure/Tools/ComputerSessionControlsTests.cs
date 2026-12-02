using FluentAssertions;
using Moq;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerSessionControlsTests
{
    [Fact]
    public void ReservationExcludesOtherSessionsAndProcessesUntilReleased()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("stemcode-desktop-reservation-");
        try
        {
            Mock<IUserDataPathProvider> paths = new();
            paths.Setup(p => p.GetConfigurationFilePath()).Returns(Path.Combine(directory.FullName, "agent-profile.json"));
            using ComputerSessionControls first = new(paths.Object);
            using ComputerSessionControls second = new(paths.Object);
            first.Reserve("session-a");
            first.Status("session-a").Should().Contain("this session");
            using (first.BeginAction("session-a"))
            {
                Action release = first.Release;
                release.Should().Throw<InvalidOperationException>();
            }
            Action sameProcess = () => { using var lease = first.BeginAction("session-b"); };
            sameProcess.Should().Throw<InvalidOperationException>();
            Action anotherProcess = () => { using var lease = second.BeginAction("session-a"); };
            anotherProcess.Should().Throw<InvalidOperationException>();
            first.Release();
            using var reopened = second.BeginAction("session-b");
        }
        finally { directory.Delete(recursive: true); }
    }
}
