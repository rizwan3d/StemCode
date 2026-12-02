using FluentAssertions;
using Moq;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Storage;

namespace StemCode.Tests.Infrastructure.Storage;

public sealed class ComputerAccessSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    private ComputerAccessSettings Create()
    {
        Mock<IUserDataPathProvider> paths = new();
        paths.Setup(p => p.GetConfigurationFilePath()).Returns(Path.Combine(_root, "user", "agent-profile.json"));
        return new ComputerAccessSettings(paths.Object);
    }

    [Fact]
    public void ProjectOverridesGlobalAndPersistsAcrossInstances()
    {
        string first = Path.Combine(_root, "first");
        string second = Path.Combine(_root, "second");
        ComputerAccessSettings settings = Create();
        settings.SetGlobal(true);
        settings.SetProject(first, false);
        Create().GetStatus(first).Enabled.Should().BeFalse();
        Create().GetStatus(second).Enabled.Should().BeTrue();
        settings.SetProject(first, null);
        Create().GetStatus(first).Enabled.Should().BeTrue();
        settings.SetGlobal(false);
        settings.SetProject(first, true);
        Create().GetStatus(first).Enabled.Should().BeTrue();
        Create().GetStatus(second).Enabled.Should().BeFalse();
    }

    [Fact]
    public void ProjectFileCannotGrantDesktopConsent()
    {
        string project = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(project, ".stemcode"));
        File.WriteAllText(Path.Combine(project, ".stemcode", "computer-access.json"), """{"global":true}""");
        ComputerAccessSettings settings = Create();
        settings.SetGlobal(false);
        settings.GetStatus(project).Enabled.Should().BeFalse();
        settings.GetStatus(project).Project.Should().BeNull();
    }

    [Fact]
    public void MalformedSettingsFailClosed()
    {
        string directory = Path.Combine(_root, "user");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "computer-access.json"), """{"global":"true"}""");
        ComputerAccessStatus status = Create().GetStatus(_root);
        status.Valid.Should().BeFalse();
        status.Enabled.Should().BeFalse();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
