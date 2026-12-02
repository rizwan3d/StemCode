using FluentAssertions;
using StemCode.Application.Abstractions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerImageTransformTests
{
    [Fact]
    public void AutomaticallyResizesLargeWindow()
    {
        byte[] pixels = new byte[2000 * 1000 * 4];
        byte[] png = ComputerImageTransform.FromPixels(pixels, 2000, 1000, new("screenshot"), 2000, 1000);
        ComputerImageValidation.ReadPngDimensions(png).Should().Be((1600, 800));
    }

    [Fact]
    public void ZoomUsesNativePixelsAndLogicalWindowCoordinates()
    {
        byte[] pixels = new byte[8 * 4 * 4];
        byte[] source = ComputerPngEncoder.Encode(pixels, 8, 4);
        ComputerDesktopRequest request = new("zoom", 1, 0, RegionWidth: 2, RegionHeight: 2);
        byte[] png = ComputerImageTransform.FromPng(source, request, 4, 2);
        ComputerImageValidation.ReadPngDimensions(png).Should().Be((4, 4));
    }

    [Fact]
    public void RejectsOutOfBoundsRegion()
    {
        ComputerDesktopRequest request = new("zoom", 3, 0, RegionWidth: 2, RegionHeight: 1);
        Action invalid = () => ComputerImageTransform.FromPixels(new byte[64], 4, 4, request, 4, 4);
        invalid.Should().Throw<ArgumentException>();
    }
}
