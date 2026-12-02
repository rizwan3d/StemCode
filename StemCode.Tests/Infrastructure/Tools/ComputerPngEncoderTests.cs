using System.Buffers.Binary;
using System.IO.Compression;
using FluentAssertions;
using StemCode.Infrastructure.Tools;

namespace StemCode.Tests.Infrastructure.Tools;

public sealed class ComputerPngEncoderTests
{
    [Fact]
    public void EncodesRgbPixelsInTopDownOrder()
    {
        byte[] png = ComputerPngEncoder.Encode([3, 2, 1, 0, 6, 5, 4, 0], 1, 2);
        png.Take(8).Should().Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)).Should().Be(1);
        BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)).Should().Be(2);
        int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        using MemoryStream data = new(png, 41, length);
        using ZLibStream unzip = new(data, CompressionMode.Decompress);
        using MemoryStream raw = new();
        unzip.CopyTo(raw);
        raw.ToArray().Should().Equal(new byte[] { 0, 1, 2, 3, 0, 4, 5, 6 });
    }

    [Fact]
    public void RejectsInvalidDimensionsAndBuffers()
    {
        Action invalid = () => ComputerPngEncoder.Encode([], int.MaxValue, int.MaxValue);
        invalid.Should().Throw<ArgumentException>();
    }
}
