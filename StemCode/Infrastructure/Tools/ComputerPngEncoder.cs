using System.Buffers.Binary;
using System.IO.Compression;

namespace StemCode.Infrastructure.Tools;

// Small, dependency-free PNG encoder for bounded, top-down BGRA window captures.
internal static class ComputerPngEncoder
{
    internal const int MaxPixels = 4_000_000;
    internal const int MaxEncodedBytes = 4 * 1024 * 1024;

    internal static byte[] Encode(byte[] pixels, int width, int height)
    {
        if (width < 1 || height < 1 || (long)width * height > MaxPixels ||
            pixels.Length != (long)width * height * 4)
            throw new ArgumentException("Invalid or oversized window image.");

        using MemoryStream compressed = new();
        using (ZLibStream zip = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] row = new byte[checked(width * 3 + 1)];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int source = (y * width + x) * 4;
                    int dest = x * 3 + 1;
                    row[dest] = pixels[source + 2];
                    row[dest + 1] = pixels[source + 1];
                    row[dest + 2] = pixels[source];
                }
                zip.Write(row);
            }
        }

        using MemoryStream result = new();
        result.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        header[9] = 2;
        WriteChunk(result, "IHDR"u8, header);
        WriteChunk(result, "IDAT"u8, compressed.ToArray());
        WriteChunk(result, "IEND"u8, []);
        if (result.Length > MaxEncodedBytes)
            throw new InvalidOperationException("Window screenshot exceeds the image size limit. Resize the window and try again.");
        return result.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        output.Write(type);
        output.Write(data);
        uint crc = 0xffffffff;
        foreach (byte value in type) crc = Update(crc, value);
        foreach (byte value in data) crc = Update(crc, value);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        output.Write(number);
    }

    private static uint Update(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }
}
