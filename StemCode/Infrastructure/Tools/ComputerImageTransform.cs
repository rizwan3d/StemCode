using System.Buffers.Binary;
using System.IO.Compression;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

// Decode a bounded subset of PNG without adding a platform-dependent image library.
// Source pixels are top-down BGRA; output is always a bounded RGB PNG.
internal static class ComputerImageTransform
{
    internal const int MaxSourcePixels = 24_000_000;
    internal const int MaxSourceBytes = 32 * 1024 * 1024;
    internal const int DefaultEdge = 1600;

    internal static byte[] FromPng(byte[] png, ComputerDesktopRequest request, int windowWidth, int windowHeight)
    {
        var (pixels, width, height) = Decode(png);
        return FromPixels(pixels, width, height, request, windowWidth, windowHeight);
    }

    internal static byte[] FromPixels(byte[] pixels, int width, int height, ComputerDesktopRequest request,
        int windowWidth, int windowHeight)
    {
        if (width <= 0 || height <= 0 || (long)width * height > MaxSourcePixels ||
            pixels.Length != (long)width * height * 4 || windowWidth <= 0 || windowHeight <= 0)
            throw new ArgumentException("Invalid source image dimensions.");

        int left = 0, top = 0, right = width, bottom = height;
        if (request.Action == "zoom")
        {
            if (request.X < 0 || request.Y < 0 || request.RegionWidth <= 0 || request.RegionHeight <= 0 ||
                (long)request.X + request.RegionWidth > windowWidth ||
                (long)request.Y + request.RegionHeight > windowHeight)
                throw new ArgumentException("Zoom region must be entirely inside the approved window.");
            left = (int)((long)request.X * width / windowWidth);
            top = (int)((long)request.Y * height / windowHeight);
            right = (int)(((long)(request.X + request.RegionWidth) * width + windowWidth - 1) / windowWidth);
            bottom = (int)(((long)(request.Y + request.RegionHeight) * height + windowHeight - 1) / windowHeight);
        }
        int sourceWidth = right - left, sourceHeight = bottom - top;
        // No artificial upscaling; zoom is a native-resolution crop before downsampling.
        int edge = request.MaxImageEdge == 0 ? DefaultEdge : request.MaxImageEdge;
        if (edge is < 256 or > 1920) throw new ArgumentException("Image edge must be between 256 and 1920 pixels.");
        double factor = Math.Min(1.0, (double)edge / Math.Max(sourceWidth, sourceHeight));
        int outWidth = Math.Max(1, (int)Math.Floor(sourceWidth * factor));
        int outHeight = Math.Max(1, (int)Math.Floor(sourceHeight * factor));
        while (true)
        {
            byte[] result = new byte[checked(outWidth * outHeight * 4)];
            for (int y = 0; y < outHeight; y++)
            for (int x = 0; x < outWidth; x++)
            {
                int sx = left + (int)(((2L * x + 1) * sourceWidth) / (2L * outWidth));
                int sy = top + (int)(((2L * y + 1) * sourceHeight) / (2L * outHeight));
                Buffer.BlockCopy(pixels, (sy * width + sx) * 4, result, (y * outWidth + x) * 4, 4);
            }
            try { return ComputerPngEncoder.Encode(result, outWidth, outHeight); }
            catch (InvalidOperationException) when (Math.Max(outWidth, outHeight) > 256)
            {
                outWidth = Math.Max(1, outWidth * 3 / 4);
                outHeight = Math.Max(1, outHeight * 3 / 4);
            }
        }
    }

    private static (byte[] Pixels, int Width, int Height) Decode(byte[] png)
    {
        if (png.Length < 45 || png.Length > MaxSourceBytes ||
            !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8)) != 13 ||
            !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidOperationException("Invalid or oversized PNG capture.");
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        int color = png[25];
        int channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (width < 1 || height < 1 || (long)width * height > MaxSourcePixels ||
            png[24] != 8 || channels == 0 || png[26] != 0 || png[27] != 0 || png[28] != 0)
            throw new InvalidOperationException("Unsupported screenshot PNG format or size.");

        using MemoryStream compressed = new();
        byte[]? palette = null, transparency = null;
        bool ended = false;
        for (int offset = 8; offset <= png.Length - 12;)
        {
            int count = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            if (count < 0 || count > png.Length - offset - 12)
                throw new InvalidOperationException("Invalid PNG chunk length.");
            ReadOnlySpan<byte> type = png.AsSpan(offset + 4, 4);
            ReadOnlySpan<byte> data = png.AsSpan(offset + 8, count);
            if (type.SequenceEqual("IDAT"u8)) compressed.Write(data);
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (count is < 3 or > 768 || count % 3 != 0) throw new InvalidOperationException("Invalid PNG palette.");
                palette = data.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (count > 256) throw new InvalidOperationException("Invalid PNG transparency table.");
                transparency = data.ToArray();
            }
            else if (type.SequenceEqual("IEND"u8)) { ended = true; break; }
            offset += count + 12;
        }
        if (!ended || compressed.Length == 0) throw new InvalidOperationException("Incomplete PNG capture.");
        compressed.Position = 0;
        using ZLibStream zip = new(compressed, CompressionMode.Decompress);
        int stride = checked(width * channels);
        byte[] previous = new byte[stride], row = new byte[stride], pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            int filter = zip.ReadByte();
            if (filter is < 0 or > 4) throw new InvalidOperationException("Invalid PNG scanline filter.");
            zip.ReadExactly(row);
            for (int i = 0; i < stride; i++)
            {
                int a = i >= channels ? row[i - channels] : 0;
                int b = previous[i];
                int c = i >= channels ? previous[i - channels] : 0;
                int correction = filter switch { 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c), _ => 0 };
                row[i] = unchecked((byte)(row[i] + correction));
            }
            for (int x = 0; x < width; x++)
            {
                int source = x * channels, dest = (y * width + x) * 4;
                byte red, green, blue, alpha = 255;
                if (color == 3)
                {
                    int p = row[source] * 3;
                    if (palette is null || p + 2 >= palette.Length) throw new InvalidOperationException("Invalid palette index.");
                    red = palette[p]; green = palette[p + 1]; blue = palette[p + 2];
                    if (transparency is not null && row[source] < transparency.Length) alpha = transparency[row[source]];
                }
                else if (color is 0 or 4)
                {
                    red = green = blue = row[source];
                    if (color == 4) alpha = row[source + 1];
                    else if (transparency is { Length: 2 } && BinaryPrimitives.ReadUInt16BigEndian(transparency) == red) alpha = 0;
                }
                else
                {
                    red = row[source]; green = row[source + 1]; blue = row[source + 2];
                    if (color == 6) alpha = row[source + 3];
                    else if (transparency is { Length: 6 } && BinaryPrimitives.ReadUInt16BigEndian(transparency) == red &&
                        BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2)) == green &&
                        BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4)) == blue) alpha = 0;
                }
                // Composite transparent pixels against white rather than exposing hidden RGB data.
                pixels[dest] = Composite(blue, alpha);
                pixels[dest + 1] = Composite(green, alpha);
                pixels[dest + 2] = Composite(red, alpha);
                pixels[dest + 3] = 255;
            }
            (row, previous) = (previous, row);
        }
        if (zip.ReadByte() != -1) throw new InvalidOperationException("Unexpected PNG image data.");
        return (pixels, width, height);
    }

    private static byte Composite(byte value, byte alpha) => (byte)((value * alpha + 255 * (255 - alpha)) / 255);

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
