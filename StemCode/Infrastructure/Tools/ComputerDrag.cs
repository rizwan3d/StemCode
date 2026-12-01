using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Tools;

internal static class ComputerDrag
{
    internal static void Validate(ComputerDesktopRequest request, int width, int height)
    {
        if (request.StartX < 0 || request.StartY < 0 || request.X < 0 || request.Y < 0 ||
            request.StartX >= width || request.X >= width || request.StartY >= height || request.Y >= height ||
            (request.StartX == request.X && request.StartY == request.Y))
            throw new ArgumentException("Both drag endpoints must be distinct and inside the approved window.");
    }

    // Bound the number of native operations; never leave a held button across calls.
    internal static IEnumerable<(int X, int Y)> Steps(ComputerDesktopRequest request)
    {
        const int count = 8;
        for (int step = 1; step <= count; step++)
            yield return (request.StartX + (request.X - request.StartX) * step / count,
                          request.StartY + (request.Y - request.StartY) * step / count);
    }
}
