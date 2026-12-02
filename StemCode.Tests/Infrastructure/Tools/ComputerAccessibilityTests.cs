using FluentAssertions;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerAccessibilityTests
{
    [Fact]
    public void ResolvesExactFreshClickableElement()
    {
        ComputerElement node = ComputerAccessibility.Create("0.1", "Save", "Button", 10, 20, 30, 40, 1, true, 100, 100)!;
        node.Clickable.Should().BeTrue();
        ComputerDesktopRequest request = new("element_click", ElementId: node.Id, ElementName: node.Name, ElementRole: node.Role);
        ComputerAccessibility.Resolve([node], request).Should().Be((25, 40));
        ComputerElement moved = ComputerAccessibility.Create("0.1", "Save", "Button", 11, 20, 30, 40, 1, true, 100, 100)!;
        Action stale = () => ComputerAccessibility.Resolve([moved], request);
        stale.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void RejectsSensitiveAndOutsideWindowNodes()
    {
        ComputerAccessibility.Create("0.1", "Secret", "Password text", 0, 0, 20, 20, 1, true, 100, 100).Should().BeNull();
        ComputerAccessibility.Create("0.1", "Save", "Button", 90, 0, 20, 20, 1, true, 100, 100).Should().BeNull();
        ComputerElement node = ComputerAccessibility.Create("0.1", "Save", "Button", 0, 0, 20, 20, 1, false, 100, 100)!;
        node.Clickable.Should().BeFalse();
    }

    [Fact]
    public void RejectsAmbiguousMatches()
    {
        ComputerElement node = ComputerAccessibility.Create("0.1", "Save", "Button", 10, 20, 30, 40, 1, true, 100, 100)!;
        Action ambiguous = () => ComputerAccessibility.Resolve([node, node], new("element_click", ElementId: node.Id, ElementName: node.Name, ElementRole: node.Role));
        ambiguous.Should().Throw<InvalidOperationException>();
    }
}
