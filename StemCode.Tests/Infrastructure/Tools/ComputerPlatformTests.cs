using FluentAssertions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerPlatformTests
{
    [Theory]
    [InlineData(":0", "x11", null, true)]
    [InlineData(":1.0", null, null, true)]
    [InlineData(":0", "wayland", "wayland-0", false)]
    [InlineData(":0", "x11", "wayland-0", false)]
    [InlineData("localhost:10.0", "x11", null, false)]
    [InlineData(null, null, null, false)]
    public void LinuxRequiresLocalX11(string? display, string? session, string? wayland, bool expected)
        => LinuxComputerDesktopService.IsLocalX11(display, session, wayland).Should().Be(expected);

    [Fact]
    public void ValidatesBoundedPng()
    {
        byte[] png = ComputerPngEncoder.Encode([1, 2, 3, 0], 1, 1);
        ComputerImageValidation.ReadPngDimensions(png).Should().Be((1, 1));
        png[0] = 0;
        Action invalid = () => ComputerImageValidation.ReadPngDimensions(png);
        invalid.Should().Throw<InvalidOperationException>();
    }
}
