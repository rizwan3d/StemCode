using System.Buffers.Binary;

namespace StemCode.Infrastructure.Tools;

internal static class ComputerImageValidation
{
    internal static (int Width, int Height) ReadPngDimensions(byte[] png)
    {
        if (png.Length < 45 || png.Length > ComputerPngEncoder.MaxEncodedBytes ||
            !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8)) != 13 ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            !png.AsSpan(png.Length - 8, 4).SequenceEqual("IEND"u8))
            throw new InvalidOperationException("Desktop capture did not return a bounded PNG image.");
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        if (width < 1 || height < 1 || (long)width * height > ComputerPngEncoder.MaxPixels)
            throw new InvalidOperationException("Desktop capture exceeds the supported pixel limit. Resize the window.");
        return (width, height);
    }
}
