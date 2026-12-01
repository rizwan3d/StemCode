using FluentAssertions;
using Moq;
using StemCode.Application.Abstractions;
using StemCode.Application.Commands;
using StemCode.Application.Models;
using StemCode.Tests.Application.Tools;

namespace StemCode.Tests.Application.Commands;

public sealed class ComputerCommandHandlerTests
{
    [Theory]
    [InlineData("enable", "project", true)]
    [InlineData("disable", "project", false)]
    [InlineData("reset", "project", null)]
    [InlineData("enable", "global", true)]
    [InlineData("disable", "universal", false)]
    [InlineData("reset", "global", null)]
    public async Task UpdatesRequestedScope(string action, string scope, bool? enabled)
    {
        Mock<IComputerAccessSettings> settings = new();
        ReplSessionContext session = TestSessionFactory.Create();
        settings.Setup(s => s.GetStatus(session.WorkspacePath)).Returns(new ComputerAccessStatus(false, null, false));
        ComputerCommandHandler handler = new(settings.Object);
        await handler.ExecuteAsync(new ReplCommandContext("computer", action + " " + scope,
            [action, scope], "/computer " + action + " " + scope, session), CancellationToken.None);
        if (scope == "project")
            settings.Verify(s => s.SetProject(session.WorkspacePath, enabled), Times.Once);
        else
            settings.Verify(s => s.SetGlobal(enabled), Times.Once);
    }
}
