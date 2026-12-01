namespace StemCode.Application.Abstractions;

internal interface IComputerDesktopService
{
    Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken);
}

internal sealed record ComputerDesktopRequest(string Action, int X = 0, int Y = 0, string? Key = null, string? Text = null);

internal sealed record ComputerDesktopResult(string Action, int Width, int Height, int CursorX, int CursorY, string? ScreenshotPath = null);
