using FluentAssertions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerActionLeaseTests
{
    [Fact]
    public void ExclusiveActionLockIsReleasedOnDisposal()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("stemcode-lease-test-");
        string path = Path.Combine(directory.FullName, "action.lock");
        try
        {
            using (ComputerDesktopService.AcquireLease(path))
            {
                Action acquire = () => { using var second = ComputerDesktopService.AcquireLease(path); };
                acquire.Should().Throw<InvalidOperationException>();
            }
            using var reopened = ComputerDesktopService.AcquireLease(path);
        }
        finally { directory.Delete(recursive: true); }
    }
}
