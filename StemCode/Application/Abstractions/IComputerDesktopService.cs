namespace StemCode.Application.Abstractions;

internal interface IComputerDesktopService
{
    Task<ComputerDesktopResult> ExecuteAsync(ComputerDesktopRequest request, CancellationToken cancellationToken);
}

internal sealed record ComputerDesktopRequest(string Action, int X = 0, int Y = 0, string? Key = null,
    string? Text = null, string? WindowId = null, string? Direction = null, int Amount = 0, int DurationMs = 0, int StartX = 0, int StartY = 0);

internal sealed record ComputerDesktopResult(string Action, int Width, int Height, int CursorX, int CursorY,
    string WindowId, string WindowTitle, string Application, byte[]? ScreenshotPng = null,
    string? Backend = null, bool WindowInputSupported = true);
