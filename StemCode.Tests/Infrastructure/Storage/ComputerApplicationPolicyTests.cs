using FluentAssertions;
using Moq;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Storage;

namespace StemCode.Tests.Infrastructure.Storage;

public sealed class ComputerApplicationPolicyTests
{
    [Fact]
    public void DenyAndAllowlistPersistAndUnverifiedPortalCannotBypassRestrictions()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("stemcode-app-policy-");
        try
        {
            Mock<IUserDataPathProvider> paths = new();
            paths.Setup(p => p.GetConfigurationFilePath()).Returns(Path.Combine(directory.FullName, "agent-profile.json"));
            ComputerApplicationPolicy policy = new(paths.Object);
            policy.Authorize("Editor");
            Action implicitBackground = () => policy.AuthorizeBackground("Editor");
            implicitBackground.Should().Throw<InvalidOperationException>();
            policy.Set("Browser", false);
            ComputerApplicationPolicy restored = new(paths.Object);
            Action blocked = () => restored.Authorize("browser");
            blocked.Should().Throw<InvalidOperationException>();
            Action unknown = () => restored.Authorize(null);
            unknown.Should().Throw<InvalidOperationException>();
            restored.Set("Editor", true);
            restored.SetRestricted(true);
            restored.Authorize("editor");
            restored.AuthorizeBackground("editor");
            Action backgroundDenied = () => restored.AuthorizeBackground("Browser");
            backgroundDenied.Should().Throw<InvalidOperationException>();
            Action unlisted = () => restored.Authorize("Calculator");
            unlisted.Should().Throw<InvalidOperationException>();
            restored.SetRestricted(false);
            restored.Set("Browser", null);
            restored.Authorize(null);
        }
        finally { directory.Delete(recursive: true); }
    }
}
