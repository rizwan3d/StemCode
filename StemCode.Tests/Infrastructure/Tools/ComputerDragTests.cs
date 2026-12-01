using FluentAssertions;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerDragTests
{
    [Fact]
    public void DragEndsAtRequestedPointAndStaysWithinBounds()
    {
        ComputerDesktopRequest request = new("drag", 2, 80, StartX: 90, StartY: 10);
        ComputerDrag.Validate(request, 100, 100);
        var steps = ComputerDrag.Steps(request).ToArray();
        steps.Should().HaveCount(8);
        steps.Last().Should().Be((2, 80));
        steps.Should().OnlyContain(p => p.X >= 2 && p.X <= 90 && p.Y >= 10 && p.Y <= 80);
    }

    [Fact]
    public void RejectsOutOfWindowEndpoints()
    {
        Action invalid = () => ComputerDrag.Validate(new("drag", 100, 10, StartX: 1, StartY: 2), 100, 100);
        invalid.Should().Throw<ArgumentException>();
    }
}
